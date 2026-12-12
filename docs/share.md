# Sharing text, addresses and files

`PlatformApp.ShareAsync` hands text, a web address and files to the system's own share UI and says how it ended.

```csharp
var result = await app.ShareAsync(
    new ShareRequest("Notes from today", "Meeting notes")
    {
        Url = "https://example.com/notes/42",
        Files = [ShareFile.FromBytes("notes.txt", "text/plain", bytes), ShareFile.FromPath(pdfPath, "application/pdf")],
    },
    window);
switch (result.Status)
{
    case ShareStatus.Completed: break;      // the user picked a target
    case ShareStatus.Cancelled: break;      // the share UI was closed without a choice
    case ShareStatus.NotAvailable: Console.WriteLine(result.Reason); break;
}
```

Call it on the thread that pumps events. A request needs at least one of text, `Url` or `Files`; an address must be absolute and not a `file:` one; at most 20 files of at most 64 MiB each (`ShareFile.MaxBytes`). A bad request throws `ArgumentException`; a system that cannot share answers `NotAvailable`, it does not throw. The old `PlatformApp.Share(ShareRequest)` (text only, throws `MobileCapabilityException` where there is no sheet) is unchanged.

| Platform | Share UI | Notes |
|---|---|---|
| Android | the chooser (`ACTION_SEND`, `ACTION_SEND_MULTIPLE`) | Files are copied into the app's cache and handed over as content URIs with a read grant. The manifest must declare `dev.oneplatform.OnePlatformShareProvider` with the authority `<applicationId>.oneplatform.share`, `exported="false"` and `grantUriPermissions="true"`; `oneapp package` writes it. `Completed` means the user chose a target (the chooser reports its `ComponentName` through an `IntentSender`); `Cancelled` means the chooser closed with none. |
| iOS | `UIActivityViewController` | A popover in the middle of the view on an iPad. `Completed` when an activity finished, `Cancelled` when dismissed. The title is not passed on. |
| macOS | `NSSharingServicePicker` | Opens under the middle of the owner window's content. `Completed` when a service was chosen, `Cancelled` when the menu closed. Files are written to a temporary folder that the next share replaces. |
| Windows | `DataTransferManager` share UI | Needs Windows 10 or later and a window of the app. Files go through a temporary folder of `StorageFile`s. `Completed` when a target was chosen. Windows reports no dismissal, so `Cancelled` is answered when the window has the foreground back for about a second after the share UI took it and no target was chosen. |
| Linux | none | There is no freedesktop share standard (no portal for it), so the answer is `NotAvailable`. An app can offer "Copy link" or "Save as…" instead. |
| Headless, browser backend of OnePlatform | none | `NotAvailable`. |
