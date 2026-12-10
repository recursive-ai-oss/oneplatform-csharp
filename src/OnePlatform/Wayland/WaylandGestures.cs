namespace OnePlatform;

// Touchpad gestures from zwp_pointer_gestures_v1 (wayland-protocols, unstable v1, version 3 for hold). The compositor sends them to the
// surface that has the pointer, in surface coordinates; deltas are converted to pixels the way pointer motion is.
internal sealed unsafe partial class WaylandBackend
{
    private WlObject? _gestures, _swipeObject, _pinchObject, _holdObject;
    private GestureStream? _swipe, _pinch, _hold;

    /// <summary>What the compositor offers: pinch and swipe from version 1, hold from version 3.</summary>
    internal GestureSupport TouchpadGestures =>
        _pinchObject is null ? GestureSupport.None
        : GestureSupport.Pinch | GestureSupport.Swipe | (_holdObject is null ? GestureSupport.None : GestureSupport.Hold);

    private void CreateGestures()
    {
        if (_gestures is null || _pointer is null || _pinchObject is not null)
        {
            return;
        }

        var version = _gestures.Version;
        _swipe = new GestureStream(App, GestureKind.Swipe);
        _pinch = new GestureStream(App, GestureKind.Pinch);
        _hold = new GestureStream(App, GestureKind.Hold);
        _swipeObject = _gestures.Create(ZwpPointerGesturesV1.Request.GetSwipeGesture, ZwpPointerGestureSwipeV1.Info, version, [0, WlObject.Arg(_pointer)]);
        _swipeObject.Handler = OnSwipe;
        _pinchObject = _gestures.Create(ZwpPointerGesturesV1.Request.GetPinchGesture, ZwpPointerGesturePinchV1.Info, version, [0, WlObject.Arg(_pointer)]);
        _pinchObject.Handler = OnPinch;
        if (version >= 3)
        {
            _holdObject = _gestures.Create(ZwpPointerGesturesV1.Request.GetHoldGesture, ZwpPointerGestureHoldV1.Info, version, [0, WlObject.Arg(_pointer)]);
            _holdObject.Handler = OnHold;
        }
    }

    private void DestroyGestures()
    {
        // The pointer is going away: a gesture that is open can no longer end.
        var mods = _xkb?.Modifiers ?? KeyModifiers.None;
        _swipe?.End(true, mods);
        _pinch?.End(true, mods);
        _hold?.End(true, mods);
        _swipeObject?.Destroy(0);
        _pinchObject?.Destroy(0);
        _holdObject?.Destroy(0);
        _swipeObject = _pinchObject = _holdObject = null;
    }

    private void OnBegin(GestureStream stream, WlArgs a)
    {
        // A gesture that begins over a client's own frame (decorations) or another client's surface is not ours.
        if (_bySurface.GetValueOrDefault(a.Object(2)) is { } w)
        {
            stream.Begin(w.Id, a.Int(3), _xkb?.Modifiers ?? KeyModifiers.None);
        }
    }

    private void OnSwipe(WlObject sender, int opcode, WlArgs a)
    {
        var mods = _xkb?.Modifiers ?? KeyModifiers.None;
        switch (opcode)
        {
            case ZwpPointerGestureSwipeV1.Event.Begin:
                OnBegin(_swipe!, a);
                break;
            case ZwpPointerGestureSwipeV1.Event.Update when _swipe!.Active && App.FindWindow(_swipe.WindowId) is WaylandSurfaceWindow w:
                _swipe.Update(w.ToPixels(a.Fixed(1)), w.ToPixels(a.Fixed(2)), mods);
                break;
            case ZwpPointerGestureSwipeV1.Event.End:
                _swipe!.End(a.Int(2) != 0, mods);
                break;
        }
    }

    private void OnPinch(WlObject sender, int opcode, WlArgs a)
    {
        var mods = _xkb?.Modifiers ?? KeyModifiers.None;
        switch (opcode)
        {
            case ZwpPointerGesturePinchV1.Event.Begin:
                OnBegin(_pinch!, a);
                break;
            case ZwpPointerGesturePinchV1.Event.Update when _pinch!.Active && App.FindWindow(_pinch.WindowId) is WaylandSurfaceWindow w:
                // Scale is the total since the begin; the rotation is the change since the previous event.
                var scale = (float)a.Fixed(3);
                _pinch.Scale = scale > 0f && float.IsFinite(scale) ? scale : _pinch.Scale;
                var turned = (float)a.Fixed(4);
                _pinch.Rotation += float.IsFinite(turned) ? turned : 0f;
                _pinch.Update(w.ToPixels(a.Fixed(1)), w.ToPixels(a.Fixed(2)), mods);
                break;
            case ZwpPointerGesturePinchV1.Event.End:
                _pinch!.End(a.Int(2) != 0, mods);
                break;
        }
    }

    private void OnHold(WlObject sender, int opcode, WlArgs a)
    {
        var mods = _xkb?.Modifiers ?? KeyModifiers.None;
        switch (opcode)
        {
            case ZwpPointerGestureHoldV1.Event.Begin:
                OnBegin(_hold!, a);
                break;
            case ZwpPointerGestureHoldV1.Event.End:
                _hold!.End(a.Int(2) != 0, mods);
                break;
        }
    }
}
