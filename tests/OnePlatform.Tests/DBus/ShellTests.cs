using System.Collections.Concurrent;
using System.Diagnostics;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

public sealed class SingleInstanceTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public SingleInstanceTests(PrivateBus bus)
    {
        _bus = bus;
    }

    [Fact]
    public void SecondLaunchInAnotherProcessHandsOverItsArguments()
    {
        using var first = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var one = SingleInstance.Acquire(first, "org.example.Notes", new[] { "--first" }, got.Add);
        Assert.True(one.IsPrimary);

        var (code, output) = RunChild("single-instance", _bus.Address!, "org.example.Notes", "--open", "file:///tmp/x.md", "plain");
        Assert.Equal(0, code);
        Assert.Equal("secondary", output.Trim());

        Assert.True(got.TryTake(out var r, 10000));
        Assert.Equal(ActivationKind.Open, r!.Kind);
        Assert.Equal(new[] { "file:///tmp/x.md" }, r.Uris);
        Assert.Equal(new[] { "--open", "file:///tmp/x.md", "plain" }, r.Arguments);

        (code, output) = RunChild("single-instance", _bus.Address!, "org.example.Notes");
        Assert.Equal(0, code);
        Assert.True(got.TryTake(out var r2, 10000));
        Assert.Equal(ActivationKind.Activate, r2!.Kind);
        Assert.Empty(r2.Arguments);
    }

    [Fact]
    public void AfterThePrimaryLeavesAnotherLaunchBecomesPrimary()
    {
        using var a = _bus.Connect();
        var first = SingleInstance.Acquire(a, "org.example.Handover", Array.Empty<string>(), _ => { });
        first.Dispose();
        using var b = _bus.Connect();
        using var second = SingleInstance.Acquire(b, "org.example.Handover", Array.Empty<string>(), _ => { });
        Assert.True(second.IsPrimary);
    }

    [Fact]
    public void ActivateActionIsDelivered()
    {
        using var a = _bus.Connect();
        using var b = _bus.Connect();
        var got = new BlockingCollection<ActivationRequest>();
        using var one = SingleInstance.Acquire(a, "org.example.Actions", Array.Empty<string>(), got.Add);
        b.Call("org.example.Actions", SingleInstance.ObjectPathFor("org.example.Actions"), "org.freedesktop.Application", "ActivateAction",
            DBusValue.FromString("new-window"), DBusValue.FromArray("v", Array.Empty<DBusValue>()), DBusValue.FromEmptyOptions());
        Assert.True(got.TryTake(out var r, 5000));
        Assert.Equal("new-window", r!.Action);
    }

    [Fact]
    public void BadAppIdIsRejected()
    {
        using var a = _bus.Connect();
        Assert.Throws<ArgumentException>(() => SingleInstance.Acquire(a, "nodots", Array.Empty<string>(), _ => { }));
        Assert.Equal("/org/example/My_App", SingleInstance.ObjectPathFor("org.example.My-App"));
    }

    internal static (int Code, string Output) RunChild(params string[] args) => RunChildWithEnvironment(null, args);

    internal static (int Code, string Output) RunChildWithEnvironment(IReadOnlyDictionary<string, string>? environment, params string[] args)
    {
        var path = Environment.ProcessPath!;
        var info = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(path) == "dotnet")
        {
            info.ArgumentList.Add(typeof(SingleInstanceTests).Assembly.Location);
        }

        info.ArgumentList.Add("--dbus-child");
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        foreach (var v in new[] { "DBUS_SESSION_BUS_ADDRESS", "DISPLAY", "WAYLAND_DISPLAY" })
        {
            info.Environment.Remove(v);
        }

        foreach (var (k, v) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[k] = v;
        }

        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(30000), "child did not exit");
        return (p.ExitCode, output + error);
    }

    /// <summary>The child half of the multi-process tests; called from the test app's entry point.</summary>
    internal static int ChildMain(string[] args)
    {
        // args: <mode> <bus address> <app id> [launch arguments...]
        using var c = DBusConnection.Connect(args[1]);
        using var s = SingleInstance.Acquire(c, args[2], args.Skip(3).ToArray(), _ => { });
        Console.WriteLine(s.IsPrimary ? "primary" : "secondary");
        return 0;
    }
}

