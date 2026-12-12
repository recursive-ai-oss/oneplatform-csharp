using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Cocoa;

/// <summary>
/// The macOS share UI: <c>NSSharingServicePicker</c> shown under a window's content. The picker's delegate hears which service the user chose,
/// or nil when the menu closed without a choice.
/// </summary>
internal static unsafe class CocoaShare
{
    private static TaskCompletionSource<ShareResult>? s_pending;
    private static nint s_delegate;
    private static string? s_folder;

    /// <summary>Shows the picker anchored in the middle of the owner's content view. Main thread.</summary>
    public static Task<ShareResult> ShareAsync(CocoaWindow? owner, ShareRequest request, CancellationToken cancellation)
    {
        if (owner is null || owner.ViewObject == 0)
        {
            return Task.FromResult(ShareResult.Unavailable("there is no window to show the share menu under"));
        }

        if (ObjC.Class("NSSharingServicePicker") == 0)
        {
            return Task.FromResult(ShareResult.Unavailable("this macOS has no NSSharingServicePicker"));
        }

        var paths = Stage(request);
        using var pool = new Pool();
        var items = Msg.Obj(Msg.Obj(ObjC.Class("NSMutableArray"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        if (!string.IsNullOrEmpty(request.Text))
        {
            Msg.Void(items, ObjC.Sel("addObject:"), ObjC.NSString(request.Text));
        }

        if (!string.IsNullOrEmpty(request.Url))
        {
            var url = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("URLWithString:"), ObjC.NSString(request.Url));
            if (url != 0)
            {
                Msg.Void(items, ObjC.Sel("addObject:"), url);
            }
        }

        foreach (var p in paths)
        {
            Msg.Void(items, ObjC.Sel("addObject:"), ObjC.NSUrl(p));
        }

        var picker = Msg.Obj(Msg.Obj(ObjC.Class("NSSharingServicePicker"), ObjC.Sel("alloc")), ObjC.Sel("initWithItems:"), items);
        Msg.Void(items, ObjC.Sel("release"));
        s_pending?.TrySetResult(new ShareResult(ShareStatus.Cancelled));
        var done = s_pending = new TaskCompletionSource<ShareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (s_delegate == 0)
        {
            var cls = ObjC.DefineClass("OnePlatformSharePickerDelegate", "NSObject",
                [("sharingServicePicker:didChooseSharingService:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidChoose, "v@:@@")],
                "NSSharingServicePickerDelegate");
            s_delegate = Msg.Obj(Msg.Obj(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
        }

        Msg.Void(picker, ObjC.Sel("setDelegate:"), s_delegate);
        var view = owner.ViewObject;
        var bounds = Msg.Ret<CGRect>(view, ObjC.Sel("bounds"));
        var anchor = new CGRect { Origin = new CGPoint { X = bounds.Size.Width / 2, Y = bounds.Size.Height / 2 }, Size = new CGSize { Width = 1, Height = 1 } };
        // NSRectEdgeMinY (1): the menu opens below the anchor.
        Msg.Void(picker, ObjC.Sel("showRelativeToRect:ofView:preferredEdge:"), anchor, view, (nuint)1);
        return done.Task.WaitAsync(cancellation);
    }

    [UnmanagedCallersOnly]
    private static void DidChoose(nint self, nint sel, nint picker, nint service)
    {
        var pending = s_pending;
        s_pending = null;
        pending?.TrySetResult(new ShareResult(service != 0 ? ShareStatus.Completed : ShareStatus.Cancelled));
    }

    // Files live in a temporary folder until the next share replaces it: a service such as Mail reads them after the choice.
    private static List<string> Stage(ShareRequest request)
    {
        var paths = new List<string>();
        if (s_folder is not null)
        {
            try
            {
                Directory.Delete(s_folder, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            s_folder = null;
        }

        if (request.Files is not { Count: > 0 } files)
        {
            return paths;
        }

        var folder = Path.Combine(Path.GetTempPath(), "oneplatform-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        s_folder = folder;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var name = file.Name;
            for (var n = 2; !used.Add(name); n++)
            {
                name = Path.GetFileNameWithoutExtension(file.Name) + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(file.Name);
            }

            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, file.ReadAll());
            paths.Add(path);
        }

        return paths;
    }
}
