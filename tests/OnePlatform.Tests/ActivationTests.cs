using System.Diagnostics;
using System.Collections.Concurrent;
using OnePlatform.DBus;
using OnePlatform.Shell;
using OnePlatform.Tests.DBus;

namespace OnePlatform.Tests;

/// <summary>What a second launch forwards, as the running instance sees it, over a private bus.</summary>
public sealed class ActivationForwardingTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public ActivationForwardingTests(PrivateBus bus) => _bus = bus;

    [Fact]
    public void AnExplicitTokenReachesTheRunningInstanceUnderBothNames()
    {
        using var a = _bus.Connect();
        using var b = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var first = SingleInstance.Acquire(a, "org.example.Token", Array.Empty<string>(), got.Add);
        using var second = SingleInstance.Acquire(b, "org.example.Token", ["--x"], _ => { }, "tok-123");
        Assert.False(second.IsPrimary);

        Assert.True(got.TryTake(out var r, 5000, TestContext.Current.CancellationToken));
        Assert.Equal("tok-123", r!.ActivationToken);
        Assert.Equal("tok-123", r.PlatformData["activation-token"].GetString());
        Assert.Equal("tok-123", r.PlatformData["desktop-startup-id"].GetString());
        Assert.Equal(["--x"], r.Arguments);
    }

    [Fact]
    public void ALaunchersTokenInTheEnvironmentIsForwardedByAnotherProcess()
    {
        using var a = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var first = SingleInstance.Acquire(a, "org.example.EnvToken", Array.Empty<string>(), got.Add);

        var (code, output) = SingleInstanceTests.RunChildWithEnvironment(
            new Dictionary<string, string> { ["XDG_ACTIVATION_TOKEN"] = "wayland-token" }, "single-instance", _bus.Address!, "org.example.EnvToken");
        Assert.Equal(0, code);
        Assert.Equal("secondary", output.Trim());
        Assert.True(got.TryTake(out var r, 10000, TestContext.Current.CancellationToken));
        Assert.Equal("wayland-token", r!.ActivationToken);
        Assert.False(r.PlatformData.ContainsKey("desktop-startup-id"));
    }

    [Fact]
    public void AStartupIdAloneIsUsedWhenThereIsNoActivationToken()
    {
        using var a = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var first = SingleInstance.Acquire(a, "org.example.StartupId", Array.Empty<string>(), got.Add);

        var (code, _) = SingleInstanceTests.RunChildWithEnvironment(
            new Dictionary<string, string> { ["DESKTOP_STARTUP_ID"] = "x11-startup_TIME123" }, "single-instance", _bus.Address!, "org.example.StartupId");
        Assert.Equal(0, code);
        Assert.True(got.TryTake(out var r, 10000, TestContext.Current.CancellationToken));
        Assert.Equal("x11-startup_TIME123", r!.ActivationToken);
        Assert.False(r.PlatformData.ContainsKey("activation-token"));
    }

    [Fact]
    public void ALaunchersDirectActivateCallCarriesItsTokenToTheRunningInstance()
    {
        // A launcher that finds the app D-Bus activatable calls org.freedesktop.Application.Activate itself; no second process exists to forward anything.
        using var a = _bus.Connect();
        using var launcher = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var first = SingleInstance.Acquire(a, "org.example.Direct", Array.Empty<string>(), got.Add);

        launcher.Call("org.example.Direct", SingleInstance.ObjectPathFor("org.example.Direct"), "org.freedesktop.Application", "Activate",
            DBusValue.FromOptions([new KeyValuePair<string, DBusValue>("activation-token", DBusValue.FromString("launcher-token"))]));
        Assert.True(got.TryTake(out var r, 5000, TestContext.Current.CancellationToken));
        Assert.Equal(ActivationKind.Activate, r!.Kind);
        Assert.Equal("launcher-token", r.ActivationToken);

        launcher.Call("org.example.Direct", SingleInstance.ObjectPathFor("org.example.Direct"), "org.freedesktop.Application", "Open",
            DBusValue.FromStrings(["myapp://x"]),
            DBusValue.FromOptions([new KeyValuePair<string, DBusValue>("desktop-startup-id", DBusValue.FromString("x11-id_TIME9"))]));
        Assert.True(got.TryTake(out r, 5000, TestContext.Current.CancellationToken));
        Assert.Equal("x11-id_TIME9", r!.ActivationToken);
    }

    [Fact]
    public void ALaunchWithoutAnyTokenHasNone()
    {
        using var a = _bus.Connect();
        using var b = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var first = SingleInstance.Acquire(a, "org.example.NoToken", Array.Empty<string>(), got.Add);
        using var second = SingleInstance.Acquire(b, "org.example.NoToken", Array.Empty<string>(), _ => { }, "");
        Assert.True(got.TryTake(out var r, 5000, TestContext.Current.CancellationToken));
        Assert.Null(r!.ActivationToken);
    }
}

