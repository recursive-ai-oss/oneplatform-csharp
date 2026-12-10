using System.Runtime.InteropServices;
using System.Text;
using OnePlatform.DBus;
using OnePlatform.Printing;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

public static partial class FdProbe
{
    [LibraryImport("libc", EntryPoint = "fcntl")]
    private static partial int Fcntl(int fd, int command, int argument);

    /// <summary>The access mode of an open descriptor: 0 read-only, 1 write-only, 2 read-write.</summary>
    public static int AccessMode(Microsoft.Win32.SafeHandles.SafeFileHandle h) => Fcntl((int)h.DangerousGetHandle(), 3, 0) & 3;
}

/// <summary>A small valid PDF for printing tests: one text line on each page, built by hand from the PDF 1.4 syntax.</summary>
internal static class TestPdf
{
    public static byte[] Make(int pages, string text = "Printed through OnePlatform")
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        void Obj(string body)
        {
            offsets.Add(sb.Length);
            sb.Append(offsets.Count).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [" + string.Join(' ', Enumerable.Range(0, pages).Select(i => (4 + i * 2) + " 0 R")) + "] /Count " + pages + " >>");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (var i = 0; i < pages; i++)
        {
            Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents " + (5 + i * 2) + " 0 R /Resources << /Font << /F1 3 0 R >> >> >>");
            var content = "BT /F1 24 Tf 72 760 Td (" + text + " - page " + (i + 1) + ") Tj ET";
            Obj("<< /Length " + content.Length + " >>\nstream\n" + content + "\nendstream");
        }

        var xref = sb.Length;
        sb.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var o in offsets)
        {
            sb.Append(o.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        sb.Append("trailer\n<< /Size ").Append(offsets.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

public sealed class PrintTests : IClassFixture<PrivateBus>
{
    private const string Iface = "org.freedesktop.portal.Print";
    private readonly PrivateBus _bus;

    public PrintTests(PrivateBus bus)
    {
        _bus = bus;
    }

    private static PrintDocument Doc(int pages = 3) => new() { Title = "Report", Pdf = TestPdf.Make(pages), PageCount = pages };

    // The stand-in portal: PreparePrint answers the way a dialog would after the user picked three landscape copies of pages 1-2 and 5;
    // Print reads the descriptor it was handed, as a backend would, and keeps the bytes.
    private sealed class Stand : IDisposable
    {
        public readonly FakePortal Portal;
        public byte[]? Printed;
        public int PrintedAccess = -1;
        public uint? TokenSeen;
        public string? TitleSeen;

        public Stand(DBusConnection desk)
        {
            Portal = new FakePortal(desk);
            Portal.AddRequest(Iface, "PreparePrint", m =>
            {
                var settings = new[]
                {
                    DBusValue.FromDictEntry(DBusValue.FromString("n-copies"), DBusValue.FromVariant(DBusValue.FromString("3"))),
                    DBusValue.FromDictEntry(DBusValue.FromString("orientation"), DBusValue.FromVariant(DBusValue.FromString("landscape"))),
                    DBusValue.FromDictEntry(DBusValue.FromString("use-color"), DBusValue.FromVariant(DBusValue.FromString("false"))),
                    DBusValue.FromDictEntry(DBusValue.FromString("print-pages"), DBusValue.FromVariant(DBusValue.FromString("ranges"))),
                    DBusValue.FromDictEntry(DBusValue.FromString("page-ranges"), DBusValue.FromVariant(DBusValue.FromString("0-1,4"))),
                    DBusValue.FromDictEntry(DBusValue.FromString("printer"), DBusValue.FromVariant(DBusValue.FromString("Office"))),
                };
                return new()
                {
                    ["settings"] = DBusValue.FromArray("{sv}", settings),
                    ["page-setup"] = DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("Width", DBusValue.FromDouble(210)), new("Height", DBusValue.FromDouble(297)), new("Name", DBusValue.FromString("iso_a4")) }),
                    ["token"] = DBusValue.FromUInt32(77),
                };
            });
            Portal.AddRequest(Iface, "Print", m =>
            {
                TitleSeen = m.Body[1].GetString();
                var options = m.Body[3].GetOptions();
                TokenSeen = options.TryGetValue("token", out var t) ? t.GetUInt32() : null;
                using var fd = m.UnixFds[(int)m.Body[2].GetUInt32()];
                PrintedAccess = FdProbe.AccessMode(fd);
                using var stream = new FileStream(fd, FileAccess.Read, 1);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                Printed = ms.ToArray();
                if (Environment.GetEnvironmentVariable("ONEPLATFORM_PRINT_OUT") is { Length: > 0 } dir)
                {
                    File.WriteAllBytes(Path.Combine(dir, "portal-print.pdf"), Printed);
                }

                return new();
            });
        }

        public void Dispose() => Portal.Dispose();
    }

    [Fact]
    public async Task DescriptorsTravelBothWaysOverTheBus()
    {
        var echoed = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        using var server = _bus.ConnectWithUnixFds();
        using var client = _bus.ConnectWithUnixFds();
        server.RequestName("org.example.FdEcho");
        server.Export("/echo", new FakeInterface("org.example.Echo", m =>
        {
            using var fd = m.UnixFds[0];
            using var s = new FileStream(fd, FileAccess.Read, 1);
            var text = new StreamReader(s).ReadToEnd();
            var path = Path.GetTempFileName();
            File.WriteAllText(path, text.ToUpperInvariant());
            var back = File.OpenHandle(path);
            File.Delete(path);
            lock (echoed)
            {
                echoed.Add(back);
            }

            m.ReplyUnixFds = new[] { back };
            return new[] { DBusValue.FromUnixFd(0) };
        }));
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "hello descriptor");
            using var handle = File.OpenHandle(file);
            var call = DBusMessage.MethodCall("org.example.FdEcho", "/echo", "org.example.Echo", "Shout", DBusValue.FromUnixFd(0));
            call.UnixFds = new[] { handle };
            var reply = await client.CallAsync(call);
            Assert.Single(reply.UnixFds);
            using var got = reply.UnixFds[0];
            using var stream = new FileStream(got, FileAccess.Read, 1);
            Assert.Equal("HELLO DESCRIPTOR", new StreamReader(stream).ReadToEnd());
        }
        finally
        {
            File.Delete(file);
            lock (echoed)
            {
                echoed.ForEach(h => h.Dispose());
            }
        }
    }

