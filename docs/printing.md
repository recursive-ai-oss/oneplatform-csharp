# Printing

`OnePlatform.Printing.PrintService` shows the system's print dialog and prints a document the app has already laid out in pages. It reports what the user chose (printer, copies, page ranges, paper, orientation, colour, collation), whether they cancelled, and why a job failed. It never prints without the app asking, and a missing service is a typed error, not a silent no-op.

```csharp
using OnePlatform.Printing;

using var printing = new PrintService(post: app.Post);          // post: runs a delegate on the UI thread
var dialog = await printing.ShowDialogAsync(new PrintDialogOptions
{
    Title = "Print report",
    Window = window,                      // the dialog's owner: required on Windows, the portal parent on Linux (Wayland through xdg-foreign, X11), ignored on macOS
    // ParentWindow = "win32:<hex handle>" | "x11:<hex id>" | "wayland:<handle>" does the same by name, and wins when both are set
    PageCount = 5,
});
if (dialog.Cancelled) return;

using var session = dialog.Session!;
var chosen = session.Settings;               // printer, copies, ranges, paper in points, orientation, colour, collate
var result = await session.PrintAsync(new PrintDocument
{
    Title = "Quarterly report",
    Pdf = pdfBytes,                          // one PDF page per printed page
    PageCount = 5,
    RenderPage = request => Rasterize(request.PageIndex, request.PreferredSize),   // Windows only, see below
});
if (result.Cancelled) return;                // the user backed out in the system's own UI
```

Order of work for an app that paginates: show the dialog first (its paper size and orientation are what the pages should fit), lay the document out, then print.

## What each system does

| | Dialog | Job | Pages and copies |
|---|---|---|---|
| Linux | XDG Print portal `PreparePrint` | `Print` with the PDF as a read-only file descriptor and the dialog's token | The backend applies ranges and copies |
| Windows | `PrintDlgExW` (common print dialog) | A printer device context: `StartDoc`, one `StretchDIBits` per page, `EndDoc` | OnePlatform loops over the chosen pages and copies |
| macOS | `NSPrintPanel` | PDFKit's `printOperationForPrintInfo:scalingMode:autoRotate:` as an `NSPrintOperation` without a panel | The print system |
| iOS, Android, browser | not available: `ShellUnavailableException` | | |

- **Linux** needs `org.freedesktop.portal.Print`, which a portal backend such as xdg-desktop-portal-gtk provides. Without it `ShowDialogAsync` throws `PortalUnavailableException` naming the interface and what to install; ask `IsAvailableAsync()` first. The portal takes a file descriptor, so the service uses a bus connection that negotiated descriptor passing (`DBusConnection.ConnectWithUnixFds`); a connection handed to the constructor without it is not used, and the service opens its own to the same address with the same `PortalAppId`. The PDF is written to an anonymous in-memory file and reopened read-only. There is no CUPS fallback: printing without the portal would need IPP over CUPS's socket plus our own PDF-to-printer conversion, and sandboxed apps may not reach it, so a missing portal is an error. The portal can print without a dialog only with the token its dialog returned, so `OpenSession` throws on Linux.
- **Windows** prints through GDI, which takes bitmaps, so the app supplies `PrintDocument.RenderPage`. It is called once per page and copy (once per page when copies are not collated) on a pool thread, with the printer's resolution; `PreferredDpi` is the device's, capped at 300 because a full sheet at 600 dpi is over a hundred megabytes. A smaller bitmap is stretched over the sheet. The bitmap covers the whole sheet; the printer's unprintable margin is clipped. `ParentWindow` is required (`PrintDlgEx` has no ownerless form). `ShowDialogAsync` may be called from any apartment: the dialog needs a single-threaded one, so elsewhere it runs on a thread of its own while the calling thread keeps handling its window messages. `PrintFailure.InvalidDocument` says when `RenderPage` is missing.
- **macOS** needs Apple silicon and PDFKit. The dialog is `NSPrintPanel` run modally, so `ShowDialogAsync` should be called with a `post` that runs on the main thread. A page range with several runs prints from the first page of the first to the last page of the last (`NSPrintInfo` keeps one range).

## Options and results

- `PrintDialogOptions.Initial` starts the dialog from earlier `PrintSettings`.
- `PrintSettings` values are immutable. Paper is in points (1/72 inch), portrait, with the orientation separate; `PaperName` is a PWG 5101.1 name when the system reports one.
- `PrintJobOptions.OutputFile` writes the job to a file instead of a printer: on Windows it is how "Microsoft Print to PDF" prints without asking for a file name, on macOS a save job. Linux throws `ShellUnavailableException` (the portal's dialog offers print-to-file itself).
- `PrintService.OpenSession(PrintSettings)` (Windows, macOS) starts a session on a named printer without a dialog, for tests and for apps that print a fixed report. Linux throws.
- `PrintJobResult.Cancelled` is the user backing out after the dialog (portal response 1). A job the system rejects is `PrintException` with `PrintFailure.JobFailed`; a bad document or setting is `InvalidDocument` or `InvalidSettings`.

## Testing

`tests/OnePlatform.Tests/DBus/PrintTests.cs` runs the Linux flow against a stand-in portal on a private bus, written from the portal documentation: it answers `PreparePrint` with settings, reads the descriptor `Print` hands over, checks it is read-only and that the bytes are the document. `PrintSystemTests` prints to "Microsoft Print to PDF" with an output file on Windows (`ONEPLATFORM_PRINT_OUT` keeps the files), and on macOS to a PDF save job when `ONEPLATFORM_PRINT_TO_FILE=1`. No test sends anything to a real printer.

## Dead portal backends

A print portal whose backend does not answer gives `PortalUnavailableException` after 10 s at most (the first exchange is bounded at 5 s), not after the bus's 25 s, and the same connection then fails that interface at once for 30 s. On Windows, `PrintSettings` paper sizes that match a standard sheet select that form in the driver's settings, and `PrintDialogOptions.Initial` starts the dialog on the chosen printer, paper and orientation.
