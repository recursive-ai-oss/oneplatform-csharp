using OnePlatform.Printing;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>
/// Printing on the systems that print through their own spooler. Every job here goes to a file (Windows: the "Microsoft Print to PDF"
/// printer with an output file; macOS: a save job), never to a real printer. Set <c>ONEPLATFORM_PRINT_OUT</c> to a folder to keep the files.
/// </summary>
public sealed class PrintSystemTests
{
    private static readonly int[] TwoPagesFromTheSecond = [1, 2], Collated = [0, 1, 0, 1], OnceEach = [0, 1];
    private const string PdfPrinter = "Microsoft Print to PDF";

    // A page that shows which page it is: a border, a diagonal and the page number in big blocks, so a printed file can be read by eye.
    private static PrintPageBitmap Page(PrintPageRequest r)
    {
        var (w, h) = r.PreferredSize;
        var px = new byte[w * h * 4];
        Array.Fill(px, (byte)255);
        void Set(int x, int y, byte b, byte g, byte rr)
        {
            if (x < 0 || y < 0 || x >= w || y >= h)
            {
                return;
            }

            var i = (y * w + x) * 4;
            px[i] = b;
            px[i + 1] = g;
            px[i + 2] = rr;
            px[i + 3] = 255;
        }

        var t = Math.Max(2, w / 150);
        for (var x = 0; x < w; x++)
        {
            for (var k = 0; k < t; k++)
            {
                Set(x, k, 0, 0, 0);
                Set(x, h - 1 - k, 0, 0, 0);
            }
        }

        for (var y = 0; y < h; y++)
        {
            for (var k = 0; k < t; k++)
            {
                Set(k, y, 0, 0, 0);
                Set(w - 1 - k, y, 0, 0, 0);
            }

            Set(y * w / h, y, 0, 0, 255);
        }

        // 3x5 digit font, one bit per cell, most significant bit first.
        ReadOnlySpan<ushort> font = [0x7B6F, 0x2C97, 0x73E7, 0x73CF, 0x5BC9, 0x79CF, 0x79EF, 0x7249, 0x7BEF, 0x7BCF];
        var cell = w / 12;
        var digit = (r.PageIndex + 1) % 10;
        for (var gy = 0; gy < 5; gy++)
        {
            for (var gx = 0; gx < 3; gx++)
            {
                if ((font[digit] & (1 << (14 - (gy * 3 + gx)))) == 0)
                {
                    continue;
                }

                for (var y = 0; y < cell; y++)
                {
                    for (var x = 0; x < cell; x++)
                    {
                        Set(w / 3 + gx * cell + x, h / 4 + gy * cell + y, 0, 0, 0);
                    }
                }
            }
        }

        return new PrintPageBitmap(w, h, px);
    }

