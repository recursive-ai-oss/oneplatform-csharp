using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace OnePlatform.Printing;

/// <summary>How the paper is turned on the sheet.</summary>
public enum PrintOrientation
{
    /// <summary>Short edge at the top.</summary>
    Portrait,

    /// <summary>Long edge at the top.</summary>
    Landscape,

    /// <summary>Portrait, turned half a revolution.</summary>
    ReversePortrait,

    /// <summary>Landscape, turned half a revolution.</summary>
    ReverseLandscape,
}

/// <summary>Colour or greyscale output.</summary>
public enum PrintColorMode
{
    /// <summary>Colour.</summary>
    Color,

    /// <summary>Black, white and greys.</summary>
    Monochrome,
}

/// <summary>A run of pages, counted from 1, ends included.</summary>
/// <param name="First">The first page.</param>
/// <param name="Last">The last page; not before <paramref name="First"/>.</param>
public readonly record struct PageRange(int First, int Last)
{
    /// <summary>Reads the portal's text form: comma-separated ranges of zero-based pages such as <c>0-2,4,9-11</c>.</summary>
    /// <returns>The ranges as one-based pages, or null when the text is empty or not that form.</returns>
    internal static IReadOnlyList<PageRange>? ParseZeroBased(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var list = new List<PageRange>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', StringComparison.Ordinal);
            int a, b;
            if (dash < 0)
            {
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out a))
                {
                    return null;
                }

                b = a;
            }
            else if (!int.TryParse(part.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out a)
                || !int.TryParse(part.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out b))
            {
                return null;
            }

            if (b < a || b >= int.MaxValue - 1)
            {
                return null;
            }

            list.Add(new PageRange(a + 1, b + 1));
        }

        return list.Count == 0 ? null : list;
    }

    /// <summary>The portal's text form of <paramref name="ranges"/>.</summary>
    internal static string ToZeroBased(IEnumerable<PageRange> ranges) =>
        string.Join(',', ranges.Select(r => r.First == r.Last
            ? (r.First - 1).ToString(CultureInfo.InvariantCulture)
            : (r.First - 1).ToString(CultureInfo.InvariantCulture) + "-" + (r.Last - 1).ToString(CultureInfo.InvariantCulture)));

    /// <summary>The pages the ranges name, in order, clipped to <paramref name="pageCount"/>; every page when <paramref name="ranges"/> is null.</summary>
    internal static IEnumerable<int> Pages(IReadOnlyList<PageRange>? ranges, int pageCount)
    {
        if (ranges is null)
        {
            return Enumerable.Range(0, pageCount);
        }

        return ranges.SelectMany(r => Enumerable.Range(Math.Max(r.First, 1) - 1, Math.Max(0, Math.Min(r.Last, pageCount) - Math.Max(r.First, 1) + 1)));
    }
}

/// <summary>What the user chose in the print dialog, or what a dialog should start from.</summary>
/// <remarks>Immutable. A value that is zero or null means "the printer's own default" when it is an input and "not reported by the system" when it is an output.</remarks>
public sealed class PrintSettings
{
    /// <summary>The destination's name as the system lists it; null for the default printer.</summary>
    public string? Printer { get; init; }

    /// <summary>How many copies; at least 1.</summary>
    public int Copies { get; init; } = 1;

    /// <summary>The pages to print, or null for all of them.</summary>
    public IReadOnlyList<PageRange>? PageRanges { get; init; }

    /// <summary>The paper by its PWG 5101.1 name such as <c>iso_a4</c>, when the system reports one.</summary>
    public string? PaperName { get; init; }

    /// <summary>Paper width in points (1/72 inch) in portrait; 0 when unknown.</summary>
    public double PaperWidthPoints { get; init; }

    /// <summary>Paper height in points (1/72 inch) in portrait; 0 when unknown.</summary>
    public double PaperHeightPoints { get; init; }

    /// <summary>How the sheet is turned.</summary>
    public PrintOrientation Orientation { get; init; }

    /// <summary>Colour or greyscale.</summary>
    public PrintColorMode Color { get; init; } = PrintColorMode.Color;

    /// <summary>Whether several copies come out as whole documents (1 2 3, 1 2 3) rather than page by page (1 1, 2 2, 3 3).</summary>
    public bool Collate { get; init; } = true;
}

/// <summary>Options for <see cref="PrintService.ShowDialogAsync"/>.</summary>
public sealed class PrintDialogOptions
{
    /// <summary>The dialog's title; the system's own when null.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// The window the dialog belongs to, in the form the system wants: <c>x11:&lt;hex id&gt;</c> or <c>wayland:&lt;handle&gt;</c> on Linux,
    /// <c>win32:&lt;hex window handle&gt;</c> on Windows (required there), ignored on macOS. Null or empty for none where that is allowed.
    /// </summary>
    public string? ParentWindow { get; init; }

