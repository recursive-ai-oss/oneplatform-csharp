using System.Globalization;
using OnePlatform.DBus;
using OnePlatform.Tests.DBus;

namespace OnePlatform.Tests;

/// <summary>Keep-above where the answer is only state: the headless backend, a closed window, and the script KWin is given.</summary>
public sealed class KeepAboveHeadlessTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public KeepAboveHeadlessTests(PrivateBus bus) => _bus = bus;

    [Fact]
    public void HeadlessWindowsHoldTheState()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "headless" });
        Assert.True(window.CanKeepAbove);
        Assert.False(window.KeepAbove);
        window.SetKeepAbove(true);
        Assert.True(window.KeepAbove);
        window.SetKeepAbove(false);
        Assert.False(window.KeepAbove);
    }

    [Fact]
    public void AClosedWindowCannotBeChanged()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "closed" });
        window.Close();
        Pump.For(app, 50);
        Assert.Throws<ObjectDisposedException>(() => window.SetKeepAbove(true));
    }

    [Fact]
    public void WithoutKwinOnTheBusTheAnswerIsTheTypedError()
    {
        _bus.RequireBus();
        Assert.False(KwinKeepAbove.IsAvailable(_bus.Address));
        var e = Assert.Throws<KeepAboveUnavailableException>(() => KwinKeepAbove.Apply("org.example.NoKwin", true, _bus.Address));
        Assert.Equal("KWin", e.Requirement);
        Assert.IsAssignableFrom<PlatformException>(e);
    }

    [Fact]
    public void TheScriptNamesTheAppIdAndNothingElse()
    {
        var script = KwinKeepAbove.BuildScript("org.example.App\"; evil(); //", true, ":1.7", "3");
        // The app id is one string literal, so it cannot end the statement it sits in.
        Assert.Contains("var appId = \"org.example.App\\\"; evil(); //\";", script);
        // Either generation of KWin's scripting API can run it: windowList on 6, clientList on 5, chosen by what the workspace has.
        Assert.Contains("typeof workspace.windowList === \"function\" ? workspace.windowList() : workspace.clientList()", script);
        Assert.DoesNotContain("caption", script);
        Assert.DoesNotContain("width", script);
        Assert.DoesNotContain("geometry", script);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(script, @"\bw\.keepAbove = keep;"));
        Assert.EndsWith("\n", script);
    }
}

/// <summary>EWMH keep-above on X11 under Xvfb with a test window manager: the request that arrives, and the property the server holds.</summary>
public sealed unsafe class KeepAboveX11Tests : IClassFixture<XvfbFixture>, IDisposable
{
    private readonly XvfbFixture _xvfb;
    private PlatformApp? _app;
    private FakeWindowManager? _wm;

    public KeepAboveX11Tests(XvfbFixture xvfb) => _xvfb = xvfb;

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

