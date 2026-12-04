using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using OnePlatform.Shell;
using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

internal static unsafe partial class SysWin
{
    [LibraryImport("user32.dll")]
    public static partial int MoveWindow(nint hwnd, int x, int y, int width, int height, int repaint);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindWindowEx(nint parent, nint after, string? className, string? title);

    [LibraryImport("user32.dll", EntryPoint = "EnumChildWindows")]
    public static partial int EnumChildWindows(nint parent, delegate* unmanaged<nint, nint, int> callback, nint data);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    public static partial int GetClassName(nint hwnd, char* buffer, int count);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    public static partial nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, char* lParam, uint flags, uint timeout, nuint* result);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    public static partial nint SendMessageTimeoutLength(nint hwnd, uint message, nuint wParam, nint lParam, uint flags, uint timeout, nuint* result);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, uint* processId);

    [LibraryImport("user32.dll")]
    public static partial int GetClientRect(nint hwnd, Win32Test.Rect* rect);

    [LibraryImport("user32.dll")]
    public static partial int ClientToScreen(nint hwnd, int* point);

    public static string ClassOf(nint hwnd)
    {
        var buffer = stackalloc char[128];
        var n = GetClassName(hwnd, buffer, 128);
        return new string(buffer, 0, n);
    }

    /// <summary>The first descendant whose class is a text control (an edit control, a rich edit control, WinForms' wrapper of one).</summary>
    public static nint FindTextControl(nint top)
    {
        nint found = 0;
        var handle = GCHandle.Alloc(new Func<nint, bool>(h =>
        {
            if (ClassOf(h).Contains("edit", StringComparison.OrdinalIgnoreCase))
            {
                found = h;
                return false;
            }

            return true;
        }));
        try
        {
            _ = EnumChildWindows(top, &Visit, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return found;
    }

    [UnmanagedCallersOnly]
    private static int Visit(nint hwnd, nint data) => ((Func<nint, bool>)GCHandle.FromIntPtr(data).Target!)(hwnd) ? 1 : 0;

    public static string TextOf(nint hwnd)
    {
        nuint length;
        _ = SendMessageTimeoutLength(hwnd, 0x000E /* WM_GETTEXTLENGTH */, 0, 0, 2, 2000, &length);
        var buffer = new char[length + 1];
        fixed (char* p = buffer)
        {
            nuint copied;
            _ = SendMessageTimeout(hwnd, 0x000D /* WM_GETTEXT */, (nuint)buffer.Length, p, 2, 2000, &copied);
            return new string(p, 0, (int)copied);
        }
    }
}

/// <summary>
/// System-wide input, display capture and click-through overlays on a real Windows desktop (one with an interactive session): input goes through
/// SendInput into another program's window, the screen is read back with GDI, and a click-through overlay lets a click reach the window below.
/// </summary>
[Collection("windows desktop")]
public sealed unsafe class SystemDesktopWindowsTests : IDisposable
{
    private readonly PlatformApp? _app;

    public SystemDesktopWindowsTests()
    {
        if (OperatingSystem.IsWindows())
        {
            _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        }
    }

    public void Dispose() => _app?.Dispose();

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "needs Windows");
            return _app!;
        }
    }

    private static void Save(ScreenshotImage image, string name)
    {
        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR");
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, name + ".png"), image.ToPng());
        }
    }

    private static (byte B, byte G, byte R) PixelAt(ScreenshotImage image, int x, int y)
    {
        var s = image.Pixels.Span.Slice((y * image.Width + x) * 4, 4);
        return (s[0], s[1], s[2]);
    }

    private static SystemInput OpenInput()
    {
        try
        {
            return SystemInput.Open();
        }
        catch (ShellUnavailableException e)
        {
            Assert.Skip("no interactive desktop: " + e.Message);
            throw;
        }
    }

    // The target takes input at its own pace (a packaged Notepad is slow to drain a burst), so wait for the text to arrive.
    private static string WaitForText(nint edit, string expected)
    {
        var end = Environment.TickCount64 + 8000;
        var text = SysWin.TextOf(edit);
        while (text != expected && Environment.TickCount64 < end)
        {
            Thread.Sleep(100);
            text = SysWin.TextOf(edit);
        }

        return text;
    }

    [Fact]
    public void AClickAndTypedTextLandInAnotherProgramsWindow()
    {
        _ = App;
        // Another program: a PowerShell process showing a window with a text box (a plain Windows edit control). Its window is found by its title,
        // and the process that owns it is stopped by id afterwards.
        const string title = "oneplatform input target";
        Assert.SkipUnless(SysWin.FindWindowEx(0, 0, null, title) == 0, "a target window is already open on this desktop");
        var script = "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; $f.Text = '" + title
            + "'; $f.StartPosition = 'Manual'; $f.Location = New-Object System.Drawing.Point(200,150); $f.Size = New-Object System.Drawing.Size(700,450); "
            + "$t = New-Object System.Windows.Forms.TextBox; $t.Multiline = $true; $t.Dock = 'Fill'; $t.Font = New-Object System.Drawing.Font('Segoe UI', 16); $f.Controls.Add($t); "
            + "$f.Add_Shown({ $f.Activate() }); [void]$f.ShowDialog()";
        using var started = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -STA -WindowStyle Hidden -Command \"" + script + "\"") { UseShellExecute = false, CreateNoWindow = true })!;
        uint pid = 0;
        try
        {
            nint hwnd = 0;
            var end = Environment.TickCount64 + 30000;
            while (hwnd == 0 && Environment.TickCount64 < end)
            {
                Thread.Sleep(250);
                hwnd = SysWin.FindWindowEx(0, 0, null, title);
            }

            Assert.SkipUnless(hwnd != 0, "the target window never appeared");
            uint owner;
            _ = SysWin.GetWindowThreadProcessId(hwnd, &owner);
            pid = owner;
            Thread.Sleep(500);
            var edit = SysWin.FindTextControl(hwnd);
            Assert.NotEqual(0, edit);

            using var input = OpenInput();
            Win32Test.Rect r;
            _ = Win32Test.GetWindowRect(hwnd, &r);
            // The middle of the window: the click gives it the keyboard focus, as a person's click would.
            input.ClickAt((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            Thread.Sleep(300);
            Assert.Equal(hwnd, Win32Test.GetForegroundWindow());
            Assert.Equal("", SysWin.TextOf(edit));
            input.TypeText("Hello é€ 日本");
            input.KeyPress(Key.A);
            input.KeyPress(Key.B);
            var text = WaitForText(edit, "Hello é€ 日本ab");
            if (text != "Hello é€ 日本ab")
            {
                Save(ScreenCapture.CaptureDisplay(0), "windows-target-failed");
            }

            Assert.Equal("Hello é€ 日本ab", text);
            Save(ScreenCapture.CaptureDisplay(0), "windows-target-typed");

            // Editing keys and a held modifier, as a person presses them: Backspace twice removes "ab", Shift+C types a capital.
            input.KeyPress(Key.Backspace);
            input.KeyPress(Key.Backspace);
            input.Key(Key.LeftShift, true);
            input.KeyPress(Key.C);
            input.Key(Key.LeftShift, false);
            Assert.Equal("Hello é€ 日本C", WaitForText(edit, "Hello é€ 日本C"));
        }
        finally
        {
            if (pid != 0)
            {
                try
                {
                    Process.GetProcessById((int)pid).Kill();
                }
                catch (ArgumentException)
                {
                }
            }

            try
            {
                if (!started.HasExited)
                {
                    started.Kill();
                }
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    [Fact]
    public void AMovedPointerIsWhereWindowsReportsIt()
    {
        _ = App;
        using var input = OpenInput();
        var displays = ScreenCapture.GetDisplays();
        var d = displays[0];
        input.MoveTo(d.Bounds.X + 123, d.Bounds.Y + 234);
        Assert.Equal((d.Bounds.X + 123, d.Bounds.Y + 234), Win32Test.CursorPosition());
        input.MoveBy(10, -4);
        Assert.Equal((d.Bounds.X + 133, d.Bounds.Y + 230), Win32Test.CursorPosition());
    }

    [Fact]
    public void ADisplayCaptureShowsTheColoursOfAWindowOnIt()
    {
        var app = App;
        var w = app.CreateWindow(new WindowOptions { Title = "capture target", Width = 400, Height = 300, Placement = new WindowPlacement(120, 90, 400, 300), SoftwareSurface = true });
        w.FillSolid(0xFF336699);
        w.Activate();
        Pump.For(app, 600);
        w.FillSolid(0xFF336699);
        Pump.For(app, 300);

        var displays = ScreenCapture.GetDisplays();
        var primary = Assert.Single(displays, d => d.IsPrimary);
        Assert.Equal(0, primary.Id);
        var shot = ScreenCapture.CaptureDisplay(primary.Id);
        Assert.Equal((primary.Bounds.Width, primary.Bounds.Height), (shot.Width, shot.Height));
        Save(shot, "windows-display-capture");
        var (b, g, r) = PixelAt(shot, w.X - primary.Bounds.X + w.Width / 2, w.Y - primary.Bounds.Y + w.Height / 2);
        Assert.Equal((0x99, 0x66, 0x33), (b, g, r));
        Assert.Equal(255, shot.Pixels.Span[3]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ScreenCapture.CaptureDisplay(displays.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickThroughOverlayPassesAClickToTheWindowBelow(bool clickThrough)
    {
        var app = App;
        var below = app.CreateWindow(new WindowOptions { Title = "below", Width = 500, Height = 400, Placement = new WindowPlacement(100, 100, 500, 400), SoftwareSurface = true });
        below.FillSolid(0xFF2D5BA8);
        below.Activate();
        Pump.For(app, 400);
        var overlay = app.CreateWindow(new WindowOptions
        {
            Title = "overlay",
            Width = 300,
            Height = 200,
            SoftwareSurface = true,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top | OverlayAnchors.Left, MarginLeft = 200, MarginTop = 200, Keyboard = OverlayKeyboard.None, ClickThrough = clickThrough },
        });
        overlay.FillSolid(0xFFC2410C);
        Pump.For(app, 400);
        overlay.FillSolid(0xFFC2410C);
        Assert.Equal(clickThrough, overlay.ClickThrough);
        var exStyle = (uint)Win32Test.GetWindowLongPtr(overlay.NativeHandle.Window, Win32Test.GwlExStyle);
        Assert.Equal(clickThrough, (exStyle & 0x20) != 0); // WS_EX_TRANSPARENT
        Assert.Equal(clickThrough, (exStyle & 0x80000) != 0); // WS_EX_LAYERED

        using var input = OpenInput();
        var shot = ScreenCapture.CaptureDisplay(0);
        Save(shot, clickThrough ? "windows-overlay-click-through" : "windows-overlay-solid");
        // The overlay still draws: its colour is on screen where it sits.
        Assert.Equal((0x0C, 0x41, 0xC2), PixelAt(shot, 350, 300));

        Pump.For(app, 100);
        while (app.TryGetEvent(out _))
        {
        }

        input.ClickAt(350, 300);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonDown), 3000);
        var down = Assert.Single(events, e => e.Kind == PlatformEventKind.PointerButtonDown);
        Assert.Equal(clickThrough ? below.Id : overlay.Id, down.WindowId);
        Assert.Equal(clickThrough, !events.Any(e => e.WindowId == overlay.Id && e.Kind == PlatformEventKind.PointerButtonDown));
    }
}
