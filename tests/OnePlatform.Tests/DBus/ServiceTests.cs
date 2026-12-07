using System.Collections.Concurrent;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

public sealed class PortalTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public PortalTests(PrivateBus bus)
    {
        _bus = bus;
    }

    [Fact]
    public async Task MissingPortalIsATypedErrorNamingTheInterface()
    {
        using var app = _bus.Connect();
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => GlobalShortcutsSession.CreateAsync(app));
        Assert.Equal("org.freedesktop.portal.GlobalShortcuts", e.Interface);
        Assert.Equal("org.freedesktop.portal.Desktop", e.BusName);
        Assert.IsType<DBusServiceUnavailableException>(e.InnerException);
        Assert.Contains("org.freedesktop.portal.GlobalShortcuts was not found on the session bus", e.Message);
        Assert.False(await GlobalShortcutsSession.IsAvailableAsync(app));

        // The file chooser names what was expected and what provides it, as a ShellUnavailableException like the rest of the shell.
        var chooser = new FileChooserPortal(app);
        Assert.False(await chooser.IsAvailableAsync());
        foreach (var call in new Func<Task>[]
        {
            () => chooser.OpenFileAsync(new FileChooserOptions()),
            () => chooser.OpenFolderAsync(new FileChooserOptions()),
            () => chooser.SaveFileAsync(new FileChooserOptions()),
        })
        {
            var c = await Assert.ThrowsAsync<PortalUnavailableException>(call);
            Assert.IsAssignableFrom<ShellUnavailableException>(c);
            Assert.Equal("File chooser", c.Service);
            Assert.Equal("org.freedesktop.portal.FileChooser", c.Interface);
            Assert.Contains("org.freedesktop.portal.FileChooser was not found on the session bus", c.Message);
            Assert.Contains("xdg-desktop-portal-gtk", c.Message);
            Assert.Contains("xdg-desktop-portal-kde", c.Message);
        }

        var shots = new ScreenshotPortal(app);
        Assert.False(await shots.IsAvailableAsync());
        await Assert.ThrowsAsync<PortalUnavailableException>(() => shots.TakeAsync());
    }

    [Fact]
    public async Task APortalThatHasTheFileChooserIsAvailable()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => new() { ["uris"] = DBusValue.FromStrings(new[] { "file:///tmp/a" }) });
        Assert.True(await new FileChooserPortal(app).IsAvailableAsync());
    }

    // A portal frontend built without a backend's interface answers a property read with InvalidArgs, "No such interface".
    private sealed class AbsentInterface : DBusInterfaceHandler
    {
        public AbsentInterface(string name) : base(name)
        {
        }

        public override DBusValue[]? HandleMethodCall(DBusMessage message) => null;

        public override DBusValue? GetProperty(string name) =>
            throw new DBusErrorException("org.freedesktop.DBus.Error.InvalidArgs", "No such interface \u201c" + InterfaceName + "\u201d");

        public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() => new Dictionary<string, DBusValue>();
    }

    [Fact]
    public async Task AnInterfaceTheFrontendAnswersWithNoSuchInterfaceIsUnavailable()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        desk.RequestName(FakePortal.Service);
        desk.Export(FakePortal.Path, new AbsentInterface("org.freedesktop.portal.Screenshot"));
        desk.Export(FakePortal.Path, new AbsentInterface("org.freedesktop.portal.GlobalShortcuts"));
        var shot = await Assert.ThrowsAsync<PortalUnavailableException>(() => new ScreenshotPortal(app).TakeAsync());
        Assert.Equal("org.freedesktop.portal.Screenshot", shot.Interface);
        var keys = await Assert.ThrowsAsync<PortalUnavailableException>(() => GlobalShortcutsSession.CreateAsync(app));
        Assert.Equal("org.freedesktop.portal.GlobalShortcuts", keys.Interface);
        desk.ReleaseName(FakePortal.Service);
    }

    [Fact]
    public async Task AFileChooserWithNoParentSendsAnEmptyParentWindow()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => new() { ["uris"] = DBusValue.FromStrings(new[] { "file:///tmp/a" }) });
        await new FileChooserPortal(app).OpenFileAsync(new FileChooserOptions { Title = "Only a title", ParentWindow = null });
        var call = portal.Calls.Last(c => c.Member == "OpenFile");
        Assert.Equal("", call.Body[0].GetString());
        Assert.Equal("Only a title", call.Body[1].GetString());
    }

    [Fact]
    public async Task PortalWithoutTheInterfaceIsReportedPerInterface()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Add("org.freedesktop.portal.Screenshot", _ => null);
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => GlobalShortcutsSession.CreateAsync(app));
        Assert.Equal("org.freedesktop.portal.GlobalShortcuts", e.Interface);
    }

    [Fact]
    public async Task AppIdIsRegisteredBeforeTheFirstPortalCall()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Add("org.freedesktop.host.portal.Registry", _ => Array.Empty<DBusValue>());
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => new() { ["uris"] = DBusValue.FromStrings(new[] { "file:///tmp/a" }) });
        app.PortalAppId = "org.example.App";

        await new FileChooserPortal(app).OpenFileAsync(new FileChooserOptions());
        await new FileChooserPortal(app).OpenFileAsync(new FileChooserOptions());

        var register = portal.Calls.Where(c => c.Member == "Register").ToList();
        Assert.Single(register);
        Assert.Equal("sa{sv}", register[0].BodySignature);
        Assert.Equal("org.example.App", register[0].Body[0].GetString());
        Assert.Equal("Register", portal.Calls[0].Member);
        Assert.Equal(PortalRegistrationState.Registered, app.PortalRegistration.State);
    }

    [Fact]
    public async Task MissingRegistryFallsBackAndTheAppIdRefusalSaysWhatIsMissing()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        const string Iface = "org.freedesktop.portal.GlobalShortcuts";
        portal.Add(Iface, m => m.Member == "CreateSession"
            ? throw new DBusErrorException("org.freedesktop.portal.Error.NotAllowed", "An app id is required")
            : null);
        app.PortalAppId = "org.example.App";

        var e = await Assert.ThrowsAsync<PortalAppIdRequiredException>(() => GlobalShortcutsSession.CreateAsync(app));
        Assert.Equal(PortalRegistrationState.Unavailable, app.PortalRegistration.State);
        Assert.Contains("org.freedesktop.host.portal.Registry", e.Message, StringComparison.Ordinal);
        Assert.Contains("registering 'org.example.App' was not possible", e.Message, StringComparison.Ordinal);
        Assert.IsType<DBusErrorException>(e.InnerException);
    }

    [Fact]
    public async Task NoAppIdMeansNoRegistration()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => new() { ["uris"] = DBusValue.FromStrings(new[] { "file:///tmp/a" }) });
        await new FileChooserPortal(app).OpenFileAsync(new FileChooserOptions());
        Assert.DoesNotContain(portal.Calls, c => c.Member == "Register");
        Assert.Equal(PortalRegistrationState.NotRequested, app.PortalRegistration.State);
    }

    [Fact]
    public void HiddenDesktopEntryIsWrittenOnceAndNeverOverwritten()
    {
        var home = Directory.CreateTempSubdirectory("u68-entry").FullName;
        try
        {
            Assert.True(OnePlatform.Shell.DesktopEntry.EnsureHidden("org.example.App", "Example", home, "/nonexistent"));
            var file = Path.Combine(home, "applications", "org.example.App.desktop");
            var text = File.ReadAllText(file);
            Assert.Contains("NoDisplay=true", text, StringComparison.Ordinal);
            Assert.Contains("Name=Example", text, StringComparison.Ordinal);
            File.WriteAllText(file, "mine");
            Assert.False(OnePlatform.Shell.DesktopEntry.EnsureHidden("org.example.App", "Example", home, "/nonexistent"));
            Assert.Equal("mine", File.ReadAllText(file));
            Assert.Throws<ArgumentException>(() => OnePlatform.Shell.DesktopEntry.EnsureHidden("../evil", "x", home, "/nonexistent"));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public async Task FileChooserOpensSavesAndPicksFolders()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Results = new() { ["uris"] = DBusValue.FromStrings(new[] { "file:///tmp/a%20b.txt", "file:///tmp/c.txt" }) };
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => portal.Results);
        portal.AddRequest("org.freedesktop.portal.FileChooser", "SaveFile", _ => portal.Results);

        var chooser = new FileChooserPortal(app);
        var png = new FileFilter { Name = "Images", Globs = new[] { "*.png" }, MimeTypes = new[] { "image/jpeg" } };
        var open = await chooser.OpenFileAsync(new FileChooserOptions { Title = "Pick", Multiple = true, Filters = new[] { png }, CurrentFilter = png, CurrentFolder = "/tmp", AcceptLabel = "Go" });
        Assert.False(open.Cancelled);
        Assert.Equal(new[] { "/tmp/a b.txt", "/tmp/c.txt" }, open.Paths);

        var call = portal.Calls.Last(c => c.Member == "OpenFile");
        Assert.Equal("ssa{sv}", call.BodySignature);
        Assert.Equal("Pick", call.Body[1].GetString());
        var opts = call.Body[2].GetOptions();
        Assert.True(opts["multiple"].GetBoolean());
        Assert.False(opts["directory"].GetBoolean());
        Assert.Equal("a(sa(us))", opts["filters"].Signature);
        var f = opts["filters"].Items[0];
        Assert.Equal("Images", f.Items[0].GetString());
        Assert.Equal(2, f.Items[1].Items.Count);
        Assert.Equal("(sa(us))", opts["current_filter"].Signature);
        Assert.Equal(new byte[] { (byte)'/', (byte)'t', (byte)'m', (byte)'p', 0 }, opts["current_folder"].GetBytes().ToArray());

        await chooser.OpenFolderAsync(new FileChooserOptions());
        Assert.True(portal.Calls.Last(c => c.Member == "OpenFile").Body[2].GetOptions()["directory"].GetBoolean());

        await chooser.SaveFileAsync(new FileChooserOptions { CurrentName = "x.txt" });
        var save = portal.Calls.Last(c => c.Member == "SaveFile").Body[2].GetOptions();
        Assert.Equal("x.txt", save["current_name"].GetString());
        Assert.False(save.ContainsKey("multiple"));
    }

    [Fact]
    public async Task UserCancelIsAResultAndTokenCancelClosesTheRequest()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => new());
        var chooser = new FileChooserPortal(app);

        portal.ResponseCode = 1;
        var r = await chooser.OpenFileAsync(new FileChooserOptions());
        Assert.True(r.Cancelled);
        Assert.Empty(r.Uris);

        portal.ResponseCode = 2;
        await Assert.ThrowsAsync<DBusException>(() => chooser.OpenFileAsync(new FileChooserOptions()));

        portal.ResponseCode = 0;
        portal.Hold = true;
        using var cts = new CancellationTokenSource();
        var pending = chooser.OpenFileAsync(new FileChooserOptions(), cts.Token);
        await Task.Delay(300);
        Assert.False(pending.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(portal.Closed.Wait(5000), "the portal should have received Request.Close");
        Assert.Single(portal.ClosedRequests);
    }

    [Fact]
    public async Task ScreenshotReturnsTheUri()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Results = new() { ["uri"] = DBusValue.FromString("file:///tmp/shot.png") };
        portal.AddRequest("org.freedesktop.portal.Screenshot", "Screenshot", _ => portal.Results);
        var shot = new ScreenshotPortal(app);
        Assert.Equal("file:///tmp/shot.png", await shot.TakeAsync(interactive: true));
        Assert.True(portal.Calls[^1].Body[1].GetOptions()["interactive"].GetBoolean());
        portal.ResponseCode = 1;
        Assert.Null(await shot.TakeAsync());
    }

    [Fact]
    public async Task GlobalShortcutsCreateBindAndReceiveSignals()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        const string Iface = "org.freedesktop.portal.GlobalShortcuts";
        const string Session = "/org/freedesktop/portal/desktop/session/x/s1";
        portal.AddRequest(Iface, "CreateSession", _ => new() { ["session_handle"] = DBusValue.FromString(Session) });
        portal.Results = new();
        // BindShortcuts answers with the shortcuts plus the trigger the "user" picked.
        portal.AddRequest(Iface, "BindShortcuts", m => new()
        {
            ["shortcuts"] = DBusValue.FromArray("(sa{sv})", m.Body[1].Items.Select(s => DBusValue.FromStruct(s.Items[0],
                DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("description", s.Items[1].GetOptions()["description"]), new("trigger_description", DBusValue.FromString("Press Ctrl+Alt+R")) })))),
        });

        using var session = await GlobalShortcutsSession.CreateAsync(app);
        Assert.Equal(Session, session.Handle);
        var bound = await session.BindAsync(new[] { new GlobalShortcut { Id = "rec", Description = "Record", PreferredTrigger = "CTRL+ALT+r" } });
        Assert.Equal("rec", bound[0].Id);
        Assert.Equal("Press Ctrl+Alt+R", bound[0].TriggerDescription);
        var sent = portal.Calls.Last(c => c.Member == "BindShortcuts");
        Assert.Equal("oa(sa{sv})sa{sv}", sent.BodySignature);
        Assert.Equal("CTRL+ALT+r", sent.Body[1].Items[0].Items[1].GetOptions()["preferred_trigger"].GetString());

        var events = new BlockingCollection<string>();
        session.Activated += (id, t) => events.Add("down " + id + " " + t);
        session.Deactivated += (id, t) => events.Add("up " + id + " " + t);
        portal.EmitSignal(Iface, "Activated", DBusValue.FromObjectPath(Session), DBusValue.FromString("rec"), DBusValue.FromUInt64(1234), DBusValue.FromEmptyOptions());
        portal.EmitSignal(Iface, "Activated", DBusValue.FromObjectPath("/other/session"), DBusValue.FromString("zzz"), DBusValue.FromUInt64(1), DBusValue.FromEmptyOptions());
        portal.EmitSignal(Iface, "Deactivated", DBusValue.FromObjectPath(Session), DBusValue.FromString("rec"), DBusValue.FromUInt64(1300), DBusValue.FromEmptyOptions());
        Assert.True(events.TryTake(out var e1, 5000));
        Assert.Equal("down rec 1234", e1);
        Assert.True(events.TryTake(out var e2, 5000));
        Assert.Equal("up rec 1300", e2);
    }
}