        return _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
    }

    // The property as the X server holds it, read over a connection of its own.
    private bool ServerSaysAbove(Window w)
    {
        var name = System.Text.Encoding.ASCII.GetBytes(_xvfb.Display + "\0");
        nint display;
        fixed (byte* p = name)
        {
            display = Xlib.OpenDisplay(p);
        }

        try
        {
            nuint Atom(string n)
            {
                var b = System.Text.Encoding.ASCII.GetBytes(n + "\0");
                fixed (byte* p = b)
                {
                    return Xlib.InternAtom(display, p, 0);
                }
            }

            nuint type, count, after;
            int format;
            byte* data;
            var found = false;
            if (Xlib.GetWindowProperty(display, (nuint)w.NativeHandle.Window, Atom("_NET_WM_STATE"), 0, 32, 0, 4, &type, &format, &count, &after, &data) == 0 && data != null)
            {
                for (nuint i = 0; i < count; i++)
                {
                    found |= ((nuint*)data)[i] == Atom("_NET_WM_STATE_ABOVE");
                }

                Xlib.Free(data);
            }

            return found;
        }
        finally
        {
            Xlib.CloseDisplay(display);
        }
    }

    [Fact]
    public void TheWindowManagerGetsTheRequestAndTheStateComesBack()
    {
        var app = Start(windowManager: true);
        var window = app.CreateWindow(new WindowOptions { Title = "on top", Width = 300, Height = 200 });
        Pump.Until(app, _ => window.IsFocused, 2000);
        Assert.True(window.CanKeepAbove);
        Assert.False(window.KeepAbove);
        Assert.False(ServerSaysAbove(window));

        window.SetKeepAbove(true);
        Pump.Until(app, _ => ServerSaysAbove(window), 2000);
        Assert.True(ServerSaysAbove(window), "the server's _NET_WM_STATE has no _NET_WM_STATE_ABOVE");
        Pump.For(app, 100);
        Assert.True(window.KeepAbove);
        Assert.Equal(1, _wm!.AboveRequests.TryDequeue(out var add) ? add : -1);

        window.SetKeepAbove(false);
        Pump.Until(app, _ => !ServerSaysAbove(window), 2000);
        Assert.False(ServerSaysAbove(window));
        Pump.For(app, 100);
        Assert.False(window.KeepAbove);
        Assert.Equal(0, _wm.AboveRequests.TryDequeue(out var remove) ? remove : -1);
    }

    [Fact]
    public void AChangeTheWindowManagerMakesItselfShowsInTheState()
    {
        var app = Start(windowManager: true);
        var window = app.CreateWindow(new WindowOptions { Title = "wm toggles", Width = 300, Height = 200 });
        Pump.Until(app, _ => window.IsFocused, 2000);
        _wm!.SetAboveFromManager((nuint)window.NativeHandle.Window, true);
        Pump.Until(app, _ => window.KeepAbove, 2000);
        Assert.True(window.KeepAbove);
        _wm.SetAboveFromManager((nuint)window.NativeHandle.Window, false);
        Pump.Until(app, _ => !window.KeepAbove, 2000);
        Assert.False(window.KeepAbove);
    }

    [Fact]
    public void WithoutAWindowManagerItIsUnavailableAndSays()
    {
        var app = Start(windowManager: false);
        var window = app.CreateWindow(new WindowOptions { Title = "bare", Width = 300, Height = 200 });
        Assert.False(window.CanKeepAbove);
        var e = Assert.Throws<KeepAboveUnavailableException>(() => window.SetKeepAbove(true));
        Assert.Equal("_NET_WM_STATE_ABOVE", e.Requirement);
        Assert.False(window.KeepAbove);
    }
}

/// <summary>
/// Keep-above under a real nested KWin, read back through KWin's own scripting interface (a read-only probe script, separate from the code
/// under test). Skipped unless ONEPLATFORM_TEST_KWIN names the compositor's socket and the session bus is its bus.
/// </summary>
[Collection("nested compositor")]
public sealed class KeepAboveKwinTests : IClassFixture<NestedKwinFixture>
{
    private const string Mine = "org.example.KeepAboveMine", Other = "org.example.KeepAboveOther";
    private readonly NestedKwinFixture _kwin;

    public KeepAboveKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    private static void Paint(Window w, uint colour)
    {
        ((WaylandSurfaceWindow)w).Painter = (px, width, height) => Array.Fill(px, colour);
        w.FillSolid(colour);
    }