    /// <summary>
    /// The window the dialog belongs to, as an object. When <see cref="ParentWindow"/> is empty it is taken from <see cref="Window.GetPortalParent"/>
    /// (the exported toplevel on Wayland, the window id on X11, the window handle on Windows), so a caller need not build the name.
    /// <see cref="PrintService.ShowDialogAsync"/> must then be called from the thread that pumps the window's events.
    /// </summary>
    public Window? Window { get; init; }

    /// <summary>How many pages the document has, so the dialog can bound the range; 0 when not known yet.</summary>
    public int PageCount { get; init; }

    /// <summary>What the dialog starts from; null for the system's defaults.</summary>
    public PrintSettings? Initial { get; init; }
}

/// <summary>What the app is asked for when a page is to be printed on a system that prints bitmaps.</summary>
public sealed class PrintPageRequest
{
    internal PrintPageRequest(int pageIndex, int dpiX, int dpiY, double widthPoints, double heightPoints)
    {
        PageIndex = pageIndex;
        DeviceDpiX = dpiX;
        DeviceDpiY = dpiY;
        PreferredDpi = Math.Min(Math.Min(dpiX, dpiY), 300);
        PageWidthPoints = widthPoints;
        PageHeightPoints = heightPoints;
    }

    /// <summary>The page to draw, counted from 0.</summary>
    public int PageIndex { get; }

    /// <summary>The printer's horizontal resolution in dots per inch.</summary>
    public int DeviceDpiX { get; }

    /// <summary>The printer's vertical resolution in dots per inch.</summary>
    public int DeviceDpiY { get; }

    /// <summary>The resolution to draw at: the printer's, but not above 300, since a full sheet at 600 dpi is over a hundred megabytes. A smaller bitmap is stretched over the sheet.</summary>
    public int PreferredDpi { get; }

    /// <summary>The sheet's width in points (1/72 inch), as it comes out of the printer's feed in the chosen orientation.</summary>
    public double PageWidthPoints { get; }

    /// <summary>The sheet's height in points (1/72 inch), as it comes out of the printer's feed in the chosen orientation.</summary>
    public double PageHeightPoints { get; }

    /// <summary>The bitmap size for <see cref="PreferredDpi"/>: the sheet's size in pixels, rounded up.</summary>
    public (int Width, int Height) PreferredSize =>
        ((int)Math.Ceiling(PageWidthPoints * PreferredDpi / 72.0), (int)Math.Ceiling(PageHeightPoints * PreferredDpi / 72.0));
}

/// <summary>One page as pixels: opaque, 8 bits per channel, blue first, top row first.</summary>
public sealed class PrintPageBitmap
{
    /// <summary>Wraps pixels.</summary>
    /// <param name="width">Width in pixels, at least 1.</param>
    /// <param name="height">Height in pixels, at least 1.</param>
    /// <param name="bgra">4 bytes per pixel (blue, green, red, alpha) in rows of <c>width * 4</c> bytes, top row first. Alpha is ignored; the page is taken as opaque.</param>
    /// <exception cref="ArgumentOutOfRangeException">The size is not positive or too large.</exception>
    /// <exception cref="ArgumentException"><paramref name="bgra"/> does not hold exactly <c>width * height * 4</c> bytes.</exception>
    public PrintPageBitmap(int width, int height, byte[] bgra)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if ((long)width * height * 4 != bgra.LongLength)
        {
            throw new ArgumentException("The pixel array must hold width * height * 4 bytes.", nameof(bgra));
        }

        Width = width;
        Height = height;
        Bgra = bgra;
    }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>The pixels.</summary>
    public byte[] Bgra { get; }
}

/// <summary>Draws one page for a system that prints bitmaps. Called on a thread pool thread, one page at a time, in print order.</summary>
/// <param name="request">Which page and at what resolution.</param>
/// <returns>The page.</returns>
public delegate PrintPageBitmap PrintPageRenderer(PrintPageRequest request);

/// <summary>A document the app has already laid out in pages.</summary>
public sealed class PrintDocument
{
    /// <summary>The job's name in the print queue.</summary>
    public required string Title { get; init; }

    /// <summary>The document as PDF, one PDF page for each printed page. Linux and macOS print it as it is.</summary>
    public required ReadOnlyMemory<byte> Pdf { get; init; }

