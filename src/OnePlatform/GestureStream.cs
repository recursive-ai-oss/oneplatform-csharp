namespace OnePlatform;

/// <summary>
/// The running state of one kind of touchpad gesture on one backend: whether one is open, which window it belongs to and the totals a
/// pinch carries (scale and rotation since its begin). Backends feed it what their window system reports and it posts the events.
/// </summary>
internal sealed class GestureStream(PlatformApp app, GestureKind kind)
{
    private int _fingers;

    /// <summary>Whether a begin was posted and no end yet.</summary>
    public bool Active { get; private set; }

    /// <summary>The window the open gesture belongs to.</summary>
    public int WindowId { get; private set; }

    /// <summary>Scale since the begin; a backend that reports ratios multiplies into it, one that reports totals assigns it.</summary>
    public float Scale { get; set; } = 1f;

    /// <summary>Degrees clockwise since the begin.</summary>
    public float Rotation { get; set; }

    /// <summary>Starts a gesture. A gesture still open (a lost end) is cancelled first, so the app never sees two at once.</summary>
    public void Begin(int windowId, int fingers, KeyModifiers modifiers)
    {
        if (Active)
        {
            End(cancelled: true, modifiers);
        }

        Active = true;
        WindowId = windowId;
        _fingers = fingers;
        Scale = 1f;
        Rotation = 0f;
        Post(GesturePhase.Begin, 0, 0, modifiers);
    }

    /// <summary>Posts an update with the current totals. Ignored when no gesture is open.</summary>
    public void Update(float deltaX, float deltaY, KeyModifiers modifiers)
    {
        if (Active)
        {
            Post(GesturePhase.Update, deltaX, deltaY, modifiers);
        }
    }

    /// <summary>Ends the open gesture. Ignored when none is open.</summary>
    public void End(bool cancelled, KeyModifiers modifiers)
    {
        if (!Active)
        {
            return;
        }

        Post(cancelled ? GesturePhase.Cancel : GesturePhase.End, 0, 0, modifiers);
        Active = false;
    }

    /// <summary>Posts a gesture that has no duration (a macOS swipe or smart magnify).</summary>
    public void Once(int windowId, float deltaX, float deltaY, int fingers, KeyModifiers modifiers)
    {
        WindowId = windowId;
        _fingers = fingers;
        Post(GesturePhase.Update, deltaX, deltaY, modifiers);
    }

    private void Post(GesturePhase phase, float deltaX, float deltaY, KeyModifiers modifiers) =>
        app.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.TouchpadGesture,
            WindowId = WindowId,
            Gesture = kind,
            GesturePhase = phase,
            Fingers = _fingers,
            GestureScale = kind == GestureKind.Pinch ? Scale : 1f,
            GestureRotation = kind == GestureKind.Pinch ? Rotation : 0f,
            DeltaX = deltaX,
            DeltaY = deltaY,
            X = app.Input.PointerX,
            Y = app.Input.PointerY,
            Modifiers = modifiers,
        });
}
