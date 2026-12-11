using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// Every portal call turns the bus errors that mean "this service is not there" into the typed <see cref="ShellUnavailableException"/>, whichever
/// way the bus says it: the name has no owner, activation failed, nobody replied, the interface or the method is unknown.
/// </summary>
public sealed class PortalErrorKindTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public PortalErrorKindTests(PrivateBus bus) => _bus = bus;

    private sealed class Failing(string iface, string error) : DBusInterfaceHandler(iface)
    {
        public override DBusValue[]? HandleMethodCall(DBusMessage message) => throw new DBusErrorException(error, "the stand-in fails every call");

        public override DBusValue? GetProperty(string name) => throw new DBusErrorException(error, "the stand-in fails every call");
    }

    public static TheoryData<string> Kinds() => new()
    {
        "none",
        "org.freedesktop.DBus.Error.ServiceUnknown",
        "org.freedesktop.DBus.Error.Spawn.ExecFailed",
        "org.freedesktop.DBus.Error.Spawn.ServiceNotFound",
        "org.freedesktop.DBus.Error.NoReply",
        "org.freedesktop.DBus.Error.UnknownInterface",
        "org.freedesktop.DBus.Error.UnknownMethod",
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task EveryPortalCallIsTypedWhateverTheBusSays(string kind)
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        if (kind != "none")
        {
            desk.RequestName(Portal.Service);
            foreach (var i in new[]
            {
                "org.freedesktop.portal.OpenURI", "org.freedesktop.portal.FileChooser", "org.freedesktop.portal.Screenshot",
                "org.freedesktop.portal.GlobalShortcuts", "org.freedesktop.portal.Notification", "org.freedesktop.host.portal.Registry",
            })
            {
                desk.Export(Portal.Path, new Failing(i, kind));
            }
        }

        using var app = _bus.Connect();
        app.PortalProbeTimeout = TimeSpan.FromSeconds(3);
        app.PortalHandleTimeout = TimeSpan.FromSeconds(3);
        var chooser = new FileChooserPortal(app);
        var calls = new (string Name, Func<Task> Call)[]
        {
            ("OpenURI", () => Task.Run(() => OpenUrlShell.OpenWithPortal("https://example.com/", _bus.Address, TimeSpan.FromSeconds(5)))),
            ("FileChooser", () => chooser.OpenFileAsync(new FileChooserOptions())),
            ("Screenshot", () => new ScreenshotPortal(app).TakeAsync()),
            ("GlobalShortcuts", () => GlobalShortcutsSession.CreateAsync(app)),
            ("Notification", async () => (await NotificationService.CreateAsync(app, "kind-test")).Dispose()),
        };
        foreach (var (name, call) in calls)
        {
            Exception? failure = null;
            try
            {
                await call();
            }
            catch (Exception e)
            {
                failure = e;
            }

            Assert.True(failure is ShellUnavailableException, $"{name} with '{kind}' threw {failure?.GetType().Name}: {failure?.Message}");
        }
    }
}