    [Fact]
    public async Task ADescriptorOnAConnectionWithoutSupportIsRefused()
    {
        using var plain = _bus.Connect();
        var file = Path.GetTempFileName();
        try
        {
            using var handle = File.OpenHandle(file);
            var call = DBusMessage.MethodCall("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", DBusValue.FromUnixFd(0));
            call.UnixFds = new[] { handle };
            var e = await Assert.ThrowsAsync<DBusException>(() => plain.CallAsync(call));
            Assert.Contains("ConnectWithUnixFds", e.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ADescriptorIndexOutsideTheMessageIsRefused()
    {
        using var c = _bus.ConnectWithUnixFds();
        var call = DBusMessage.MethodCall("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", DBusValue.FromUnixFd(3));
        await Assert.ThrowsAsync<DBusProtocolException>(() => c.CallAsync(call));
    }

    [Fact]
    public async Task TheDialogReportsWhatTheUserChoseAndThePdfReachesThePortalAsAReadOnlyDescriptor()
    {
        using var desk = _bus.ConnectWithUnixFds();
        using var stand = new Stand(desk);
        using var app = _bus.Connect(); // no descriptor support: the service opens its own connection to the same bus
        using var service = new PrintService(bus: app);
        Assert.True(await service.IsAvailableAsync());

        var dialog = await service.ShowDialogAsync(new PrintDialogOptions { Title = "Print report", PageCount = 5 });
        Assert.False(dialog.Cancelled);
        using var session = dialog.Session!;
        var s = session.Settings;
        Assert.Equal("Office", s.Printer);
        Assert.Equal(3, s.Copies);
        Assert.Equal(PrintOrientation.Landscape, s.Orientation);
        Assert.Equal(PrintColorMode.Monochrome, s.Color);
        Assert.Equal(new[] { new PageRange(1, 2), new PageRange(5, 5) }, s.PageRanges);
        Assert.Equal("iso_a4", s.PaperName);
        Assert.Equal(595, s.PaperWidthPoints, 0);
        Assert.Equal(842, s.PaperHeightPoints, 0);

        var doc = Doc(5);
        var result = await session.PrintAsync(doc);
        Assert.False(result.Cancelled);
        Assert.Equal(77u, stand.TokenSeen);
        Assert.Equal("Report", stand.TitleSeen);
        Assert.Equal(doc.Pdf.ToArray(), stand.Printed);
        Assert.Equal(0, stand.PrintedAccess); // O_RDONLY
    }

    [Fact]
    public async Task TheUserCancellingTheDialogOrThePrintIsACancelledResultNotAnError()
    {
        using var desk = _bus.ConnectWithUnixFds();
        using var stand = new Stand(desk);
        using var service = new PrintService(bus: _bus.ConnectWithUnixFds());

        stand.Portal.ResponseCode = 1;
        var dialog = await service.ShowDialogAsync(new PrintDialogOptions());
        Assert.True(dialog.Cancelled);
        Assert.Null(dialog.Session);

        stand.Portal.ResponseCode = 0;
        using var session = (await service.ShowDialogAsync(new PrintDialogOptions())).Session!;
        stand.Portal.ResponseCode = 1;
        var result = await session.PrintAsync(Doc());
        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task AJobTheBackendRefusesIsAPrintException()
    {
        using var desk = _bus.ConnectWithUnixFds();
        using var stand = new Stand(desk);
        using var service = new PrintService(bus: _bus.ConnectWithUnixFds());
        using var session = (await service.ShowDialogAsync(new PrintDialogOptions())).Session!;
        stand.Portal.ResponseCode = 2;
        var e = await Assert.ThrowsAsync<PrintException>(() => session.PrintAsync(Doc()));
        Assert.Equal(PrintFailure.JobFailed, e.Failure);
        Assert.Contains("printer", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingPortalNamesWhatToInstall()
    {
        using var service = new PrintService(bus: _bus.ConnectWithUnixFds());
        Assert.False(await service.IsAvailableAsync());
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => service.ShowDialogAsync(new PrintDialogOptions()));
        Assert.Equal("Printing", e.Service);
        Assert.Equal(Iface, e.Interface);
        Assert.Contains("xdg-desktop-portal", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnusableDocumentsAndOptionsAreTypedErrors()
    {
        using var desk = _bus.ConnectWithUnixFds();
        using var stand = new Stand(desk);
        using var service = new PrintService(bus: _bus.ConnectWithUnixFds());
        using var session = (await service.ShowDialogAsync(new PrintDialogOptions())).Session!;

        var empty = await Assert.ThrowsAsync<PrintException>(() => session.PrintAsync(new PrintDocument { Title = "x", Pdf = default, PageCount = 0 }));
        Assert.Equal(PrintFailure.InvalidDocument, empty.Failure);
        await Assert.ThrowsAsync<ShellUnavailableException>(() => session.PrintAsync(Doc(), new PrintJobOptions { OutputFile = "/tmp/x.pdf" }));
        Assert.Throws<ShellUnavailableException>(() => service.OpenSession(new PrintSettings()));
        Assert.Null(stand.Printed);

        session.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.PrintAsync(Doc()));
    }

    [Fact]
    public async Task TheDialogStartsFromTheInitialSettingsInThePortalsWords()
    {
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk);
        DBusMessage? prepare = null;
        portal.AddRequest(Iface, "PreparePrint", m =>
        {
            prepare = m;
            return new();
        });
        using var service = new PrintService(bus: _bus.ConnectWithUnixFds());
        var initial = new PrintSettings { Printer = "Office", Copies = 2, Orientation = PrintOrientation.ReverseLandscape, Color = PrintColorMode.Monochrome, PageRanges = [new PageRange(2, 4), new PageRange(7, 7)], PaperWidthPoints = 612, PaperHeightPoints = 792 };
        _ = await service.ShowDialogAsync(new PrintDialogOptions { Initial = initial, ParentWindow = "x11:1f", Title = "T" });
        Assert.NotNull(prepare);
        Assert.Equal("x11:1f", prepare!.Body[0].GetString());
        Assert.Equal("T", prepare.Body[1].GetString());
        var settings = prepare.Body[2].GetOptions().ToDictionary(k => k.Key, k => k.Value.GetString());
        Assert.Equal("Office", settings["printer"]);
        Assert.Equal("2", settings["n-copies"]);
        Assert.Equal("reverse_landscape", settings["orientation"]);
        Assert.Equal("false", settings["use-color"]);
        Assert.Equal("ranges", settings["print-pages"]);
        Assert.Equal("1-3,6", settings["page-ranges"]);
        Assert.Equal("215.9", settings["paper-width"]);
        Assert.Equal("279.4", settings["paper-height"]);
        Assert.Equal(612 / (72 / 25.4), prepare.Body[3].GetOptions()["Width"].GetDouble(), 3);
    }

    [Theory]
    [InlineData("0-2,4,9-11", "1-3,5-5,10-12")]
    [InlineData("0", "1-1")]
    [InlineData("3-3", "4-4")]
    public void PortalPageRangesAreZeroBasedAndBecomeOneBased(string portal, string expected)
    {
        var ranges = PageRange.ParseZeroBased(portal)!;
        Assert.Equal(expected, string.Join(',', ranges.Select(r => r.First + "-" + r.Last)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a-b")]
    [InlineData("5-2")]
    [InlineData("-1")]
    [InlineData("1,,x")]
    [InlineData("99999999999")]
    public void MalformedPageRangesAreRejectedNotGuessed(string text) => Assert.Null(PageRange.ParseZeroBased(text));

    [Fact]
    public void RangesSelectPagesInOrderClippedToTheDocument()
    {
        Assert.Equal(new[] { 0, 1, 2, 3 }, PageRange.Pages(null, 4));
        Assert.Equal(new[] { 1, 2, 4 }, PageRange.Pages([new PageRange(2, 3), new PageRange(5, 9)], 5));
        Assert.Empty(PageRange.Pages([new PageRange(7, 9)], 5));
    }

    [Fact]
    public void ABitmapMustMatchItsSize()
    {
        Assert.Throws<ArgumentException>(() => new PrintPageBitmap(2, 2, new byte[15]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrintPageBitmap(0, 2, []));
        _ = new PrintPageBitmap(2, 2, new byte[16]);
    }
}