    private static string OutDir()
    {
        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_PRINT_OUT");
        if (string.IsNullOrEmpty(dir))
        {
            dir = Directory.CreateTempSubdirectory("oneplatform-print").FullName;
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PrintDocument Doc(int pages, List<int>? asked = null) => new()
    {
        Title = "OnePlatform print test",
        Pdf = OnePlatform.Tests.DBus.TestPdf.Make(pages),
        PageCount = pages,
        RenderPage = r =>
        {
            asked?.Add(r.PageIndex);
            return Page(r);
        },
    };

    [Fact]
    public async Task WindowsPrintsTheChosenPagesToThePdfPrinterWithoutADialog()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        using var service = new PrintService();
        using var session = Open(service, new PrintSettings { Printer = PdfPrinter, PageRanges = [new PageRange(2, 3)] });
        Assert.Equal(PdfPrinter, session.Settings.Printer);
        Assert.InRange(session.Settings.PaperWidthPoints, 400, 700); // a real sheet: A4 is 595 x 842, Letter 612 x 792

        var asked = new List<int>();
        var file = Path.Combine(OutDir(), "windows-print.pdf");
        File.Delete(file);
        var result = await session.PrintAsync(Doc(4, asked), new PrintJobOptions { OutputFile = file }, TestContext.Current.CancellationToken);
        Assert.False(result.Cancelled);
        Assert.Equal(2, result.PagesSent);
        Assert.Equal(TwoPagesFromTheSecond, asked);
        Assert.True(File.Exists(file), "the printer wrote no file");
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(file), 0, 4));
    }

    [Theory]
    [InlineData(595, 842, false)]
    [InlineData(612, 792, false)]
    [InlineData(595, 842, true)]
    public async Task WindowsPrintsOnTheChosenPaperAndOrientation(int widthPt, int heightPt, bool landscape)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        using var service = new PrintService();
        var settings = new PrintSettings
        {
            Printer = PdfPrinter,
            PaperWidthPoints = widthPt,
            PaperHeightPoints = heightPt,
            Orientation = landscape ? PrintOrientation.Landscape : PrintOrientation.Portrait,
        };
        using var session = Open(service, settings);
        var file = Path.Combine(OutDir(), $"windows-paper-{widthPt}x{heightPt}{(landscape ? "-landscape" : "")}.pdf");
        File.Delete(file);
        _ = await session.PrintAsync(Doc(1), new PrintJobOptions { OutputFile = file }, TestContext.Current.CancellationToken);

        // The sheet the printer was given, read back from the file it wrote: /MediaBox [0 0 w h] in points.
        var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file));
        var m = System.Text.RegularExpressions.Regex.Match(text, @"/MediaBox\s*\[\s*[-\d.]+\s+[-\d.]+\s+([\d.]+)\s+([\d.]+)\s*\]");
        Assert.True(m.Success, "no /MediaBox in the printed file");
        var w = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var h = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(landscape ? heightPt : widthPt, w, 3.0);
        Assert.Equal(landscape ? widthPt : heightPt, h, 3.0);
    }

    [Fact]
    public async Task WindowsCopiesAreCollatedOrPageByPageAsAsked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        using var service = new PrintService();
        var file = Path.Combine(OutDir(), "windows-copies.pdf");

        using (var collated = Open(service, new PrintSettings { Printer = PdfPrinter, Copies = 2, Collate = true }))
        {
            var asked = new List<int>();
            var r = await collated.PrintAsync(Doc(2, asked), new PrintJobOptions { OutputFile = file }, TestContext.Current.CancellationToken);
            Assert.Equal(4, r.PagesSent);
            Assert.Equal(Collated, asked);
        }

        using (var plain = Open(service, new PrintSettings { Printer = PdfPrinter, Copies = 2, Collate = false }))
        {
            var asked = new List<int>();
            var r = await plain.PrintAsync(Doc(2, asked), new PrintJobOptions { OutputFile = file }, TestContext.Current.CancellationToken);
            Assert.Equal(4, r.PagesSent);
            Assert.Equal(OnceEach, asked); // each page is drawn once and sent twice
        }
    }

    [Fact]
    public async Task WindowsErrorsNameWhatIsWrong()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        using var service = new PrintService();
        var unknown = Assert.Throws<PrintException>(() => service.OpenSession(new PrintSettings { Printer = "No such printer" }));
        Assert.Equal(PrintFailure.InvalidSettings, unknown.Failure);
        Assert.Contains("No such printer", unknown.Message, StringComparison.Ordinal);

        using var session = Open(service, new PrintSettings { Printer = PdfPrinter });
        var noRenderer = await Assert.ThrowsAsync<PrintException>(() => session.PrintAsync(new PrintDocument { Title = "x", Pdf = OnePlatform.Tests.DBus.TestPdf.Make(1), PageCount = 1 }, null, TestContext.Current.CancellationToken));
        Assert.Equal(PrintFailure.InvalidDocument, noRenderer.Failure);
        Assert.Contains("RenderPage", noRenderer.Message, StringComparison.Ordinal);

        var outOfRange = Open(service, new PrintSettings { Printer = PdfPrinter, PageRanges = [new PageRange(9, 9)] });
        var e = await Assert.ThrowsAsync<PrintException>(() => outOfRange.PrintAsync(Doc(2), null, TestContext.Current.CancellationToken));
        Assert.Equal(PrintFailure.InvalidSettings, e.Failure);

        var dialog = await Assert.ThrowsAsync<PrintException>(() => service.ShowDialogAsync(new PrintDialogOptions(), TestContext.Current.CancellationToken));
        Assert.Contains("ParentWindow", dialog.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MacSavesTheJobAsAPdfWithoutAPanel()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ONEPLATFORM_PRINT_TO_FILE") == "1", "set ONEPLATFORM_PRINT_TO_FILE=1 to run the print operation (it uses the print system but shows nothing)");
        using var service = new PrintService();
        using var session = service.OpenSession(new PrintSettings { PageRanges = [new PageRange(1, 2)] });
        var file = Path.Combine(OutDir(), "mac-print.pdf");
        File.Delete(file);
        var result = await session.PrintAsync(Doc(3), new PrintJobOptions { OutputFile = file }, TestContext.Current.CancellationToken);
        Assert.False(result.Cancelled);
        Assert.True(File.Exists(file));
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(file), 0, 4));
    }

    [Fact]
    public async Task SystemsWithoutPrintingSayWhat()
    {
        Assert.SkipUnless(!PrintService.IsSupported, "this system prints");
        using var service = new PrintService();
        Assert.False(await service.IsAvailableAsync());
        await Assert.ThrowsAsync<ShellUnavailableException>(() => service.ShowDialogAsync(new PrintDialogOptions(), TestContext.Current.CancellationToken));
        Assert.Throws<ShellUnavailableException>(() => service.OpenSession(new PrintSettings()));
    }

    // The default printer's name is not used: the test names its printer, and a machine without it skips instead of printing elsewhere.
    private static PrintSession Open(PrintService service, PrintSettings settings)
    {
        try
        {
            return service.OpenSession(settings);
        }
        catch (PrintException e) when (e.Failure == PrintFailure.InvalidSettings && settings.Printer == PdfPrinter)
        {
            Assert.Skip("no \"" + PdfPrinter + "\" printer on this machine: " + e.Message);
            throw;
        }
    }
}
