using System.Collections.Concurrent;
using System.Text;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>The menu a desktop's global menu reads: the dbusmenu layout and properties, activation and live updates.</summary>
public sealed class MenuBarTests : IClassFixture<PrivateBus>
{
    private const string Menu = "com.canonical.dbusmenu";
    private const string Registrar = "com.canonical.AppMenu.Registrar";
    private readonly PrivateBus _bus;

    public MenuBarTests(PrivateBus bus) => _bus = bus;

    /// <summary>A stand-in for the menu registrar a panel's global menu runs, recording the windows registered with it.</summary>
    private sealed class FakeRegistrar : IDisposable
    {
        private readonly DBusConnection _c;

        public FakeRegistrar(DBusConnection c)
        {
            _c = c;
            c.Export("/com/canonical/AppMenu/Registrar", new FakeInterface(Registrar, m =>
            {
                switch (m.Member)
                {
                    case "RegisterWindow":
                        Calls.Add("register " + m.Body[0].GetUInt32() + " " + m.Body[1].GetString() + " from " + m.Sender);
                        return Array.Empty<DBusValue>();
                    case "UnregisterWindow":
                        Calls.Add("unregister " + m.Body[0].GetUInt32());
                        return Array.Empty<DBusValue>();
                    default:
                        return null;
                }
            }));
            c.RequestName(Registrar);
        }

        public BlockingCollection<string> Calls { get; } = new();

        public void Dispose() => _c.ReleaseName(Registrar);
    }

    private static NativeMenu[] SampleMenus(Action<string> log) =>
    [
        new("File",
        [
            new TrayMenuItem { Label = "New", Shortcut = "Ctrl+N", Click = () => log("new") },
            new TrayMenuItem { Label = "Save As", Shortcut = "Ctrl+Shift+S", Click = () => log("saveas") },
            TrayMenuItem.Separator(),
            new TrayMenuItem { Label = "Quit", Enabled = false, Click = () => log("never") },
        ]),
        new("View",
        [
            new TrayMenuItem { Label = "Sidebar", Checked = true, Click = () => log("sidebar") },
            new TrayMenuItem { Label = "Compact", Checked = false, Radio = true, Click = () => log("compact") },
            new TrayMenuItem { Label = "Zoom", Children = [new TrayMenuItem { Label = "In", Shortcut = "Ctrl++", Click = () => log("zoom-in") }] },
        ]),
    ];

    private static DBusValue Layout(DBusConnection host, string service, string path, int parent = 0, int depth = -1) =>
        host.Call(service, path, Menu, "GetLayout", DBusValue.FromInt32(parent), DBusValue.FromInt32(depth), DBusValue.FromStrings(Array.Empty<string>())).Body[1];

    [Fact]
    public void ShortcutTextBecomesTheProtocolsKeyNames()
    {
        Assert.Equal(["Control", "Shift", "S"], DBusMenu.ShortcutKeys("Ctrl+Shift+S")!);
        Assert.Equal(["Alt", "F4"], DBusMenu.ShortcutKeys("Alt+F4")!);
        Assert.Equal(["Super", "L"], DBusMenu.ShortcutKeys("meta+l")!);
        Assert.Equal(["Control", "Return"], DBusMenu.ShortcutKeys("Control + Return")!);
        Assert.Null(DBusMenu.ShortcutKeys(null));
        Assert.Null(DBusMenu.ShortcutKeys("  "));
        Assert.Null(DBusMenu.ShortcutKeys("Ctrl+"));
    }

