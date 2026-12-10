using System.Threading.Tasks;
using System.Text;

namespace OnePlatform;

// Drag and drop on Wayland through the core data-device protocol (wl_data_device, wl_data_offer, wl_data_source): enter, motion, leave and
// drop for a window that accepts drops, and start_drag for a drag the app starts. Data moves through pipes the compositor passes along
// (wl_data_offer.receive, wl_data_source.send).
internal sealed unsafe partial class WaylandBackend
{
    private const uint ActionCopy = 1, ActionMove = 2;
    private const int PipeIdleMilliseconds = 10_000;

    private readonly Dictionary<nint, uint> _offerSourceActions = [];
    private WaylandSurfaceWindow? _dndWindow;
    private WaylandOfferSource? _dndSource;
    private bool _dndDropped;
    private bool _pointerButtonDown;

    private WaylandDragRun? _dragRun;

    internal bool DragTargetAvailable => _dataDevice is not null;

    internal bool DragSourceAvailable => _dataDeviceManager is not null && _dataDevice is not null;

    private void OnDragEnter(uint serial, nint surface, double x, double y, nint offerId)
    {
        EndDndTarget(leaveWindow: true);
        if (offerId == 0 || !_offers.TryGetValue(offerId, out var entry))
        {
            return;
        }

        var window = _bySurface.GetValueOrDefault(surface);
        if (window is null || !window.AcceptDrops)
        {
            DiscardOffer(offerId);
            return;
        }

        _offers.Remove(offerId);
        _offerSourceActions.Remove(offerId, out var actions);
        var allowed = (actions & ActionCopy) != 0 ? DragActions.Copy : DragActions.None;
        if ((actions & ActionMove) != 0)
        {
            allowed |= DragActions.Move;
        }

        if (actions == 0 && entry.Offer.Version < 3)
        {
            allowed = DragActions.Copy; // A version 1 or 2 source cannot say; it moves data as a copy.
        }

        var source = new WaylandOfferSource(this, entry.Offer, entry.Mimes, serial);
        _dndSource = source;
        _dndWindow = window;
        _dndDropped = false;
        var offer = new DragOffer(window.Id, entry.Mimes, allowed, source);
        window.RaiseDragEnter(offer, window.ToPixels(x), window.ToPixels(y), _xkb?.Modifiers ?? KeyModifiers.None);
    }

    private void OnDragMotion(double x, double y)
    {
        if (_dndWindow is { } w && !_dndDropped)
        {
            w.RaiseDragOver(w.ToPixels(x), w.ToPixels(y), _xkb?.Modifiers ?? KeyModifiers.None);
        }
    }

    private void OnDragLeave()
    {
        // After a drop the session is over for the compositor too; the offer lives on until the app finishes it.
        if (!_dndDropped)
        {
            EndDndTarget(leaveWindow: true);
        }

        _dndDropped = false;
        _dndWindow = null;
        _dndSource = null;
    }

    private void OnDragDrop()
    {
        if (_dndWindow is { } w && _dndSource is not null && !_dndDropped)
        {
            _dndDropped = true;
            w.RaiseDrop(0, 0, _xkb?.Modifiers ?? KeyModifiers.None);
        }
    }

    private void EndDndTarget(bool leaveWindow)
    {
        if (_dndWindow is { } w && leaveWindow && !_dndDropped)
        {
            w.RaiseDragLeave();
        }

        _dndWindow = null;
        _dndSource = null;
        _dndDropped = false;
    }

    internal void WindowGone(WaylandSurfaceWindow w)
    {
        if (_dndWindow == w)
        {
            _dndWindow = null;
            _dndSource = null;
        }

        if (_dragRun?.Owner == w)
        {
            _dragRun.Cancel();
        }
    }

    /// <summary>One incoming drag's offer on the Wayland side.</summary>
    internal sealed class WaylandOfferSource(WaylandBackend backend, WlObject offer, IReadOnlyList<string> mimes, uint serial) : DragOfferSource
    {
        private bool _destroyed;

        public override Task<byte[]> Read(string format, CancellationToken cancel)
        {
            if (_destroyed)
            {
                return Task.FromException<byte[]>(new IOException("The drag is over."));
            }

            return backend.ReceiveOffer(offer, format, cancel);
        }

