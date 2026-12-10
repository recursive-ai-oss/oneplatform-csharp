namespace OnePlatform;

/// <summary>
/// Makes input events without hardware: for tests and tools that drive a running app. Events enter the same queue and
/// state as real ones, so app code cannot tell them apart.
/// </summary>
public sealed class InputInjector
{
    private readonly PlatformApp _app;
    private int _nextGamepadId = 1;

    internal InputInjector(PlatformApp app) => _app = app;

    /// <summary>Presses or releases a physical key. Modifiers come from the modifier keys currently held.</summary>
    public void Key(int windowId, Key key, bool down)
    {
        var repeat = down && _app.Input.IsKeyDown(key);
        var mods = _app.Input.Modifiers;
        _app.Post(new PlatformEvent
        {
            Kind = down ? PlatformEventKind.KeyDown : PlatformEventKind.KeyUp,
            WindowId = windowId,
            Key = key,
            Modifiers = mods,
            IsRepeat = repeat,
        });
    }

    /// <summary>Presses and releases a key.</summary>
    public void KeyPress(int windowId, Key key)
    {
        Key(windowId, key, true);
        Key(windowId, key, false);
    }

    /// <summary>Types text, as if produced by the keyboard layout. <paramref name="text"/> must not be empty.</summary>
    public void Text(int windowId, string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = windowId, Text = text, Modifiers = _app.Input.Modifiers });
    }

    /// <summary>Reports an input method's pre-edit string, as a real IME would while the user composes. An empty string ends the composition.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="preedit">The whole pre-edit text.</param>
    /// <param name="cursorStart">UTF-16 index where the highlighted part starts, or -1 for no cursor. Defaults to the end of the text.</param>
    /// <param name="cursorEnd">UTF-16 index where it ends. Defaults to <paramref name="cursorStart"/>.</param>
    public void Composition(int windowId, string preedit, int? cursorStart = null, int? cursorEnd = null)
    {
        ArgumentNullException.ThrowIfNull(preedit);
        var start = cursorStart ?? preedit.Length;
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TextComposition, WindowId = windowId, Text = preedit, CursorStart = start, CursorEnd = cursorEnd ?? start });
    }

    /// <summary>Moves the pointer to a position in window pixels.</summary>
    public void PointerMove(int windowId, float x, float y) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = windowId, X = x, Y = y, Modifiers = _app.Input.Modifiers });

    /// <summary>Presses or releases a pointer button at the current pointer position.</summary>
    public void PointerButton(int windowId, MouseButton button, bool down) =>
        _app.Post(new PlatformEvent
        {
            Kind = down ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp,
            WindowId = windowId,
            Button = button,
            X = _app.Input.PointerX,
            Y = _app.Input.PointerY,
            Modifiers = _app.Input.Modifiers,
        });

    /// <summary>Turns the wheel at the current pointer position (the last injected or real move); amounts are in notches.</summary>
    public void Wheel(int windowId, float deltaX, float deltaY) =>
        _app.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.PointerWheel,
            WindowId = windowId,
            DeltaX = deltaX,
            DeltaY = deltaY,
            X = _app.Input.PointerX,
            Y = _app.Input.PointerY,
            Modifiers = _app.Input.Modifiers,
        });

    /// <summary>Reports raw pointer motion in pixels, as sent while the cursor is locked.</summary>
    public void RelativeMotion(int windowId, float deltaX, float deltaY) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.PointerRelativeMotion, WindowId = windowId, DeltaX = deltaX, DeltaY = deltaY });

    /// <summary>
    /// Reports one step of a touchpad gesture, as the window system would, at the current pointer position. The injector keeps nothing between
    /// calls: pass the totals you want the event to carry.
    /// </summary>
    /// <param name="windowId">The window.</param>
    /// <param name="gesture">Which gesture.</param>
    /// <param name="phase">Where it is.</param>
    /// <param name="fingers">How many fingers.</param>
    /// <param name="scale">For a pinch, the scale since its begin (1 at the start).</param>
    /// <param name="rotation">For a pinch, degrees clockwise since its begin.</param>
    /// <param name="deltaX">Movement since the previous event in pixels.</param>
    /// <param name="deltaY">Movement since the previous event in pixels.</param>
    public void Gesture(int windowId, GestureKind gesture, GesturePhase phase, int fingers = 2, float scale = 1f, float rotation = 0f, float deltaX = 0f, float deltaY = 0f) =>
        _app.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.TouchpadGesture,
            WindowId = windowId,
            Gesture = gesture,
            GesturePhase = phase,
            Fingers = fingers,
            GestureScale = scale,
            GestureRotation = rotation,
            DeltaX = deltaX,
            DeltaY = deltaY,
            X = _app.Input.PointerX,
            Y = _app.Input.PointerY,
            Modifiers = _app.Input.Modifiers,
        });

    /// <summary>Reports a value the system wrote into an autofill field, as an Android autofill service would.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="fieldId">The <see cref="AutofillField.Id"/>.</param>
    /// <param name="text">The value.</param>
    public void Autofill(int windowId, int fieldId, string text) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.AutofillFill, WindowId = windowId, FieldId = fieldId, Text = text });

    /// <summary>Puts a finger down at a position in window pixels.</summary>
    public void TouchDown(int windowId, int touchId, float x, float y) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TouchDown, WindowId = windowId, TouchId = touchId, X = x, Y = y, Pressure = 1f });

    /// <summary>Moves a finger that is down.</summary>
    public void TouchMove(int windowId, int touchId, float x, float y) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TouchMove, WindowId = windowId, TouchId = touchId, X = x, Y = y, Pressure = 1f });

    /// <summary>Lifts a finger.</summary>
    public void TouchUp(int windowId, int touchId, float x, float y) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TouchUp, WindowId = windowId, TouchId = touchId, X = x, Y = y });

    /// <summary>Takes a finger away without a lift, as the system does when it claims a gesture.</summary>
    public void TouchCancel(int windowId, int touchId) =>
        _app.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.TouchCancel,
            WindowId = windowId,
            TouchId = touchId,
            X = _app.Input.TryGetTouch(touchId, out var x, out var y) ? x : 0,
            Y = y,
        });

    /// <summary>Touches and lifts one finger at a position.</summary>
    public void Tap(int windowId, float x, float y, int touchId = 0)
    {
        TouchDown(windowId, touchId, x, y);
        TouchUp(windowId, touchId, x, y);
    }

    /// <summary>Puts a finger, pen or other pointer down at a position, with a pressure.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="touchId">The finger's id until it lifts.</param>
    /// <param name="x">Window pixels.</param>
    /// <param name="y">Window pixels.</param>
    /// <param name="pressure">0 to 1.</param>
    /// <param name="pointerType">What made the touch.</param>
    public void TouchDown(int windowId, int touchId, float x, float y, float pressure, PointerKind pointerType) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TouchDown, WindowId = windowId, TouchId = touchId, X = x, Y = y, Pressure = pressure, PointerType = pointerType });

    /// <summary>Moves a finger that is down, with a pressure.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="touchId">The finger.</param>
    /// <param name="x">Window pixels.</param>
    /// <param name="y">Window pixels.</param>
    /// <param name="pressure">0 to 1.</param>
    /// <param name="pointerType">What made the touch.</param>
    public void TouchMove(int windowId, int touchId, float x, float y, float pressure, PointerKind pointerType) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.TouchMove, WindowId = windowId, TouchId = touchId, X = x, Y = y, Pressure = pressure, PointerType = pointerType });

    /// <summary>One finger down, moved in equal steps and lifted: a swipe or a drag.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="fromX">Start, window pixels.</param>
    /// <param name="fromY">Start, window pixels.</param>
    /// <param name="toX">End, window pixels.</param>
    /// <param name="toY">End, window pixels.</param>
    /// <param name="steps">How many moves between the down and the up; at least 1.</param>
    /// <param name="touchId">The finger.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="steps"/> is below 1.</exception>
    public void Swipe(int windowId, float fromX, float fromY, float toX, float toY, int steps = 8, int touchId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(steps, 1);
        TouchDown(windowId, touchId, fromX, fromY);
        for (var i = 1; i <= steps; i++)
        {
            var t = (float)i / steps;
            TouchMove(windowId, touchId, fromX + ((toX - fromX) * t), fromY + ((toY - fromY) * t));
        }

        TouchUp(windowId, touchId, toX, toY);
    }

    /// <summary>Two fingers on a horizontal line through a centre, moved apart or together in equal steps and lifted: a pinch.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="centerX">Window pixels.</param>
    /// <param name="centerY">Window pixels.</param>
    /// <param name="startDistance">Distance between the fingers at the start, in pixels.</param>
    /// <param name="endDistance">Distance at the end, in pixels.</param>
    /// <param name="steps">How many moves; at least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="steps"/> is below 1.</exception>
    public void Pinch(int windowId, float centerX, float centerY, float startDistance, float endDistance, int steps = 8)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(steps, 1);
        TouchDown(windowId, 0, centerX - (startDistance / 2), centerY);
        TouchDown(windowId, 1, centerX + (startDistance / 2), centerY);
        for (var i = 1; i <= steps; i++)
        {
            var d = startDistance + ((endDistance - startDistance) * i / steps);
            TouchMove(windowId, 0, centerX - (d / 2), centerY);
            TouchMove(windowId, 1, centerX + (d / 2), centerY);
        }

        TouchUp(windowId, 0, centerX - (endDistance / 2), centerY);
        TouchUp(windowId, 1, centerX + (endDistance / 2), centerY);
    }

    /// <summary>Reports that the soft keyboard now covers the window up to a height, as the system does when it shows, moves or hides it.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="height">Pixels from the bottom edge; 0 for hidden.</param>
    /// <exception cref="ArgumentException">The window does not exist.</exception>
    public void KeyboardChanged(int windowId, int height) => WindowFor(windowId).InjectKeyboard(height);

    /// <summary>Reports that the device is held another way (the size change is reported separately, with <see cref="PlatformApp.CreateWindow"/>'s window as the app sees it).</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="orientation">The new orientation.</param>
    /// <exception cref="ArgumentException">The window does not exist.</exception>
    public void OrientationChanged(int windowId, ScreenOrientation orientation) => WindowFor(windowId).InjectOrientation(orientation);

    /// <summary>Reports a new safe area, as the system does for a cut-out, a bar or the gesture area.</summary>
    /// <param name="windowId">The window.</param>
    /// <param name="insets">Pixels from each edge.</param>
    /// <exception cref="ArgumentException">The window does not exist.</exception>
    public void SafeAreaChanged(int windowId, EdgeInsets insets) => WindowFor(windowId).InjectSafeArea(insets);

    private Window WindowFor(int windowId) =>
        _app.FindWindow(windowId) ?? throw new ArgumentException("There is no window with this id.", nameof(windowId));

    /// <summary>Reports that the app moved to the foreground or background, or that memory is short.</summary>
    public void Lifecycle(AppLifecycleState state) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = state });

    /// <summary>Reports that the OS asked a window to close.</summary>
    public void CloseRequest(int windowId) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = windowId });

    /// <summary>Reports the system's back button or gesture, as Android sends it.</summary>
    public void Back(int windowId) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.BackRequested, WindowId = windowId });

    /// <summary>Connects a virtual gamepad that already speaks the standard layout, and returns its id.</summary>
    public int GamepadConnect(string name = "Virtual Gamepad")
    {
        var id = _nextGamepadId++;
        _app.Gamepads.RegisterSynthetic(id, name);
        return id;
    }

    /// <summary>Removes a virtual gamepad.</summary>
    public void GamepadDisconnect(int gamepadId) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.GamepadDisconnected, GamepadId = gamepadId });

    /// <summary>Presses or releases a button on a gamepad.</summary>
    public void GamepadButton(int gamepadId, GamepadButton button, bool down) =>
        _app.Post(new PlatformEvent
        {
            Kind = down ? PlatformEventKind.GamepadButtonDown : PlatformEventKind.GamepadButtonUp,
            GamepadId = gamepadId,
            GamepadButton = button,
        });

    /// <summary>Moves a gamepad axis. Values are used as given, with no dead zone.</summary>
    public void GamepadAxis(int gamepadId, GamepadAxis axis, float value) =>
        _app.Post(new PlatformEvent { Kind = PlatformEventKind.GamepadAxisMoved, GamepadId = gamepadId, GamepadAxis = axis, Value = value });
}