/// <summary>Activation on the headless backend and the typed answer where a window system cannot do it.</summary>
public sealed class ActivationHeadlessTests
{
    [Fact]
    public void ActivatingAMinimizedWindowRestoresAndFocusesIt()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "headless" });
        window.Minimize();
        Assert.True(window.IsMinimized);
        window.Activate("ignored-token");
        Assert.False(window.IsMinimized);
        Assert.True(window.IsFocused);
    }

    [Fact]
    public void ActivatingAClosedWindowThrows()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "closed" });
        window.Close();
        Pump.For(app, 50);
        Assert.Throws<ObjectDisposedException>(() => window.Activate());
    }
}

/// <summary>A compositor without xdg_activation_v1 says so, naming the protocol.</summary>
public sealed class ActivationWithoutTheProtocolTests : IDisposable
{
    private readonly FakeCompositor? _server;
    private readonly PlatformApp? _app;

    public ActivationWithoutTheProtocolTests()
    {
        try
        {
            _server = new FakeCompositor(Path.Combine(Path.GetTempPath(), $"oneplatform-fake-{Environment.ProcessId}-{Guid.NewGuid():N}"));
        }
        catch (DllNotFoundException)
        {
            return;
        }

        _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = _server.SocketPath, EnableGamepadDevices = false });
    }

    public void Dispose()
    {
        _app?.Dispose();
        _server?.Dispose();
    }

    [Fact]
    public void ActivateThrowsATypedErrorThatNamesTheProtocol()
    {
        Assert.SkipUnless(_app is not null, "libwayland-server is not installed");
        var window = _app!.CreateWindow(new WindowOptions { SoftwareSurface = true });
        var e = Assert.Throws<ActivationUnavailableException>(() => window.Activate());
        Assert.Equal("xdg_activation_v1", e.Requirement);
        Assert.Contains("xdg_activation_v1", e.Message);
        Assert.IsAssignableFrom<PlatformException>(e);
        Assert.Throws<ActivationUnavailableException>(() => window.Activate("a-token"));
    }
}

/// <summary>EWMH activation on X11 under Xvfb: with a test window manager, and on a bare server.</summary>
public sealed class ActivationX11Tests : IClassFixture<XvfbFixture>, IDisposable
{
    private readonly XvfbFixture _xvfb;
    private PlatformApp? _app;
    private FakeWindowManager? _wm;

    public ActivationX11Tests(XvfbFixture xvfb) => _xvfb = xvfb;

    public void Dispose()
    {
        _app?.Dispose();
        _wm?.Dispose();
    }

    private PlatformApp Start(bool windowManager)
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        if (windowManager)
        {
            _wm = new FakeWindowManager(_xvfb.Display!);
        }