    [Fact]
    public void WithoutAMenuHostTheAnswerIsTypedAndNothingIsExported()
    {
        _bus.RequireBus();
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "no host" });
        using var conn = _bus.Connect();
        var status = LinuxMenuBar.Probe(conn, window);
        Assert.False(status.IsAvailable);
        Assert.Equal(GlobalMenuReason.NoMenuHost, status.Reason);
        Assert.Contains("AppMenu.Registrar", status.Message);
        var e = Assert.Throws<ShellUnavailableException>(() => LinuxMenuBar.Create(conn, window, SampleMenus(_ => { })));
        Assert.Equal("Global menu", e.Service);
        Assert.Null(window.AppMenuAddress);
    }

    [Fact]
    public void AWindowThatCannotCarryTheAddressIsNotAvailableEvenWithAHost()
    {
        _bus.RequireBus();
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "closed" });
        window.Close();
        Pump.For(app, 50);
        using var shell = _bus.Connect();
        using var registrar = new FakeRegistrar(shell);
        using var conn = _bus.Connect();
        Assert.Equal(GlobalMenuReason.WindowCannotCarryAddress, LinuxMenuBar.Probe(conn, window).Reason);
    }

    [Fact]
    public void TheMenuIsServedAnnouncedActivatedAndUpdatedLive()
    {
        _bus.RequireBus();
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "bar" });
        using var shell = _bus.Connect();
        using var registrar = new FakeRegistrar(shell);
        using var conn = _bus.Connect();
        using var host = _bus.Connect();
        var log = new BlockingCollection<string>();

        using var bar = LinuxMenuBar.Create(conn, window, SampleMenus(log.Add));
        Assert.Equal((conn.UniqueName, bar.ObjectPath), window.AppMenuAddress);

        // The panel reads the whole tree: menus at the top, items below, with the properties it draws.
        var root = Layout(host, bar.ServiceName, bar.ObjectPath);
        var menus = root.Items[2].Items.Select(v => v.GetVariant()).ToArray();
        Assert.Equal(["File", "View"], menus.Select(m => m.Items[1].GetOptions()["label"].GetString()));
        Assert.All(menus, m => Assert.Equal("submenu", m.Items[1].GetOptions()["children-display"].GetString()));
        var file = menus[0].Items[2].Items.Select(v => v.GetVariant()).ToArray();
        Assert.Equal(4, file.Length);
        var saveAs = file[1].Items[1].GetOptions();
        Assert.Equal("Save As", saveAs["label"].GetString());
        var keys = saveAs["shortcut"];
        Assert.Equal("aas", keys.Signature);
        Assert.Equal(["Control", "Shift", "S"], keys.Items[0].GetStrings());
        Assert.Equal("separator", file[2].Items[1].GetOptions()["type"].GetString());
        Assert.False(file[3].Items[1].GetOptions()["enabled"].GetBoolean());
        var view = menus[1].Items[2].Items.Select(v => v.GetVariant()).ToArray();
        var sidebar = view[0].Items[1].GetOptions();
        Assert.Equal("checkmark", sidebar["toggle-type"].GetString());
        Assert.Equal(1, sidebar["toggle-state"].GetInt32());
        var compact = view[1].Items[1].GetOptions();
        Assert.Equal("radio", compact["toggle-type"].GetString());
        Assert.Equal(0, compact["toggle-state"].GetInt32());
        var zoomIn = view[2].Items[2].Items[0].GetVariant();
        Assert.Equal("In", zoomIn.Items[1].GetOptions()["label"].GetString());

        // Activation: a click on an enabled item reaches the app; a disabled one and a separator do not.
        var newId = file[0].Items[0].GetInt32();
        Click(host, bar, newId);
        Assert.Equal("new", Take(log));
        Click(host, bar, file[3].Items[0].GetInt32());
        Click(host, bar, file[2].Items[0].GetInt32());
        Click(host, bar, zoomIn.Items[0].GetInt32());
        Assert.Equal("zoom-in", Take(log));
        Assert.Empty(log);

        // A change of state keeps the shape, so the host is sent the changed properties only.
        var updates = new BlockingCollection<DBusMessage>();
        var layouts = new BlockingCollection<DBusMessage>();
        using var s1 = host.Subscribe(new DBusMatchRule { Interface = Menu, Member = "ItemsPropertiesUpdated", Path = bar.ObjectPath }, updates.Add);
        using var s2 = host.Subscribe(new DBusMatchRule { Interface = Menu, Member = "LayoutUpdated", Path = bar.ObjectPath }, layouts.Add);
        var changed = SampleMenus(log.Add);
        changed[1] = new NativeMenu("View",
        [
            new TrayMenuItem { Label = "Sidebar", Checked = false, Click = () => log.Add("sidebar") },
            changed[1].Items[1],
            changed[1].Items[2],
        ]);
        bar.SetMenus(changed);
        Assert.True(updates.TryTake(out var upd, 5000));
        Assert.Equal("a(ia{sv})a(ias)", upd!.BodySignature);
        var one = Assert.Single(upd.Body[0].Items);
        Assert.Equal(view[0].Items[0].GetInt32(), one.Items[0].GetInt32());
        var props = one.Items[1].GetOptions();
        Assert.Equal(0, props["toggle-state"].GetInt32());
        Assert.Single(props); // the label and the rest did not change
        Assert.Empty(upd.Body[1].Items);
        Assert.Empty(layouts);

        // The new state is what a fresh read returns.
        var reread = Layout(host, bar.ServiceName, bar.ObjectPath).Items[2].Items[1].GetVariant().Items[2].Items[0].GetVariant();
        Assert.Equal(0, reread.Items[1].GetOptions()["toggle-state"].GetInt32());

        // Items that come or go need a new layout, and the revision moves on.
        var before = host.Call(bar.ServiceName, bar.ObjectPath, Menu, "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(0),
            DBusValue.FromStrings(Array.Empty<string>())).Body[0].GetUInt32();
        bar.SetMenus([new NativeMenu("Only", [new TrayMenuItem { Label = "One", Click = () => log.Add("one") }])]);
        Assert.True(layouts.TryTake(out var lu, 5000));
        Assert.True(lu!.Body[0].GetUInt32() > before);
        Assert.Single(Layout(host, bar.ServiceName, bar.ObjectPath).Items[2].Items);

        // Taking the menu away clears the address and removes the object.
        var path = bar.ObjectPath;
        bar.Dispose();
        Assert.Null(window.AppMenuAddress);
        Assert.ThrowsAny<DBusException>(() => host.Call(conn.UniqueName, path, Menu, "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(-1), DBusValue.FromStrings(Array.Empty<string>())));
        Assert.Empty(registrar.Calls); // headless has no X11 window id: nothing is registered
        Assert.Throws<ObjectDisposedException>(() => bar.SetMenus(changed));
    }

    private static void Click(DBusConnection host, LinuxMenuBar bar, int id) =>
        host.Call(bar.ServiceName, bar.ObjectPath, Menu, "Event", DBusValue.FromInt32(id), DBusValue.FromString("clicked"), DBusValue.FromVariant(DBusValue.FromInt32(0)), DBusValue.FromUInt32(0));

    private static string Take(BlockingCollection<string> q) => q.TryTake(out var s, 5000) ? s! : "<timeout>";
}

