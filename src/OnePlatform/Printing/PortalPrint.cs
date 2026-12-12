using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Printing;

/// <summary>Printing on Linux through <c>org.freedesktop.portal.Print</c>: <c>PreparePrint</c> shows the dialog, <c>Print</c> hands over the PDF as a file descriptor.</summary>
internal static class PortalPrint
{
    private const string Iface = "org.freedesktop.portal.Print";
    private static readonly string[] PdfOnly = ["pdf"];
    private const double PointsPerMillimetre = 72.0 / 25.4;

    public static Task<bool> IsAvailableAsync(DBusConnection c) => Portal.IsAvailableAsync(c, Iface);

    public static Task<PrintDialogResult> ShowDialogAsync(DBusConnection c, PrintDialogOptions o, CancellationToken ct) =>
        Portal.GuardAsync("Printing", () => PrepareAsync(c, o, ct));

    private static async Task<PrintDialogResult> PrepareAsync(DBusConnection c, PrintDialogOptions o, CancellationToken ct)
    {
        await Portal.RequireAsync(c, Iface, ct: ct).ConfigureAwait(false);
        var (code, results) = await Portal.RequestAsync(c, Iface, "PreparePrint", token => new[]
        {
            Portal.Str(o.ParentWindow),
            Portal.Str(o.Title ?? "Print"),
            DBusValue.FromOptions(SettingsToPortal(o.Initial)),
            DBusValue.FromOptions(PageSetupToPortal(o.Initial)),
            DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
            {
                new("handle_token", Portal.Str(token)),
                new("modal", DBusValue.FromBoolean(true)),
                // The document is a PDF; the portal's print-to-file formats are for apps that can also produce PostScript or SVG.
                new("supported_output_file_formats", DBusValue.FromStrings(PdfOnly)),
            }),
        }, ct).ConfigureAwait(false);

        if (code == 1)
        {
            return new PrintDialogResult(null);
        }

        if (code != 0)
        {
            throw new PrintException(PrintFailure.JobFailed, "The print dialog ended with an error (portal response " + code + ").");
        }

