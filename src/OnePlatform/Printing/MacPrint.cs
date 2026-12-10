using System.Runtime.InteropServices;
using System.Threading.Tasks;
using OnePlatform.Cocoa;
using OnePlatform.Shell;

namespace OnePlatform.Printing;

/// <summary>
/// Printing on macOS: <c>NSPrintPanel</c> for the dialog, and <c>NSPrintInfo</c> kept as the session. The pages go out through PDFKit's
/// <c>PDFDocument printOperationForPrintInfo:scalingMode:autoRotate:</c>, an <c>NSPrintOperation</c> that draws the PDF as it is.
/// </summary>
internal static class MacPrint
{
    private const string PdfKitPath = "/System/Library/Frameworks/PDFKit.framework/PDFKit";
    private const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";

    // NSPrintPanelOptions: copies, page range, paper size, orientation, preview.
    private const nuint PanelOptions = 0x1 | 0x2 | 0x4 | 0x8 | 0x20000;
    private const nint ModalOk = 1;
    private const nint ScaleDownToFit = 2; // kPDFPrintPageScaleDownToFit

    public static PrintDialogResult ShowDialog(PrintDialogOptions o, Action<Action>? post)
    {
        Require();
        using var pool = new Pool();
        var info = NewPrintInfo(o.Initial);
        var panel = ObjC.Send(ObjC.Class("NSPrintPanel"), "printPanel");
        Msg.Void(panel, ObjC.Sel("setOptions:"), PanelOptions);
        if (o.Title is { Length: > 0 } title)
        {
            Msg.Void(panel, ObjC.Sel("setDefaultButtonTitle:"), ObjC.NSString(title));
        }

        // The panel is shown for the app, not sheeted on a window: the caller's window handle is a portal or Win32 notion.
        var result = Msg.Obj(panel, ObjC.Sel("runModalWithPrintInfo:"), info);
        if (result != ModalOk)
        {
            ObjC.objc_release(info);
            return new PrintDialogResult(null);
        }

        return new PrintDialogResult(new MacSession(info, post));
    }

    public static PrintSession Open(PrintSettings s, Action<Action>? post)
    {
        Require();
        using var pool = new Pool();
        var info = NewPrintInfo(s);
        if (s.Printer is { Length: > 0 } name)
        {
            var printer = Msg.Obj(ObjC.Class("NSPrinter"), ObjC.Sel("printerWithName:"), ObjC.NSString(name));
            if (printer == 0)
            {
                ObjC.objc_release(info);
                throw new PrintException(PrintFailure.InvalidSettings, "macOS has no printer named '" + name + "'. Check System Settings, Printers & Scanners.");
            }

            Msg.Void(info, ObjC.Sel("setPrinter:"), printer);
        }

        return new MacSession(info, post);
    }

    private static void Require()
    {
        if (!ObjC.IsSupported)
        {
            throw new ShellUnavailableException("Printing", "macOS printing runs on Apple silicon only");
        }

        ObjC.LoadFrameworks();
        if (!NativeLibrary.TryLoad(PdfKitPath, out _) || ObjC.Class("PDFDocument") == 0)
        {
            throw new ShellUnavailableException("Printing", "PDFKit is missing, which prints the PDF");
        }
    }

    // The attribute keys are NSString constants of AppKit (NSPrintInfo.AttributeKey); the exported symbol is read, with the published value as fallback.
    private static nint Key(string symbol, string fallback)
    {
        if (NativeLibrary.TryLoad(AppKitPath, out var lib) && NativeLibrary.TryGetExport(lib, symbol, out var p))
        {
            return Marshal.ReadIntPtr(p);
        }

        return ObjC.NSString(fallback);
    }

    private static nint Number(nint n) => Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithInteger:"), n);

    private static nint Bool(bool b) => Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithBool:"), (byte)(b ? 1 : 0));

    // A private copy of the shared print info, so the app's page setup is not changed by one job's choices. Retained: the caller releases.
    private static nint NewPrintInfo(PrintSettings? s)
    {
        var info = Msg.Obj(ObjC.Send(ObjC.Class("NSPrintInfo"), "sharedPrintInfo"), ObjC.Sel("copy"));
        if (s is null)
        {
            return info;
        }

        var dict = ObjC.Send(info, "dictionary");
        Msg.Void(dict, ObjC.Sel("setObject:forKey:"), Number(Math.Max(s.Copies, 1)), Key("NSPrintCopies", "NSCopies"));
        Msg.Void(dict, ObjC.Sel("setObject:forKey:"), Bool(s.Collate), Key("NSPrintMustCollate", "NSMustCollate"));
        Msg.Void(info, ObjC.Sel("setOrientation:"), (nint)(s.Orientation is PrintOrientation.Landscape or PrintOrientation.ReverseLandscape ? 1 : 0));
        if (s.PaperWidthPoints > 0 && s.PaperHeightPoints > 0)
        {
            Msg.Void(info, ObjC.Sel("setPaperSize:"), new CGSize { Width = s.PaperWidthPoints, Height = s.PaperHeightPoints });
        }

        if (s.PageRanges is { Count: > 0 } r)
        {
            // NSPrintInfo holds one contiguous range; several ranges are the dialog's job on other systems, and here they cover first to last.
            Msg.Void(dict, ObjC.Sel("setObject:forKey:"), Bool(false), Key("NSPrintAllPages", "NSAllPages"));
            Msg.Void(dict, ObjC.Sel("setObject:forKey:"), Number(r[0].First), Key("NSPrintFirstPage", "NSFirstPage"));
            Msg.Void(dict, ObjC.Sel("setObject:forKey:"), Number(r[^1].Last), Key("NSPrintLastPage", "NSLastPage"));
        }

        return info;
    }

