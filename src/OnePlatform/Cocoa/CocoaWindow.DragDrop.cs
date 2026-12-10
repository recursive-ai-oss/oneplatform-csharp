using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace OnePlatform.Cocoa;

// Drag and drop on macOS through AppKit's dragging protocols (AppKit reference, "NSDraggingDestination", "NSDraggingSource",
// "NSDraggingInfo", "NSPasteboard"): the content view registers for pasteboard types and answers draggingEntered:, draggingUpdated:,
// draggingExited: and performDragOperation:; a drag the app starts is an NSDraggingSession begun from the mouse event that began it.
internal sealed unsafe partial class CocoaWindow
{
    // NSDragOperation values: copy 1, link 2, move 16.
    private const nuint OpCopy = 1, OpLink = 2, OpMove = 16;

    private static readonly string[] s_dragTypes = ["public.file-url", "public.utf8-plain-text", "public.html", "public.url"];
    private static nint s_dragSource;
    private static CocoaWindow? s_dragFrom;

    private MacOffer? _macOffer;
    private nint _lastMouseDown;
    private PendingDrag? _macDrag;

    public override bool IsDragTargetSupported => true;

    public override bool IsDragSourceSupported => true;

    private protected override void ApplyAcceptDrops(bool accept)
    {
        using var pool = new Pool();
        if (accept)
        {
            var types = Msg.Obj(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
            foreach (var t in s_dragTypes)
            {
                Msg.Void(types, ObjC.Sel("addObject:"), ObjC.NSString(t));
            }

            Msg.Void(_view, ObjC.Sel("registerForDraggedTypes:"), types);
        }
        else
        {
            Msg.Void(_view, ObjC.Sel("unregisterDraggedTypes"));
        }
    }

    // Remember the press that may begin a drag: the session needs that event.
    private void RememberMouseDown(nint e)
    {
        if (_lastMouseDown != 0)
        {
            ObjC.objc_release(_lastMouseDown);
        }

        _lastMouseDown = ObjC.objc_retain(e);
    }

    private (float X, float Y) DragPoint(nint info)
    {
        var inWindow = Msg.Ret<CGPoint>(info, ObjC.Sel("draggingLocation"));
        var p = Msg.Ret<CGPoint, CGPoint, nint>(_view, ObjC.Sel("convertPoint:fromView:"), inWindow, 0);
        return ((float)(p.X * Scale), (float)(p.Y * Scale));
    }

    private static DragActions FromOps(nuint ops)
    {
        var a = DragActions.None;
        if ((ops & OpCopy) != 0)
        {
            a |= DragActions.Copy;
        }

        if ((ops & OpMove) != 0)
        {
            a |= DragActions.Move;
        }

        if ((ops & OpLink) != 0)
        {
            a |= DragActions.Link;
        }

        return a;
    }

    private static nuint ToOps(DragActions a) =>
        (nuint)(((a & DragActions.Copy) != 0 ? OpCopy : 0) | ((a & DragActions.Move) != 0 ? OpMove : 0) | ((a & DragActions.Link) != 0 ? OpLink : 0));

    // ---- the app accepts drops ----

    // AppKit runs the dragging callbacks from inside the call that waits for the next event, which then keeps waiting: the events they
    // queue (enter, leave, drop, end) would sit until the next mouse move. The wake makes the wait return so the app sees them now.
    private static T Guarded<T>(Func<T> body, T fallback)
    {
        try
        {
            return body();
        }
        catch (Exception e)
        {
            CocoaBackend.Fail(e);
            return fallback;
        }
        finally
        {
            CocoaBackend.Current?.Wake();
        }
    }

    [UnmanagedCallersOnly]
    internal static nuint DraggingEntered(nint self, nint cmd, nint info) => Guarded<nuint>(() => (nuint)(OfView(self)?.OnDragEntered(info) ?? 0), 0);

    [UnmanagedCallersOnly]
    internal static nuint DraggingUpdated(nint self, nint cmd, nint info) => Guarded<nuint>(() => (nuint)(OfView(self)?.OnDragUpdated(info) ?? 0), 0);

    [UnmanagedCallersOnly]
    internal static void DraggingExited(nint self, nint cmd, nint info) => Guarded(() =>
    {
        OfView(self)?.OnDragExited();
        return 0;
    }, 0);

    [UnmanagedCallersOnly]
    internal static byte PrepareForDrag(nint self, nint cmd, nint info) => 1;

    [UnmanagedCallersOnly]
    internal static byte PerformDrag(nint self, nint cmd, nint info) => Guarded(() => OfView(self)?.OnPerformDrag(info) == true ? (byte)1 : (byte)0, (byte)0);

    [UnmanagedCallersOnly]
    internal static void ConcludeDrag(nint self, nint cmd, nint info)
    {
    }

    private static CocoaWindow? OfView(nint view) => CocoaBackend.ByView.GetValueOrDefault(view);

    private ulong OnDragEntered(nint info)
    {
        if (!AcceptDrops)
        {
            return 0;
        }

        var board = Msg.Obj(info, ObjC.Sel("draggingPasteboard"));
        var source = new MacOffer(board);
        _macOffer = source;
        var allowed = FromOps(Msg.UL(info, ObjC.Sel("draggingSourceOperationMask")));
        var (x, y) = DragPoint(info);
        RaiseDragEnter(new DragOffer(Id, source.Formats(), allowed, source), x, y, _eventModifiers);
        return 0; // The app answers from its own loop; AppKit asks again with draggingUpdated:.
    }

    private ulong OnDragUpdated(nint info)
    {
        var (x, y) = DragPoint(info);
        RaiseDragOver(x, y, _eventModifiers);
        return CurrentOffer is { } o ? ToOps(o.Accepted) & Msg.UL(info, ObjC.Sel("draggingSourceOperationMask")) : 0;
    }

    private void OnDragExited()
    {
        RaiseDragLeave();
        _macOffer = null;
    }

    private bool OnPerformDrag(nint info)
    {
        var offer = CurrentOffer;
        if (offer is null || _macOffer is not { } source || offer.Accepted == DragActions.None)
        {
            return false;
        }

        // The pasteboard is only certain to answer during this call, so everything offered is read now.
        source.LoadAll(offer.Formats);
        var (x, y) = DragPoint(info);
        RaiseDrop(x, y, _eventModifiers);
        return true;
    }

    /// <summary>The dragging pasteboard of one drag, read as MIME formats.</summary>
    private sealed class MacOffer : DragOfferSource
    {
        private readonly nint _board;
        private readonly Dictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);

        public MacOffer(nint board) => _board = ObjC.objc_retain(board);

        public List<string> Formats()
        {
            var list = new List<string>();
            var types = Msg.Obj(_board, ObjC.Sel("types"));
            var count = (int)Msg.UL(types, ObjC.Sel("count"));
            var have = new HashSet<string>();
            for (var i = 0; i < count && i < 256; i++)
            {
                have.Add(ObjC.ToManaged(Msg.Obj(types, ObjC.Sel("objectAtIndex:"), (nuint)i)));
            }

            if (have.Contains("public.file-url") || have.Contains("public.url"))
            {
                list.Add(DragFormats.UriList);
            }

            if (have.Contains("public.html"))
            {
                list.Add(DragFormats.Html);
            }

            if (have.Contains("public.utf8-plain-text"))
            {
                list.Add(DragFormats.Text);
            }

            return list;
        }

        public void LoadAll(IEnumerable<string> formats)
        {
            foreach (var f in formats)
            {
                if (Load(f) is { } bytes)
                {
                    _cache[f] = bytes;
                }
            }
        }

        private string? Text(string type)
        {
            var s = Msg.Obj(_board, ObjC.Sel("stringForType:"), ObjC.NSString(type));
            return s == 0 ? null : ObjC.ToManaged(s);
        }

        private byte[]? Load(string format)
        {
            using var pool = new Pool();
            var mime = DragUri.BaseType(format);
            if (mime.Equals(DragFormats.UriList, StringComparison.OrdinalIgnoreCase))
            {
                var lines = new List<string>();
                var items = Msg.Obj(_board, ObjC.Sel("pasteboardItems"));
                var count = items == 0 ? 0 : (int)Msg.UL(items, ObjC.Sel("count"));
                for (var i = 0; i < count && i < DragFormats.MaxUris; i++)
                {
                    var item = Msg.Obj(items, ObjC.Sel("objectAtIndex:"), (nuint)i);
                    foreach (var type in (string[])["public.file-url", "public.url"])
                    {
                        var s = Msg.Obj(item, ObjC.Sel("stringForType:"), ObjC.NSString(type));
                        if (s != 0)
                        {
                            lines.Add(ResolveFileReference(ObjC.ToManaged(s)));
                            break;
                        }
                    }
                }

                return lines.Count == 0 ? null : Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");
            }

            if (mime.Equals(DragFormats.Html, StringComparison.OrdinalIgnoreCase))
            {
                return Text("public.html") is { } h ? Encoding.UTF8.GetBytes(h) : null;
            }

            return mime.Equals(DragFormats.Text, StringComparison.OrdinalIgnoreCase) && Text("public.utf8-plain-text") is { } t ? Encoding.UTF8.GetBytes(t) : null;
        }

        // Finder offers its files as file reference URLs (file:///.file/id=...), which only mean something to AppKit. NSURL's filePathURL
        // turns one into the path URL the rest of the world reads; a URL that already is a path URL comes back unchanged.
        private static string ResolveFileReference(string url)
        {
            if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !url.Contains("/.file/id=", StringComparison.Ordinal))
            {
                return url;
            }

            var parsed = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("URLWithString:"), ObjC.NSString(url));
            var path = parsed == 0 ? 0 : ObjC.Send(parsed, "filePathURL");
            var text = path == 0 ? 0 : ObjC.Send(path, "absoluteString");
            return text == 0 ? url : ObjC.ToManaged(text);
        }

        public override Task<byte[]> Read(string format, CancellationToken cancel)
        {
            if (_cache.TryGetValue(format, out var cached))
            {
                return Task.FromResult(cached);
            }

            return Load(format) is { } bytes ? Task.FromResult(bytes) : Task.FromException<byte[]>(new IOException("The drag has no data in that format."));
        }

        public override void Ended()
        {
        }
    }

    // ---- the app starts a drag ----

    private protected override void BeginDrag(PendingDrag drag, CancellationToken cancel)
    {
        if (_lastMouseDown == 0)
        {
            throw new InvalidOperationException("Start a drag from the handler of the pointer press or move that began it: AppKit begins a drag from that mouse event.");
        }

        _macDrag = drag;
        s_dragFrom = this;
        using var pool = new Pool();
        var items = Msg.Obj(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
        var data = drag.Data;
        var at = Msg.Ret<CGPoint>(_lastMouseDown, ObjC.Sel("locationInWindow"));
        var local = Msg.Ret<CGPoint, CGPoint, nint>(_view, ObjC.Sel("convertPoint:fromView:"), at, 0);

        // Finder refuses a drop whose items are not all files, so the text, HTML, link and custom formats ride on the first file's own
        // pasteboard item (as a file dragged out of a browser carries its address) and only a drag with no files gets an item of its own.
        var board = Msg.Obj(Msg.Obj(ObjC.Class("NSPasteboardItem"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        var any = false;
        foreach (var url in data.Urls)
        {
            Msg.Void(board, ObjC.Sel("setString:forType:"), ObjC.NSString(url), ObjC.NSString("public.url"));
            any = true;
            break;
        }

        if (!string.IsNullOrEmpty(data.Text))
        {
            Msg.Void(board, ObjC.Sel("setString:forType:"), ObjC.NSString(data.Text), ObjC.NSString("public.utf8-plain-text"));
            any = true;
        }

        if (!string.IsNullOrEmpty(data.Html))
        {
            Msg.Void(board, ObjC.Sel("setString:forType:"), ObjC.NSString(data.Html), ObjC.NSString("public.html"));
            any = true;
        }

        foreach (var (mime, bytes) in data.Custom)
        {
            fixed (byte* p = bytes)
            {
                var ns = Msg.Obj(ObjC.Class("NSData"), ObjC.Sel("dataWithBytes:length:"), (nint)p, (nuint)bytes.Length);
                Msg.Void(board, ObjC.Sel("setData:forType:"), ns, ObjC.NSString(mime));
            }

            any = true;
        }

        var first = true;
        foreach (var file in data.Files)
        {
            var url = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NSString(file));
            var item = first && any ? board : Msg.Obj(Msg.Obj(ObjC.Class("NSPasteboardItem"), ObjC.Sel("alloc")), ObjC.Sel("init"));
            Msg.Void(item, ObjC.Sel("setString:forType:"), ObjC.Send(url, "absoluteString"), ObjC.NSString("public.file-url"));
            AddItem(items, item, local);
            first = false;
        }

        if (any && data.Files.Count == 0)
        {
            AddItem(items, board, local);
        }

        var source = DragSourceObject();
        var session = Msg.Obj(_view, ObjC.Sel("beginDraggingSessionWithItems:event:source:"), items, _lastMouseDown, source);
        if (session == 0)
        {
            _macDrag = null;
            s_dragFrom = null;
            throw new PlatformException("AppKit did not begin the drag session.");
        }
    }

    private static void AddItem(nint items, nint writer, CGPoint at)
    {
        var item = Msg.Obj(Msg.Obj(ObjC.Class("NSDraggingItem"), ObjC.Sel("alloc")), ObjC.Sel("initWithPasteboardWriter:"), writer);
        var frame = new CGRect { Origin = new CGPoint { X = at.X - 16, Y = at.Y - 16 }, Size = new CGSize { Width = 32, Height = 32 } };
        var icon = Msg.Obj(Msg.Obj(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("iconForFileType:"), ObjC.NSString("public.data"));
        Msg.Void(item, ObjC.Sel("setDraggingFrame:contents:"), frame, icon);
        Msg.Void(items, ObjC.Sel("addObject:"), item);
    }

    private static nint DragSourceObject()
    {
        if (s_dragSource == 0)
        {
            var cls = ObjC.DefineClass(
                "OnePlatformDragSource",
                "NSObject",
                [
                    ("draggingSession:sourceOperationMaskForDraggingContext:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nuint>)&SourceMask, "Q@:@q"),
                    ("draggingSession:endedAtPoint:operation:", (nint)(delegate* unmanaged<nint, nint, nint, CGPoint, nuint, void>)&SessionEnded, "v@:@{CGPoint=dd}Q"),
                ],
                "NSDraggingSource");
            s_dragSource = ObjC.Send(ObjC.Send(cls, "alloc"), "init");
        }

        return s_dragSource;
    }

    [UnmanagedCallersOnly]
    private static nuint SourceMask(nint self, nint cmd, nint session, nint context) =>
        s_dragFrom?._macDrag is { } d ? ToOps(d.Allowed) : 0;

    [UnmanagedCallersOnly]
    private static void SessionEnded(nint self, nint cmd, nint session, CGPoint point, nuint operation) => Guarded(() =>
    {
        if (s_dragFrom is { } w)
        {
            s_dragFrom = null;
            w._macDrag = null;
            var done = FromOps(operation);
            // An operation of several bits counts as the first of copy, move, link.
            if (((byte)done & ((byte)done - 1)) != 0)
            {
                done = (done & DragActions.Copy) != 0 ? DragActions.Copy : (done & DragActions.Move) != 0 ? DragActions.Move : DragActions.Link;
            }

            w.EndDrag(done);
        }

        return 0;
    }, 0);

    private protected override void CancelNativeDrag()
    {
        // AppKit has no call to cancel a session from the source; the drag ends when the user releases or presses Escape.
        s_dragFrom = null;
        _macDrag = null;
        EndDrag(DragActions.None);
    }
}
