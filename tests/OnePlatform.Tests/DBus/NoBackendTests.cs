using System.Diagnostics;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// A portal frontend with no backend accepts a request and never answers it, which looks the same as a dialog nobody has closed yet.
/// The calls fail with the typed error because no backend exists, not because a timer ran out; a dialog that is up is waited for.
/// </summary>
public sealed class NoBackendTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public NoBackendTests(PrivateBus bus)
    {
        _bus = bus;
    }

    private static FakePortal Frontend(DBusConnection desk, bool backend)
    {
        var portal = new FakePortal(desk, backend) { Hold = true };
        portal.AddRequest("org.freedesktop.portal.FileChooser", "OpenFile", _ => new());
        portal.AddRequest("org.freedesktop.portal.FileChooser", "SaveFile", _ => new());
        portal.AddRequest("org.freedesktop.portal.Screenshot", "Screenshot", _ => new());
        portal.AddRequest("org.freedesktop.portal.GlobalShortcuts", "CreateSession", _ => new());
        return portal;
    }

    [Fact]
    public async Task EveryPortalCallFailsTypedAtOnceWhenTheFrontendHasNoBackend()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = Frontend(desk, backend: false);
        using var app = _bus.Connect();

        var chooser = new FileChooserPortal(app);
        Assert.False(await chooser.IsAvailableAsync());
        Assert.False(await new ScreenshotPortal(app).IsAvailableAsync());
        Assert.False(await GlobalShortcutsSession.IsAvailableAsync(app));

        var clock = Stopwatch.StartNew();
        foreach (var (call, feature, iface) in new (Func<Task>, string, string)[]
        {
            (() => chooser.OpenFileAsync(new FileChooserOptions()), "File chooser", "org.freedesktop.portal.FileChooser"),
            (() => chooser.OpenFolderAsync(new FileChooserOptions()), "File chooser", "org.freedesktop.portal.FileChooser"),
            (() => chooser.SaveFileAsync(new FileChooserOptions()), "File chooser", "org.freedesktop.portal.FileChooser"),
            (() => new ScreenshotPortal(app).TakeAsync(), "Screenshot", "org.freedesktop.portal.Screenshot"),
            (() => GlobalShortcutsSession.CreateAsync(app), "Global shortcuts", "org.freedesktop.portal.GlobalShortcuts"),
        })
        {
            var e = await Assert.ThrowsAsync<PortalUnavailableException>(call);
            Assert.Equal(feature, e.Service);
            Assert.Equal(iface, e.Interface);
            Assert.Contains("no portal backend", e.Message);
            Assert.Contains("org.freedesktop.impl.portal.desktop.*", e.Message);
            Assert.Contains("xdg-desktop-portal-kde", e.Message);
        }

        Assert.InRange(clock.ElapsedMilliseconds, 0, 3000);
        Assert.DoesNotContain(portal.Calls, m => m.Member is "OpenFile" or "SaveFile" or "Screenshot" or "CreateSession");
    }

    [Fact]
    public async Task ADialogThatIsUpIsWaitedForPastEveryBoundAndCancelClosesIt()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = Frontend(desk, backend: true);
        using var app = _bus.Connect();
        app.PortalProbeTimeout = TimeSpan.FromMilliseconds(200);
        app.PortalHandleTimeout = TimeSpan.FromMilliseconds(200);

        using var cancel = new CancellationTokenSource();
        var open = new FileChooserPortal(app).OpenFileAsync(new FileChooserOptions(), cancel.Token);
        await Task.Delay(1500);
        Assert.False(open.IsCompleted, "a request the user has not answered must not time out");

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
        Assert.True(portal.Closed.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ANotificationFallsBackToTheNotificationServerWhenThePortalHasNoBackend()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk, withBackend: false);
        portal.Add("org.freedesktop.portal.Notification", _ => Array.Empty<DBusValue>());
        using var app = _bus.Connect();

        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => NotificationService.CreateAsync(app, "probe"));
        Assert.Equal("org.freedesktop.Notifications", e.Interface);
        Assert.IsType<DBusServiceUnavailableException>(e.InnerException);
    }
}