public sealed class TrayTests : IClassFixture<PrivateBus>
{
    private const string Menu = "com.canonical.dbusmenu";
    private readonly PrivateBus _bus;

    public TrayTests(PrivateBus bus)
    {
        _bus = bus;
    }

    /// <summary>A StatusNotifierWatcher stand-in that records registrations.</summary>
    private sealed class Watcher : IDisposable
    {
        private readonly DBusConnection _c;

        public Watcher(DBusConnection c, string name)
        {
            _c = c;
            Name = name;
            // The object is exported before the name is owned, as a real watcher does: a client told "the watcher is here" calls at once.
            c.Export("/StatusNotifierWatcher", new FakeInterface(name, m =>
            {
                if (m.Member != "RegisterStatusNotifierItem")
                {
                    return null;
                }

                Registered.Add(m.Body[0].GetString());
                return Array.Empty<DBusValue>();
            }));
            c.RequestName(name);
        }

        public string Name { get; }

        public BlockingCollection<string> Registered { get; } = new();

        public void Dispose() => _c.ReleaseName(Name);
    }

    [Fact]
    public async Task NoWatcherIsATypedError()
    {
        using var app = _bus.Connect();
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => TrayIcon.CreateAsync(app, "id", "t", "icon"));
        Assert.Equal("org.kde.StatusNotifierWatcher", e.BusName);
        Assert.Contains("org.kde.StatusNotifierWatcher was not found on the session bus", e.Message);
    }

    [Fact]
    public async Task TheIconCanBeDisposedFromItsOwnMenuClick()
    {
        using var shell = _bus.Connect();
        using var app = _bus.Connect();
        using var host = _bus.Connect();
        using var watcher = new Watcher(shell, "org.kde.StatusNotifierWatcher");
        var tray = await TrayIcon.CreateAsync(app, "notes", "Notes", "icon");
        Assert.True(watcher.Registered.TryTake(out var service, 5000));
        var failed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        tray.SetMenu([new TrayMenuItem { Label = "Quit", Click = () => failed.TrySetResult(Record.Exception(tray.Dispose)) }]);

        var layout = host.Call(service, "/MenuBar", "com.canonical.dbusmenu", "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(-1), DBusValue.FromStrings([])).Body[1];
        var id = layout.Items[2].Items[0].GetVariant().Items[0];
        host.Call(service, "/MenuBar", "com.canonical.dbusmenu", "Event", id, DBusValue.FromString("clicked"), DBusValue.FromVariant(DBusValue.FromInt32(0)), DBusValue.FromUInt32(0));

        Assert.Null(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegistersExposesPropertiesAndAnswersClicks()
    {
        using var shell = _bus.Connect();
        using var app = _bus.Connect();
        using var host = _bus.Connect();
        using var watcher = new Watcher(shell, "org.kde.StatusNotifierWatcher");

        using var tray = await TrayIcon.CreateAsync(app, "notes", "Notes", "notes-icon");
        Assert.True(watcher.Registered.TryTake(out var service, 5000));
        Assert.StartsWith("org.kde.StatusNotifierItem-", service);
        Assert.Equal("org.kde.StatusNotifierWatcher", tray.Watcher);

        // The host reads the item's properties through its bus name.
        var props = host.Call(service, "/StatusNotifierItem", "org.freedesktop.DBus.Properties", "GetAll", DBusValue.FromString("org.kde.StatusNotifierItem")).Body[0].GetOptions();
        Assert.Equal("notes-icon", props["IconName"].GetString());
        Assert.Equal("Notes", props["Title"].GetString());
        Assert.Equal("Active", props["Status"].GetString());
        Assert.Equal("/MenuBar", props["Menu"].GetString());
        Assert.Equal("a(iiay)", props["IconPixmap"].Signature);
        Assert.Empty(props["IconPixmap"].Items);

        var newIcon = new BlockingCollection<DBusMessage>();
        using var sub = host.Subscribe(new DBusMatchRule { Interface = "org.kde.StatusNotifierItem", Member = "NewIcon" }, newIcon.Add);
        tray.SetPixmap(2, 1, new byte[] { 255, 1, 2, 3, 255, 4, 5, 6 });
        Assert.True(newIcon.TryTake(out _, 5000));
        var px = host.Call(service, "/StatusNotifierItem", "org.freedesktop.DBus.Properties", "Get", DBusValue.FromString("org.kde.StatusNotifierItem"), DBusValue.FromString("IconPixmap")).Body[0].GetVariant();
        Assert.Equal(2, px.Items[0].Items[0].GetInt32());
        Assert.Equal(new byte[] { 255, 1, 2, 3, 255, 4, 5, 6 }, px.Items[0].Items[2].GetBytes().ToArray());
        Assert.Throws<ArgumentException>(() => tray.SetPixmap(2, 2, new byte[4]));

        tray.SetToolTip("Notes", "3 unread");
        var tip = host.Call(service, "/StatusNotifierItem", "org.freedesktop.DBus.Properties", "Get", DBusValue.FromString("org.kde.StatusNotifierItem"), DBusValue.FromString("ToolTip")).Body[0].GetVariant();
        Assert.Equal("3 unread", tip.Items[3].GetString());

        var clicks = new BlockingCollection<string>();
        tray.Activated += (x, y) => clicks.Add("activate " + x + "," + y);
        tray.SecondaryActivated += (x, y) => clicks.Add("secondary " + x + "," + y);
        host.Call(service, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "Activate", DBusValue.FromInt32(10), DBusValue.FromInt32(20));
        host.Call(service, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "SecondaryActivate", DBusValue.FromInt32(1), DBusValue.FromInt32(2));
        Assert.True(clicks.TryTake(out var c1, 5000));
        Assert.Equal("activate 10,20", c1);
        Assert.True(clicks.TryTake(out var c2, 5000));
        Assert.Equal("secondary 1,2", c2);
    }

    [Fact]
    public async Task MenuLayoutPropertiesAndClicks()
    {
        using var shell = _bus.Connect();
        using var app = _bus.Connect();
        using var host = _bus.Connect();
        using var watcher = new Watcher(shell, "org.kde.StatusNotifierWatcher");
        using var tray = await TrayIcon.CreateAsync(app, "notes", "Notes", "icon");
        Assert.True(watcher.Registered.TryTake(out var service, 5000));

        var clicked = new BlockingCollection<string>();
        tray.SetMenu(new[]
        {
            new TrayMenuItem { Label = "Open_Notes", Click = () => clicked.Add("open") },
            TrayMenuItem.Separator(),
            new TrayMenuItem { Label = "Mute", Checked = true, Click = () => clicked.Add("mute") },
            new TrayMenuItem { Label = "Disabled", Enabled = false, Click = () => clicked.Add("never") },
            new TrayMenuItem { Label = "More", Children = new[] { new TrayMenuItem { Label = "Inner", IconName = "go-next", Click = () => clicked.Add("inner") } } },
        });

        var layout = host.Call(service, "/MenuBar", Menu, "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(-1), DBusValue.FromStrings(Array.Empty<string>()));
        Assert.Equal("u(ia{sv}av)", layout.BodySignature);
        Assert.True(layout.Body[0].GetUInt32() >= 2);
        var root = layout.Body[1];
        Assert.Equal(0, root.Items[0].GetInt32());
        Assert.Equal("submenu", root.Items[1].GetOptions()["children-display"].GetString());
        var items = root.Items[2].Items.Select(v => v.GetVariant()).ToArray();
        Assert.Equal(5, items.Length);

        var open = items[0].Items[1].GetOptions();
        Assert.Equal("Open__Notes", open["label"].GetString()); // a literal underscore is doubled
        Assert.True(open["enabled"].GetBoolean());
        Assert.Equal("separator", items[1].Items[1].GetOptions()["type"].GetString());
        var mute = items[2].Items[1].GetOptions();
        Assert.Equal("checkmark", mute["toggle-type"].GetString());
        Assert.Equal(1, mute["toggle-state"].GetInt32());
        Assert.False(items[3].Items[1].GetOptions()["enabled"].GetBoolean());
        var more = items[4];
        Assert.Equal("submenu", more.Items[1].GetOptions()["children-display"].GetString());
        var inner = more.Items[2].Items[0].GetVariant();
        Assert.Equal("go-next", inner.Items[1].GetOptions()["icon-name"].GetString());

        // Depth 1 from the root hides the grandchildren; property filtering keeps only what was asked.
        var shallow = host.Call(service, "/MenuBar", Menu, "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(1), DBusValue.FromStrings(new[] { "label" })).Body[1];
        Assert.Empty(shallow.Items[2].Items[4].GetVariant().Items[2].Items);
        Assert.Equal(new[] { "label" }, shallow.Items[2].Items[0].GetVariant().Items[1].GetOptions().Keys.ToArray());

        var group = host.Call(service, "/MenuBar", Menu, "GetGroupProperties", DBusValue.FromArray("i", new[] { DBusValue.FromInt32(items[0].Items[0].GetInt32()) }), DBusValue.FromStrings(Array.Empty<string>())).Body[0];
        Assert.Equal("Open__Notes", group.Items[0].Items[1].GetOptions()["label"].GetString());
        Assert.Equal("Mute", host.Call(service, "/MenuBar", Menu, "GetProperty", DBusValue.FromInt32(items[2].Items[0].GetInt32()), DBusValue.FromString("label")).Body[0].GetVariant().GetString());

        Click(host, service, items[0].Items[0].GetInt32());
        Click(host, service, items[3].Items[0].GetInt32());
        Click(host, service, inner.Items[0].GetInt32());
        Click(host, service, items[2].Items[0].GetInt32());
        Assert.Equal(new[] { "open", "inner", "mute" }, new[] { Take(clicked), Take(clicked), Take(clicked) });
        Assert.Empty(clicked);

        Assert.Throws<DBusErrorException>(() => host.Call(service, "/MenuBar", Menu, "GetLayout", DBusValue.FromInt32(999), DBusValue.FromInt32(-1), DBusValue.FromStrings(Array.Empty<string>())));
        Assert.Equal(3u, host.Call(service, "/MenuBar", "org.freedesktop.DBus.Properties", "Get", DBusValue.FromString(Menu), DBusValue.FromString("Version")).Body[0].GetVariant().GetUInt32());

        // Replacing the menu bumps the revision and signals LayoutUpdated.
        var updated = new BlockingCollection<DBusMessage>();
        using var sub = host.Subscribe(new DBusMatchRule { Interface = Menu, Member = "LayoutUpdated" }, updated.Add);
        tray.SetMenu(new[] { new TrayMenuItem { Label = "Only" } });
        Assert.True(updated.TryTake(out var u, 5000));
        Assert.True(u!.Body[0].GetUInt32() > layout.Body[0].GetUInt32());
    }

    [Fact]
    public async Task PicturesArePublishedAsArgbBytesAtSeveralSizes()
    {
        using var shell = _bus.Connect();
        using var app = _bus.Connect();
        using var host = _bus.Connect();
        using var watcher = new Watcher(shell, "org.kde.StatusNotifierWatcher");

        // A 64x64 square: left half opaque red, right half half-transparent blue.
        var rgba = new byte[64 * 64 * 4];
        for (var i = 0; i < 64 * 64; i++)
        {
            var left = i % 64 < 32;
            (rgba[i * 4], rgba[(i * 4) + 1], rgba[(i * 4) + 2], rgba[(i * 4) + 3]) = left ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)128);
        }

        using var tray = await TrayIcon.CreateAsync(app, "pix", "Pix", new[] { new IconImage(64, 64, rgba) });
        Assert.True(watcher.Registered.TryTake(out var service, 5000));
        var props = host.Call(service, "/StatusNotifierItem", "org.freedesktop.DBus.Properties", "GetAll", DBusValue.FromString("org.kde.StatusNotifierItem")).Body[0].GetOptions();

        // No themed name when none was given, so the host has only the pictures to draw.
        Assert.Equal("", props["IconName"].GetString());
        var sizes = props["IconPixmap"].Items.Select(p => p.Items[0].GetInt32()).ToArray();
        Assert.Equal(new[] { 16, 22, 24, 32, 48, 64 }, sizes);
        foreach (var p in props["IconPixmap"].Items)
        {
            var w = p.Items[0].GetInt32();
            Assert.Equal(w, p.Items[1].GetInt32());
            var bytes = p.Items[2].GetBytes().ToArray();
            Assert.Equal(w * w * 4, bytes.Length);

            // Network byte order: alpha, red, green, blue.
            Assert.Equal(new byte[] { 255, 255, 0, 0 }, bytes[..4]);
            var lastPixel = bytes[^4..];
            Assert.Equal(new byte[] { 128, 0, 0, 255 }, lastPixel);
        }

        // A change is announced, and a themed name can ride along.
        var newIcon = new BlockingCollection<DBusMessage>();
        using var sub = host.Subscribe(new DBusMatchRule { Interface = "org.kde.StatusNotifierItem", Member = "NewIcon" }, newIcon.Add);
        tray.SetIcon(new[] { new IconImage(16, 16, new byte[16 * 16 * 4]), new IconImage(32, 32, new byte[32 * 32 * 4]) }, "notes");
        Assert.True(newIcon.TryTake(out _, 5000));
        var after = host.Call(service, "/StatusNotifierItem", "org.freedesktop.DBus.Properties", "GetAll", DBusValue.FromString("org.kde.StatusNotifierItem")).Body[0].GetOptions();
        Assert.Equal("notes", after["IconName"].GetString());
        Assert.Equal(new[] { 16, 32 }, after["IconPixmap"].Items.Select(p => p.Items[0].GetInt32()).ToArray());
        Assert.Throws<ArgumentException>(() => tray.SetIcon(Array.Empty<IconImage>()));
    }

    [Fact]
    public async Task ReRegistersWhenTheWatcherRestarts()
    {
        using var shell = _bus.Connect();
        using var app = _bus.Connect();
        var w1 = new Watcher(shell, "org.kde.StatusNotifierWatcher");
        using var tray = await TrayIcon.CreateAsync(app, "notes", "Notes", "icon");
        Assert.True(w1.Registered.TryTake(out _, 5000));
        w1.Dispose();

        using var shell2 = _bus.Connect();
        using var w2 = new Watcher(shell2, "org.kde.StatusNotifierWatcher");
        Assert.True(w2.Registered.TryTake(out var again, 10000));
        Assert.StartsWith("org.kde.StatusNotifierItem-", again);
    }

    private static void Click(DBusConnection host, string service, int id) =>
        host.Call(service, "/MenuBar", Menu, "Event", DBusValue.FromInt32(id), DBusValue.FromString("clicked"), DBusValue.FromVariant(DBusValue.FromInt32(0)), DBusValue.FromUInt32(0));

    private static string Take(BlockingCollection<string> q) => q.TryTake(out var s, 5000) ? s! : "<timeout>";
}
