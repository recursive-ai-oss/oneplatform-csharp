using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>macOS Quartz event services (Apple developer documentation, "CGEvent"): events posted at the HID event tap reach the frontmost app and the window under the pointer.</summary>
internal sealed unsafe class QuartzSystemInput : ISystemInputBackend
{
    private const uint HidEventTap = 0;
    private const uint LeftDown = 1, LeftUp = 2, RightDown = 3, RightUp = 4, Moved = 5, LeftDragged = 6, RightDragged = 7, OtherDown = 25, OtherUp = 26, OtherDragged = 27;
    private const uint FieldClickState = 1; // kCGMouseEventClickState
    private const ulong FlagShift = 0x20000, FlagControl = 0x40000, FlagAlt = 0x80000, FlagCommand = 0x100000, FlagCaps = 0x10000;
    private Cocoa.CGPoint _position;
    private bool _positioned;
    private readonly bool[] _down = new bool[5];
    private ulong _flags;

    private QuartzSystemInput()
    {
    }

    public SystemInputBackend Kind => SystemInputBackend.Quartz;

    /// <summary>Opens the input, checking the Accessibility permission without showing the system's prompt.</summary>
    /// <exception cref="ShellUnavailableException">Not macOS.</exception>
    /// <exception cref="OsPermissionException">The program is not trusted for Accessibility.</exception>
    public static QuartzSystemInput Open()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new ShellUnavailableException("System-wide input", "Quartz events need macOS");
        }

        if (!MacNative.AXIsProcessTrusted())
        {
            throw new OsPermissionException("System-wide input", "Accessibility",
                "open System Settings, Privacy & Security, Accessibility and switch this program on, then start it again");
        }

        return new QuartzSystemInput();
    }

    private Cocoa.CGPoint Position()
    {
        if (!_positioned)
        {
            var probe = MacNative.CGEventCreate(0);
            if (probe != 0)
            {
                _position = MacNative.CGEventGetLocation(probe);
                MacNative.CFRelease(probe);
            }

            _positioned = true;
        }

        return _position;
    }

    private static void Post(nint ev, ulong flags)
    {
        if (ev == 0)
        {
            throw new ShellUnavailableException("System-wide input", "macOS refused to create the event");
        }

        MacNative.CGEventSetFlags(ev, flags);
        MacNative.CGEventPost(HidEventTap, ev);
        MacNative.CFRelease(ev);
    }

    public void MoveTo(int x, int y)
    {
        _position = new Cocoa.CGPoint { X = x, Y = y };
        _positioned = true;
        var (type, button) = _down[(int)MouseButton.Left] ? (LeftDragged, 0u) : _down[(int)MouseButton.Right] ? (RightDragged, 1u) : _down[(int)MouseButton.Middle] ? (OtherDragged, 2u) : (Moved, 0u);
        Post(MacNative.CGEventCreateMouseEvent(0, type, _position, button), _flags);
    }

    public void MoveBy(int dx, int dy)
    {
        var p = Position();
        MoveTo((int)Math.Round(p.X) + dx, (int)Math.Round(p.Y) + dy);
    }

    public void Button(MouseButton button, bool down)
    {
        var p = Position();
        var (downType, upType, number) = button switch
        {
            MouseButton.Left => (LeftDown, LeftUp, 0u),
            MouseButton.Right => (RightDown, RightUp, 1u),
            MouseButton.Middle => (OtherDown, OtherUp, 2u),
            MouseButton.Back => (OtherDown, OtherUp, 3u),
            _ => (OtherDown, OtherUp, 4u),
        };
        var ev = MacNative.CGEventCreateMouseEvent(0, down ? downType : upType, p, number);
        if (ev != 0)
        {
            MacNative.CGEventSetIntegerValueField(ev, FieldClickState, 1);
        }

        _down[(int)button] = down;
        Post(ev, _flags);
    }

    public void Scroll(int dx, int dy)
    {
        // Line units; a positive wheel value scrolls up, so down is negative.
        Post(MacNative.CGEventCreateScrollWheelEvent2(0, 1, 2, checked(-dy), dx, 0), _flags);
    }

    public void Key(Key key, bool down)
    {
        var code = KeyCodes.Mac(key);
        if (code < 0)
        {
            throw new ArgumentException($"{key} has no virtual key code on macOS.", nameof(key));
        }

        var flag = key switch
        {
            OnePlatform.Key.LeftShift or OnePlatform.Key.RightShift => FlagShift,
            OnePlatform.Key.LeftControl or OnePlatform.Key.RightControl => FlagControl,
            OnePlatform.Key.LeftAlt or OnePlatform.Key.RightAlt => FlagAlt,
            OnePlatform.Key.LeftMeta or OnePlatform.Key.RightMeta => FlagCommand,
            OnePlatform.Key.CapsLock => FlagCaps,
            _ => 0UL,
        };
        // The system does not add modifier state to events posted this way, so the flags held so far are set on each event.
        if (flag != 0)
        {
            _flags = down ? _flags | flag : _flags & ~flag;
        }

        Post(MacNative.CGEventCreateKeyboardEvent(0, (ushort)code, down), _flags);
    }

    public void Text(string text)
    {
        // One key-down/up pair per chunk of up to 20 UTF-16 units (the documented limit of CGEventKeyboardSetUnicodeString), virtual key 0.
        for (var i = 0; i < text.Length;)
        {
            var n = Math.Min(20, text.Length - i);
            if (n < text.Length - i && char.IsHighSurrogate(text[i + n - 1]))
            {
                n--;
            }

            fixed (char* p = text)
            {
                foreach (var down in new[] { true, false })
                {
                    var ev = MacNative.CGEventCreateKeyboardEvent(0, 0, down);
                    if (ev != 0)
                    {
                        MacNative.CGEventKeyboardSetUnicodeString(ev, (nuint)n, p + i);
                    }

                    Post(ev, _flags & ~(FlagControl | FlagCommand));
                }
            }

            i += n;
        }
    }

    public void Dispose()
    {
        // A button still held would stay pressed in the system, so release them.
        for (var b = 0; b < _down.Length; b++)
        {
            if (_down[b])
            {
                try
                {
                    Button((MouseButton)b, false);
                }
                catch (ShellUnavailableException)
                {
                }
            }
        }
    }
}