    [Fact]
    public void OnlyThisAppsWindowChangesAndNothingStaysLoaded()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 }, "no session bus");
        using var probe = new KwinProbe();
        Assert.SkipUnless(probe.KwinPresent, "the session bus has no KWin");

        using var app = _kwin.Connect(serverDecorations: true);
        var mine = app.CreateWindow(new WindowOptions { Title = "keep above: mine", Width = 320, Height = 200, AppId = Mine, SoftwareSurface = true });
        Paint(mine, 0xFF2D5BA8);
        var other = app.CreateWindow(new WindowOptions { Title = "keep above: other app", Width = 320, Height = 200, AppId = Other, SoftwareSurface = true });
        Paint(other, 0xFFB8661B);
        Pump.Until(app, _ => probe.Read().ContainsKey(Mine) && probe.Read().ContainsKey(Other), 5000);
        Assert.True(mine.CanKeepAbove);
        Assert.False(probe.Read()[Mine]);
        Assert.False(probe.Read()[Other]);
        Assert.Empty(probe.LoadedOneplatformScripts());

        mine.SetKeepAbove(true);
        Assert.True(mine.KeepAbove);
        var on = probe.Read();
        Console.WriteLine("kwin after on: " + string.Join(", ", on.Select(kv => kv.Key + "=" + kv.Value)));
        Assert.True(on[Mine], "KWin does not report keepAbove for this app's window");
        Assert.False(on[Other], "the other app's window was touched");
        Assert.Empty(probe.LoadedOneplatformScripts());
        Assert.Empty(Directory.GetFiles(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")!, "oneplatform-keepabove-*"));

        mine.SetKeepAbove(false);
        Assert.False(mine.KeepAbove);
        var off = probe.Read();
        Assert.False(off[Mine], "keepAbove was not cleared");
        Assert.False(off[Other]);
        Assert.Empty(probe.LoadedOneplatformScripts());

        // The other app's own state is its own: setting it on the other id leaves this one alone.
        other.SetKeepAbove(true);
        var swapped = probe.Read();
        Assert.True(swapped[Other]);
        Assert.False(swapped[Mine]);
        other.SetKeepAbove(false);
        Assert.False(probe.Read()[Other]);
    }

    [Fact]
    public void AWindowKeptAboveStaysAboveAfterAClickOnAnother()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        Assert.SkipUnless(_kwin.Input is not null, "the nested compositor offers no fake input to this program");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 }, "no session bus");
        using var probe = new KwinProbe();
        Assert.SkipUnless(probe.KwinPresent, "the session bus has no KWin");

        using var app = _kwin.Connect(serverDecorations: true);
        var mine = app.CreateWindow(new WindowOptions { Title = "keep above: mine (blue)", Width = 640, Height = 260, AppId = Mine, SoftwareSurface = true });
        Paint(mine, 0xFF2D5BA8);
        var other = app.CreateWindow(new WindowOptions { Title = "keep above: other app (orange)", Width = 260, Height = 460, AppId = Other, SoftwareSurface = true });
        Paint(other, 0xFFB8661B);
        Pump.Until(app, _ => probe.Layout().Count(w => w.AppId is Mine or Other) == 2, 5000);

        void ClickOn(string appId)
        {
            // A point of the target that the other window does not cover: the two are a wide and a tall window, so each has arms the other leaves free.
            var all = probe.Layout();
            var w = all.Single(l => l.AppId == appId);
            var o = all.Single(l => l.AppId != appId && l.AppId is Mine or Other);
            double px = 0, py = 0;
            var found = false;
            for (var y = w.Y + 60; y < w.Y + w.Height - 20 && !found; y += 10)
            {
                for (var x = w.X + 20; x < w.X + w.Width - 20 && !found; x += 10)
                {
                    if (x < o.X || x > o.X + o.Width || y < o.Y || y > o.Y + o.Height)
                    {
                        (px, py, found) = (x, y, true);
                    }
                }
            }

            Assert.True(found, "no part of " + appId + " is free of the other window");
            _kwin.Input!.MoveTo(px, py);
            _kwin.Input.Click(0x110, true);
            _kwin.Input.Click(0x110, false);
            Pump.For(app, 400);
        }

        int Rank(string appId) => probe.Layout().FindIndex(l => l.AppId == appId);

        // Without keep-above a click raises the clicked window: the control that shows the click does what the test relies on.
        ClickOn(Mine);
        Assert.True(Rank(Mine) > Rank(Other), "a click on mine did not raise it");
        ClickOn(Other);
        Assert.True(Rank(Other) > Rank(Mine), "a click on the other app's window did not raise it");
        NestedKwinFixture.Capture("keepabove-0-other-raised");

        mine.SetKeepAbove(true);
        ClickOn(Other);
        NestedKwinFixture.Capture("keepabove-1-on-after-click");
        Assert.True(Rank(Mine) > Rank(Other), "the window kept above dropped below after a click on another app's window");

        mine.SetKeepAbove(false);
        ClickOn(Other);
        NestedKwinFixture.Capture("keepabove-2-cleared-after-click");
        Assert.True(Rank(Other) > Rank(Mine), "after clearing keep-above the other window did not come to the front");
    }

    [Fact]
    public void AnAppIdKwinHasNeverSeenIsTheTypedErrorAndNothingStaysLoaded()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 }, "no session bus");
        using var probe = new KwinProbe();
        Assert.SkipUnless(probe.KwinPresent, "the session bus has no KWin");
        var e = Assert.Throws<KeepAboveUnavailableException>(() => KwinKeepAbove.Apply("org.example.NoSuchWindow", true));
        Assert.Equal("KWin window", e.Requirement);
        Assert.Empty(probe.LoadedOneplatformScripts());
    }
}

