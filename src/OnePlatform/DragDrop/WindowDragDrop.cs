using System.Threading.Tasks;
namespace OnePlatform;

public abstract partial class Window
{
    private bool _acceptDrops;
    private DragOffer? _dragOffer;
    private PendingDrag? _pendingDrag;

    /// <summary>
    /// Whether drags from other programs may land on this window. Off by default, so a window that does not handle drops does not show the
    /// system's drop cursor. Turn it on, then handle <see cref="PlatformEventKind.DragEnter"/>, <see cref="PlatformEventKind.DragOver"/>,
    /// <see cref="PlatformEventKind.DragLeave"/> and <see cref="PlatformEventKind.Drop"/>. Set it on the app thread.
    /// </summary>
    /// <exception cref="DragDropUnavailableException">Set to true where <see cref="IsDragTargetSupported"/> is false.</exception>
    public bool AcceptDrops
    {
        get => _acceptDrops;
        set
        {
            if (value == _acceptDrops)
            {
                return;
            }

            if (value && !IsDragTargetSupported)
            {
                throw new DragDropUnavailableException(DragDropUnavailableReason);
            }

            _acceptDrops = value;
            if (!IsClosed)
            {
                ApplyAcceptDrops(value);
            }

            if (!value)
            {
                EndOffer();
            }
        }
    }

    /// <summary>
    /// Whether this window can take drops: Wayland (<c>wl_data_device</c>), X11 (XDND 5), Windows (OLE <c>IDropTarget</c>), macOS
    /// (<c>NSDraggingDestination</c>), a browser page and the headless backend. False on Android and iOS, which have their own touch-based
    /// drag services this library does not map.
    /// </summary>
    public virtual bool IsDragTargetSupported => false;

    /// <summary>
    /// Whether <see cref="StartDragAsync"/> works: Wayland, X11, Windows, macOS and the headless backend. False in a browser page (the page's
    /// own <c>dragstart</c> starts drags there) and on phones.
    /// </summary>
    public virtual bool IsDragSourceSupported => false;

    /// <summary>
    /// Starts dragging something out of this window, while the user holds a pointer button down: call it from the handler of the
    /// <see cref="PlatformEventKind.PointerButtonDown"/> or <see cref="PlatformEventKind.PointerMoved"/> that decided a drag began. The system
    /// then owns the pointer: its drag cursor shows, other programs see the data, and the task completes when the user drops or cancels.
    /// Call on the app thread.
    /// </summary>
    /// <param name="data">What is dragged. At least one of its parts is set; file paths are absolute.</param>
    /// <param name="allowed">The actions a target may choose from; at least one.</param>
    /// <param name="cancel">Cancelling ends the drag as cancelled where the system allows it.</param>
    /// <returns>The action the target took, or <see cref="DragActions.None"/> when the user cancelled or dropped where nothing accepts it.</returns>
    /// <exception cref="DragDropUnavailableException">The platform cannot start drags; see <see cref="IsDragSourceSupported"/>.</exception>
    /// <exception cref="ArgumentException">The data is empty or malformed, or <paramref name="allowed"/> is <see cref="DragActions.None"/>.</exception>
    /// <exception cref="InvalidOperationException">The window is closed, a drag started here is still running, or, on X11, Wayland and macOS, no pointer button is
    /// down: the system starts a drag from that press. The headless backend holds no pointer and starts one without a press, so a test can
    /// call this directly.</exception>
    public Task<DragActions> StartDragAsync(DragData data, DragActions allowed, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsDragSourceSupported)
        {
            throw new DragDropUnavailableException(DragDropUnavailableReason);
        }

        data.Validate();
        if (allowed == DragActions.None || (allowed & ~(DragActions.Copy | DragActions.Move | DragActions.Link)) != 0)
        {
            throw new ArgumentException("Allow at least one of Copy, Move and Link.", nameof(allowed));
        }

        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (_pendingDrag is not null)
        {
            throw new InvalidOperationException("A drag started from this window is still running.");
        }

        if (cancel.IsCancellationRequested)
        {
            return Task.FromResult(DragActions.None);
        }

        var pending = new PendingDrag(data, allowed);
        _pendingDrag = pending;
        try
        {
            BeginDrag(pending, cancel);
        }
        catch
        {
            _pendingDrag = null;
            throw;
        }

        if (cancel.CanBeCanceled)
        {
            pending.Registration = cancel.Register(static s => ((Window)s!).CancelDrag(), this);
        }

