using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

/// <summary>
/// A real Win32 window on the machine's desktop. Messages are sent to the window the way the system sends them (SendMessage runs the window
/// procedure), so the whole path from the window procedure through the translator to the event queue is exercised. These tests only run on Windows.
/// </summary>
[Collection("windows desktop")]
public sealed partial class Win32LiveTests : IDisposable
{
    private const uint WmKeyDown = 0x100, WmKeyUp = 0x101, WmChar = 0x102, WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202, WmMouseWheel = 0x20A;

    private readonly PlatformApp? _app;
    private readonly Window? _window;

    public Win32LiveTests()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        _window = _app.CreateWindow(new WindowOptions { Title = "win32 test", Width = 320, Height = 200 });
        Pump.For(_app, 100);
    }

    public void Dispose() => _app?.Dispose();

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    private static partial nint SendMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [Fact]
    public void ATouchpadPinchIsCtrlPlusWheelAndTheWindowSaysItHasNoGestures()
    {
        Assert.SkipUnless(_app is not null && _window is not null, "needs Windows");
        Assert.Equal(GestureSupport.None, _window!.TouchpadGestures);

        // What a precision touchpad's pinch sends: WM_MOUSEWHEEL with MK_CONTROL (0x0008) in the low word of wParam and a small delta.
        SendMessage(_window.NativeHandle.Window, WmMouseWheel, (nuint)((30u << 16) | 0x0008u), Xy(40, 40));
        var events = Pump.Until(_app!, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerWheel));
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerWheel && (e.Modifiers & KeyModifiers.Control) != 0 && e.DeltaY is > 0f and < 1f);
        Assert.DoesNotContain(events, e => e.Kind == PlatformEventKind.TouchpadGesture);
    }

    [Fact]
    public void PowerMessagesBecomePowerEventsAndAHoldIsTaken()
    {
        Assert.SkipUnless(_app is not null && _window is not null, "needs Windows");
        var power = _app!.Power;
        Assert.True(power.Capabilities.HasFlag(PowerCapabilities.SuspendResume | PowerCapabilities.ScreenLock | PowerCapabilities.PreventSleep));
        var hwnd = _window!.NativeHandle.Window;
        // WM_POWERBROADCAST with PBT_APMSUSPEND and PBT_APMRESUMEAUTOMATIC, and WM_WTSSESSION_CHANGE with WTS_SESSION_LOCK and WTS_SESSION_UNLOCK,
        // sent to the window as the system sends them.
        SendMessage(hwnd, 0x0218, 0x4, 0);
        SendMessage(hwnd, 0x0218, 0x12, 0);
        SendMessage(hwnd, 0x02B1, 0x7, 1);
        SendMessage(hwnd, 0x02B1, 0x8, 1);
        var events = Pump.Until(_app, ev => ev.Count(e => e.Kind == PlatformEventKind.Power) >= 4);
        Assert.Equal(
            [PowerEventKind.Suspending, PowerEventKind.Resumed, PowerEventKind.ScreenLocked, PowerEventKind.ScreenUnlocked],
            events.Where(e => e.Kind == PlatformEventKind.Power).Select(e => e.PowerKind));

        Assert.NotNull(power.IdleTime);
        Assert.NotEqual(PowerSource.Unknown, power.Status.Source);
        using (power.PreventSleep(PowerInhibit.Sleep | PowerInhibit.Idle, "test hold"))
        {
        }

        // A machine nobody is using reports idleness once the threshold passes.
        power.SetIdleThreshold(TimeSpan.FromSeconds(1));
        Assert.SkipWhen(power.IdleTime < TimeSpan.FromSeconds(3), "someone is using the machine");
        Assert.Contains(Pump.Until(_app, ev => ev.Any(e => e is { Kind: PlatformEventKind.Power, PowerKind: PowerEventKind.UserIdle }), 5000), e => e.PowerKind == PowerEventKind.UserIdle);
        power.SetIdleThreshold(null);
    }

    [LibraryImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint hwnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "MonitorFromWindow")]
    private static partial nint MonitorFromWindowNative(nint hwnd, uint flags);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfoNative
    {
        public uint Size;
        public int MLeft, MTop, MRight, MBottom, WLeft, WTop, WRight, WBottom;
        public uint Flags;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static partial int GetMonitorInfoNative(nint monitor, ref MonitorInfoNative info);

    [Fact]
    public void AMaximizedFramelessWindowFitsTheWorkAreaAndLeavesTheTaskbar()
    {
        var app = App;
        var w = app.CreateWindow(new WindowOptions { Title = "frameless", Width = 400, Height = 300, Decorations = DecorationPreference.None });
        w.FillSolid(0xFF2288CC);
        Pump.For(app, 200);
        w.Maximize();
        // A person (or a screenshot) can look at the result while the window is held up.
        Pump.For(app, int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_HOLD_MS"), out var hold) ? hold : 400);
        var info = new MonitorInfoNative { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfoNative>() };
        Assert.NotEqual(0, GetMonitorInfoNative(MonitorFromWindowNative(w.NativeHandle.Window, 2), ref info));
        var workW = info.WRight - info.WLeft;
        var workH = info.WBottom - info.WTop;
        Console.WriteLine($"maximized frameless client {w.Width}x{w.Height}, monitor {info.MRight - info.MLeft}x{info.MBottom - info.MTop}, work area {workW}x{workH}");
        Assert.True(w.IsMaximized);
        Assert.Equal((workW, workH), (w.Width, w.Height));
        w.Restore();
        Pump.For(app, 300);
        Assert.False(w.IsMaximized);
        w.Close();
    }

    [Fact]
    public void HideTakesTheWindowOffTheScreenAndShowBringsItBack()
    {
        var app = App;
        var w = _window!;
        var hold = int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_HOLD_MS"), out var ms) ? ms : 0;
        w.FillSolid(0xFFCC2288);
        Assert.True(w.CanHide);
        Assert.NotEqual(0, IsWindowVisible(w.NativeHandle.Window));
        Pump.For(app, hold);
        w.Hide();
        Assert.False(w.IsVisible);
        Assert.Equal(0, IsWindowVisible(w.NativeHandle.Window));
        Pump.For(app, hold);
        w.Show();
        Pump.For(app, 100 + hold);
        Assert.True(w.IsVisible);
        Assert.NotEqual(0, IsWindowVisible(w.NativeHandle.Window));
    }

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "needs Windows");
            return _app!;
        }
    }

    private static nint Xy(int x, int y) => (nint)((y << 16) | (x & 0xFFFF));

    private static nint KeyParam(int scan, bool extended = false, bool up = false) =>
        unchecked((nint)((up ? 0xC0000000u : 0u) | ((uint)scan << 16) | (extended ? 1u << 24 : 0u) | 1u));

    [Fact]
    public void TheWindowIsCreatedVisibleAndSizedInPixels()
    {
        var app = App;
        Assert.Equal(PlatformBackendKind.Win32, app.Backend);
        Assert.Equal(NativeWindowKind.Win32, _window!.NativeHandle.Kind);
        Assert.NotEqual(0, _window.NativeHandle.Window);
        Assert.NotEqual(0, IsWindowVisible(_window.NativeHandle.Window));
        Assert.Equal((320, 200), (_window.Width, _window.Height));
        Assert.Equal("win32 test", _window.Title);
        Assert.True(_window.Scale >= 1f);
    }

    [Fact]
    public void KeepAboveSetsAndClearsTheTopmostStyleBit()
    {
        var app = App;
        const int GwlExStyle = -20;
        const nint WsExTopmost = 0x8;
        var hwnd = _window!.NativeHandle.Window;
        Assert.True(_window.CanKeepAbove);
        Assert.Equal(0, GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost);

        _window.SetKeepAbove(true);
        Assert.True(_window.KeepAbove);
        Assert.NotEqual(0, GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost);
        Console.WriteLine($"keep above on: WS_EX_TOPMOST bit set, exstyle=0x{GetWindowLongPtr(hwnd, GwlExStyle):x}");

        _window.SetKeepAbove(false);
        Assert.False(_window.KeepAbove);
        Assert.Equal(0, GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost);
        Pump.For(app, 50);
        Assert.Equal((320, 200), (_window.Width, _window.Height));
    }

    [Fact]
    public void MaximizeReadCloseCreateFromThePlacementAndItIsMaximizedAtTheSamePosition()
    {
        var app = App;
        var first = app.CreateWindow(new WindowOptions { Title = "placed", Placement = new WindowPlacement(100, 80, 320, 200) });
        Pump.For(app, 100);
        Assert.Equal(new WindowPlacement(100, 80, 320, 200), first.Placement);

        first.Maximize();
        Pump.Until(app, _ => first.IsMaximized);
        Assert.True(first.IsMaximized);
        Assert.True(first.Width > 320);
        var saved = first.Placement;
        Assert.Equal(new WindowPlacement(100, 80, 320, 200, WindowState.Maximized), saved);
        first.Close();

        var second = app.CreateWindow(new WindowOptions { Title = "placed again", Placement = saved });
        Pump.For(app, 100);
        Assert.True(second.IsMaximized);
        Assert.Equal(saved, second.Placement);

        second.Restore();
        Pump.Until(app, _ => !second.IsMaximized && second.Width == 320);
        Assert.Equal(new WindowPlacement(100, 80, 320, 200), second.Placement);
        Assert.Equal((100, 80), (second.X, second.Y));
    }

    [Fact]
    public void APlacementOnADisconnectedMonitorLandsOnAScreen()
    {
        var app = App;
        Assert.NotEmpty(app.GetWorkAreas());
        var w = app.CreateWindow(new WindowOptions { Placement = new WindowPlacement(40000, 30000, 320, 200) });
        Pump.For(app, 100);
        var area = app.GetWorkAreas()[0];
        Assert.True(w.X >= area.X && w.X < area.Right && w.Y >= area.Y && w.Y < area.Bottom, w.Placement.ToString());
    }

    [Fact]
    public void ResizeIsReportedWithTheClientSize()
    {
        var app = App;
        _window!.RequestSize(400, 300);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.WindowResized && e.Width == 400));
        var resized = events.Last(e => e.Kind == PlatformEventKind.WindowResized);
        Assert.Equal((400, 300), (resized.Width, resized.Height));
        Assert.Equal((400, 300), (_window.Width, _window.Height));
    }

    [Fact]
    public void KeyTextPointerAndWheelMessagesBecomeEvents()
    {
        var app = App;
        var hwnd = _window!.NativeHandle.Window;
        while (app.TryGetEvent(out _))
        {
        }

        SendMessage(hwnd, WmMouseMove, 0, Xy(50, 60));
        SendMessage(hwnd, WmLButtonDown, 1, Xy(50, 60));
        SendMessage(hwnd, WmLButtonUp, 0, Xy(50, 60));
        SendMessage(hwnd, WmMouseWheel, (nuint)(120u << 16), Xy(0, 0));
        SendMessage(hwnd, WmKeyDown, 0x41, KeyParam(0x1E));
        SendMessage(hwnd, WmChar, 'a', KeyParam(0x1E));
        SendMessage(hwnd, WmKeyUp, 0x41, KeyParam(0x1E, up: true));
        SendMessage(hwnd, WmKeyDown, 0x25, KeyParam(0x4B, extended: true));
        SendMessage(hwnd, WmKeyUp, 0x25, KeyParam(0x4B, extended: true, up: true));

        var events = Pump.Until(app, ev => ev.Count(e => e.Kind == PlatformEventKind.KeyUp) >= 2);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerMoved, X: 50, Y: 60 });
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerButtonDown, Button: MouseButton.Left, X: 50, Y: 60 });
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerButtonUp, Button: MouseButton.Left });
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerWheel, DeltaY: 1f });
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.A });
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.TextInput, Text: "a" });
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.ArrowLeft });
        Assert.False(app.Input.IsKeyDown(Key.A));
    }

    [Fact]
    public void AFullscreenWindowJoinsTheTopmostBandAndLeavesItAgain()
    {
        _ = App; // skips off Windows
        var window = _window!;
        var hwnd = window.NativeHandle.Window;
        const int GwlExStyle = -20;
        const nint WsExTopmost = 0x8;
        Assert.Equal(0, GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost);
        window.SetFullscreen(true);
        Pump.For(App, 100);
        Assert.NotEqual(0, GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost);

        // For a person looking at the screen: ONEPLATFORM_TEST_HOLD_MS keeps the window up, with another program in front of it, which is the
        // case where Explorer leaves the taskbar drawn over a fullscreen window that is not in the foreground.
        if (int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_HOLD_MS"), out var hold) && hold > 0)
        {
            using var other = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe") { UseShellExecute = true });
            try
            {
                Pump.For(App, hold);
            }
            finally
            {
                other?.Kill();
            }
        }

        window.SetFullscreen(false);
        Pump.For(App, 100);
        Assert.Equal(0, GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost);
    }

    // Windows PowerShell is the "other program": it reads and writes the clipboard through the system's own classes.
    private static string PowerShell(string script)
    {
        var start = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-STA");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; Add-Type -AssemblyName System.Windows.Forms; " + script);
        using var p = System.Diagnostics.Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(30000), "PowerShell did not finish");
        Assert.True(p.ExitCode == 0, error);
        return output.Trim();
    }

    [Fact]
    public void HtmlAndFilesCopiedHereArePastedByAnotherProgramAndBack()
    {
        var app = App;
        var file = Path.Combine(Path.GetTempPath(), "oneplatform clipboard \u00e9.txt");
        File.WriteAllText(file, "x");
        try
        {
            Assert.True(app.Clipboard.Set(new ClipboardContent { Text = "plain", Html = "<b>bold \u00e9</b>", Files = [file] }));
            Assert.Equal(file, PowerShell("(Get-Clipboard -Format FileDropList).FullName"));
            var html = PowerShell("[System.Windows.Forms.Clipboard]::GetText([System.Windows.Forms.TextDataFormat]::Html)");
            Assert.Contains("<!--StartFragment--><b>bold", html, StringComparison.Ordinal);

            // The other program copies; this one reads. SetText with Html wraps the fragment in the HTML Format header.
            PowerShell("[System.Windows.Forms.Clipboard]::SetText('<i>from powershell</i>', [System.Windows.Forms.TextDataFormat]::Html)");
            Assert.Equal("<i>from powershell</i>", app.Clipboard.GetHtml());
            PowerShell($"Set-Clipboard -Path '{file}'");
            Assert.Equal([file], app.Clipboard.GetFiles());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void AnImageCopiedHereIsPastedByAnotherProgramAndBack()
    {
        var app = App;
        // 4x3, the first pixel opaque red, the last half transparent blue.
        var pixels = new byte[4 * 3 * 4];
        pixels[0] = 255;
        pixels[3] = 255;
        pixels[pixels.Length - 4 + 2] = 255;
        pixels[^1] = 128;
        Assert.True(app.Clipboard.SetImage(ImageFormats.EncodePng(4, 3, pixels)));
        Assert.Equal("4x3", PowerShell("Add-Type -AssemblyName System.Drawing; $i = [System.Windows.Forms.Clipboard]::GetImage(); \"$($i.Width)x$($i.Height)\""));
        Assert.Equal("255,0,0,255", PowerShell("$i = [System.Windows.Forms.Clipboard]::GetImage(); $c = $i.GetPixel(0,0); \"$($c.R),$($c.G),$($c.B),$($c.A)\""));

        // The other program copies an image; this one reads it back as a PNG.
        PowerShell("Add-Type -AssemblyName System.Drawing; $b = New-Object System.Drawing.Bitmap 5,2; $b.SetPixel(0,0,[System.Drawing.Color]::FromArgb(255,10,20,30)); [System.Windows.Forms.Clipboard]::SetImage($b)");
        var png = app.Clipboard.GetImage();
        Assert.NotNull(png);
        Assert.True(ImageFormats.TryDecodePng(png, out var w, out var h, out var back));
        Assert.Equal((5, 2), (w, h));
        Assert.Equal([10, 20, 30, 255], back[..4]);
        Assert.True(app.Clipboard.HasImage());
    }

    [Fact]
    public void TheClipboardRoundTripsHtmlFilesAndCustomFormats()
    {
        var app = App;
        var content = new ClipboardContent { Text = "t \u00e9", Html = "<b>\u00e9</b>", Files = [@"C:\Windows\notepad.exe", @"C:\Windows\System32\a b.txt"] };
        content.SetData("application/x-oneplatform-test", [7, 8, 9]);
        Assert.True(app.Clipboard.Set(content));
        Assert.Equal("t \u00e9", app.Clipboard.GetText());
        Assert.Equal("<b>\u00e9</b>", app.Clipboard.GetHtml());
        Assert.Equal(content.Files, app.Clipboard.GetFiles());
        Assert.Equal([7, 8, 9], app.Clipboard.GetData("application/x-oneplatform-test"));
        Assert.True(app.Clipboard.Has("text/uri-list"));
    }

    [Fact]
    public void TheClipboardRoundTripsUnicodeText()
    {
        var app = App;
        const string text = "clipboard \u00e9 \u3042 \U0001F600";
        Assert.True(app.Clipboard.SetText(text));
        Assert.Equal(text, app.Clipboard.GetText());
    }
}