/// <summary>Reads KWin's own view of every window (its app id and keepAbove) with a script of the test's own, and lists scripts still loaded.</summary>
internal sealed class KwinProbe : IDisposable
{
    private readonly DBusConnection _bus = DBusConnection.ConnectSession();
    private readonly Report _report = new();
    private int _n;

    public KwinProbe()
    {
        KwinPresent = _bus.NameHasOwner("org.kde.KWin");
        _bus.Export("/probe", _report);
    }

    public bool KwinPresent { get; }

    public Dictionary<string, bool> Read()
    {
        var token = (++_n).ToString(CultureInfo.InvariantCulture);
        var name = "oneplatform-test-probe-" + Environment.ProcessId + "-" + token;
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")!, name + ".js");
        _report.Reset();
        File.WriteAllText(path,
            "var out = [];\n(typeof workspace.windowList === 'function' ? workspace.windowList() : workspace.clientList()).forEach(function (w) { out.push(w.resourceClass + '=' + w.keepAbove); });\n"
            + $"callDBus('{_bus.UniqueName}', '/probe', 'org.oneplatform.Probe', 'Done', out.join(';'));\n");
        try
        {
            var id = _bus.Call("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", "loadScript", DBusValue.FromString(path), DBusValue.FromString(name)).Body[0].GetInt32();
            try
            {
                _bus.Call("org.kde.KWin", "/Scripting/Script" + id, "org.kde.kwin.Script", "run");
            }
            catch (DBusException)
            {
                _bus.Call("org.kde.KWin", "/" + id, "org.kde.kwin.Script", "run");
            }

            Assert.True(_report.Done.Wait(3000), "the probe script did not report");
        }
        finally
        {
            _bus.Call("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", "unloadScript", DBusValue.FromString(name));
            File.Delete(path);
        }

        var result = new Dictionary<string, bool>();
        foreach (var item in _report.Text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = item.LastIndexOf('=');
            result[item[..i]] = item[(i + 1)..] == "true";
        }

        return result;
    }

