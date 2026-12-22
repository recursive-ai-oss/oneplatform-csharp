using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform.Printing;

// The Win32 printing calls (Microsoft Learn: PrintDlgExW, PRINTDLGEXW, DEVMODEW, DEVNAMES, CreateDCW, DOCINFOW, StartDocW, StretchDIBits,
// GetDeviceCaps, DocumentPropertiesW, GetDefaultPrinterW).
internal static unsafe partial class WindowsPrintNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct PrintDlgEx
    {
        public uint StructSize;
        public nint Owner;
        public nint DevMode;
        public nint DevNames;
        public nint Dc;
        public uint Flags;
        public uint Flags2;
        public uint ExclusionFlags;
        public uint PageRangeCount;
        public uint PageRangeCapacity;
        public PageRangeValue* PageRanges;
        public uint MinPage;
        public uint MaxPage;
        public uint Copies;
        public nint Instance;
        public nint TemplateName;
        public nint Callback;
        public uint PropertyPageCount;
        public nint PropertyPages;
        public uint StartPage;
        public uint ResultAction;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PageRangeValue
    {
        public uint From;
        public uint To;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DocInfo
    {
        public int Size;
        public char* Name;
        public char* Output;
        public char* DataType;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    [LibraryImport("comdlg32.dll", EntryPoint = "PrintDlgExW")]
    public static partial int PrintDlgExW(PrintDlgEx* dialog);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateDCW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateDC(string driver, string device, nint output, nint devMode);

    [LibraryImport("gdi32.dll", EntryPoint = "GetDeviceCaps")]
    public static partial int GetDeviceCaps(nint dc, int index);

    [LibraryImport("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true)]
    public static partial int StartDoc(nint dc, DocInfo* info);

    [LibraryImport("gdi32.dll", EntryPoint = "StartPage", SetLastError = true)]
    public static partial int StartPage(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "EndPage", SetLastError = true)]
    public static partial int EndPage(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "EndDoc", SetLastError = true)]
    public static partial int EndDoc(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "AbortDoc")]
    public static partial int AbortDoc(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "SetStretchBltMode")]
    public static partial int SetStretchBltMode(nint dc, int mode);

    [LibraryImport("gdi32.dll", EntryPoint = "StretchDIBits", SetLastError = true)]
    public static partial int StretchDIBits(nint dc, int xDest, int yDest, int wDest, int hDest, int xSrc, int ySrc, int wSrc, int hSrc, byte* bits, BitmapInfoHeader* info, uint usage, uint rop);

    [LibraryImport("winspool.drv", EntryPoint = "GetDefaultPrinterW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int GetDefaultPrinter(char* buffer, uint* size);

    [LibraryImport("winspool.drv", EntryPoint = "OpenPrinterW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int OpenPrinter(string name, nint* handle, nint defaults);

    [LibraryImport("winspool.drv", EntryPoint = "ClosePrinter")]
    public static partial int ClosePrinter(nint handle);

    [LibraryImport("winspool.drv", EntryPoint = "DocumentPropertiesW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int DocumentProperties(nint owner, nint printer, string name, byte* output, byte* input, uint mode);

    [LibraryImport("kernel32.dll", EntryPoint = "GetLastError")]
    public static partial uint GetLastError();

    [LibraryImport("user32.dll", EntryPoint = "PostQuitMessage")]
    public static partial void PostQuitMessage(int exitCode);
}

/// <summary>Printing on Windows: the common print dialog, then a printer device context fed one bitmap per page.</summary>
internal static unsafe class WindowsPrint
{
    private const uint PdPageNums = 0x2, PdNoSelection = 0x4, PdCollate = 0x10, PdReturnDc = 0x100, PdNoCurrentPage = 0x800000;
    private const uint ResultCancel = 0, ResultPrint = 1, ResultApply = 2;
    private const int HorzRes = 8, VertRes = 10, LogPixelsX = 88, LogPixelsY = 90, PhysicalWidth = 110, PhysicalHeight = 111, PhysicalOffsetX = 112, PhysicalOffsetY = 113;
    private const uint DmIn = 8, DmOut = 2;

    // DEVMODEW field offsets and DM_* bits (Microsoft Learn: DEVMODEW).
    private const int OffOrientation = 76, OffPaperSize = 78, OffPaperLength = 80, OffPaperWidth = 82, OffColor = 92, OffFields = 72;
    private const uint DmOrientation = 0x1, DmPaperSize = 0x2, DmPaperLength = 0x4, DmPaperWidth = 0x8, DmColor = 0x800;
    private const short DmPaperUser = 256;

    public static PrintDialogResult ShowDialog(PrintDialogOptions o)
    {
        var owner = WindowsFileDialogs.ParseOwner(o.ParentWindow);
        if (owner == 0)
        {
            throw new PrintException(PrintFailure.InvalidSettings, "The Windows print dialog needs its owner window: set PrintDialogOptions.ParentWindow to win32:<hex window handle>, which is Window.NativeHandle.Window in hex.");
        }

        // PrintDlgExW faults outside a single-threaded apartment, and a thread cannot change the apartment it is in.
        return Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? Show(o, owner) : OnStaThread(() => Show(o, owner));
    }

    // Runs work on a single-threaded apartment thread of its own and returns what it returned. The calling thread may own the dialog's
    // parent window, which the dialog sends messages to, so it keeps handling messages until the work ends, as the dialog's own modal
    // loop does when it runs on the calling thread.
    internal static T OnStaThread<T>(Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        using var done = new ManualResetEvent(false);
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = "OnePlatform print dialog",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        PumpUntil(done);
        error?.Throw();
        return result;
    }

    private static void PumpUntil(ManualResetEvent done)
    {
        const uint WmQuit = 0x12, Infinite = 0xFFFFFFFF;
        var handle = done.SafeWaitHandle.DangerousGetHandle();
        Win32Native.Msg message;
        int? quit = null;
        while (!done.WaitOne(0))
        {
            while (Win32Native.PeekMessage(&message, 0, 0, 0, Win32Native.PmRemove) != 0)
            {
                if (message.Message == WmQuit)
                {
                    quit = (int)message.WParam; // for the app's own loop, after the dialog
                    continue;
                }

                Win32Native.TranslateMessage(&message);
                Win32Native.DispatchMessage(&message);
            }

            Win32Native.MsgWaitForMultipleObjects(1, &handle, 0, Infinite, Win32Native.QsAllInput);
        }

        if (quit is { } code)
        {
            WindowsPrintNative.PostQuitMessage(code);
        }
    }

    private static PrintDialogResult Show(PrintDialogOptions o, nint owner)
    {
        _ = ShellNative.CoInitializeEx(0, 2);
        var ranges = (WindowsPrintNative.PageRangeValue*)NativeMemory.AllocZeroed(8, (nuint)sizeof(WindowsPrintNative.PageRangeValue));
        try
        {
            var init = o.Initial;
            var d = new WindowsPrintNative.PrintDlgEx
            {
                StructSize = (uint)sizeof(WindowsPrintNative.PrintDlgEx),
                Owner = owner,
                DevMode = InitialDevMode(init),
                // Without PD_USEDEVMODECOPIESANDCOLLATE the dialog reports copies and collation for the app to carry out, which this
                // library does itself so every printer driver behaves alike.
                Flags = PdReturnDc | PdNoSelection | PdNoCurrentPage | PdPageNums | (init is { Collate: true } or null ? PdCollate : 0),
                PageRanges = ranges,
                PageRangeCapacity = 8,
                MinPage = 1,
                MaxPage = (uint)(o.PageCount > 0 ? o.PageCount : 0xFFFF),
                Copies = (uint)Math.Max(init?.Copies ?? 1, 1),
                StartPage = 0xFFFFFFFF, // START_PAGE_GENERAL: open on the General tab
            };
            if (init?.PageRanges is { Count: > 0 } pre)
            {
                var n = Math.Min(pre.Count, 8);
                for (var i = 0; i < n; i++)
                {
                    ranges[i] = new() { From = (uint)pre[i].First, To = (uint)pre[i].Last };
                }

                d.PageRangeCount = (uint)n;
            }
            else
            {
                ranges[0] = new() { From = 1, To = (uint)(o.PageCount > 0 ? o.PageCount : 1) };
                d.PageRangeCount = 1;
                d.Flags &= ~PdPageNums; // PD_ALLPAGES
            }

            var hr = WindowsPrintNative.PrintDlgExW(&d);
            try
            {
                if (hr != 0)
                {
                    throw new PrintException(PrintFailure.JobFailed, "The Windows print dialog failed (error 0x" + hr.ToString("X8", CultureInfo.InvariantCulture) + ").");
                }

                if (d.ResultAction == ResultCancel)
                {
                    return new PrintDialogResult(null);
                }

                if (d.ResultAction is not (ResultPrint or ResultApply) || d.Dc == 0)
                {
                    // Apply keeps the dialog's settings without printing; the app asked for a device context, which only Print gives.
                    return new PrintDialogResult(null);
                }

                var printer = PrinterNameOf(d.DevNames);
                var pages = (d.Flags & PdPageNums) != 0 ? ReadRanges(d, o.PageCount) : null;
                var session = new GdiSession(d.Dc, printer, (int)Math.Max(d.Copies, 1), (d.Flags & PdCollate) != 0, pages, ColorOf(d.DevMode));
                d.Dc = 0; // the session owns it now
                return new PrintDialogResult(session);
            }
            finally
            {
                if (d.Dc != 0)
                {
                    _ = Win32Native.DeleteDC(d.Dc);
                }

                if (d.DevMode != 0)
                {
                    _ = Win32Native.GlobalFree(d.DevMode);
                }

                if (d.DevNames != 0)
                {
                    _ = Win32Native.GlobalFree(d.DevNames);
                }
            }
        }
        finally
        {
            NativeMemory.Free(ranges);
        }
    }

    private static string PrinterFor(PrintSettings s)
    {
        var name = s.Printer;
        if (string.IsNullOrEmpty(name))
        {
            uint len = 0;
            _ = WindowsPrintNative.GetDefaultPrinter(null, &len);
            if (len == 0)
            {
                throw new PrintException(PrintFailure.InvalidSettings, "No printer name was given and Windows has no default printer; install one or set PrintSettings.Printer.");
            }

            var buf = stackalloc char[(int)len];
            if (WindowsPrintNative.GetDefaultPrinter(buf, &len) == 0)
            {
                throw new PrintException(PrintFailure.InvalidSettings, "Windows could not name its default printer (error " + WindowsPrintNative.GetLastError() + ").");
            }

            name = new string(buf);
        }

        return name;
    }

    // Standard paper ids (DMPAPER_*, Microsoft Learn: DEVMODEW.dmPaperSize) for the sheets drivers list by name; a printer such as
    // "Microsoft Print to PDF" offers only its named forms and ignores a user-defined size.
    private static short StandardPaper(double widthPt, double heightPt)
    {
        (short Id, double W, double H)[] known =
        [
            (1, 612, 792), (3, 792, 1224), (5, 612, 1008), (7, 522, 756), (8, 842, 1191), (9, 595, 842), (11, 420, 595), (13, 516, 729),
        ];
        foreach (var (id, w, h) in known)
        {
            if (Math.Abs(w - widthPt) <= 3 && Math.Abs(h - heightPt) <= 3)
            {
                return id;
            }
        }

        return 0;
    }

    // The starting choices as a movable global block the dialog reads (PRINTDLGEX.hDevMode), or 0 for the printer's own defaults.
    private static nint InitialDevMode(PrintSettings? init)
    {
        if (init is null || (init.PaperWidthPoints <= 0 && init.Orientation == PrintOrientation.Portrait && init.Printer is null))
        {
            return 0;
        }

        try
        {
            var dm = BuildDevMode(PrinterFor(init), init);
            var h = Win32Native.GlobalAlloc(Win32Native.GmemMoveable, (nuint)dm.Length);
            if (h == 0)
            {
                return 0;
            }

            var p = Win32Native.GlobalLock(h);
            dm.AsSpan().CopyTo(new Span<byte>(p, dm.Length));
            _ = Win32Native.GlobalUnlock(h);
            return h;
        }
        catch (PrintException)
        {
            // An unknown printer or a driver that gives nothing: the dialog opens on the system defaults instead.
            return 0;
        }
    }

    public static PrintSession Open(PrintSettings s)
    {
        var name = PrinterFor(s);
        var devMode = BuildDevMode(name, s);
        try
        {
            fixed (byte* dm = devMode)
            {
                var dc = WindowsPrintNative.CreateDC("WINSPOOL", name, 0, (nint)dm);
                if (dc == 0)
                {
                    throw new PrintException(PrintFailure.InvalidSettings, "Windows has no printer named '" + name + "' or cannot open it (error " + Marshal.GetLastPInvokeError() + "). Check Settings, Printers & scanners.");
                }

                return new GdiSession(dc, name, Math.Max(s.Copies, 1), s.Collate, s.PageRanges, s.Color);
            }
        }
        catch (EntryPointNotFoundException e)
        {
            throw new ShellUnavailableException("Printing", "the Windows printing libraries are not present", e);
        }
    }

    // The printer's own DEVMODE with the choices applied, so a driver's defaults for everything else stay.
    private static byte[] BuildDevMode(string printer, PrintSettings s)
    {
        nint handle = 0;
        if (WindowsPrintNative.OpenPrinter(printer, &handle, 0) == 0)
        {
            throw new PrintException(PrintFailure.InvalidSettings, "Windows has no printer named '" + printer + "' (error " + Marshal.GetLastPInvokeError() + "). Check Settings, Printers & scanners.");
        }

        try
        {
            var size = WindowsPrintNative.DocumentProperties(0, handle, printer, null, null, 0);
            if (size <= 0)
            {
                throw new PrintException(PrintFailure.InvalidSettings, "The driver of printer '" + printer + "' gave no settings (error " + Marshal.GetLastPInvokeError() + ").");
            }

            var dm = new byte[size];
            fixed (byte* p = dm)
            {
                if (WindowsPrintNative.DocumentProperties(0, handle, printer, p, null, DmOut) < 0)
                {
                    throw new PrintException(PrintFailure.InvalidSettings, "The driver of printer '" + printer + "' would not give its default settings.");
                }

                var fields = *(uint*)(p + OffFields);
                *(short*)(p + OffOrientation) = (short)(s.Orientation is PrintOrientation.Landscape or PrintOrientation.ReverseLandscape ? 2 : 1);
                fields |= DmOrientation;
                *(short*)(p + OffColor) = (short)(s.Color == PrintColorMode.Color ? 2 : 1);
                fields |= DmColor;
                if (s.PaperWidthPoints > 0 && s.PaperHeightPoints > 0)
                {
                    var std = StandardPaper(s.PaperWidthPoints, s.PaperHeightPoints);
                    *(short*)(p + OffPaperSize) = std != 0 ? std : DmPaperUser;
                    fields |= DmPaperSize;
                    if (std == 0)
                    {
                        *(short*)(p + OffPaperWidth) = (short)Math.Round(s.PaperWidthPoints * 254.0 / 72.0);
                        *(short*)(p + OffPaperLength) = (short)Math.Round(s.PaperHeightPoints * 254.0 / 72.0);
                        fields |= DmPaperWidth | DmPaperLength;
                    }
                }

                *(uint*)(p + OffFields) = fields;
                // Let the driver check what we changed (DM_IN_BUFFER | DM_OUT_BUFFER), since it may round or refuse values.
                var merged = new byte[size];
                fixed (byte* q = merged)
                {
                    if (WindowsPrintNative.DocumentProperties(0, handle, printer, q, p, DmIn | DmOut) < 0)
                    {
                        return dm;
                    }
                }

                return merged;
            }
        }
        finally
        {
            _ = WindowsPrintNative.ClosePrinter(handle);
        }
    }

    private static string PrinterNameOf(nint devNames)
    {
        if (devNames == 0)
        {
            return "";
        }

        var p = (byte*)Win32Native.GlobalLock(devNames);
        if (p is null)
        {
            return "";
        }

        try
        {
            // DEVNAMES: four WORDs (driver, device, output, default flag); each offset counts characters from the structure's start.
            var deviceOffset = *(ushort*)(p + 2);
            return new string((char*)p + deviceOffset);
        }
        finally
        {
            _ = Win32Native.GlobalUnlock(devNames);
        }
    }

    private static PrintColorMode ColorOf(nint devMode)
    {
        if (devMode == 0)
        {
            return PrintColorMode.Color;
        }

        var p = (byte*)Win32Native.GlobalLock(devMode);
        if (p is null)
        {
            return PrintColorMode.Color;
        }

        try
        {
            return (*(uint*)(p + OffFields) & DmColor) != 0 && *(short*)(p + OffColor) == 1 ? PrintColorMode.Monochrome : PrintColorMode.Color;
        }
        finally
        {
            _ = Win32Native.GlobalUnlock(devMode);
        }
    }

    private static List<PageRange> ReadRanges(in WindowsPrintNative.PrintDlgEx d, int pageCount)
    {
        var list = new List<PageRange>();
        for (var i = 0; i < d.PageRangeCount && i < d.PageRangeCapacity; i++)
        {
            var r = d.PageRanges[i];
            if (r.From >= 1 && r.To >= r.From && r.To <= int.MaxValue)
            {
                list.Add(new PageRange((int)r.From, (int)r.To));
            }
        }

        return list;
    }

    private sealed class GdiSession(nint dc, string printer, int copies, bool collate, IReadOnlyList<PageRange>? ranges, PrintColorMode color) : PrintSession
    {
        private nint _dc = dc;
        private readonly object _gate = new();

        public override PrintSettings Settings
        {
            get
            {
                var (w, h, _, _, _, _) = Geometry();
                var landscape = w > h;
                return new PrintSettings
                {
                    Printer = printer,
                    Copies = copies,
                    PageRanges = ranges,
                    PaperWidthPoints = Math.Min(w, h),
                    PaperHeightPoints = Math.Max(w, h),
                    Orientation = landscape ? PrintOrientation.Landscape : PrintOrientation.Portrait,
                    Color = color,
                    Collate = collate,
                };
            }
        }

        // The sheet and the printable area's offset, in points and in device pixels, plus the resolution.
        private (double WidthPt, double HeightPt, int DpiX, int DpiY, (int X, int Y, int W, int H) Sheet, int Unused) Geometry()
        {
            var dpiX = Math.Max(WindowsPrintNative.GetDeviceCaps(_dc, LogPixelsX), 1);
            var dpiY = Math.Max(WindowsPrintNative.GetDeviceCaps(_dc, LogPixelsY), 1);
            var pw = WindowsPrintNative.GetDeviceCaps(_dc, PhysicalWidth);
            var ph = WindowsPrintNative.GetDeviceCaps(_dc, PhysicalHeight);
            if (pw <= 0 || ph <= 0)
            {
                pw = WindowsPrintNative.GetDeviceCaps(_dc, HorzRes);
                ph = WindowsPrintNative.GetDeviceCaps(_dc, VertRes);
            }

            return (pw * 72.0 / dpiX, ph * 72.0 / dpiY, dpiX, dpiY, (WindowsPrintNative.GetDeviceCaps(_dc, PhysicalOffsetX), WindowsPrintNative.GetDeviceCaps(_dc, PhysicalOffsetY), pw, ph), 0);
        }

        internal override Task<PrintJobResult> PrintCoreAsync(PrintDocument document, PrintJobOptions options, CancellationToken cancellation)
        {
            if (document.RenderPage is null)
            {
                return Task.FromException<PrintJobResult>(new PrintException(PrintFailure.InvalidDocument,
                    "Windows prints pages as bitmaps: set PrintDocument.RenderPage so the app can draw each page at the printer's resolution."));
            }

            // GDI printing is a blocking sequence of calls; the app's renderer runs inside it, so the whole job goes to a pool thread.
            return Task.Run(() => Print(document, document.RenderPage, options, cancellation), CancellationToken.None);
        }

        private PrintJobResult Print(PrintDocument doc, PrintPageRenderer render, PrintJobOptions options, CancellationToken ct)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_dc == 0, this);
                var (wPt, hPt, dpiX, dpiY, sheet, _) = Geometry();
                var pages = PageRange.Pages(ranges, doc.PageCount).ToList();
                if (pages.Count == 0)
                {
                    throw new PrintException(PrintFailure.InvalidSettings, "The chosen page range holds no page of this " + doc.PageCount + "-page document.");
                }

                var order = new List<int>();
                if (collate)
                {
                    for (var c = 0; c < copies; c++)
                    {
                        order.AddRange(pages);
                    }
                }
                else
                {
                    foreach (var p in pages)
                    {
                        for (var c = 0; c < copies; c++)
                        {
                            order.Add(p);
                        }
                    }
                }

                var name = (char*)Marshal.StringToHGlobalUni(doc.Title);
                var output = options.OutputFile is null ? null : (char*)Marshal.StringToHGlobalUni(options.OutputFile);
                try
                {
                    var info = new WindowsPrintNative.DocInfo { Size = sizeof(WindowsPrintNative.DocInfo), Name = name, Output = output };
                    if (WindowsPrintNative.StartDoc(_dc, &info) <= 0)
                    {
                        throw new PrintException(PrintFailure.JobFailed, "The spooler would not start the job (error " + Marshal.GetLastPInvokeError() + "). Is the printer offline or the spooler stopped?");
                    }

                    var sent = 0;
                    try
                    {
                        _ = WindowsPrintNative.SetStretchBltMode(_dc, 4); // HALFTONE: smooth scaling when the bitmap is below printer resolution
                        PrintPageBitmap? last = null;
                        var lastPage = -1;
                        foreach (var pageIndex in order)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (last is null || lastPage != pageIndex)
                            {
                                last = render(new PrintPageRequest(pageIndex, dpiX, dpiY, wPt, hPt))
                                    ?? throw new PrintException(PrintFailure.InvalidDocument, "RenderPage returned null for page " + pageIndex + ".");
                                lastPage = pageIndex;
                            }

                            DrawPage(last, sheet);
                            sent++;
                        }

                        if (WindowsPrintNative.EndDoc(_dc) <= 0)
                        {
                            throw new PrintException(PrintFailure.JobFailed, "The spooler failed to finish the job (error " + Marshal.GetLastPInvokeError() + ").");
                        }
                    }
                    catch
                    {
                        _ = WindowsPrintNative.AbortDoc(_dc);
                        throw;
                    }

                    return new PrintJobResult(false, sent);
                }
                finally
                {
                    Marshal.FreeHGlobal((nint)name);
                    if (output is not null)
                    {
                        Marshal.FreeHGlobal((nint)output);
                    }
                }
            }
        }

        // The bitmap covers the whole sheet; the device context's origin is the printable area's corner, so the sheet starts at minus the offset.
        private void DrawPage(PrintPageBitmap bitmap, (int X, int Y, int W, int H) sheet)
        {
            if (WindowsPrintNative.StartPage(_dc) <= 0)
            {
                throw new PrintException(PrintFailure.JobFailed, "The printer would not start a page (error " + Marshal.GetLastPInvokeError() + ").");
            }

            var header = new WindowsPrintNative.BitmapInfoHeader
            {
                Size = (uint)sizeof(WindowsPrintNative.BitmapInfoHeader),
                Width = bitmap.Width,
                Height = -bitmap.Height, // negative: top row first
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            fixed (byte* bits = bitmap.Bgra)
            {
                var lines = WindowsPrintNative.StretchDIBits(_dc, -sheet.X, -sheet.Y, sheet.W, sheet.H, 0, 0, bitmap.Width, bitmap.Height, bits, &header, 0, 0x00CC0020);
                if (lines == 0)
                {
                    _ = WindowsPrintNative.AbortDoc(_dc);
                    throw new PrintException(PrintFailure.JobFailed, "Drawing a page on the printer failed (error " + Marshal.GetLastPInvokeError() + ").");
                }
            }

            if (WindowsPrintNative.EndPage(_dc) <= 0)
            {
                throw new PrintException(PrintFailure.JobFailed, "The printer would not finish a page (error " + Marshal.GetLastPInvokeError() + ").");
            }
        }

        internal override void Release()
        {
            lock (_gate)
            {
                if (_dc != 0)
                {
                    _ = Win32Native.DeleteDC(_dc);
                    _dc = 0;
                }
            }
        }
    }
}
