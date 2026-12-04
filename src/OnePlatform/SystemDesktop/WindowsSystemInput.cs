using System.Runtime.InteropServices;
using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>Windows <c>SendInput</c> (Microsoft Learn, "SendInput"): events go to the input stream as if from hardware.</summary>
internal sealed unsafe partial class WindowsSystemInput : ISystemInputBackend
{
    private const uint InputMouse = 0, InputKeyboard = 1;
    private const uint MouseMove = 1, MouseLeftDown = 2, MouseLeftUp = 4, MouseRightDown = 8, MouseRightUp = 0x10, MouseMiddleDown = 0x20, MouseMiddleUp = 0x40,
        MouseXDown = 0x80, MouseXUp = 0x100, MouseWheel = 0x800, MouseHWheel = 0x1000, MouseVirtualDesk = 0x4000, MouseAbsolute = 0x8000;
    private const uint KeyExtended = 1, KeyUp = 2, KeyUnicode = 4, KeyScan = 8;
    private const int WheelDelta = 120;
    private const int SmXVirtualScreen = 76, SmYVirtualScreen = 77, SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;
    private static readonly nint PerMonitorV2 = -4;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [LibraryImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static partial uint SendInput(uint count, Input* inputs, int size);

    [LibraryImport("user32.dll", EntryPoint = "SetThreadDpiAwarenessContext")]
    internal static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static partial int GetSystemMetrics(int index);

    private WindowsSystemInput()
    {
    }

    public SystemInputBackend Kind => SystemInputBackend.Windows;

    public static WindowsSystemInput Open() =>
        OperatingSystem.IsWindows() ? new WindowsSystemInput() : throw new ShellUnavailableException("System-wide input", "SendInput needs Windows");

    /// <summary>Position to the 0..65535 range that spans the whole virtual desktop, aimed at the middle of the pixel.</summary>
    internal static int Normalize(int value, int origin, int extent)
    {
        if (extent <= 0)
        {
            throw new ShellUnavailableException("System-wide input", "Windows reports an empty desktop (no interactive session)");
        }

        var v = (long)(value - origin);
        v = Math.Clamp(v, 0, extent - 1);
        return (int)(((v * 2 + 1) * 65536) / (extent * 2L));
    }

    public void MoveTo(int x, int y)
    {
        // Metrics and the 0..65535 range follow the thread's DPI awareness; per-monitor awareness makes them real pixels.
        var old = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            int vx = GetSystemMetrics(SmXVirtualScreen), vy = GetSystemMetrics(SmYVirtualScreen);
            int vw = GetSystemMetrics(SmCxVirtualScreen), vh = GetSystemMetrics(SmCyVirtualScreen);
            Send(Mouse(Normalize(x, vx, vw), Normalize(y, vy, vh), 0, MouseMove | MouseAbsolute | MouseVirtualDesk));
        }
        finally
        {
            if (old != 0)
            {
                _ = SetThreadDpiAwarenessContext(old);
            }
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "GetCursorPos")]
    private static partial int GetCursorPos(int* point);

    public void MoveBy(int dx, int dy)
    {
        // A relative MOUSEEVENTF_MOVE goes through the user's pointer-speed and acceleration settings, so the distance moved would
        // depend on them. Moving to an absolute position computed from where the pointer is keeps "by dx, dy" exact.
        var old = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            var p = stackalloc int[2];
            if (GetCursorPos(p) == 0)
            {
                throw new ShellUnavailableException("System-wide input", "Windows would not say where the pointer is (no interactive session)");
            }

            MoveTo(checked(p[0] + dx), checked(p[1] + dy));
        }
        finally
        {
            if (old != 0)
            {
                _ = SetThreadDpiAwarenessContext(old);
            }
        }
    }

    public void Button(MouseButton button, bool down)
    {
        uint flags;
        uint data = 0;
        switch (button)
        {
            case MouseButton.Left: flags = down ? MouseLeftDown : MouseLeftUp; break;
            case MouseButton.Right: flags = down ? MouseRightDown : MouseRightUp; break;
            case MouseButton.Middle: flags = down ? MouseMiddleDown : MouseMiddleUp; break;
            case MouseButton.Back: flags = down ? MouseXDown : MouseXUp; data = 1; break; // XBUTTON1
            default: flags = down ? MouseXDown : MouseXUp; data = 2; break; // XBUTTON2
        }

        Send(Mouse(0, 0, data, flags));
    }

    public void Scroll(int dx, int dy)
    {
        // WHEEL_DELTA is one notch; a positive wheel value is away from the user (scrolls up), so down is negative.
        if (dy != 0)
        {
            Send(Mouse(0, 0, unchecked((uint)checked(-dy * WheelDelta)), MouseWheel));
        }

        if (dx != 0)
        {
            Send(Mouse(0, 0, unchecked((uint)checked(dx * WheelDelta)), MouseHWheel));
        }
    }

    public void Key(Key key, bool down)
    {
        if (!KeyCodes.TryWindowsScan(key, out var scan, out var extended))
        {
            throw new ArgumentException($"{key} has no scan code on Windows.", nameof(key));
        }

        // A scan code names the physical key, so the layout the target uses decides the character, as on a real keyboard.
        Send(Keyboard(0, (ushort)scan, KeyScan | (extended ? KeyExtended : 0) | (down ? 0 : KeyUp)));
    }

    public void Text(string text)
    {
        // KEYEVENTF_UNICODE sends each UTF-16 unit as a character packet, so any text works whatever the layout. The packets go one
        // character at a time: a target that handles text through the Text Services Framework (the current Notepad) can fall behind
        // a long burst and lose the rest of it.
        foreach (var unit in text)
        {
            Send(Keyboard(0, unit, KeyUnicode), Keyboard(0, unit, KeyUnicode | KeyUp));
            Thread.Sleep(2);
        }
    }

    private static Input Mouse(int dx, int dy, uint data, uint flags) =>
        new() { Type = InputMouse, U = { Mouse = new MouseInput { Dx = dx, Dy = dy, Data = data, Flags = flags } } };

    private static Input Keyboard(ushort vk, ushort scan, uint flags) =>
        new() { Type = InputKeyboard, U = { Key = new KeybdInput { Vk = vk, Scan = scan, Flags = flags } } };

    private static void Send(params Input[] events)
    {
        fixed (Input* p = events)
        {
            var sent = SendInput((uint)events.Length, p, sizeof(Input));
            if (sent != events.Length)
            {
                var error = Marshal.GetLastPInvokeError();
                // ERROR_ACCESS_DENIED (5) is what a blocked desktop gives: the input desktop is the lock screen, a secure prompt or another session.
                throw new ShellUnavailableException("System-wide input", $"Windows delivered {sent} of {events.Length} events (error {error}); the input desktop may be locked or belong to another session");
            }
        }
    }

    public void Dispose()
    {
    }
}