        _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        return _app;
    }

    [Fact]
    public void ActivatingAMinimizedWindowMapsItAndAsksTheWindowManagerWithSourceAndTime()
    {
        var app = Start(windowManager: true);
        var window = app.CreateWindow(new WindowOptions { Title = "to restore", Width = 300, Height = 200 });
        Pump.Until(app, _ => window.IsFocused, 2000);

        window.Minimize();
        Pump.Until(app, _ => window.IsMinimized, 2000);
        Assert.True(window.IsMinimized);

        window.Activate("startup-id_TIME42");
        Pump.Until(app, _ => !window.IsMinimized, 2000);
        Assert.False(window.IsMinimized);

        Assert.True(Wait(() => !_wm!.ActiveRequests.IsEmpty), "the window manager got no _NET_ACTIVE_WINDOW");
        _wm!.ActiveRequests.TryDequeue(out var request);
        Assert.Equal((nuint)window.NativeHandle.Window, request.Window);
        Assert.Equal(1, request.Source); // a normal application
        Pump.Until(app, _ => window.IsFocused, 2000);
        Assert.True(window.IsFocused);
    }

    [Fact]
    public void WithoutAWindowManagerTheWindowTakesTheFocusItself()
    {
        var app = Start(windowManager: false);
        var first = app.CreateWindow(new WindowOptions { Title = "first", Width = 200, Height = 150 });
        var second = app.CreateWindow(new WindowOptions { Title = "second", Width = 200, Height = 150 });
        Pump.Until(app, _ => second.IsFocused, 2000);
        Assert.True(second.IsFocused, "second never got focus");

        first.Activate();
        Pump.Until(app, _ => first.IsFocused, 2000);
        Assert.True(first.IsFocused);
    }

    private static bool Wait(Func<bool> condition)
    {
        var end = Environment.TickCount64 + 2000;
        while (!condition() && Environment.TickCount64 < end)
        {
            Thread.Sleep(10);
        }

        return condition();
    }
}

/// <summary>
/// The whole path against a real nested KWin: a window is minimized by a real click on its title bar, a second process is launched with an
/// activation token the compositor made for a launcher's click, and the first window comes back with the keyboard. Input goes into the compositor
/// as if from a device, so the serials and tokens are real. Skipped unless ONEPLATFORM_TEST_KWIN names the compositor's socket.
/// </summary>
[Collection("nested compositor")]
public sealed class ActivationKwinTests : IClassFixture<NestedKwinFixture>, IClassFixture<PrivateBus>
{
    private const uint Left = 0x110, KeyA = 30;
    private readonly NestedKwinFixture _kwin;
    private readonly PrivateBus _bus;
    private readonly List<PlatformEvent> _mainEvents = [];

    public ActivationKwinTests(NestedKwinFixture kwin, PrivateBus bus)
    {
        _kwin = kwin;
        _bus = bus;
    }

    private KwinInput Input
    {
        get
        {
            Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
            Assert.SkipUnless(_kwin.Input is not null, "the nested compositor offers no fake input to this program");
            _bus.RequireBus();
            return _kwin.Input!;
        }
    }

    private static void Paint(Window w, string label, uint top, uint bottom)
    {
        ((WaylandSurfaceWindow)w).Painter = (px, width, height) =>
        {
            for (var y = 0; y < height; y++)
            {
                var t = (float)y / Math.Max(1, height - 1);
                uint Mix(int shift)
                {
                    var from = (int)((top >> shift) & 0xFF);
                    var to = (int)((bottom >> shift) & 0xFF);
                    return (uint)(from + (int)((to - from) * t));
                }

                Array.Fill(px, 0xFF000000 | (Mix(16) << 16) | (Mix(8) << 8) | Mix(0), y * width, width);
            }

            TinyFont.Draw(px, width, height, 16, 16, 3, label, 0xFFFFFFFF);
        };
        w.FillSolid(top);
    }

