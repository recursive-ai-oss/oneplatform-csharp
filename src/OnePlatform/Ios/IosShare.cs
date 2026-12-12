using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform;

internal static unsafe partial class IosShell
{
    /// <summary>
    /// Presents <c>UIActivityViewController</c> with the text, the address and the files, and answers when the sheet closes: completed when the
    /// user finished an activity, cancelled when it was dismissed. On an iPad the sheet is a popover in the middle of the view.
    /// </summary>
    internal static Task<ShareResult> ShareAsync(ShareRequest request, CancellationToken cancellation)
    {
        var done = new TaskCompletionSource<ShareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var folder = request.Files is { Count: > 0 } ? Path.Combine(Path.GetTempPath(), "oneplatform-share-" + Guid.NewGuid().ToString("N")) : null;
        var paths = new List<string>();
        try
        {
            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in request.Files!)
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
            }
        }
        catch
        {
            Cleanup(folder);
            throw;
        }

        IosObjc.OnMain(() =>
        {
            var view = IosUi.View;
            var root = IosUi.Window == 0 ? 0 : IosObjc.Obj(IosUi.Window, IosObjc.Sel("rootViewController"));
            if (view == 0 || root == 0)
            {
                Cleanup(folder);
                done.TrySetResult(ShareResult.Unavailable("the app has no visible view to present the share sheet from"));
                return;
            }

            var items = IosObjc.Obj(IosObjc.Obj(IosObjc.Cls("NSMutableArray"), IosObjc.Sel("alloc")), IosObjc.Sel("init"));
            if (!string.IsNullOrEmpty(request.Text))
            {
                IosObjc.Void(items, IosObjc.Sel("addObject:"), IosObjc.NSString(request.Text));
            }

            if (!string.IsNullOrEmpty(request.Url))
            {
                var url = IosObjc.Obj(IosObjc.Cls("NSURL"), IosObjc.Sel("URLWithString:"), IosObjc.NSString(request.Url));
                if (url != 0)
                {
                    IosObjc.Void(items, IosObjc.Sel("addObject:"), url);
                }
            }

            foreach (var path in paths)
            {
                IosObjc.Void(items, IosObjc.Sel("addObject:"), IosObjc.Obj(IosObjc.Cls("NSURL"), IosObjc.Sel("fileURLWithPath:"), IosObjc.NSString(path)));
            }

            var sheet = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIActivityViewController")), IosObjc.Sel("initWithActivityItems:applicationActivities:"), items, (nint)0));
            IosObjc.Void(items, IosObjc.Sel("release"));
            // activityType, completed, returnedItems, error. The block runs on the main thread when the sheet closes.
            var handler = IosMobileShell.Block4((type, completed, returned, error) =>
            {
                Cleanup(folder);
                done.TrySetResult(error != 0 ? ShareResult.Unavailable("the share sheet reported an error")
                    : (completed & 0xFF) != 0 ? new ShareResult(ShareStatus.Completed) : new ShareResult(ShareStatus.Cancelled));
            });
            IosObjc.Void(sheet, IosObjc.Sel("setCompletionWithItemsHandler:"), handler);
            var popover = IosObjc.Obj(sheet, IosObjc.Sel("popoverPresentationController"));
            if (popover != 0)
            {
                var bounds = IosObjc.Ret<CGRect>(view, IosObjc.Sel("bounds"));
                IosObjc.Void(popover, IosObjc.Sel("setSourceView:"), view);
                IosObjc.Void(popover, IosObjc.Sel("setSourceRect:"), new CGRect { Origin = new CGPoint { X = bounds.Size.Width / 2, Y = bounds.Size.Height / 2 }, Size = new CGSize { Width = 1, Height = 1 } });
            }

            IosObjc.Void(root, IosObjc.Sel("presentViewController:animated:completion:"), sheet, (byte)1, (nint)0);
        });
        return done.Task.WaitAsync(cancellation);
    }

    private static void Cleanup(string? folder)
    {
        if (folder is null)
        {
            return;
        }

        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