        public override void Accepted(DragActions action)
        {
            if (_destroyed)
            {
                return;
            }

            var mime = action == DragActions.None ? null : PickMime(mimes);
            backend.SendAccept(offer, serial, mime, action);
        }

        public override void Finished(DragActions performed, bool dropped)
        {
            if (_destroyed)
            {
                return;
            }

            _destroyed = true;
            backend.FinishOffer(offer, dropped && performed is DragActions.Copy or DragActions.Move);
        }

        public override void Ended()
        {
            if (_destroyed)
            {
                return;
            }

            _destroyed = true;
            backend.FinishOffer(offer, finish: false);
        }

        private static string? PickMime(IReadOnlyList<string> offered)
        {
            foreach (var wanted in (string[])[DragFormats.UriList, DragFormats.Html, DragFormats.Text])
            {
                foreach (var m in offered)
                {
                    if (DragUri.BaseType(m).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return m;
                    }
                }
            }

            return offered.Count > 0 ? offered[0] : null;
        }
    }

    private void SendAccept(WlObject offer, uint serial, string? mime, DragActions action)
    {
        var bytes = mime is null ? null : Encoding.UTF8.GetBytes(mime + "\0");
        fixed (byte* m = bytes)
        {
            offer.Send(WlDataOffer.Request.Accept, [serial, (ulong)m]);
        }

        if (offer.Version >= 3)
        {
            var mask = action switch { DragActions.Copy => ActionCopy, DragActions.Move => ActionMove, _ => 0u };
            offer.Send(WlDataOffer.Request.SetActions, [mask, mask]);
        }

        _ = WlClient.DisplayFlush(_display);
    }

    private void FinishOffer(WlObject offer, bool finish)
    {
        if (finish && offer.Version >= 3)
        {
            offer.Send(WlDataOffer.Request.Finish);
        }

        offer.Destroy(WlDataOffer.Request.Destroy);
        _ = WlClient.DisplayFlush(_display);
    }

    private Task<byte[]> ReceiveOffer(WlObject offer, string format, CancellationToken cancel)
    {
        var fds = stackalloc int[2];
        if (Libc.Pipe2(fds, Libc.O_CLOEXEC) != 0)
        {
            return Task.FromException<byte[]>(new IOException("Could not make a pipe for the drag data."));
        }

        var bytes = Encoding.UTF8.GetBytes(format + "\0");
        fixed (byte* m = bytes)
        {
            offer.Send(WlDataOffer.Request.Receive, [(ulong)m, (ulong)fds[1]]);
        }

        // The compositor hands the write end to the source. Ours must be closed after the request is flushed or the read never ends.
        _ = WlClient.DisplayFlush(_display);
        _ = Libc.Close(fds[1]);
        var read = fds[0];
        return Task.Run(() => ReadPipe(read, cancel), CancellationToken.None);
    }