    /// <summary>Whether KWin counts each window, by app id, as having an application menu: it is set by a non-empty <c>set_address</c> and cleared by <c>release</c>.</summary>
    public Dictionary<string, bool> HasAppMenu()
    {
        var token = (++_n).ToString(CultureInfo.InvariantCulture);
        var name = "oneplatform-test-probe-" + Environment.ProcessId + "-" + token;
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")!, name + ".js");
        _report.Reset();
        File.WriteAllText(path,
            "var out = [];\n(typeof workspace.windowList === 'function' ? workspace.windowList() : workspace.clientList()).forEach(function (w) { if (w.resourceClass) out.push(w.resourceClass + '=' + w.hasApplicationMenu); });\n"
            + $"callDBus('{_bus.UniqueName}', '/probe', 'org.oneplatform.Probe', 'Done', out.join(';'));\n");
        try
        {
            RunProbe(path, name);
        }
        finally
        {
            File.Delete(path);
        }

        return _report.Text.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(i => i.Split('=')).ToDictionary(f => f[0], f => f[1] == "true");
    }

    /// <summary>Every window in stacking order, bottom first, with its app id and frame rectangle in the compositor's logical pixels.</summary>
    public List<(string AppId, double X, double Y, double Width, double Height)> Layout()
    {
        var token = (++_n).ToString(CultureInfo.InvariantCulture);
        var name = "oneplatform-test-probe-" + Environment.ProcessId + "-" + token;
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")!, name + ".js");
        _report.Reset();
        File.WriteAllText(path,
            "var out = [];\ntry { var so = workspace.stackingOrder; if (!so) { so = workspace.clientList().sort(function (a, b) { return a.stackingOrder - b.stackingOrder; }); } so.forEach(function (w) { var g = w.frameGeometry || w.geometry; if (w.resourceClass) out.push(w.resourceClass + ',' + g.x + ',' + g.y + ',' + g.width + ',' + g.height); }); } catch (e) { out.push('ERR,' + e); }\n"
            + $"callDBus('{_bus.UniqueName}', '/probe', 'org.oneplatform.Probe', 'Done', out.join(';'));\n");
        try
        {
            RunProbe(path, name);
        }
        finally
        {
            File.Delete(path);
        }

        return _report.Text.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(item =>
        {
            var f = item.Split(',');
            Assert.True(f.Length == 5, "probe: " + item);
            double N(int i) => double.Parse(f[i], CultureInfo.InvariantCulture);
            return (f[0], N(1), N(2), N(3), N(4));
        }).ToList();
    }

    private void RunProbe(string path, string name)
    {
        try
        {
            var id = _bus.Call("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", "loadScript", DBusValue.FromString(path), DBusValue.FromString(name)).Body[0].GetInt32();
            try
            {
                _bus.Call("org.kde.KWin", "/Scripting/Script" + id, "org.kde.kwin.Script", "run");
            }
            catch (DBusException)
            {
                _bus.Call("org.kde.KWin", "/" + id, "org.kde.kwin.Script", "run");
            }

            Assert.True(_report.Done.Wait(3000), "the probe script did not report");
        }
        finally
        {
            _bus.Call("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", "unloadScript", DBusValue.FromString(name));
        }
    }

    /// <summary>The names of the code under test's scripts that KWin still has loaded: it asks about the names the code could have used.</summary>
    public List<string> LoadedOneplatformScripts()
    {
        var found = new List<string>();
        for (var n = 1; n <= 64; n++)
        {
            var name = "oneplatform-keepabove-" + Environment.ProcessId + "-" + n.ToString(CultureInfo.InvariantCulture);
            if (_bus.Call("org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting", "isScriptLoaded", DBusValue.FromString(name)).Body[0].GetBoolean())
            {
                found.Add(name);
            }
        }

        return found;
    }

    public void Dispose() => _bus.Dispose();

    private sealed class Report : DBusInterfaceHandler
    {
        public Report() : base("org.oneplatform.Probe")
        {
        }

        public ManualResetEventSlim Done { get; } = new(false);

        public string Text { get; private set; } = "";

        public void Reset()
        {
            Text = "";
            Done.Reset();
        }

        public override DBusValue[]? HandleMethodCall(DBusMessage message)
        {
            if (message.Member != "Done")
            {
                return null;
            }

            Text = message.Body[0].GetString();
            Done.Set();
            return System.Array.Empty<DBusValue>();
        }
    }
}