public sealed class NotificationTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public NotificationTests(PrivateBus bus)
    {
        _bus = bus;
    }

    [Fact]
    public async Task PortalIsPreferredAndActionsComeBack()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Add("org.freedesktop.portal.Notification", _ => Array.Empty<DBusValue>());
        using var svc = await NotificationService.CreateAsync(app, "Test");
        Assert.Equal(NotificationBackend.Portal, svc.Backend);

        await svc.ShowAsync(new DesktopNotification
        {
            Id = "n1", Title = "Hello", Body = "World", IconName = "dialog-information", DefaultAction = "open", Priority = NotificationPriority.High,
            Buttons = new[] { new NotificationButton("Reply", "reply") },
        });
        var call = portal.Calls.Last(c => c.Member == "AddNotification");
        Assert.Equal("sa{sv}", call.BodySignature);
        Assert.Equal("n1", call.Body[0].GetString());
        var d = call.Body[1].GetOptions();
        Assert.Equal("Hello", d["title"].GetString());
        Assert.Equal("high", d["priority"].GetString());
        Assert.Equal("(sv)", d["icon"].Signature);
        Assert.Equal("reply", d["buttons"].Items[0].GetOptions()["action"].GetString());

        var got = new BlockingCollection<(string, string)>();
        svc.ActionInvoked += (id, action) => got.Add((id, action));
        portal.EmitSignal("org.freedesktop.portal.Notification", "ActionInvoked", DBusValue.FromString("n1"), DBusValue.FromString("reply"), DBusValue.FromArray("v", Array.Empty<DBusValue>()));
        Assert.True(got.TryTake(out var a, 5000));
        Assert.Equal(("n1", "reply"), a);

        await svc.CloseAsync("n1");
        Assert.Contains(portal.Calls, c => c.Member == "RemoveNotification");
    }

    [Fact]
    public async Task ANotificationWithOnlyAnIdAndATitleIsShownWithTheOtherKeysLeftOut()
    {
        using var desk = _bus.Connect();
        using var app = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Add("org.freedesktop.portal.Notification", _ => Array.Empty<DBusValue>());
        using var svc = await NotificationService.CreateAsync(app, "Test");
        await svc.ShowAsync(new DesktopNotification { Id = "t", Title = "Just a title", Body = null, IconName = null, DefaultAction = null });
        var d = portal.Calls.Last(c => c.Member == "AddNotification").Body[1].GetOptions();
        Assert.Equal("Just a title", d["title"].GetString());
        Assert.False(d.ContainsKey("body"));
        Assert.False(d.ContainsKey("icon"));
        Assert.False(d.ContainsKey("default-action"));
    }

    [Fact]
    public async Task FallsBackToTheFreedesktopServer()
    {
        using var server = _bus.Connect();
        using var app = _bus.Connect();
        server.RequestName("org.freedesktop.Notifications");
        var calls = new List<DBusMessage>();
        uint next = 10;
        server.Export("/org/freedesktop/Notifications", new FakeInterface("org.freedesktop.Notifications", m =>
        {
            calls.Add(m);
            return m.Member switch
            {
                "Notify" => new[] { DBusValue.FromUInt32(m.Body[1].GetUInt32() != 0 ? m.Body[1].GetUInt32() : next++) },
                "CloseNotification" => Array.Empty<DBusValue>(),
                _ => null,
            };
        }));

        using var svc = await NotificationService.CreateAsync(app, "Test App");
        Assert.Equal(NotificationBackend.FreedesktopNotifications, svc.Backend);
        await svc.ShowAsync(new DesktopNotification { Id = "a", Title = "T", Body = "B", DefaultAction = "open", Buttons = new[] { new NotificationButton("Go", "go") } });
        var notify = calls.Single(c => c.Member == "Notify");
        Assert.Equal("susssasa{sv}i", notify.BodySignature);
        Assert.Equal("Test App", notify.Body[0].GetString());
        Assert.Equal(new[] { "open", "", "go", "Go" }, notify.Body[5].GetStrings());

        var got = new BlockingCollection<(string, string)>();
        svc.ActionInvoked += (id, action) => got.Add((id, action));
        server.EmitSignal("/org/freedesktop/Notifications", "org.freedesktop.Notifications", "ActionInvoked", DBusValue.FromUInt32(10), DBusValue.FromString("go"));
        Assert.True(got.TryTake(out var a, 5000));
        Assert.Equal(("a", "go"), a);

        await svc.ShowAsync(new DesktopNotification { Id = "a", Title = "T2" });
        Assert.Equal(10u, calls.Last(c => c.Member == "Notify").Body[1].GetUInt32());
        await svc.CloseAsync("a");
        Assert.Equal(10u, calls.Last(c => c.Member == "CloseNotification").Body[0].GetUInt32());
    }

    [Fact]
    public async Task NoServiceAtAllNamesBoth()
    {
        using var app = _bus.Connect();
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => NotificationService.CreateAsync(app, "x"));
        Assert.Equal("org.freedesktop.Notifications", e.Interface);
        Assert.IsType<DBusServiceUnavailableException>(e.InnerException);
        Assert.Contains("org.freedesktop.portal.Notification", e.InnerException!.Message);
    }
}
