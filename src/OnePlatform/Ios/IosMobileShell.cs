using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Cocoa;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// File pickers and notifications on iOS (developer.apple.com: <c>UIDocumentPickerViewController</c>, <c>PHPickerViewController</c>,
/// <c>UNUserNotificationCenter</c>). Open, save and folder choices go through the document picker; a filter of images and videos only goes
/// through the photo picker, which needs no permission and copies each pick into the app's temporary folder. Document-picker URLs are
/// security-scoped: access starts when the pick arrives and ends when the <see cref="PickedFile"/> is disposed; a folder's scope covers the
/// entries it lists. The system sheets live in UIKit on the main thread; the app thread only waits for their answer.
/// </summary>
internal sealed class IosMobileShell : MobileShellBackend
{
    private const string PhotosUi = "/System/Library/Frameworks/PhotosUI.framework/PhotosUI";
    private const string UserNotifications = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string UniformTypes = "/System/Library/Frameworks/UniformTypeIdentifiers.framework/UniformTypeIdentifiers";

    private static IosMobileShell? s_current;
    private static IosMobileShell? s_documents;
    private static nint s_delegateClass;
    private static readonly object Gate = new();

    private readonly nint _delegate;
    private readonly Dictionary<string, nint> _categories = new(StringComparer.Ordinal);
    private TaskCompletionSource<FileChooserResult>? _pick;
    private int _pickMode;
    private nint _pickController;
    private bool _pickPersist;

    public IosMobileShell()
    {
        lock (Gate)
        {
            s_current = this;
        }

        _delegate = IosObjc.Obj(IosObjc.Alloc(DelegateClass()), IosObjc.Sel("init"));
        EnsureCenterDelegate();
    }