        return pending.Completion.Task;
    }

    /// <summary>The words a <see cref="DragDropUnavailableException"/> carries on this backend.</summary>
    private protected virtual string DragDropUnavailableReason =>
        "this window system has no drag-and-drop service this library maps (phones use their own touch drag; a browser page uses its own drag events)";

    /// <summary>Registers or unregisters the window with the system as a drop target.</summary>
    private protected virtual void ApplyAcceptDrops(bool accept)
    {
    }

    /// <summary>Starts the system's drag with the pending data. Complete it through <see cref="EndDrag"/>.</summary>
    private protected virtual void BeginDrag(PendingDrag drag, CancellationToken cancel) =>
        throw new DragDropUnavailableException(DragDropUnavailableReason);

    /// <summary>Asks the system to cancel the drag in progress, where it can.</summary>
    private protected virtual void CancelNativeDrag() => EndDrag(DragActions.None);

    private void CancelDrag()
    {
        if (_pendingDrag is not null && !IsClosed)
        {
            CancelNativeDrag();
        }
    }

    /// <summary>Completes the drag started by <see cref="StartDragAsync"/> with what the target did.</summary>
    internal void EndDrag(DragActions result)
    {
        var p = _pendingDrag;
        _pendingDrag = null;
        if (p is null)
        {
            return;
        }

        p.Registration.Dispose();
        p.Completion.TrySetResult(result);
    }

    /// <summary>A drag from another program entered or moved over the window: raises the event and keeps the offer.</summary>
    internal void RaiseDragEnter(DragOffer offer, float x, float y, KeyModifiers modifiers)
    {
        EndOffer();
        _dragOffer = offer;
        _lastOffer = offer;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.DragEnter, WindowId = Id, X = x, Y = y, Modifiers = modifiers, Drag = offer });
    }

    internal void RaiseDragOver(float x, float y, KeyModifiers modifiers)
    {
        if (_dragOffer is { } o)
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.DragOver, WindowId = Id, X = x, Y = y, Modifiers = modifiers, Drag = o });
        }
    }

    internal void RaiseDragLeave()
    {
        if (_dragOffer is { } o)
        {
            _dragOffer = null;
            App.Post(new PlatformEvent { Kind = PlatformEventKind.DragLeave, WindowId = Id, Drag = o });
            o.End();
        }
    }

    internal void RaiseDrop(float x, float y, KeyModifiers modifiers)
    {
        if (_dragOffer is { } o)
        {
            _dragOffer = null;
            o.MarkDropped();
            App.Post(new PlatformEvent { Kind = PlatformEventKind.Drop, WindowId = Id, X = x, Y = y, Modifiers = modifiers, Drag = o });
        }
    }

    internal DragOffer? CurrentOffer => _dragOffer;

    private void EndOffer()
    {
        if (_dragOffer is { } o)
        {
            _dragOffer = null;
            o.End();
        }
    }

    internal void ClearDragState()
    {
        EndOffer();
        EndDrag(DragActions.None);
    }

    /// <summary>What a started drag holds while the system runs it.</summary>
    internal sealed class PendingDrag(DragData data, DragActions allowed)
    {
        public DragData Data { get; } = data;

        public DragActions Allowed { get; } = allowed;

        public TaskCompletionSource<DragActions> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration { get; set; }
    }

    // ---- test hooks: the same event path a real drag takes, with the data in memory ----

    internal bool TestDragEnter(DragData data, DragActions allowed, float x, float y, KeyModifiers modifiers)
    {
        if (!_acceptDrops || IsClosed || data.IsEmpty)
        {
            return false;
        }

        RaiseDragEnter(new DragOffer(Id, data.Formats(), allowed, new MemoryDragSource(data)), x, y, modifiers);
        return true;
    }

    internal bool TestDragOver(float x, float y, KeyModifiers modifiers)
    {
        if (_dragOffer is null)
        {
            return false;
        }

        RaiseDragOver(x, y, modifiers);
        return true;
    }

    internal bool TestDragLeave()
    {
        if (_dragOffer is null)
        {
            return false;
        }

        RaiseDragLeave();
        return true;
    }

    internal bool TestDrop(float x, float y, KeyModifiers modifiers)
    {
        if (_dragOffer is null)
        {
            return false;
        }

        RaiseDrop(x, y, modifiers);
        return true;
    }

    internal DragActions TestDragAnswer() => _lastOffer?.Accepted ?? DragActions.None;

    internal DragActions? TestDropResult => _lastOffer?.Source is MemoryDragSource { Done: true } m ? m.Performed : null;

    private DragOffer? _lastOffer;

    internal DragData? TestStartedDrag => _pendingDrag?.Data;

    internal DragActions TestStartedDragAllowed => _pendingDrag?.Allowed ?? DragActions.None;

    internal bool TestCompleteDrag(DragActions result)
    {
        if (_pendingDrag is null)
        {
            return false;
        }

        EndDrag(result);
        return true;
    }
}
