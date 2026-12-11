using System.Diagnostics;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// A portal frontend that is on the bus while its backend is dead answers some calls and never the rest. Callers get the typed
/// "not available" error within the bound, not after the bus's 25 s.
/// </summary>
public sealed class DeadBackendTests : IClassFixture<PrivateBus>, IClassFixture<XvfbFixture>
{
    private const string PrintIface = "org.freedesktop.portal.FileChooser";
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
            if (m.Member == "OpenFile")
            {
                release.Wait(TimeSpan.FromSeconds(20));
            }

            return null;
        });
        using var app = _bus.Connect();
        app.PortalHandleTimeout = TimeSpan.FromMilliseconds(600);

        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<PortalUnavailableException>(() => Portal.GuardAsync("File chooser", () => Portal.RequestAsync(app, PrintIface, "OpenFile", _ => [Portal.Str("")], CancellationToken.None)));
        var first = clock.ElapsedMilliseconds;
        Assert.Contains("did not answer within 0.6 seconds", e.Message);
        Assert.Equal(PrintIface, e.Interface);
        Assert.InRange(first, 500, 4000);

        // The connection remembers: the next call does not wait again.
        clock.Restart();
        await Assert.ThrowsAsync<PortalUnavailableException>(() => Portal.GuardAsync("File chooser", () => Portal.RequestAsync(app, PrintIface, "OpenFile", _ => [Portal.Str("")], CancellationToken.None)));
        Assert.InRange(clock.ElapsedMilliseconds, 0, 300);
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
}