    private static unsafe nint DelegateClass()
    {
        _ = NativeLibrary.TryLoad(UserNotifications, out _);
        _ = NativeLibrary.TryLoad(UniformTypes, out _);
        _ = NativeLibrary.TryLoad(PhotosUi, out _);
        lock (Gate)
        {
            if (s_delegateClass == 0)
            {
                s_delegateClass = IosObjc.DefineClass("OnePlatformShellDelegate", "NSObject",
                    ["UNUserNotificationCenterDelegate", "UIDocumentPickerDelegate", "PHPickerViewControllerDelegate", "UIAdaptivePresentationControllerDelegate", "UIImagePickerControllerDelegate", "UINavigationControllerDelegate"],
                    [
                        new("userNotificationCenter:willPresentNotification:withCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&WillPresent, "v@:@@@"),
                        new("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DidReceive, "v@:@@@"),
                        new("documentPicker:didPickDocumentsAtURLs:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DocumentsPicked, "v@:@@"),
                        new("documentPickerWasCancelled:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DocumentsCancelled, "v@:@"),
                        new("picker:didFinishPicking:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&PhotosPicked, "v@:@@"),
                        new("presentationControllerDidDismiss:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SheetDismissed, "v@:@"),
                        new("imagePickerController:didFinishPickingMediaWithInfo:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&CameraPicked, "v@:@@"),
                        new("imagePickerControllerDidCancel:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&CameraCancelled, "v@:@"),
                    ]);
            }

            return s_delegateClass;
        }
    }

    private static nint s_centerDelegate;

    /// <summary>
    /// Makes one shared object the notification center's delegate, once (any thread). The center asks its delegate whether to show a
    /// notification while the app is in front and who to tell about a tap; a tap that starts the app is only delivered to a delegate that
    /// was set while the app launched, so the app delegate calls this from <c>didFinishLaunching</c>.
    /// </summary>
    internal static void EnsureCenterDelegate()
    {
        if (!HasNotificationCenter)
        {
            return;
        }

        lock (Gate)
        {
            if (s_centerDelegate != 0)
            {
                return;
            }

            s_centerDelegate = IosObjc.Obj(IosObjc.Alloc(DelegateClass()), IosObjc.Sel("init"));
        }

        IosObjc.OnMainWait(() => IosObjc.Void(IosObjc.Obj(IosObjc.Cls("UNUserNotificationCenter"), IosObjc.Sel("currentNotificationCenter")), IosObjc.Sel("setDelegate:"), s_centerDelegate));
    }

    private static bool HasNotificationCenter => IosObjc.Cls("UNUserNotificationCenter") != 0;

    // ---- pickers ----------------------------------------------------------------------------------------------------------------

    public override unsafe Task<FileChooserResult> Pick(int mode, FileChooserOptions options, bool persist, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var spec = FilterSpec.From(options);
        var tcs = new TaskCompletionSource<FileChooserResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (_pick is not null)
            {
                throw new InvalidOperationException("A file picker is already showing.");
            }

            _pick = tcs;
            _pickMode = mode;
            _pickPersist = persist;
        }

        var photos = mode == 0 && spec.MediaOnly && IosObjc.Cls("PHPickerViewController") != 0;
        IosObjc.OnMain(() =>
        {
            try
            {
                var controller = photos ? MakePhotoPicker(spec, options) : MakeDocumentPicker(mode, spec, options);
                var top = TopController();
                if (top == 0)
                {
                    Fail(new ShellUnavailableException("File picker", "the app has no window to show it over"));
                    return;
                }

                _pickController = controller;
                var presentation = IosObjc.Obj(controller, IosObjc.Sel("presentationController"));
                if (presentation != 0)
                {
                    IosObjc.Void(presentation, IosObjc.Sel("setDelegate:"), _delegate);
                }

                var popover = IosObjc.Obj(controller, IosObjc.Sel("popoverPresentationController"));
                var view = IosUi.View;
                if (popover != 0 && view != 0)
                {
                    var b = IosObjc.Ret<CGRect>(view, IosObjc.Sel("bounds"));
                    IosObjc.Void(popover, IosObjc.Sel("setSourceView:"), view);
                    IosObjc.Void(popover, IosObjc.Sel("setSourceRect:"), new CGRect { Origin = new CGPoint { X = b.Size.Width / 2, Y = b.Size.Height / 2 }, Size = new CGSize { Width = 1, Height = 1 } });
                }

                IosObjc.Void(top, IosObjc.Sel("presentViewController:animated:completion:"), controller, (byte)1, (nint)0);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        });
        return Wait(tcs, cancellation);
    }

    private async Task<FileChooserResult> Wait(TaskCompletionSource<FileChooserResult> tcs, CancellationToken cancellation)
    {
        try
        {
            return await tcs.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The sheet stays until the user closes it; its answer is dropped.
            lock (Gate)
            {
                if (ReferenceEquals(_pick, tcs))
                {
                    _pick = null;
                }
            }

            throw;
        }
    }

    private void Fail(Exception e)
    {
        TaskCompletionSource<FileChooserResult>? tcs;
        lock (Gate)
        {
            tcs = _pick;
            _pick = null;
        }

        tcs?.TrySetException(e);
    }

    private void Finish(FileChooserResult result)
    {
        TaskCompletionSource<FileChooserResult>? tcs;
        lock (Gate)
        {
            tcs = _pick;
            _pick = null;
        }

        tcs?.TrySetResult(result);
    }

    // The view controller a sheet can be presented from: the top of whatever the root already presents.
    private static nint TopController()
    {
        if (IosUi.Window == 0)
        {
            return 0;
        }

        var c = IosObjc.Obj(IosUi.Window, IosObjc.Sel("rootViewController"));
        while (c != 0 && IosObjc.Obj(c, IosObjc.Sel("presentedViewController")) is var next and not 0)
        {
            c = next;
        }

        return c;
    }

    private unsafe nint MakeDocumentPicker(int mode, FilterSpec spec, FileChooserOptions options)
    {
        var cls = IosObjc.Cls("UIDocumentPickerViewController");
        if (cls == 0 || IosObjc.Cls("UTType") == 0)
        {
            throw new ShellUnavailableException("File picker", "iOS 14 or later (UIDocumentPickerViewController with content types)");
        }

        nint picker;
        if (mode == 1)
        {
            // An export picker copies an existing file to where the user chooses, so an empty one with the suggested name is made first; what
            // comes back is the copy, which the app then writes.
            var name = PickerRecords.CleanName(options.CurrentName ?? "Untitled", "Untitled");
            if (Path.GetExtension(name).Length == 0 && spec.Extensions.Count > 0)
            {
                name += "." + spec.Extensions[0];
            }

            var folder = Path.Combine(Path.GetTempPath(), "oneplatform-save", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, []);
            var urls = IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObject:"), IosObjc.Obj(IosObjc.Cls("NSURL"), IosObjc.Sel("fileURLWithPath:"), IosObjc.NSString(path)));
            picker = IosObjc.Obj(IosObjc.Alloc(cls), IosObjc.Sel("initForExportingURLs:asCopy:"), urls, (byte)1);
        }
        else
        {
            var types = mode == 2 ? [ContentType("public.folder")] : ContentTypes(spec);
            var array = IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObjects:count:"), types.Length == 0 ? 0 : Pin(types, out _), (nuint)types.Length);
            picker = IosObjc.Obj(IosObjc.Alloc(cls), IosObjc.Sel("initForOpeningContentTypes:asCopy:"), array, (byte)0);
            IosObjc.Void(picker, IosObjc.Sel("setAllowsMultipleSelection:"), (byte)(mode == 0 && options.Multiple ? 1 : 0));
        }

        IosObjc.Void(picker, IosObjc.Sel("setDelegate:"), _delegate);
        if (options.CurrentFolder is { Length: > 0 } start && Directory.Exists(start))
        {
            IosObjc.Void(picker, IosObjc.Sel("setDirectoryURL:"), IosObjc.Obj(IosObjc.Cls("NSURL"), IosObjc.Sel("fileURLWithPath:"), IosObjc.NSString(start)));
        }

        return IosObjc.Autorelease(picker);
    }

    private static readonly List<nint> Pinned = [];

    // NSArray arrayWithObjects:count: wants a C array; the objects are kept alive by the array, the buffer only lives for the call.
    private static unsafe nint Pin(nint[] items, out int count)
    {
        count = items.Length;
        var buffer = (nint*)NativeMemory.Alloc((nuint)(items.Length * sizeof(nint)));
        for (var i = 0; i < items.Length; i++)
        {
            buffer[i] = items[i];
        }

        lock (Pinned)
        {
            Pinned.Add((nint)buffer);
            if (Pinned.Count > 4)
            {
                NativeMemory.Free((void*)Pinned[0]);
                Pinned.RemoveAt(0);
            }
        }

        return (nint)buffer;
    }

    private static nint ContentType(string identifier) => IosObjc.Obj(IosObjc.Cls("UTType"), IosObjc.Sel("typeWithIdentifier:"), IosObjc.NSString(identifier));

    /// <summary>The UTType identifier a MIME wildcard stands for, or null when it is an exact type.</summary>
    internal static string? WildcardIdentifier(string mime) => mime switch
    {
        "image/*" => "public.image",
        "video/*" => "public.movie",
        "audio/*" => "public.audio",
        "text/*" => "public.text",
        _ => null,
    };

    private static nint[] ContentTypes(FilterSpec spec)
    {
        if (spec.Any)
        {
            return [ContentType("public.item")];
        }

        var list = new List<nint>();
        foreach (var ext in spec.Extensions)
        {
            var t = IosObjc.Obj(IosObjc.Cls("UTType"), IosObjc.Sel("typeWithFilenameExtension:"), IosObjc.NSString(ext));
            if (t != 0)
            {
                list.Add(t);
            }
        }

        foreach (var mime in spec.MimeTypes)
        {
            var wild = WildcardIdentifier(mime);
            var t = wild is not null ? ContentType(wild) : IosObjc.Obj(IosObjc.Cls("UTType"), IosObjc.Sel("typeWithMIMEType:"), IosObjc.NSString(mime));
            if (t != 0)
            {
                list.Add(t);
            }
        }

        // Types the system does not know leave nothing to filter by: showing everything beats an empty picker.
        return list.Count == 0 ? [ContentType("public.item")] : [.. list];
    }

    private unsafe nint MakePhotoPicker(FilterSpec spec, FileChooserOptions options)
    {
        var config = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("PHPickerConfiguration")), IosObjc.Sel("init"));
        IosObjc.Void(config, IosObjc.Sel("setSelectionLimit:"), (nint)(options.Multiple ? 0 : 1));
        var images = spec.Extensions.Any(e => !IsVideoExtension(e)) || spec.MimeTypes.Any(m => m.StartsWith("image/", StringComparison.Ordinal));
        var videos = spec.Extensions.Any(IsVideoExtension) || spec.MimeTypes.Any(m => m.StartsWith("video/", StringComparison.Ordinal));
        var filterClass = IosObjc.Cls("PHPickerFilter");
        var filter = images && videos
            ? IosObjc.Obj(filterClass, IosObjc.Sel("anyFilterMatchingSubfilters:"), IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObjects:count:"), Pin([IosObjc.Obj(filterClass, IosObjc.Sel("imagesFilter")), IosObjc.Obj(filterClass, IosObjc.Sel("videosFilter"))], out _), (nuint)2))
            : IosObjc.Obj(filterClass, IosObjc.Sel(videos ? "videosFilter" : "imagesFilter"));
        IosObjc.Void(config, IosObjc.Sel("setFilter:"), filter);
        var picker = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("PHPickerViewController")), IosObjc.Sel("initWithConfiguration:"), config);
        IosObjc.objc_release(config);
        IosObjc.Void(picker, IosObjc.Sel("setDelegate:"), _delegate);
        return IosObjc.Autorelease(picker);
    }

    private static bool IsVideoExtension(string e) => e is "mp4" or "mov" or "m4v" or "3gp" or "webm" or "mkv";

    [UnmanagedCallersOnly]
    private static void DocumentsPicked(nint self, nint sel, nint controller, nint urls)
    {
        try
        {
            var shell = s_current;
            if (shell is null)
            {
                return;
            }

            var files = new List<PickedFile>();
            foreach (var url in IosObjc.Items(urls))
            {
                files.Add(shell.Scoped(url, owner: true));
            }

            shell.Finish(FileChooserResult.FromFiles(files.Count == 0, files));
        }
        catch (Exception e)
        {
            s_current?.Fail(e);
        }
    }

    // Swiping the sheet down (or tapping outside it) ends it without a delegate call of the picker's own.
    [UnmanagedCallersOnly]
    private static void SheetDismissed(nint self, nint sel, nint presentation)
    {
        s_current?.Finish(FileChooserResult.FromFiles(true, Array.Empty<PickedFile>()));
        s_current?.FinishCapture(null);
    }

    [UnmanagedCallersOnly]
    private static void DocumentsCancelled(nint self, nint sel, nint controller) =>
        s_current?.Finish(FileChooserResult.FromFiles(true, Array.Empty<PickedFile>()));

    // A file the system opened in this app. The URL arrives retained; the item owns that reference and drops it, with the security scope,
    // when disposed. A shell made for the purpose is not the picker's current one, so a pick in progress is left alone.
    internal static PickedFile ScopedDocument(nint url)
    {
        IosMobileShell shell;
        lock (Gate)
        {
            var previous = s_current;
            shell = s_documents ??= new IosMobileShell();
            s_current = previous;
        }

        var file = shell.Scoped(url, owner: true);
        IosObjc.objc_release(url); // Scoped took its own reference
        return file;
    }

    // A picked URL: access to it starts now and stops when the item is disposed. The URL is retained for that long.
    private PickedFile Scoped(nint url, bool owner)
    {
        var path = IosObjc.ToManaged(IosObjc.Obj(url, IosObjc.Sel("path")));
        var uri = IosObjc.ToManaged(IosObjc.Obj(url, IosObjc.Sel("absoluteString")));
        object? token = null;
        if (owner)
        {
            IosObjc.objc_retain(url);
            var started = IosObjc.Flag(url, IosObjc.Sel("startAccessingSecurityScopedResource"));
            token = new Scope(url, started);
        }

        var file = Describe(path, uri, token);
        return owner && _pickPersist ? WithBookmark(file, url) : file;
    }

    private const string BookmarkPrefix = "bookmark:";
    private const int MaxBookmarkText = 256 * 1024;

    // A security-scoped bookmark is what outlives the process on iOS; it is made while the pick's scope is open (the URL is only readable then).
    private static unsafe PickedFile WithBookmark(PickedFile file, nint url)
    {
        nint error = 0;
        var data = IosObjc.Obj(url, IosObjc.Sel("bookmarkDataWithOptions:includingResourceValuesForKeys:relativeToURL:error:"), (nuint)0, (nint)0, (nint)0, (nint)(&error));
        if (data == 0)
        {
            return file.WithPersist(null, PersistedAccessProblem.NotSupported);
        }

        return file.WithPersist(BookmarkPrefix + ToBase64(data), null);
    }

    private static string ToBase64(nint data) =>
        IosObjc.ToManaged(IosObjc.Obj(data, IosObjc.Sel("base64EncodedStringWithOptions:"), (nuint)0));

    public override Task<PickedFile> Reopen(string address)
    {
        if (!address.StartsWith(BookmarkPrefix, StringComparison.Ordinal) || address.Length > MaxBookmarkText)
        {
            throw new PersistedAccessException(address, PersistedAccessProblem.Invalid);
        }

        var text = address[BookmarkPrefix.Length..];
        var raw = new byte[System.Buffers.Text.Base64.GetMaxDecodedFromUtf8Length(text.Length)];
        if (!Convert.TryFromBase64String(text, raw, out var length) || length == 0)
        {
            throw new PersistedAccessException(address, PersistedAccessProblem.Invalid);
        }

        PickedFile? result = null;
        PersistedAccessException? failure = null;
        IosObjc.OnMainWait(() => ResolveBookmark(address, raw.AsSpan(0, length), out result, out failure));
        return failure is not null ? throw failure : Task.FromResult(result!);
    }

    private unsafe void ResolveBookmark(string address, ReadOnlySpan<byte> bytes, out PickedFile? result, out PersistedAccessException? failure)
    {
        result = null;
        failure = null;
        nint data;
        fixed (byte* p = bytes)
        {
            data = IosObjc.Obj(IosObjc.Cls("NSData"), IosObjc.Sel("dataWithBytes:length:"), (nint)p, (nuint)bytes.Length);
        }

        nint error = 0;
        byte stale = 0;
        var url = IosObjc.Ret<nint, nint, nuint, nint, nint, nint>(IosObjc.Cls("NSURL"), IosObjc.Sel("URLByResolvingBookmarkData:options:relativeToURL:bookmarkDataIsStale:error:"), data, 0, 0, (nint)(&stale), (nint)(&error));
        if (url == 0)
        {
            // Foundation file errors 4 and 260, POSIX 2 and the file provider's no-such-item (-1005, what a deleted file in the app's own folder gives) mean no such file, 257 and 513 and POSIX 1 and 13 no permission; anything else means the data is not a bookmark.
            var code = error == 0 ? 0 : (long)IosObjc.Int(error, IosObjc.Sel("code"));
            var domain = error == 0 ? "" : IosObjc.ToManaged(IosObjc.Obj(error, IosObjc.Sel("domain")));
            var detail = error == 0 ? null : IosObjc.ToManaged(IosObjc.Obj(error, IosObjc.Sel("localizedDescription"))) + ", " + domain + " " + code.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var posix = domain == "NSPOSIXErrorDomain";
            var provider = domain == "NSFileProviderErrorDomain";
            failure = new PersistedAccessException(address, (posix, provider, code) switch
            {
                (true, _, 2) or (_, true, -1005) or (false, false, 4 or 260) => PersistedAccessProblem.NotFound,
                (true, _, 1 or 13) or (false, false, 257 or 513) => PersistedAccessProblem.Revoked,
                _ => PersistedAccessProblem.Invalid,
            }, detail is { Length: > 300 } ? detail[..300] : detail);
            return;
        }

        var path = IosObjc.ToManaged(IosObjc.Obj(url, IosObjc.Sel("path")));
        var uri = IosObjc.ToManaged(IosObjc.Obj(url, IosObjc.Sel("absoluteString")));
        IosObjc.objc_retain(url);
        var started = IosObjc.Flag(url, IosObjc.Sel("startAccessingSecurityScopedResource"));
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            if (started)
            {
                IosObjc.Void(url, IosObjc.Sel("stopAccessingSecurityScopedResource"));
            }

            IosObjc.objc_release(url);
            failure = new PersistedAccessException(address, PersistedAccessProblem.NotFound);
            return;
        }

        var file = Describe(path, uri, new Scope(url, started));
        if (stale != 0)
        {
            // The system moved the item; the old bookmark still resolved, and a fresh one replaces it.
            var fresh = WithBookmark(file, url);
            result = fresh;
            return;
        }

        result = file.WithPersist(address, null);
    }

    private PickedFile Describe(string path, string uri, object? token)
    {
        var folder = Directory.Exists(path);
        long? length = null;
        if (!folder)
        {
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (IOException)
            {
                // Not yet readable (a cloud file that has not downloaded): the size stays unknown.
            }
        }

        return new PickedFile(this, uri, PickerRecords.CleanName(Path.GetFileName(path), uri), length, folder ? null : MimeFor(Path.GetExtension(path)), folder, token);
    }

    private static string? MimeFor(string extension)
    {
        if (extension.Length < 2 || IosObjc.Cls("UTType") == 0)
        {
            return null;
        }

        var t = IosObjc.Obj(IosObjc.Cls("UTType"), IosObjc.Sel("typeWithFilenameExtension:"), IosObjc.NSString(extension[1..]));
        var mime = t == 0 ? 0 : IosObjc.Obj(t, IosObjc.Sel("preferredMIMEType"));
        return mime == 0 ? null : IosObjc.ToManaged(mime);
    }

    private sealed record Scope(nint Url, bool Started);

    private sealed record Copy(string Folder);

    [UnmanagedCallersOnly]
    private static unsafe void PhotosPicked(nint self, nint sel, nint picker, nint results)
    {
        var shell = s_current;
        if (shell is null)
        {
            return;
        }

        try
        {
            IosObjc.Void(picker, IosObjc.Sel("dismissViewControllerAnimated:completion:"), (byte)1, (nint)0);
            var items = IosObjc.Items(results);
            if (items.Count == 0)
            {
                shell.Finish(FileChooserResult.FromFiles(true, Array.Empty<PickedFile>()));
                return;
            }

            var folder = Path.Combine(Path.GetTempPath(), "oneplatform-picks", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var picked = new ConcurrentDictionary<int, PickedFile>();
            var remaining = items.Count;
            for (var i = 0; i < items.Count; i++)
            {
                var index = i;
                var provider = IosObjc.Obj(items[i], IosObjc.Sel("itemProvider"));
                var identifier = IosObjc.Obj(IosObjc.Obj(provider, IosObjc.Sel("registeredTypeIdentifiers")), IosObjc.Sel("firstObject"));
                var handler = Block2((url, error) =>
                {
                    try
                    {
                        // The file is the system's and goes away when this returns, so it is copied now.
                        if (url != 0)
                        {
                            var name = PickerRecords.CleanName(IosObjc.ToManaged(IosObjc.Obj(url, IosObjc.Sel("lastPathComponent"))), "photo");
                            var target = Path.Combine(folder, index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + name);
                            File.Copy(IosObjc.ToManaged(IosObjc.Obj(url, IosObjc.Sel("path"))), target, overwrite: true);
                            var copy = shell.Describe(target, new Uri(target).AbsoluteUri, new Copy(target));
                            picked[index] = shell._pickPersist ? copy.WithPersist(null, PersistedAccessProblem.NotSupported) : copy;
                        }
                    }
                    catch (IOException)
                    {
                        // This one is skipped; the others still arrive.
                    }

                    if (Interlocked.Decrement(ref remaining) == 0)
                    {
                        shell.Finish(FileChooserResult.FromFiles(picked.IsEmpty, [.. picked.OrderBy(k => k.Key).Select(k => k.Value)]));
                    }
                });
                IosObjc.Void(provider, IosObjc.Sel("loadFileRepresentationForTypeIdentifier:completionHandler:"), identifier, handler);
            }
        }
        catch (Exception e)
        {
            shell.Fail(e);
        }
    }

    // ---- camera -----------------------------------------------------------------------------------------------------------------

    private const string AvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";
    private TaskCompletionSource<PickedFile?>? _capture;
    private bool _captureSave;

    private void FinishCapture(PickedFile? file)
    {
        TaskCompletionSource<PickedFile?>? tcs;
        lock (Gate)
        {
            tcs = _capture;
            _capture = null;
        }

        tcs?.TrySetResult(file);
    }

    private void FailCapture(Exception e)
    {
        TaskCompletionSource<PickedFile?>? tcs;
        lock (Gate)
        {
            tcs = _capture;
            _capture = null;
        }

        tcs?.TrySetException(e);
    }

    public override async Task<PickedFile?> Capture(CaptureOptions options, CancellationToken cancellation)
    {
        _ = NativeLibrary.TryLoad(AvFoundation, out _);
        var picker = IosObjc.Cls("UIImagePickerController");
        // UIImagePickerControllerSourceTypeCamera is 1; the simulator and a few iPads have no camera.
        if (picker == 0 || !IosObjc.Flag(picker, IosObjc.Sel("isSourceTypeAvailable:"), (nint)1))
        {
            throw new ShellUnavailableException("Camera capture", "this device has no camera (the iOS simulator has none; OpenFileAsync with an image filter picks from the photo library instead)");
        }

        // AVAuthorizationStatus: 0 not determined, 1 restricted, 2 denied, 3 authorized. The picker would prompt on its own, but a refusal
        // then shows a black preview with no word to the app.
        var video = IosObjc.NSString("vide");
        var device = IosObjc.Cls("AVCaptureDevice");
        if (device != 0)
        {
            var status = (int)IosObjc.Int(device, IosObjc.Sel("authorizationStatusForMediaType:"), video);
            if (status == 0)
            {
                var asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var block = Block1(granted => asked.TrySetResult((granted & 0xFF) != 0));
                IosObjc.Void(device, IosObjc.Sel("requestAccessForMediaType:completionHandler:"), video, block);
                status = await asked.Task.WaitAsync(cancellation).ConfigureAwait(false) ? 3 : 2;
            }

            if (status is 1 or 2)
            {
                throw new PermissionDeniedException(PermissionKind.Camera, status == 1 ? PermissionStatus.Restricted : PermissionStatus.Denied);
            }
        }

        var tcs = new TaskCompletionSource<PickedFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (_capture is not null)
            {
                throw new InvalidOperationException("The camera is already showing.");
            }

            _capture = tcs;
            _captureSave = options.SaveToLibrary;
        }

        IosObjc.OnMain(() =>
        {
            try
            {
                var controller = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(picker), IosObjc.Sel("init")));
                IosObjc.Void(controller, IosObjc.Sel("setSourceType:"), (nint)1);
                var type = IosObjc.NSString(options.Kind == CaptureKind.Video ? "public.movie" : "public.image");
                IosObjc.Void(controller, IosObjc.Sel("setMediaTypes:"), IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObject:"), type));
                if (options.Kind == CaptureKind.Video)
                {
                    IosObjc.Void(controller, IosObjc.Sel("setCameraCaptureMode:"), (nint)1);
                    if (options.MaxDuration is { } d)
                    {
                        IosObjc.Void(controller, IosObjc.Sel("setVideoMaximumDuration:"), Math.Clamp(d.TotalSeconds, 1, 24 * 3600));
                    }
                }

                if (options.FrontCamera && IosObjc.Flag(picker, IosObjc.Sel("isCameraDeviceAvailable:"), (nint)1))
                {
                    IosObjc.Void(controller, IosObjc.Sel("setCameraDevice:"), (nint)1);
                }

                IosObjc.Void(controller, IosObjc.Sel("setDelegate:"), _delegate);
                var top = TopController();
                if (top == 0)
                {
                    FailCapture(new ShellUnavailableException("Camera capture", "the app has no window to show it over"));
                    return;
                }

                // A full-screen camera has no sheet to drag down, so Cancel is the only way out.
                IosObjc.Void(controller, IosObjc.Sel("setModalPresentationStyle:"), (nint)0);
                IosObjc.Void(top, IosObjc.Sel("presentViewController:animated:completion:"), controller, (byte)1, (nint)0);
            }
            catch (Exception e)
            {
                FailCapture(e);
            }
        });
        try
        {
            return await tcs.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (Gate)
            {
                if (ReferenceEquals(_capture, tcs))
                {
                    _capture = null;
                }
            }

            throw;
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe void CameraPicked(nint self, nint sel, nint controller, nint info)
    {
        var shell = s_current;
        if (shell is null)
        {
            return;
        }

        try
        {
            IosObjc.Void(controller, IosObjc.Sel("dismissViewControllerAnimated:completion:"), (byte)1, (nint)0);
            var folder = Path.Combine(Path.GetTempPath(), "oneplatform-picks", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var save = shell._captureSave;
            string path;
            var movie = IosObjc.Obj(info, IosObjc.Sel("objectForKey:"), IosObjc.NSString("UIImagePickerControllerMediaURL"));
            if (movie != 0)
            {
                // The movie is in the system's temporary folder; moving it makes it the app's.
                var source = IosObjc.ToManaged(IosObjc.Obj(movie, IosObjc.Sel("path")));
                path = Path.Combine(folder, "capture-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(source));
                File.Move(source, path);
                if (save)
                {
                    SaveToLibrary("UISaveVideoAtPathToSavedPhotosAlbum", IosObjc.NSString(path));
                }
            }
            else
            {
                var image = IosObjc.Obj(info, IosObjc.Sel("objectForKey:"), IosObjc.NSString("UIImagePickerControllerOriginalImage"));
                var uikit = NativeLibrary.Load("/System/Library/Frameworks/UIKit.framework/UIKit");
                var jpeg = ((delegate* unmanaged<nint, double, nint>)NativeLibrary.GetExport(uikit, "UIImageJPEGRepresentation"))(image, 0.9);
                if (jpeg == 0)
                {
                    shell.FailCapture(new IOException("iOS could not encode the photo."));
                    return;
                }

                var length = (int)IosObjc.Int(jpeg, IosObjc.Sel("length"));
                var bytes = new byte[length];
                Marshal.Copy(IosObjc.Obj(jpeg, IosObjc.Sel("bytes")), bytes, 0, length);
                path = Path.Combine(folder, "capture-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".jpg");
                File.WriteAllBytes(path, bytes);
                if (save)
                {
                    SaveToLibrary("UIImageWriteToSavedPhotosAlbum", image);
                }
            }

            shell.FinishCapture(shell.Describe(path, new Uri(path).AbsoluteUri, new Copy(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            shell.FailCapture(e);
        }
    }

    // The two C functions take the item, then an optional completion target, selector and context, which are not needed here.
    private static unsafe void SaveToLibrary(string function, nint item)
    {
        var uikit = NativeLibrary.Load("/System/Library/Frameworks/UIKit.framework/UIKit");
        ((delegate* unmanaged<nint, nint, nint, nint, void>)NativeLibrary.GetExport(uikit, function))(item, 0, 0, 0);
    }

    [UnmanagedCallersOnly]
    private static void CameraCancelled(nint self, nint sel, nint controller)
    {
        IosObjc.Void(controller, IosObjc.Sel("dismissViewControllerAnimated:completion:"), (byte)1, (nint)0);
        s_current?.FinishCapture(null);
    }

    public override Stream Open(PickedFile file, bool write, bool truncate)
    {
        var path = file.Path ?? throw new IOException($"'{file.Name}' has no file path.");
        try
        {
            return write
                ? new FileStream(path, truncate ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite)
                : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException($"iOS refused access to '{file.Name}': {e.Message}", e);
        }
    }

    public override IReadOnlyList<PickedFile> List(PickedFile folder)
    {
        var path = folder.Path ?? throw new IOException($"'{folder.Name}' has no file path.");
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Take(PickerRecords.MaxRecords).Select(e => Describe(e, new Uri(e).AbsoluteUri, null)).ToArray();
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException($"iOS refused access to '{folder.Name}': {e.Message}", e);
        }
    }

    public override void Release(PickedFile file)
    {
        switch (file.Token)
        {
            case Scope s:
                IosObjc.OnMain(() =>
                {
                    if (s.Started)
                    {
                        IosObjc.Void(s.Url, IosObjc.Sel("stopAccessingSecurityScopedResource"));
                    }

                    IosObjc.objc_release(s.Url);
                });
                break;
            case Copy c:
                try
                {
                    File.Delete(c.Folder);
                }
                catch (IOException)
                {
                    // The system clears the temporary folder anyway.
                }

                break;
        }
    }

    // ---- blocks -----------------------------------------------------------------------------------------------------------------

    private static unsafe nint Block1(Action<nint> handler) =>
        ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, void>)&Invoke1, GCHandle.ToIntPtr(GCHandle.Alloc(handler)));

    internal static unsafe nint Block2(Action<nint, nint> handler) =>
        ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, nint, void>)&Invoke2, GCHandle.ToIntPtr(GCHandle.Alloc(handler)));

    internal static unsafe nint Block4(Action<nint, nint, nint, nint> handler) =>
        ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&Invoke4, GCHandle.ToIntPtr(GCHandle.Alloc(handler)));

    [UnmanagedCallersOnly]
    private static void Invoke4(nint block, nint a, nint b, nint c, nint d)
    {
        try
        {
            ((Action<nint, nint, nint, nint>)GCHandle.FromIntPtr(ObjC.BlockContext(block)).Target!)(a, b, c, d);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: completion handler failed: " + ex.Message);
        }
    }

    [UnmanagedCallersOnly]
    private static void Invoke1(nint block, nint a)
    {
        try
        {
            ((Action<nint>)GCHandle.FromIntPtr(ObjC.BlockContext(block)).Target!)(a);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: completion handler failed: " + ex.Message);
        }
    }

    [UnmanagedCallersOnly]
    private static void Invoke2(nint block, nint a, nint b)
    {
        try
        {
            ((Action<nint, nint>)GCHandle.FromIntPtr(ObjC.BlockContext(block)).Target!)(a, b);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: completion handler failed: " + ex.Message);
        }
    }

    // ---- notifications ----------------------------------------------------------------------------------------------------------

    public override async Task Show(DesktopNotification n, CancellationToken cancellation)
    {
        if (!HasNotificationCenter)
        {
            throw new ShellUnavailableException("Notifications", "the UserNotifications framework");
        }

        // Reads the standing answer and, the first time, shows the system's prompt; a refusal is final until the user changes it in Settings.
        var status = await ApplePermissions.Run(PermissionKind.Notifications, request: true, IosObjc.OnMainWait, cancellation).ConfigureAwait(false);
        if (status is PermissionStatus.Denied or PermissionStatus.Restricted)
        {
            throw new NotificationPermissionException(status);
        }

        if (status == PermissionStatus.Unavailable)
        {
            throw new ShellUnavailableException("Notifications", "the app to run from a bundle with an identifier");
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(n, done);
        await done.Task.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private unsafe void Post(DesktopNotification n, TaskCompletionSource done)
    {
        IosObjc.OnMain(() =>
        {
            try
            {
                var center = IosObjc.Obj(IosObjc.Cls("UNUserNotificationCenter"), IosObjc.Sel("currentNotificationCenter"));
                var info = IosObjc.Obj(IosObjc.Cls("NSMutableDictionary"), IosObjc.Sel("dictionary"));
                var category = "";
                if (n.Buttons.Count > 0)
                {
                    category = "oneplatform." + n.Id;
                    var actions = new List<nint>();
                    for (var i = 0; i < n.Buttons.Count; i++)
                    {
                        var identifier = "button" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        // Foreground (4): choosing a button brings the app up, as it does on Android.
                        actions.Add(IosObjc.Obj(IosObjc.Cls("UNNotificationAction"), IosObjc.Sel("actionWithIdentifier:title:options:"), IosObjc.NSString(identifier), IosObjc.NSString(n.Buttons[i].Label), (nuint)4));
                        IosObjc.Void(info, IosObjc.Sel("setObject:forKey:"), IosObjc.NSString(n.Buttons[i].Action), IosObjc.NSString("a:" + identifier));
                    }

                    var cat = IosObjc.Obj(IosObjc.Cls("UNNotificationCategory"), IosObjc.Sel("categoryWithIdentifier:actions:intentIdentifiers:options:"), IosObjc.NSString(category), ArrayOf(actions), ArrayOf([]), (nuint)0);
                    if (_categories.Remove(category, out var old))
                    {
                        IosObjc.objc_release(old);
                    }

                    _categories[category] = IosObjc.objc_retain(cat);
                    IosObjc.Void(center, IosObjc.Sel("setNotificationCategories:"), IosObjc.Obj(IosObjc.Cls("NSSet"), IosObjc.Sel("setWithArray:"), ArrayOf([.. _categories.Values])));
                }

                if (!n.ShowWhileAppInFront)
                {
                    IosObjc.Void(info, IosObjc.Sel("setObject:forKey:"), IosObjc.NSString("1"), IosObjc.NSString("oneplatform.hidden"));
                }

                if (n.DefaultAction is { } defaultAction)
                {
                    IosObjc.Void(info, IosObjc.Sel("setObject:forKey:"), IosObjc.NSString(defaultAction), IosObjc.NSString("a:default"));
                }

                var content = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UNMutableNotificationContent")), IosObjc.Sel("init"));
                IosObjc.Void(content, IosObjc.Sel("setTitle:"), IosObjc.NSString(n.Title ?? ""));
                IosObjc.Void(content, IosObjc.Sel("setBody:"), IosObjc.NSString(n.Body ?? ""));
                IosObjc.Void(content, IosObjc.Sel("setUserInfo:"), info);
                if (category.Length > 0)
                {
                    IosObjc.Void(content, IosObjc.Sel("setCategoryIdentifier:"), IosObjc.NSString(category));
                }

                var request = IosObjc.Obj(IosObjc.Cls("UNNotificationRequest"), IosObjc.Sel("requestWithIdentifier:content:trigger:"), IosObjc.NSString(n.Id), content, (nint)0);
                IosObjc.objc_release(content);
                IosObjc.Void(center, IosObjc.Sel("addNotificationRequest:withCompletionHandler:"), request, Block1(error =>
                {
                    if (error != 0)
                    {
                        done.TrySetException(new ShellUnavailableException("Notifications", "the system refused the notification: " + IosObjc.ToManaged(IosObjc.Obj(error, IosObjc.Sel("localizedDescription")))));
                    }
                    else
                    {
                        done.TrySetResult();
                    }
                }));
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        });
    }

    private static unsafe nint ArrayOf(List<nint> items)
    {
        var a = Pin([.. items], out _);
        return IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObjects:count:"), items.Count == 0 ? 0 : a, (nuint)items.Count);
    }

    public override Task Close(string id)
    {
        IosObjc.OnMain(() =>
        {
            var center = IosObjc.Obj(IosObjc.Cls("UNUserNotificationCenter"), IosObjc.Sel("currentNotificationCenter"));
            var ids = ArrayOf([IosObjc.NSString(id)]);
            IosObjc.Void(center, IosObjc.Sel("removeDeliveredNotificationsWithIdentifiers:"), ids);
            IosObjc.Void(center, IosObjc.Sel("removePendingNotificationRequestsWithIdentifiers:"), ids);
        });
        return Task.CompletedTask;
    }

    [UnmanagedCallersOnly]
    private static void WillPresent(nint self, nint sel, nint center, nint notification, nint handler)
    {
        var info = IosObjc.Obj(IosObjc.Obj(IosObjc.Obj(notification, IosObjc.Sel("request")), IosObjc.Sel("content")), IosObjc.Sel("userInfo"));
        if (IosPush.IsPush(info))
        {
            // A push that arrives while the app is in front is also the app's to know about, and the app chooses whether it shows.
            IosPush.Presenting(info, handler);
            return;
        }

        // Banner | List: a notification shows even while the app is in front, which is what a person who just asked for it expects,
        // unless the app said otherwise for this one.
        var hidden = info != 0 && IosObjc.Obj(info, IosObjc.Sel("objectForKey:"), IosObjc.NSString("oneplatform.hidden")) != 0;
        ObjC.CallBlock(handler, hidden ? 0 : (1 << 4) | (1 << 3));
    }

    [UnmanagedCallersOnly]
    private static void DidReceive(nint self, nint sel, nint center, nint response, nint handler)
    {
        try
        {
            var shell = s_current;
            var action = IosObjc.ToManaged(IosObjc.Obj(response, IosObjc.Sel("actionIdentifier")));
            var request = IosObjc.Obj(IosObjc.Obj(response, IosObjc.Sel("notification")), IosObjc.Sel("request"));
            var id = IosObjc.ToManaged(IosObjc.Obj(request, IosObjc.Sel("identifier")));
            if (action == "com.apple.UNNotificationDefaultActionIdentifier")
            {
                action = "default";
            }

            // The names the app gave the actions travel in the notification, so a tap that starts the app finds them too.
            var info = IosObjc.Obj(IosObjc.Obj(request, IosObjc.Sel("content")), IosObjc.Sel("userInfo"));
            if (action == "default")
            {
                IosPush.Chosen(info);
            }

            var value = info == 0 ? 0 : IosObjc.Obj(info, IosObjc.Sel("objectForKey:"), IosObjc.NSString("a:" + action));
            if (shell is not null && value != 0 && IosAppHost.Current is { } host)
            {
                var name = IosObjc.ToManaged(value);
                host.Post(new IosEvent { Kind = IosEventKind.Work, Work = () => shell.RaiseAction(id, name) });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: notification response failed: " + ex.Message);
        }
        finally
        {
            ObjC.CallBlock(handler, 0);
        }
    }

    public override void Dispose()
    {
        lock (Gate)
        {
            if (ReferenceEquals(s_current, this))
            {
                s_current = null;
            }
        }

        base.Dispose();
    }
}