/// <summary>The same menu on an X11 window: the properties the server holds and the registrar's calls.</summary>
public sealed unsafe class MenuBarX11Tests : IClassFixture<PrivateBus>, IClassFixture<XvfbFixture>
{
    private readonly PrivateBus _bus;
    private readonly XvfbFixture _xvfb;

    public MenuBarX11Tests(PrivateBus bus, XvfbFixture xvfb)
    {
        _bus = bus;
        _xvfb = xvfb;
    }

    private string? ReadProperty(nuint window, string name)
    {
        var display = Xlib.OpenDisplay(Z(_xvfb.Display!));
        try
        {
            nuint type, count, after;
            int format;
            byte* data;
            var atom = Atom(display, name);
            if (Xlib.GetWindowProperty(display, window, atom, 0, 256, 0, 0, &type, &format, &count, &after, &data) != 0 || data == null || count == 0)
            {
                return null;
            }

            var text = Encoding.ASCII.GetString(data, (int)count);
            Xlib.Free(data);
            return text;
        }
        finally
        {
            Xlib.CloseDisplay(display);
        }
    }

    private static nuint Atom(nint display, string name)
    {
        var b = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* p = b)
        {
            return Xlib.InternAtom(display, p, 0);
        }
    }

    private static byte* Z(string s)
    {
        var b = Encoding.ASCII.GetBytes(s + "\0");
        var p = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)b.Length);
        b.CopyTo(new Span<byte>(p, b.Length));
        return p;
    }

    [Fact]
    public void ThePropertiesAreSetTheRegistrarIsToldAndBothAreTakenBack()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        _bus.RequireBus();
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "x11 menu", Width = 300, Height = 200 });
        var id = (nuint)window.NativeHandle.Window;
        Assert.True(window.CanSetAppMenuAddress);

        using var shell = _bus.Connect();
        using var conn = _bus.Connect();
        // No registrar yet: the typed reason, and the window carries nothing.
        Assert.Equal(GlobalMenuReason.NoMenuHost, LinuxMenuBar.Probe(conn, window).Reason);
        Assert.Null(ReadProperty(id, "_KDE_NET_WM_APPMENU_SERVICE_NAME"));

        var calls = new BlockingCollection<string>();
        shell.Export("/com/canonical/AppMenu/Registrar", new FakeInterface("com.canonical.AppMenu.Registrar", m =>
        {
            calls.Add(m.Member + " " + m.Body[0].GetUInt32() + (m.Member == "RegisterWindow" ? " " + m.Body[1].GetString() : ""));
            return Array.Empty<DBusValue>();
        }));
        shell.RequestName("com.canonical.AppMenu.Registrar");

        using var bar = LinuxMenuBar.Create(conn, window, [new NativeMenu("File", [new TrayMenuItem { Label = "Open" }])]);
        Assert.Equal(conn.UniqueName, ReadProperty(id, "_KDE_NET_WM_APPMENU_SERVICE_NAME"));
        Assert.Equal(bar.ObjectPath, ReadProperty(id, "_KDE_NET_WM_APPMENU_OBJECT_PATH"));
        Assert.True(calls.TryTake(out var reg, 5000));
        Assert.Equal("RegisterWindow " + (uint)id + " " + bar.ObjectPath, reg);

        bar.Dispose();
        Assert.Null(ReadProperty(id, "_KDE_NET_WM_APPMENU_SERVICE_NAME"));
        Assert.Null(ReadProperty(id, "_KDE_NET_WM_APPMENU_OBJECT_PATH"));
        Assert.True(calls.TryTake(out var unreg, 5000));
        Assert.Equal("UnregisterWindow " + (uint)id, unreg);
    }

    [Fact]
    public void ABadAddressIsRefused()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "x11 bad", Width = 300, Height = 200 });
        Assert.Throws<ArgumentException>(() => window.SetAppMenuAddress(":1.2", null));
        Assert.Throws<ArgumentException>(() => window.SetAppMenuAddress("nodots", "/p"));
        Assert.Throws<ArgumentException>(() => window.SetAppMenuAddress(":1.2", "not/absolute"));
    }
}