        var settings = results.TryGetValue("settings", out var s) && s.Signature == "a{sv}" ? s.GetOptions() : new Dictionary<string, DBusValue>();
        var setup = results.TryGetValue("page-setup", out var p) && p.Signature == "a{sv}" ? p.GetOptions() : new Dictionary<string, DBusValue>();
        uint? token = results.TryGetValue("token", out var t) && t.Signature == "u" ? t.GetUInt32() : null;
        return new PrintDialogResult(new PortalSession(c, o.Title ?? "Print", o.ParentWindow, token, SettingsFromPortal(settings, setup, o.Initial)));
    }

    // The portal's settings are the keys of a GTK print settings file, every value a string (portal documentation, "PreparePrint").
    internal static List<KeyValuePair<string, DBusValue>> SettingsToPortal(PrintSettings? s)
    {
        var list = new List<KeyValuePair<string, DBusValue>>();
        if (s is null)
        {
            return list;
        }

        void Add(string key, string value) => list.Add(new(key, Portal.Str(value)));
        if (s.Printer is { Length: > 0 })
        {
            Add("printer", s.Printer);
        }

        Add("n-copies", s.Copies.ToString(CultureInfo.InvariantCulture));
        Add("orientation", OrientationText(s.Orientation));
        Add("use-color", s.Color == PrintColorMode.Color ? "true" : "false");
        Add("collate", s.Collate ? "true" : "false");
        if (s.PaperName is { Length: > 0 })
        {
            Add("paper-format", s.PaperName);
        }

        if (s.PaperWidthPoints > 0 && s.PaperHeightPoints > 0)
        {
            Add("paper-width", Millimetres(s.PaperWidthPoints));
            Add("paper-height", Millimetres(s.PaperHeightPoints));
        }

        if (s.PageRanges is { Count: > 0 })
        {
            Add("print-pages", "ranges");
            Add("page-ranges", PageRange.ToZeroBased(s.PageRanges));
        }

        return list;
    }

    internal static List<KeyValuePair<string, DBusValue>> PageSetupToPortal(PrintSettings? s)
    {
        var list = new List<KeyValuePair<string, DBusValue>>();
        if (s is { PaperWidthPoints: > 0, PaperHeightPoints: > 0 })
        {
            list.Add(new("Width", DBusValue.FromDouble(s.PaperWidthPoints / PointsPerMillimetre)));
            list.Add(new("Height", DBusValue.FromDouble(s.PaperHeightPoints / PointsPerMillimetre)));
            list.Add(new("Orientation", Portal.Str(OrientationText(s.Orientation).Replace('_', '-'))));
        }

        return list;
    }

    internal static PrintSettings SettingsFromPortal(IReadOnlyDictionary<string, DBusValue> settings, IReadOnlyDictionary<string, DBusValue> setup, PrintSettings? initial)
    {
        string? Text(string key) => settings.TryGetValue(key, out var v) && v.Signature == "s" ? v.GetString() : null;
        double? Number(IReadOnlyDictionary<string, DBusValue> d, string key) => d.TryGetValue(key, out var v) && v.Signature == "d" ? v.GetDouble() : null;

        var copies = int.TryParse(Text("n-copies"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : initial?.Copies ?? 1;
        var orientation = (Text("orientation") ?? (setup.TryGetValue("Orientation", out var o) && o.Signature == "s" ? o.GetString() : null))?.Replace('-', '_') switch
        {
            "landscape" => PrintOrientation.Landscape,
            "reverse_portrait" => PrintOrientation.ReversePortrait,
            "reverse_landscape" => PrintOrientation.ReverseLandscape,
            _ => PrintOrientation.Portrait,
        };
        var width = Number(setup, "Width");
        var height = Number(setup, "Height");
        if (width is null && double.TryParse(Text("paper-width"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pw))
        {
            width = pw;
        }

        if (height is null && double.TryParse(Text("paper-height"), NumberStyles.Float, CultureInfo.InvariantCulture, out var ph))
        {
            height = ph;
        }

        // "print-pages" says which of the other keys counts; "all" (or nothing) means every page whatever page-ranges holds.
        var ranges = Text("print-pages") is "ranges" ? PageRange.ParseZeroBased(Text("page-ranges")) : null;
        return new PrintSettings
        {
            Printer = Text("printer") ?? initial?.Printer,
            Copies = copies,
            PageRanges = ranges,
            PaperName = Text("paper-format") ?? (setup.TryGetValue("Name", out var name) && name.Signature == "s" ? name.GetString() : null),
            PaperWidthPoints = (width ?? 0) * PointsPerMillimetre,
            PaperHeightPoints = (height ?? 0) * PointsPerMillimetre,
            Orientation = orientation,
            Color = Text("use-color") == "false" ? PrintColorMode.Monochrome : PrintColorMode.Color,
            Collate = Text("collate") != "false",
        };
    }

    private static string Millimetres(double points) => (points / PointsPerMillimetre).ToString("0.##", CultureInfo.InvariantCulture);

    private static string OrientationText(PrintOrientation o) => o switch
    {
        PrintOrientation.Landscape => "landscape",
        PrintOrientation.ReversePortrait => "reverse_portrait",
        PrintOrientation.ReverseLandscape => "reverse_landscape",
        _ => "portrait",
    };

    /// <summary>
    /// The document as a descriptor open for reading, which is what <c>Print</c> takes so a sandboxed app can print only what it can read.
    /// It is written to an anonymous in-memory file and reopened read-only through <c>/proc/self/fd</c>, so the portal gets a descriptor
    /// that cannot write and nothing is left on disk.
    /// </summary>
    internal static unsafe SafeFileHandle DocumentDescriptor(ReadOnlySpan<byte> pdf)
    {
        const uint MfdCloexec = 1;
        int memfd;
        fixed (byte* name = "oneplatform-print\0"u8)
        {
            memfd = Libc.MemfdCreate(name, MfdCloexec);
        }

        if (memfd < 0)
        {
            throw new PrintException(PrintFailure.JobFailed, "The system would not make an anonymous file for the document (memfd_create failed, error " + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + ").");
        }

        try
        {
            fixed (byte* p = pdf)
            {
                nuint done = 0;
                while (done < (nuint)pdf.Length)
                {
                    var n = Libc.Write(memfd, p + done, (nuint)pdf.Length - done);
                    if (n <= 0)
                    {
                        throw new PrintException(PrintFailure.JobFailed, "Writing the document to an anonymous file failed (error " + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + ").");
                    }

                    done += (nuint)n;
                }
            }

            var path = Encoding.UTF8.GetBytes("/proc/self/fd/" + memfd.ToString(CultureInfo.InvariantCulture) + "\0");
            int ro;
            fixed (byte* pp = path)
            {
                ro = Libc.Open(pp, Libc.O_RDONLY | Libc.O_CLOEXEC);
            }

            if (ro < 0)
            {
                throw new PrintException(PrintFailure.JobFailed, "Reopening the document read-only failed (error " + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + "); is /proc mounted?");
            }

            return new SafeFileHandle((nint)ro, true);
        }
        finally
        {
            _ = Libc.Close(memfd);
        }
    }

    private sealed class PortalSession(DBusConnection c, string title, string? parent, uint? token, PrintSettings settings) : PrintSession
    {
        public override PrintSettings Settings => settings;

        internal override Task<PrintJobResult> PrintCoreAsync(PrintDocument document, PrintJobOptions options, CancellationToken ct)
        {
            if (options.OutputFile is not null)
            {
                return Task.FromException<PrintJobResult>(new ShellUnavailableException("Printing", "printing to a file by path is not available through the print portal; the print dialog offers print-to-file"));
            }

            return Portal.GuardAsync("Printing", () => SendAsync(document, ct));
        }

        private async Task<PrintJobResult> SendAsync(PrintDocument document, CancellationToken ct)
        {
            if (!c.SupportsUnixFds)
            {
                throw new ShellUnavailableException("Printing", "the session bus connection was made without file descriptor passing; use DBusConnection.ConnectSessionWithUnixFds or let PrintService open its own connection");
            }

            await Portal.RequireAsync(c, Iface, ct: ct).ConfigureAwait(false);
            using var fd = DocumentDescriptor(document.Pdf.Span);
            (uint Code, Dictionary<string, DBusValue> Results) answer;
            try
            {
                answer = await Portal.RequestAsync(c, Iface, "Print", handleToken =>
                {
                    var opts = new List<KeyValuePair<string, DBusValue>> { new("handle_token", Portal.Str(handleToken)), new("modal", DBusValue.FromBoolean(true)) };
                    if (token is { } t)
                    {
                        opts.Add(new("token", DBusValue.FromUInt32(t)));
                    }

                    opts.Add(new("supported_output_file_formats", DBusValue.FromStrings(PdfOnly)));
                    return new[] { Portal.Str(parent), Portal.Str(document.Title.Length > 0 ? document.Title : title), DBusValue.FromUnixFd(0), DBusValue.FromOptions(opts) };
                }, ct, new[] { fd }).ConfigureAwait(false);
            }
            catch (DBusErrorException e)
            {
                throw new PrintException(PrintFailure.JobFailed, "The print portal refused the job: " + e.Message, e);
            }

            return answer.Code switch
            {
                0 => new PrintJobResult(false, 0),
                1 => new PrintJobResult(true, 0),
                _ => throw new PrintException(PrintFailure.JobFailed, "The print portal reported that the job failed (response " + answer.Code + "); check the printer and the print queue."),
            };
        }
    }
}
