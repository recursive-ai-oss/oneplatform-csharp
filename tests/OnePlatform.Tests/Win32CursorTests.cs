using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

/// <summary>
/// <see cref="Window.SetCursor"/> on a real Win32 window: with the pointer over the client area, the cursor the window's thread shows
/// (<c>GetCursor</c>) is the system cursor of the shape; over the resize border it is the border's own. <c>GetCursorInfo</c> answers the
/// same on a desktop with a pointing device, but returns no cursor at all on a machine with none, so it is only printed. These tests only
/// run on Windows.
/// </summary>
[Collection("windows desktop")]
public sealed unsafe partial class Win32CursorTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public uint Size;
        public uint Flags;
        public nint Cursor;
        public int X, Y;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetCursorInfo")]
    private static partial int GetCursorInfo(CursorInfo* info);

    [LibraryImport("user32.dll", EntryPoint = "SetCursorPos")]
    private static partial int SetCursorPos(int x, int y);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static partial nint LoadCursor(nint instance, nint name);

    [LibraryImport("user32.dll", EntryPoint = "GetCursor")]
    private static partial nint GetCursor();

    private static nint Current()
    {
        var info = new CursorInfo { Size = (uint)sizeof(CursorInfo) };
        Assert.NotEqual(0, GetCursorInfo(&info));
        Console.WriteLine($"  GetCursorInfo: flags {info.Flags} cursor 0x{info.Cursor:X}; GetCursor 0x{GetCursor():X}");
        return GetCursor();
    }

    [Fact]
    public void TheShapeShowsOverTheClientAreaAndTheBorderKeepsItsOwnCursor()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "cursor test", Width = 320, Height = 200 });
        Pump.For(app, 200);
        Assert.True(window.CursorShapesSupported);

        // Put the pointer inside the client area, then a pixel moves it so Windows asks the window for its cursor.
        var cx = window.X + 100;
        var cy = window.Y + 100;
        Assert.NotEqual(0, SetCursorPos(cx, cy));
        Pump.For(app, 100);
        Assert.NotEqual(0, SetCursorPos(cx + 1, cy));
        Pump.For(app, 100);

        var failures = new List<string>();
        foreach (var shape in Enum.GetValues<SystemCursor>())
        {
            window.SetCursor(shape);
            Pump.For(app, 30);
            var want = LoadCursor(0, CursorMaps.Win32Resource(shape));
            var got = Current();
            Console.WriteLine($"win32 cursor {shape}: IDC {CursorMaps.Win32Resource(shape)} want 0x{want:X} got 0x{got:X}");
            if (got != want)
            {
                failures.Add($"{shape}: want 0x{want:X} got 0x{got:X}");
            }
        }

        Assert.Empty(failures);

        // Hidden: no cursor handle; shown again: the shape comes back.
        window.SetCursor(SystemCursor.Text);
        window.SetCursorHidden(true);
        Pump.For(app, 30);
        Assert.Equal(0, Current());
        window.SetCursorHidden(false);
        Pump.For(app, 30);
        Assert.Equal(LoadCursor(0, CursorMaps.Win32Resource(SystemCursor.Text)), Current());

        // The left resize border answers with the system's horizontal resize cursor, not the text beam.
        Assert.NotEqual(0, SetCursorPos(window.X - 2, cy));
        Pump.For(app, 100);
        Assert.NotEqual(0, SetCursorPos(window.X - 3, cy));
        Pump.For(app, 100);
        Assert.Equal(LoadCursor(0, 32644 /* IDC_SIZEWE */), Current());
    }
}
