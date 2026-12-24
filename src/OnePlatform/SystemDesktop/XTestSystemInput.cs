using System.Linq;
using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>X11 XTEST (the X Test extension protocol): the server treats the events as coming from its own input devices, so they reach whichever window the server would give a real device's events to.</summary>
internal sealed unsafe class XTestSystemInput : ISystemInputBackend
{
    private const nuint KeysymShiftL = 0xFFE1, KeysymReturn = 0xFF0D, KeysymTab = 0xFF09;
    private readonly nint _display;
    private readonly int _minKeycode, _maxKeycode;

    private XTestSystemInput(nint display, int min, int max)
    {
        _display = display;
        _minKeycode = min;
        _maxKeycode = max;
    }

    public SystemInputBackend Kind => SystemInputBackend.XTest;

    /// <summary>Connects to the X server and checks XTEST.</summary>
    /// <exception cref="ShellUnavailableException">No libX11 or libXtst, no reachable X server, or the server lacks the extension.</exception>
    public static XTestSystemInput Open(string? displayName)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new ShellUnavailableException("System-wide input", "XTEST needs an X11 system");
        }

        try
        {
            using var connections = Xlib.Connections.EnterScope();
            var display = XSystemNative.Open(displayName);
            if (display == 0)
            {
                throw new ShellUnavailableException("System-wide input", $"the X display '{displayName ?? Environment.GetEnvironmentVariable("DISPLAY") ?? "(DISPLAY is not set)"}' cannot be opened");
            }

            XSystemNative.IgnoreErrors();
            int ev, err, major, minor;
            if (XSystemNative.XTestQueryExtension(display, &ev, &err, &major, &minor) == 0)
            {
                Xlib.CloseDisplay(display);
                throw new ShellUnavailableException("System-wide input", "the X server has no XTEST extension");
            }

            int min, max;
            _ = XSystemNative.DisplayKeycodes(display, &min, &max);
            return new XTestSystemInput(display, min, max);
        }
        catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
        {
            throw new ShellUnavailableException("System-wide input", "libX11 and libXtst are needed for XTEST (" + e.Message + ")");
        }
    }

    private void Flush() => Xlib.Flush(_display);

    public void MoveTo(int x, int y)
    {
        _ = XSystemNative.XTestFakeMotionEvent(_display, -1, x, y, 0);
        Flush();
    }

    public void MoveBy(int dx, int dy)
    {
        _ = XSystemNative.XTestFakeRelativeMotionEvent(_display, dx, dy, 0);
        Flush();
    }

    private static uint ButtonNumber(MouseButton b) => b switch
    {
        MouseButton.Left => 1,
        MouseButton.Middle => 2,
        MouseButton.Right => 3,
        MouseButton.Back => 8,
        _ => 9,
    };

    public void Button(MouseButton button, bool down)
    {
        _ = XSystemNative.XTestFakeButtonEvent(_display, ButtonNumber(button), down ? 1 : 0, 0);
        Flush();
    }

    public void Scroll(int dx, int dy)
    {
        // X has no wheel axis: a notch is a click of button 4 (up), 5 (down), 6 (left) or 7 (right).
        Notches(dy, 5, 4);
        Notches(dx, 7, 6);
        Flush();
    }

    private void Notches(int count, uint positive, uint negative)
    {
        var n = Math.Abs((long)count);
        var button = count > 0 ? positive : negative;
        for (long i = 0; i < n; i++)
        {
            _ = XSystemNative.XTestFakeButtonEvent(_display, button, 1, 0);
            _ = XSystemNative.XTestFakeButtonEvent(_display, button, 0, 0);
        }
    }

    public void Key(Key key, bool down)
    {
        // X keycodes are evdev codes plus 8 on every server that uses the evdev or libinput key maps.
        var evdev = KeyCodes.Evdev(key);
        var keycode = evdev + 8;
        if (evdev < 0 || keycode < _minKeycode || keycode > _maxKeycode)
        {
            throw new ArgumentException($"{key} has no key code on this X server.", nameof(key));
        }

        _ = XSystemNative.XTestFakeKeyEvent(_display, (uint)keycode, down ? 1 : 0, 0);
        Flush();
    }

    public void Text(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            var keysym = cp switch
            {
                '\n' or '\r' => KeysymReturn,
                '\t' => KeysymTab,
                < 0x20 or 0x7F => throw new ArgumentException("Control characters are typed with Key, not TypeText.", nameof(text)),
                < 0x100 => (nuint)cp, // Latin-1 characters have the keysym of their code point (X11 protocol, keysym encoding)
                _ => 0x01000000u + (nuint)cp, // Unicode keysyms
            };
            TypeKeysym(keysym);
        }
    }

    private void TypeKeysym(nuint keysym)
    {
        var temporary = 0;
        var keycode = (int)XSystemNative.KeysymToKeycode(_display, keysym);
        if (keycode == 0)
        {
            // No key makes it: bind it to an unused key code for the length of the keystroke, as the protocol allows.
            temporary = keycode = FindSpareKeycode();
            var one = keysym;
            _ = XSystemNative.ChangeKeyboardMapping(_display, keycode, 1, &one, 1);
            Xlib.Sync(_display, 0);
            Thread.Sleep(20); // the server announces the new mapping to clients; give the target a moment to read it
        }

        var shift = XSystemNative.KeycodeToKeysym(_display, (byte)keycode, 0) != keysym && XSystemNative.KeycodeToKeysym(_display, (byte)keycode, 1) == keysym;
        var shiftCode = shift ? XSystemNative.KeysymToKeycode(_display, KeysymShiftL) : (byte)0;
        if (shiftCode != 0)
        {
            _ = XSystemNative.XTestFakeKeyEvent(_display, shiftCode, 1, 0);
        }

        _ = XSystemNative.XTestFakeKeyEvent(_display, (uint)keycode, 1, 0);
        _ = XSystemNative.XTestFakeKeyEvent(_display, (uint)keycode, 0, 0);
        if (shiftCode != 0)
        {
            _ = XSystemNative.XTestFakeKeyEvent(_display, shiftCode, 0, 0);
        }

        Flush();
        if (temporary != 0)
        {
            Xlib.Sync(_display, 0);
            Thread.Sleep(20);
            nuint none = 0;
            _ = XSystemNative.ChangeKeyboardMapping(_display, temporary, 1, &none, 1);
            Xlib.Sync(_display, 0);
        }
    }

    private int FindSpareKeycode()
    {
        int per;
        var count = _maxKeycode - _minKeycode + 1;
        var map = XSystemNative.GetKeyboardMapping(_display, (byte)_minKeycode, count, &per);
        if (map is null)
        {
            throw new ShellUnavailableException("System-wide input", "the X server did not return its keyboard map");
        }

        try
        {
            for (var code = _maxKeycode; code >= _minKeycode; code--)
            {
                var empty = true;
                for (var i = 0; i < per; i++)
                {
                    if (map[(code - _minKeycode) * per + i] != 0)
                    {
                        empty = false;
                        break;
                    }
                }

                if (empty)
                {
                    return code;
                }
            }
        }
        finally
        {
            Xlib.Free(map);
        }

        throw new ShellUnavailableException("System-wide input", "the X keyboard map has no free key code to type this character with");
    }

    public void Dispose() => Xlib.CloseDisplay(_display);
}
