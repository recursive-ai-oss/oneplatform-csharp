using System.Diagnostics;
using OnePlatform.DBus;
using OnePlatform.Printing;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// A portal frontend that is on the bus while its backend is dead answers some calls and never the rest. Callers get the typed
/// "not available" error within the bound, not after the bus's 25 s.
/// </summary>
public sealed class DeadBackendTests : IClassFixture<PrivateBus>, IClassFixture<XvfbFixture>
{
    private const string PrintIface = "org.freedesktop.portal.Print";
    private readonly PrivateBus _bus;
    private readonly XvfbFixture _xvfb;

    public DeadBackendTests(PrivateBus bus, XvfbFixture xvfb)
    {
        _bus = bus;
        _xvfb = xvfb;
    }

    [Fact]
    public async Task ARequestTheBackendNeverAnswersFailsTypedWithinTheBoundAndThenAtOnce()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk);
        using var release = new ManualResetEventSlim();
        portal.Add(PrintIface, m =>
        {
            if (m.Member == "PreparePrint")
            {
                release.Wait(TimeSpan.FromSeconds(20));
            }

            return null;
        });
        using var app = _bus.Connect();
        app.PortalHandleTimeout = TimeSpan.FromMilliseconds(600);

        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => PortalPrint.ShowDialogAsync(app, new PrintDialogOptions(), CancellationToken.None));
        var first = clock.ElapsedMilliseconds;
        Assert.Contains("did not answer within 0.6 seconds", e.Message);
        Assert.Equal(PrintIface, e.Interface);
        Assert.InRange(first, 500, 4000);

        // The connection remembers: the next call does not wait again.
        clock.Restart();
        await Assert.ThrowsAsync<PortalUnavailableException>(() => PortalPrint.ShowDialogAsync(app, new PrintDialogOptions(), CancellationToken.None));
        Assert.InRange(clock.ElapsedMilliseconds, 0, 300);
        release.Set();
    }

    [Fact]
    public async Task AFrontendBusyWithADialogIsWaitedForWhileItsBackendIsAlive()
    {
        // The frontend takes its calls one at a time, so while the user has a backend's dialog (a permission prompt) open it answers nothing,
        // although the backend itself is running and answers Ping. That is busy, not dead: the call must complete after the dialog.
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk, withBackend: false);
        using var backend = _bus.Connect();
        backend.RequestName(FakePortal.BackendName);
        portal.AddRequest(PrintIface, "PreparePrint", m =>
        {
            Thread.Sleep(1500);
            return new() { ["settings"] = DBusValue.FromArray("{sv}", []), ["page-setup"] = DBusValue.FromOptions([]), ["token"] = DBusValue.FromUInt32(1) };
        });
        using var app = _bus.Connect();
        app.PortalHandleTimeout = TimeSpan.FromMilliseconds(400);

        var clock = Stopwatch.StartNew();
        var result = await PortalPrint.ShowDialogAsync(app, new PrintDialogOptions(), CancellationToken.None);
        Assert.NotNull(result);
        Assert.InRange(clock.ElapsedMilliseconds, 1400, 8000);
        Assert.Null(app.PortalDead);
    }

    [Fact]
    public async Task ABusyFrontendWaitIsStillCancelable()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk, withBackend: false);
        using var backend = _bus.Connect();
        backend.RequestName(FakePortal.BackendName);
        using var release = new ManualResetEventSlim();
        portal.AddRequest(PrintIface, "PreparePrint", m =>
        {
            release.Wait(TimeSpan.FromSeconds(20));
            return new() { ["settings"] = DBusValue.FromArray("{sv}", []), ["page-setup"] = DBusValue.FromOptions([]), ["token"] = DBusValue.FromUInt32(1) };
        });
        using var app = _bus.Connect();
        app.PortalHandleTimeout = TimeSpan.FromMilliseconds(300);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PortalPrint.ShowDialogAsync(app, new PrintDialogOptions(), cts.Token));
        release.Set();
    }

    [Fact]
    public async Task APortalThatNeverAnswersRegistrationIsReportedUnavailableWithinTheBound()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk);
        using var release = new ManualResetEventSlim();
        portal.Add("org.freedesktop.host.portal.Registry", m =>
        {
            release.Wait(TimeSpan.FromSeconds(20));
            return null;
        });
        portal.Add(PrintIface, _ => null);
        using var app = _bus.Connect();
        app.PortalAppId = "org.example.Dead";
        app.PortalProbeTimeout = TimeSpan.FromMilliseconds(500);

        var clock = Stopwatch.StartNew();
        await Portal.EnsureRegisteredAsync(app);
        Assert.InRange(clock.ElapsedMilliseconds, 400, 4000);
        Assert.Equal(PortalRegistrationState.Unavailable, app.PortalRegistration.State);
        Assert.Contains("did not answer within 0.5 seconds", app.PortalRegistration.Note);
        release.Set();
    }

    [Fact]
    public async Task ThePrintDialogIsGivenTheWindowsPortalParent()
    {
        _bus.RequireBus();
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk);
        string? parent = null;
        portal.AddRequest(PrintIface, "PreparePrint", m =>
        {
            parent = m.Body[0].GetString();
            return new() { ["settings"] = DBusValue.FromArray("{sv}", []), ["page-setup"] = DBusValue.FromOptions([]), ["token"] = DBusValue.FromUInt32(1) };
        });
        using var platform = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = platform.CreateWindow(new WindowOptions { Width = 100, Height = 80 });
        using var app = _bus.Connect();
        using var service = new PrintService(bus: app);

        _ = await service.ShowDialogAsync(new PrintDialogOptions { Window = window });
        Assert.Equal(window.GetPortalParent(), parent);
        Assert.StartsWith("x11:", parent, StringComparison.Ordinal);
    }
}