/// <summary>
/// The menu bar on a Wayland window under a real nested KWin: the compositor is sent the address (the run's Wayland request trace shows it), and a client on the session bus reads the layout and activates an item. Skipped unless a nested compositor is configured.
/// </summary>
[Collection("nested compositor")]
public sealed class MenuBarKwinTests : IClassFixture<NestedKwinFixture>
{
    private const string AppId = "org.example.MenuBarKwin";
    private readonly NestedKwinFixture _kwin;

    public MenuBarKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    [Fact]
    public void TheCompositorIsSentTheAddressAndAClientActivatesAnItem()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 }, "no session bus");
        using var probe = new KwinProbe();
        Assert.SkipUnless(probe.KwinPresent, "the session bus has no KWin");

        // The services a panel's global menu runs: the registrar, and the one KWin watches to learn that menus are shown outside windows.
        using var shell = DBusConnection.ConnectSession();
        shell.Export("/com/canonical/AppMenu/Registrar", new FakeInterface("com.canonical.AppMenu.Registrar", _ => Array.Empty<DBusValue>()));
        shell.Export("/KAppMenu", new FakeInterface("org.kde.kappmenu", _ => Array.Empty<DBusValue>()));
        shell.RequestName("com.canonical.AppMenu.Registrar");
        shell.RequestName("org.kde.kappmenu");

        using var app = _kwin.Connect(serverDecorations: true);
        var window = app.CreateWindow(new WindowOptions { Title = "menu bar", Width = 400, Height = 240, AppId = AppId, SoftwareSurface = true });
        ((WaylandSurfaceWindow)window).Painter = (px, w, h) => Array.Fill(px, 0xFF2D5BA8u);
        window.FillSolid(0xFF2D5BA8);
        Pump.Until(app, _ => probe.HasAppMenu().ContainsKey(AppId), 5000);
        Assert.False(probe.HasAppMenu()[AppId]);
        Assert.True(window.CanSetAppMenuAddress, "KWin offers org_kde_kwin_appmenu_manager");

        using var conn = DBusConnection.ConnectSession();
        var picked = new System.Collections.Concurrent.BlockingCollection<string>();
        using var bar = LinuxMenuBar.Create(conn, window, [new NativeMenu("File", [new TrayMenuItem { Label = "Open", Shortcut = "Ctrl+O", Click = () => picked.Add("open") }])]);
        // KWin counts the window as having a menu only while a program that draws menus outside windows is running (Plasma's menu applet or
        // the titlebar button), which a bare nested session has not got; the address itself is seen in the Wayland request trace of the run.
        Pump.For(app, 300);
        Console.WriteLine("kwin hasApplicationMenu: " + probe.HasAppMenu()[AppId]);
        Assert.Equal((bar.ServiceName, bar.ObjectPath), window.AppMenuAddress);

        // What a panel does with the address: read the layout, then activate an item.
        using var panel = DBusConnection.ConnectSession();
        var layout = panel.Call(bar.ServiceName, bar.ObjectPath, "com.canonical.dbusmenu", "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(-1), DBusValue.FromStrings([])).Body[1];
        var file = layout.Items[2].Items[0].GetVariant();
        Assert.Equal("File", file.Items[1].GetOptions()["label"].GetString());
        var open = file.Items[2].Items[0].GetVariant();
        Assert.Equal("Open", open.Items[1].GetOptions()["label"].GetString());
        panel.Call(bar.ServiceName, bar.ObjectPath, "com.canonical.dbusmenu", "Event", DBusValue.FromInt32(open.Items[0].GetInt32()), DBusValue.FromString("clicked"),
            DBusValue.FromVariant(DBusValue.FromInt32(0)), DBusValue.FromUInt32(0));
        Assert.True(picked.TryTake(out var p, 5000));
        Assert.Equal("open", p);

        bar.Dispose();
        Assert.Null(window.AppMenuAddress);
    }
}
