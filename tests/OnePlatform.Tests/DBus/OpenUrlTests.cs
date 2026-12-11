using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

public sealed class OpenUrlTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public OpenUrlTests(PrivateBus bus)
    {
        _bus = bus;
    }

    [Fact]
    public void ThePortalIsAskedToOpenTheAddress()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk);
        portal.Add("org.freedesktop.portal.OpenURI", m =>
            m.Member == "OpenURI" ? new[] { DBusValue.FromObjectPath("/org/freedesktop/portal/desktop/request/x/y") } : null);

        OpenUrlShell.OpenWithPortal("https://example.com/a?b=1", _bus.Address);

        var call = Assert.Single(portal.Calls, c => c.Member == "OpenURI");
        Assert.Equal("https://example.com/a?b=1", call.Body[1].GetString());
    }

    [Fact]
    public void WithoutAPortalTheErrorNamesWhatIsMissing()
    {
        _bus.RequireBus();
        var e = Assert.Throws<ShellUnavailableException>(() => OpenUrlShell.OpenWithPortal("https://example.com/", _bus.Address));
        Assert.Contains("OpenURI", e.Message);
    }

    [Fact]
    public void WithoutASessionBusTheErrorIsTyped()
    {
        var e = Assert.Throws<ShellUnavailableException>(() => OpenUrlShell.OpenWithPortal("https://example.com/", "unix:path=/nonexistent/oneplatform-bus"));
        Assert.Equal("OpenURI", e.Service);
    }

    [Fact]
    public void APortalWhoseBackendNeverAnswersIsATypedErrorWithinTheBound()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var portal = new FakePortal(desk);
        using var release = new ManualResetEventSlim();
        // The frontend is up (it answers the version property) but the call waits on a backend that never replies.
        portal.Add("org.freedesktop.portal.OpenURI", m =>
        {
            if (m.Member == "OpenURI")
            {
                release.Wait(TimeSpan.FromSeconds(20));
            }

            return null;
        });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var e = Assert.Throws<ShellUnavailableException>(() => OpenUrlShell.OpenWithPortal("https://example.com/", _bus.Address, TimeSpan.FromMilliseconds(700)));
        release.Set();
        Assert.Equal("OpenURI", e.Service);
        Assert.Contains("within 0.7 seconds", e.Message);
        Assert.IsType<TimeoutException>(e.InnerException);
        Assert.InRange(clock.ElapsedMilliseconds, 600, 4000);
    }
}