    private sealed class MacSession(nint info, Action<Action>? post) : PrintSession
    {
        private nint _info = info;

        public override PrintSettings Settings
        {
            get
            {
                using var pool = new Pool();
                if (_info == 0)
                {
                    return new PrintSettings();
                }

                var dict = ObjC.Send(_info, "dictionary");
                nint Get(string symbol, string literal) => Msg.Obj(dict, ObjC.Sel("objectForKey:"), Key(symbol, literal));
                var copies = Get("NSPrintCopies", "NSCopies");
                var all = Get("NSPrintAllPages", "NSAllPages");
                var first = Get("NSPrintFirstPage", "NSFirstPage");
                var last = Get("NSPrintLastPage", "NSLastPage");
                var collate = Get("NSPrintMustCollate", "NSMustCollate");
                var size = Msg.Ret<CGSize>(_info, ObjC.Sel("paperSize"));
                var printer = ObjC.Send(_info, "printer");
                var landscape = Msg.Obj(_info, ObjC.Sel("orientation")) == 1;
                var colorModel = Msg.Obj(ObjC.Send(_info, "printSettings"), ObjC.Sel("objectForKey:"), ObjC.NSString("ColorModel"));
                IReadOnlyList<PageRange>? ranges = null;
                if (all != 0 && Msg.Flag(all, ObjC.Sel("boolValue")) == 0 && first != 0 && last != 0)
                {
                    ranges = new[] { new PageRange((int)Math.Max(Msg.Obj(first, ObjC.Sel("integerValue")), 1), (int)Math.Max(Msg.Obj(last, ObjC.Sel("integerValue")), 1)) };
                }

                return new PrintSettings
                {
                    Printer = printer == 0 ? null : ObjC.ToManaged(ObjC.Send(printer, "name")),
                    Copies = copies == 0 ? 1 : (int)Math.Max(Msg.Obj(copies, ObjC.Sel("integerValue")), 1),
                    PageRanges = ranges,
                    PaperWidthPoints = size.Width,
                    PaperHeightPoints = size.Height,
                    Orientation = landscape ? PrintOrientation.Landscape : PrintOrientation.Portrait,
                    Color = colorModel != 0 && ObjC.ToManaged(colorModel) == "Gray" ? PrintColorMode.Monochrome : PrintColorMode.Color,
                    Collate = collate == 0 || Msg.Flag(collate, ObjC.Sel("boolValue")) != 0,
                };
            }
        }

        internal override Task<PrintJobResult> PrintCoreAsync(PrintDocument document, PrintJobOptions options, CancellationToken cancellation)
        {
            if (post is null)
            {
                return Task.FromResult(Run(document, options));
            }

            var tcs = new TaskCompletionSource<PrintJobResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() =>
            {
                try
                {
                    tcs.SetResult(Run(document, options));
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
            });
            return tcs.Task;
        }

        private PrintJobResult Run(PrintDocument document, PrintJobOptions options)
        {
            ObjectDisposedException.ThrowIf(_info == 0, this);
            using var pool = new Pool();
            Require();
            var bytes = document.Pdf.ToArray();
            nint data;
            unsafe
            {
                fixed (byte* p = bytes)
                {
                    data = Msg.Obj(ObjC.Class("NSData"), ObjC.Sel("dataWithBytes:length:"), (nint)p, (nuint)bytes.Length);
                }
            }

            var pdf = Msg.Obj(ObjC.Send(ObjC.Class("PDFDocument"), "alloc"), ObjC.Sel("initWithData:"), data);
            if (pdf == 0)
            {
                throw new PrintException(PrintFailure.InvalidDocument, "PDFKit could not read the document as a PDF.");
            }

            try
            {
                var info = Msg.Obj(_info, ObjC.Sel("copy"));
                try
                {
                    if (options.OutputFile is { } file)
                    {
                        // A "save job": the print system writes the PDF to the file instead of a printer (NSPrintSaveJob, NSPrintJobSavingURL).
                        var dict = ObjC.Send(info, "dictionary");
                        var url = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NSString(file));
                        Msg.Void(dict, ObjC.Sel("setObject:forKey:"), url, Key("NSPrintJobSavingURL", "NSJobSavingURL"));
                        Msg.Void(info, ObjC.Sel("setJobDisposition:"), Key("NSPrintSaveJob", "NSSaveJob"));
                    }

                    var op = Msg.Obj(pdf, ObjC.Sel("printOperationForPrintInfo:scalingMode:autoRotate:"), info, ScaleDownToFit, (byte)1);
                    if (op == 0)
                    {
                        throw new PrintException(PrintFailure.InvalidSettings, "PDFKit could not make a print operation for these settings (is a printer installed?).");
                    }

                    Msg.Void(op, ObjC.Sel("setShowsPrintPanel:"), (byte)0);
                    Msg.Void(op, ObjC.Sel("setShowsProgressPanel:"), (byte)0);
                    Msg.Void(op, ObjC.Sel("setJobTitle:"), ObjC.NSString(document.Title));
                    if (Msg.Flag(op, ObjC.Sel("runOperation")) == 0)
                    {
                        throw new PrintException(PrintFailure.JobFailed, "macOS reported that the print job failed or was cancelled; check the printer and its queue in System Settings.");
                    }

                    return new PrintJobResult(false, 0);
                }
                finally
                {
                    ObjC.objc_release(info);
                }
            }
            finally
            {
                ObjC.objc_release(pdf);
            }
        }

        internal override void Release()
        {
            if (_info != 0)
            {
                ObjC.objc_release(_info);
                _info = 0;
            }
        }
    }
}
