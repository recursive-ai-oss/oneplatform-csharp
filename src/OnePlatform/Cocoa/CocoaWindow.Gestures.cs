namespace OnePlatform.Cocoa;

// Touchpad gestures from NSResponder: magnifyWithEvent:, rotateWithEvent:, swipeWithEvent: and smartMagnifyWithEvent:. AppKit sends magnify
// and rotate as two streams, each with an NSEventPhase; the window folds them into one pinch that ends when both have ended.
internal sealed unsafe partial class CocoaWindow
{
    private const ulong PhaseBegan = 1, PhaseChanged = 4, PhaseEnded = 8, PhaseCancelled = 16;
    private const int SourceMagnify = 1, SourceRotate = 2;

    private GestureStream? _pinchStream, _swipeStream, _smartStream;
    private int _pinchSources;

    public override GestureSupport TouchpadGestures => GestureSupport.Pinch | GestureSupport.Swipe | GestureSupport.SmartMagnify;

    internal void MagnifyEvent(nint e) =>
        Pinch(SourceMagnify, Msg.UL(e, ObjC.Sel("phase")), Msg.Dbl(e, ObjC.Sel("magnification")), 0, Mods(e));

    internal void RotateEvent(nint e) =>
        Pinch(SourceRotate, Msg.UL(e, ObjC.Sel("phase")), 0, Msg.Ret<float>(e, ObjC.Sel("rotation")), Mods(e));

    // magnification is the change in size as a fraction (0.1 is ten per cent larger); rotation is in degrees counterclockwise.
    internal void Pinch(int source, ulong phase, double magnification, double rotationCounterClockwise, KeyModifiers mods)
    {
        var stream = _pinchStream ??= new GestureStream(App, GestureKind.Pinch);
        if ((phase & (PhaseEnded | PhaseCancelled)) != 0)
        {
            _pinchSources &= ~source;
            if (_pinchSources == 0)
            {
                stream.End((phase & PhaseCancelled) != 0, mods);
            }

            return;
        }

        // A gesture whose began event was missed (it started before the window had the pointer) starts at its first change.
        _pinchSources |= source;
        if (!stream.Active)
        {
            stream.Begin(Id, 0, mods);
        }

        if (magnification != 0 || rotationCounterClockwise != 0)
        {
            var factor = 1.0 + magnification;
            if (double.IsFinite(factor) && factor > 0)
            {
                stream.Scale *= (float)factor;
            }

            stream.Rotation -= double.IsFinite(rotationCounterClockwise) ? (float)rotationCounterClockwise : 0f;
            stream.Update(0, 0, mods);
        }
    }

    // deltaX is 1 for a swipe to the left and -1 to the right, deltaY 1 up and -1 down; the event reports where the fingers went, with y down.
    internal void SwipeEvent(nint e) => Swipe(0.0 - Msg.Dbl(e, ObjC.Sel("deltaX")), 0.0 - Msg.Dbl(e, ObjC.Sel("deltaY")), Mods(e)); // 0 minus, so a zero stays +0

    internal void Swipe(double deltaX, double deltaY, KeyModifiers mods) =>
        (_swipeStream ??= new GestureStream(App, GestureKind.Swipe)).Once(Id, (float)deltaX, (float)deltaY, 0, mods);

    internal void SmartMagnifyEvent(nint e) => SmartMagnify(Mods(e));

    internal void SmartMagnify(KeyModifiers mods) => (_smartStream ??= new GestureStream(App, GestureKind.SmartMagnify)).Once(Id, 0, 0, 0, mods);

    private static KeyModifiers Mods(nint e) => CocoaKeys.ModifiersFromFlags(Msg.UL(e, ObjC.Sel("modifierFlags")));
}