    /// <summary>How many pages the document has.</summary>
    public required int PageCount { get; init; }

    /// <summary>
    /// Draws a page as pixels. Windows prints through the spooler's device context, which takes bitmaps and drawing calls, not PDF, so
    /// printing there needs this; other systems ignore it.
    /// </summary>
    public PrintPageRenderer? RenderPage { get; init; }
}

/// <summary>Options for one print job.</summary>
public sealed class PrintJobOptions
{
    /// <summary>
    /// Write the output to this file instead of sending it to the printer's port. With the Windows "Microsoft Print to PDF" printer the
    /// result is a PDF, and no file dialog appears; on macOS the print system saves the PDF there. Linux throws <see cref="Shell.ShellUnavailableException"/>: the portal's own dialog offers print-to-file.
    /// </summary>
    public string? OutputFile { get; init; }
}

/// <summary>The outcome of <see cref="PrintSession.PrintAsync"/>.</summary>
public sealed class PrintJobResult
{
    internal PrintJobResult(bool cancelled, int pagesSent)
    {
        Cancelled = cancelled;
        PagesSent = pagesSent;
    }

    /// <summary>True when the user backed out in the system's own print UI after the dialog. Nothing was printed.</summary>
    public bool Cancelled { get; }

    /// <summary>Pages handed to the system, counting every copy this library printed itself; 0 where the system counts (Linux and macOS).</summary>
    public int PagesSent { get; }
}

/// <summary>What the user answered in the print dialog.</summary>
public sealed class PrintDialogResult
{
    internal PrintDialogResult(PrintSession? session) => Session = session;

    /// <summary>True when the user dismissed the dialog.</summary>
    public bool Cancelled => Session is null;

    /// <summary>The choices, ready to print with; null when <see cref="Cancelled"/>. The caller disposes it.</summary>
    public PrintSession? Session { get; }
}

/// <summary>Why a print job could not be done.</summary>
public enum PrintFailure
{
    /// <summary>The system accepted the document and then reported an error (printer offline, spooler refused, backend failed).</summary>
    JobFailed,

    /// <summary>The document is not usable: empty, no page renderer where one is needed, or a renderer that returned nothing sensible.</summary>
    InvalidDocument,

    /// <summary>The settings cannot be honoured: an unknown printer, no parent window where one is required.</summary>
    InvalidSettings,
}

/// <summary>A print job failed or was refused for a reason the app can name. A missing service (no portal, no printing system) is a <see cref="Shell.ShellUnavailableException"/> instead.</summary>
public class PrintException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failure">What went wrong.</param>
    /// <param name="message">What to do about it, in a sentence.</param>
    /// <param name="inner">The system's error, if any.</param>
    public PrintException(PrintFailure failure, string message, Exception? inner = null)
        : base(message, inner!)
    {
        Failure = failure;
    }

    /// <summary>What went wrong.</summary>
    public PrintFailure Failure { get; }
}

/// <summary>
/// The user's choices, kept by the system until the job is printed (a portal token, a printer device context, a print info). Dispose it
/// when done; it is cheap to keep for several jobs with the same settings.
/// </summary>
public abstract class PrintSession : IDisposable
{
    private int _disposed;

    /// <summary>What was chosen.</summary>
    public abstract PrintSettings Settings { get; }

    /// <summary>Prints the document with these settings.</summary>
    /// <param name="document">The laid-out pages.</param>
    /// <param name="options">Per-job options; null for none.</param>
    /// <param name="cancellation">Cancels the wait; a job already with the system is not recalled.</param>
    /// <returns>Whether it was printed or the user backed out.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    /// <exception cref="PrintException">The document is unusable or the system reported an error.</exception>
    /// <exception cref="Shell.ShellUnavailableException">The printing service is missing, or an option is not available on this system.</exception>
    public Task<PrintJobResult> PrintAsync(PrintDocument document, PrintJobOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (document.PageCount < 1 || document.Pdf.IsEmpty)
        {
            return Task.FromException<PrintJobResult>(new PrintException(PrintFailure.InvalidDocument, "The document has no pages: PageCount is " + document.PageCount + " and the PDF holds " + document.Pdf.Length + " bytes."));
        }

        return PrintCoreAsync(document, options ?? new PrintJobOptions(), cancellation);
    }

    /// <summary>Releases what the system holds for the session.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Release();
            GC.SuppressFinalize(this);
        }
    }

    internal abstract Task<PrintJobResult> PrintCoreAsync(PrintDocument document, PrintJobOptions options, CancellationToken cancellation);

    internal virtual void Release()
    {
    }
}