    /// <summary>Reads a pipe to its end on a worker thread and closes it; fails when the source stalls, sends too much or the token is cancelled.</summary>
    internal static byte[] ReadPipe(int fd, CancellationToken cancel)
    {
        try
        {
            using var all = new MemoryStream();
            var buffer = new byte[16 * 1024];
            var idleEnd = Environment.TickCount64 + PipeIdleMilliseconds;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var left = idleEnd - Environment.TickCount64;
                if (left <= 0)
                {
                    throw new IOException("The drag source did not deliver its data in time.");
                }

                var p = new Libc.PollFd { Fd = fd, Events = Libc.POLLIN };
                var ready = Libc.Poll(&p, 1, (int)Math.Min(left, 100));
                if (ready < 0)
                {
                    throw new IOException("Reading the drag data failed.");
                }

                if (ready == 0)
                {
                    continue;
                }

                nint n;
                fixed (byte* b = buffer)
                {
                    n = Libc.Read(fd, b, (nuint)buffer.Length);
                }

                if (n < 0)
                {
                    throw new IOException("Reading the drag data failed.");
                }

                if (n == 0)
                {
                    return all.ToArray();
                }

                if (all.Length + n > DragFormats.MaxBytes)
                {
                    throw new IOException("The drag data is larger than DragFormats.MaxBytes.");
                }

                all.Write(buffer, 0, (int)n);
                idleEnd = Environment.TickCount64 + PipeIdleMilliseconds;
            }
        }
        finally
        {
            _ = Libc.Close(fd);
        }
    }

    // ---- the app starts a drag ----

    internal void StartDrag(WaylandSurfaceWindow window, Window.PendingDrag pending)
    {
        if (_dataDeviceManager is null || _dataDevice is null)
        {
            throw new DragDropUnavailableException("the compositor offers no wl_data_device_manager");
        }

        if (_dragRun is not null)
        {
            throw new InvalidOperationException("A drag is already running.");
        }

        if (!_pointerButtonDown || _pressSerial == 0 || _pointerWindow != window)
        {
            throw new InvalidOperationException("Start a drag from the handler of the pointer press or move that began it, with a button held over this window: the compositor only starts a drag from a button press it just sent.");
        }

        var source = _dataDeviceManager.Create(WlDataDeviceManager.Request.CreateDataSource, WlDataSource.Info, _dataDeviceManager.Version, [0]);
        var run = new WaylandDragRun(this, window, pending, source);
        _dragRun = run;
        source.Handler = run.OnSource;
        foreach (var mime in pending.Data.Formats())
        {
            var bytes = Encoding.UTF8.GetBytes(mime + "\0");
            fixed (byte* m = bytes)
            {
                source.Send(WlDataSource.Request.Offer, [(ulong)m]);
            }
        }

        if (source.Version >= 3)
        {
            var mask = (pending.Allowed & DragActions.Copy) != 0 ? ActionCopy : 0u;
            if ((pending.Allowed & DragActions.Move) != 0)
            {
                mask |= ActionMove;
            }

            if (mask == 0)
            {
                _dragRun = null;
                source.Destroy(WlDataSource.Request.Destroy);
                throw new DragDropUnavailableException("Wayland's data-device protocol has copy and move but no link action");
            }

            source.Send(WlDataSource.Request.SetActions, [mask]);
        }

        _dataDevice.Send(WlDataDevice.Request.StartDrag, [WlObject.Arg(source), WlObject.Arg(window.Surface), 0, _pressSerial]);
        _ = WlClient.DisplayFlush(_display);
    }

    internal void CancelDrag() => _dragRun?.Cancel();

    private sealed class WaylandDragRun(WaylandBackend backend, WaylandSurfaceWindow window, Window.PendingDrag pending, WlObject source)
    {
        private uint _action;

        public WaylandSurfaceWindow Owner => window;

        public void OnSource(WlObject sender, int opcode, WlArgs a)
        {
            switch (opcode)
            {
                case WlDataSource.Event.Send:
                    var fd = a.Fd(1);
                    var data = a.String(0) is { } mime ? pending.Data.Bytes(mime) : null;
                    if (data is null)
                    {
                        _ = Libc.Close(fd);
                        break;
                    }

                    // The target may read slowly; the app thread does not wait for it.
                    ThreadPool.UnsafeQueueUserWorkItem(static s => WriteAndClose(s.Fd, s.Data), (Fd: fd, Data: data), preferLocal: false);
                    break;
                case WlDataSource.Event.Action:
                    _action = a.Uint(0);
                    break;
                case WlDataSource.Event.DndDropPerformed:
                    // A version 1 or 2 source gets no dnd_finished: the drop is the end.
                    if (source.Version < 3)
                    {
                        Complete(DragActions.Copy);
                    }

                    break;
                case WlDataSource.Event.DndFinished:
                    Complete(_action == ActionMove ? DragActions.Move : _action == ActionCopy ? DragActions.Copy : DragActions.None);
                    break;
                case WlDataSource.Event.Cancelled:
                    // The user cancelled, or dropped where nothing accepted.
                    Complete(DragActions.None);
                    break;
            }
        }

        public void Cancel() => Complete(DragActions.None);

        private void Complete(DragActions result)
        {
            if (backend._dragRun != this)
            {
                return;
            }

            backend._dragRun = null;
            source.Destroy(WlDataSource.Request.Destroy);
            _ = WlClient.DisplayFlush(backend._display);
            window.EndDrag(result);
        }
    }
}