    private void Both(PlatformApp main, PlatformApp launcher, int milliseconds)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end)
        {
            main.PumpEvents(10);
            launcher.PumpEvents(10);
            while (main.TryGetEvent(out var e))
            {
                _mainEvents.Add(e);
            }

            while (launcher.TryGetEvent(out _))
            {
            }
        }
    }

    // The window's content corner on the output, found the way a person would: sweep the pointer until the window says it entered.
    private (int X, int Y) Locate(PlatformApp owner, PlatformApp other, Window w)
    {
        foreach (var (x, y) in Enumerable.Range(0, 20).SelectMany(r => Enumerable.Range(0, 32).Select(c => (X: 20 + (c * 40), Y: 20 + (r * 40)))).OrderBy(p => Math.Abs(p.X - 640) + Math.Abs(p.Y - 400)))
        {
            Input.MoveTo(x, y);
            var end = Environment.TickCount64 + 25;
            PlatformEvent moved = default;
            while (Environment.TickCount64 < end)
            {
                owner.PumpEvents(5);
                other.PumpEvents(5);
                while (owner.TryGetEvent(out var e))
                {
                    _mainEvents.Add(e);
                    if (e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id)
                    {
                        moved = e;
                    }
                }

                while (other.TryGetEvent(out var e))
                {
                    if (e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id && ReferenceEquals(w.App, other))
                    {
                        moved = e;
                    }
                }
            }

            if (moved.Kind == PlatformEventKind.PointerMoved)
            {
                return (x - (int)Math.Round(moved.X), y - (int)Math.Round(moved.Y));
            }
        }

        throw new InvalidOperationException("the pointer never entered the window");
    }

    private void Click(PlatformApp a, PlatformApp b, double x, double y)
    {
        Input.MoveTo(x, y);
        Both(a, b, 60);
        Input.Click(Left, true);
        Both(a, b, 60);
        Input.Click(Left, false);
        Both(a, b, 150);
    }

    private void Snap(PlatformApp a, PlatformApp b, string name)
    {
        Input.MoveTo(1279, 799);
        Both(a, b, 150);
        NestedKwinFixture.Capture(name);
    }

    [Fact]
    public void ASecondLaunchWithATokenBringsAMinimizedWindowBackWithTheKeyboard() => SecondLaunchRaises(fromDesktopEntry: false);

    // The same flow with the second process started the way a launcher starts an app: from its .desktop entry, with startup notification asked
    // for, and the token the compositor made in the launcher's environment (Desktop Entry Specification, Startup Notification).
    [Fact]
    public void ASecondLaunchFromTheDesktopEntryBringsTheFirstWindowBack() => SecondLaunchRaises(fromDesktopEntry: true);

    private void SecondLaunchRaises(bool fromDesktopEntry)
    {
        _ = Input;
        if (fromDesktopEntry)
        {
            Assert.SkipUnless(File.Exists("/usr/bin/gio"), "gio is not installed");
        }

        using var launcherApp = _kwin.Connect(serverDecorations: false);
        var launcher = launcherApp.CreateWindow(new WindowOptions { Title = "Launcher", Width = 360, Height = 240, SoftwareSurface = true });
        Paint(launcher, "Launcher", 0xFFB8661B, 0xFF5A3109);
        using var app = _kwin.Connect(serverDecorations: false);
        var main = app.CreateWindow(new WindowOptions { Title = "Primary instance", Width = 480, Height = 300, SoftwareSurface = true });
        Paint(main, "Primary instance", 0xFF2D5BA8, 0xFF16294D);
        Both(app, launcherApp, 500);

        // The user clicks into the window (in the margin the launcher's smaller window leaves free), so it is on top with the keyboard before it is minimized.
        var (mx, my) = Locate(app, launcherApp, main);
        Click(app, launcherApp, mx + 10, my + 10);
        Assert.True(main.IsFocused, "a click into the window should give it the focus");
        Snap(app, launcherApp, "activation-1-before-minimize");

        // Minimize with a real click on the frame's minimize button.
        Click(app, launcherApp, mx + main.Width - 110, my - 16);
        Both(app, launcherApp, 400);
        Assert.True(main.IsMinimized);
        Assert.False(main.IsFocused, "the compositor took the focus away when the window was minimized");
        Snap(app, launcherApp, "activation-2-minimized");

        // The launcher gets a click (a fresh input serial), and the compositor makes a token for it, as a desktop's launcher does.
        var (lx, ly) = Locate(launcherApp, app, launcher);
        Click(launcherApp, app, lx + 150, ly + 120);
        string? token = null;
        ((WaylandSurfaceWindow)launcher).RequestActivationToken(t => token = t);
        for (var i = 0; i < 100 && token is null; i++)
        {
            Both(app, launcherApp, 20);
        }

        Assert.False(string.IsNullOrEmpty(token), "the compositor made no activation token");

        // The first instance owns the bus name; the second process is launched with the token in its environment and hands over.
        using var connection = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var first = SingleInstance.Acquire(connection, "org.example.ActivationRaise", Array.Empty<string>(), got.Add);
        if (fromDesktopEntry)
        {
            LaunchDesktopEntry(token!, _bus.Address!, "org.example.ActivationRaise");
        }
        else
        {
            var (code, output) = SingleInstanceTests.RunChildWithEnvironment(
                new Dictionary<string, string> { ["XDG_ACTIVATION_TOKEN"] = token! }, "single-instance", _bus.Address!, "org.example.ActivationRaise");
            Assert.Equal(0, code);
            Assert.Equal("secondary", output.Trim());
        }

        Assert.True(got.TryTake(out var request, 10000, TestContext.Current.CancellationToken));
        Assert.Equal(token, request!.ActivationToken);

        // The running instance acts on it, on its UI thread.
        main.Activate(request.ActivationToken);
        for (var i = 0; i < 100 && !(main.IsFocused && !main.IsMinimized); i++)
        {
            Both(app, launcherApp, 20);
        }

        Assert.False(main.IsMinimized);
        Assert.True(main.IsFocused, "the window did not get the focus back");
        Both(app, launcherApp, 300);
        Snap(app, launcherApp, "activation-3-after-token");

        // And it has the keyboard: a real key press lands in it.
        _mainEvents.Clear();
        Input.Key(KeyA, true);
        Both(app, launcherApp, 80);
        Input.Key(KeyA, false);
        Both(app, launcherApp, 150);
        Assert.Contains(_mainEvents, e => e.Kind == PlatformEventKind.KeyDown && e.WindowId == main.Id);
    }

    private static void LaunchDesktopEntry(string token, string busAddress, string appId)
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d ? d : Path.Combine(Path.GetTempPath(), "oneplatform-entry-" + Environment.ProcessId);
        var dir = Path.Combine(data, "applications");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "org.example.ActivationRaise.desktop");
        var self = Environment.ProcessPath!;
        var dll = Path.GetFileNameWithoutExtension(self) == "dotnet" ? "\"" + typeof(ActivationKwinTests).Assembly.Location + "\" " : "";
        File.WriteAllText(path,
            "[Desktop Entry]\nType=Application\nName=Activation raise\nStartupNotify=true\nTerminal=false\n"
            + $"Exec=\"{self}\" {dll}--dbus-child single-instance \"{busAddress}\" {appId}\n");
        try
        {
            var info = new ProcessStartInfo("/usr/bin/gio") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("launch");
            info.ArgumentList.Add(path);
            // What a launcher does: the token it asked the compositor for travels in the environment of the program it starts.
            info.Environment["XDG_ACTIVATION_TOKEN"] = token;
            info.Environment.Remove("DBUS_SESSION_BUS_ADDRESS");
            using var p = Process.Start(info)!;
            _ = p.StandardOutput.ReadToEnd();
            _ = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(30000), "gio launch did not return");
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A compositor hands a token only to a window that has the focus, so a minimized window cannot ask for one on its own behalf. The case
    // that works without a launcher is a program with a second window: the user clicks one window, and its handler raises the other.
    [Fact]
    public void WithoutATokenAWindowOfTheSameProgramAsksForOneTiedToTheLatestClick()
    {
        _ = Input;
        using var app = _kwin.Connect(serverDecorations: false);
        var clicked = app.CreateWindow(new WindowOptions { Title = "Clicked", Width = 360, Height = 240, SoftwareSurface = true });
        Paint(clicked, "Clicked", 0xFF5B3A78, 0xFF221B38);
        var raised = app.CreateWindow(new WindowOptions { Title = "Raised", Width = 480, Height = 300, SoftwareSurface = true });
        Paint(raised, "Raised", 0xFF3B6E3B, 0xFF17301A);
        Both(app, app, 500);

        raised.Minimize();
        Both(app, app, 400);
        Assert.True(raised.IsMinimized);

        var (cx, cy) = Locate(app, app, clicked);
        Click(app, app, cx + 150, cy + 120);
        Assert.True(clicked.IsFocused, "the click should give the window the focus");

        // No token came with the request, so the platform layer makes one from the click it just received.
        raised.Activate();
        for (var i = 0; i < 100 && !(raised.IsFocused && !raised.IsMinimized); i++)
        {
            Both(app, app, 20);
        }

        Snap(app, app, "activation-4-own-token");
        Assert.False(raised.IsMinimized);
        Assert.True(raised.IsFocused);
    }
}
