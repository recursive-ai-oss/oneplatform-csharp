using OnePlatform.DBus;
using OnePlatform.Shell;
using OnePlatform.Tests.DBus;

namespace OnePlatform.Tests;

// The managed side of camera capture, position and "confirm it's you": how text from the Android activity and the answers of Apple's
// frameworks map to results, how GeoClue is read over a private bus, and how Geolocation filters and stops.
[Collection("Sensors")]
public class SensorMappingTests
{
    private const char US = '\u001f';

    private static string Fix(string lat = "52.5", string lon = "13.4", string acc = "12.5", string alt = "34", string altAcc = "3", string heading = "90", string speed = "1.5", string ms = "1700000000000") =>
        string.Join(US, lat, lon, acc, alt, altAcc, heading, speed, ms);

    [Fact]
    public void AFixIsRead()
    {
        Assert.True(GeoPosition.TryParse(Fix(), out var p));
        Assert.Equal(52.5, p.Latitude);
        Assert.Equal(13.4, p.Longitude);
        Assert.Equal(12.5, p.Accuracy);
        Assert.Equal(34, p.Altitude);
        Assert.Equal(3, p.AltitudeAccuracy);
        Assert.Equal(90, p.Heading);
        Assert.Equal(1.5, p.Speed);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000000000), p.Timestamp);
    }

    [Fact]
    public void EmptyFieldsAreUnknown()
    {
        Assert.True(GeoPosition.TryParse(Fix(alt: "", altAcc: "", heading: "", speed: ""), out var p));
        Assert.Null(p.Altitude);
        Assert.Null(p.AltitudeAccuracy);
        Assert.Null(p.Heading);
        Assert.Null(p.Speed);
    }

    [Theory]
    [InlineData("91", "0")]
    [InlineData("-91", "0")]
    [InlineData("0", "181")]
    [InlineData("NaN", "0")]
    [InlineData("abc", "0")]
    [InlineData("", "0")]
    public void AnOutOfRangeOrMalformedFixIsRefused(string lat, string lon) => Assert.False(GeoPosition.TryParse(Fix(lat: lat, lon: lon), out _));

    [Theory]
    [InlineData("")]
    [InlineData("1\u001f2\u001f3")]
    public void ATextWithTheWrongNumberOfFieldsIsRefused(string text) => Assert.False(GeoPosition.TryParse(text, out _));

    [Fact]
    public void ANegativeTimeOrHugeTimeIsRefused()
    {
        Assert.False(GeoPosition.TryParse(Fix(ms: "-5"), out _));
        Assert.False(GeoPosition.TryParse(Fix(ms: "1e30"), out _));
    }

    [Fact]
    public void AnImpossibleHeadingOrSpeedIsDroppedNotTrusted()
    {
        Assert.True(GeoPosition.TryParse(Fix(heading: "400", speed: "-1"), out var p));
        Assert.Null(p.Heading);
        Assert.Null(p.Speed);
    }

    [Theory]
    [InlineData("success", UserPresenceResult.Success)]
    [InlineData("cancelled", UserPresenceResult.Cancelled)]
    [InlineData("notenrolled", UserPresenceResult.NotEnrolled)]
    [InlineData("lockedout", UserPresenceResult.LockedOut)]
    [InlineData("notavailable", UserPresenceResult.NotAvailable)]
    [InlineData("anything else", UserPresenceResult.NotAvailable)]
    public void TheActivitysBiometricAnswerMaps(string text, UserPresenceResult expected) => Assert.Equal(expected, AndroidUserPresence.Map(text));

    [Theory]
    [InlineData(-1, UserPresenceResult.Cancelled)] // LAErrorAuthenticationFailed: the face or finger did not match
    [InlineData(-2, UserPresenceResult.Cancelled)] // user cancel
    [InlineData(-4, UserPresenceResult.Cancelled)] // system cancel
    [InlineData(-9, UserPresenceResult.Cancelled)] // app cancel
    [InlineData(-5, UserPresenceResult.NotEnrolled)] // passcode not set
    [InlineData(-7, UserPresenceResult.NotEnrolled)] // biometry not enrolled
    [InlineData(-8, UserPresenceResult.LockedOut)]
    [InlineData(-6, UserPresenceResult.NotAvailable)] // biometry not available
    [InlineData(-1000, UserPresenceResult.NotAvailable)]
    public void ALocalAuthenticationErrorMaps(int code, UserPresenceResult expected) => Assert.Equal(expected, AppleUserPresence.Map(code));

    [Fact]
    public async Task WithoutABiometricPromptTheAnswerIsNotAvailable()
    {
        UserPresence.Backend = new NoUserPresence();
        Assert.Equal(UserPresenceResult.NotAvailable, UserPresence.CanConfirm());
        Assert.Equal(UserPresenceResult.NotAvailable, await UserPresence.ConfirmAsync("Unlock", null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => UserPresence.ConfirmAsync(" ", null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AMissingPermissionIsATypedError()
    {
        var e = new PermissionDeniedException(PermissionKind.Camera, PermissionStatus.Denied);
        Assert.Equal(PermissionKind.Camera, e.Permission);
        Assert.Contains("system settings", e.Message);
        Assert.IsAssignableFrom<ShellUnavailableException>(e);
    }

    private sealed class Scripted(Action<Action<GeoPosition>, Action<Exception>> start, Action? stopped = null) : GeolocationBackend
    {
        public override IDisposable Start(GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error)
        {
            start(position, error);
            return new Stop(stopped);
        }

        private sealed class Stop(Action? stopped) : IDisposable
        {
            public void Dispose() => stopped?.Invoke();
        }
    }

    private static GeoPosition At(DateTimeOffset when) => new(1, 2, 3, null, null, null, null, when);

    [Fact]
    public async Task CurrentSkipsAFixOlderThanTheMaximumAge()
    {
        Geolocation.Backend = new Scripted((position, _) =>
        {
            position(At(DateTimeOffset.UtcNow.AddHours(-1)));
            position(At(DateTimeOffset.UtcNow));
        });
        var p = await Geolocation.GetCurrentAsync(new GeolocationOptions { MaximumAge = TimeSpan.FromMinutes(1) }, TestContext.Current.CancellationToken);
        Assert.True(DateTimeOffset.UtcNow - p.Timestamp < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task CurrentAcceptsACachedFixWhenTheAgeAllowsIt()
    {
        var old = DateTimeOffset.UtcNow.AddMinutes(-10);
        Geolocation.Backend = new Scripted((position, _) => position(At(old)));
        var p = await Geolocation.GetCurrentAsync(new GeolocationOptions { MaximumAge = TimeSpan.FromHours(1) }, TestContext.Current.CancellationToken);
        Assert.Equal(old, p.Timestamp);
    }

    [Fact]
    public async Task CurrentTimesOutWithATypedError()
    {
        var stopped = new ManualResetEventSlim();
        Geolocation.Backend = new Scripted((_, _) => { }, stopped.Set);
        var e = await Assert.ThrowsAsync<GeolocationException>(() => Geolocation.GetCurrentAsync(new GeolocationOptions { Timeout = TimeSpan.FromMilliseconds(100) }, TestContext.Current.CancellationToken));
        Assert.Equal(GeolocationError.Timeout, e.Code);
        Assert.True(stopped.Wait(2000, TestContext.Current.CancellationToken), "the updates are stopped when the wait ends");
    }

    [Fact]
    public async Task CurrentPassesABackendErrorOn()
    {
        Geolocation.Backend = new Scripted((_, error) => error(new PermissionDeniedException(PermissionKind.Location, PermissionStatus.Denied)));
        await Assert.ThrowsAsync<PermissionDeniedException>(() => Geolocation.GetCurrentAsync(cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CurrentCanBeCancelled()
    {
        Geolocation.Backend = new Scripted((_, _) => { });
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Geolocation.GetCurrentAsync(cancellation: cts.Token));
    }

    [Fact]
    public void AWatchStopsDeliveringWhenDisposed()
    {
        Action<GeoPosition>? send = null;
        var stopped = 0;
        Geolocation.Backend = new Scripted((position, _) => send = position, () => stopped++);
        var got = new List<GeoPosition>();
        var watch = Geolocation.Watch(got.Add);
        send!(At(DateTimeOffset.UtcNow));
        watch.Dispose();
        watch.Dispose();
        send(At(DateTimeOffset.UtcNow));
        Assert.Single(got);
        Assert.Equal(1, stopped);
    }

    [Fact]
    public void AnUnsupportedPlatformReportsNotAvailableThroughTheErrorCallback()
    {
        Geolocation.Backend = new UnavailableGeolocation("no service here");
        Exception? seen = null;
        using var watch = Geolocation.Watch(_ => { }, e => seen = e);
        var e = Assert.IsType<ShellUnavailableException>(seen);
        Assert.Contains("no service here", e.Message);
    }
}

/// <summary>GeoClue2 read from a stand-in service on a private bus, written from the service's D-Bus interface description.</summary>
[Collection("Sensors")]
public sealed class GeoClueTests : IClassFixture<PrivateBus>
{
    private const string Service = "org.freedesktop.GeoClue2";
    private const string ClientPath = "/org/freedesktop/GeoClue2/Client/1";
    private const string LocationPath = "/org/freedesktop/GeoClue2/Location/1";
    private readonly PrivateBus _bus;

    public GeoClueTests(PrivateBus bus) => _bus = bus;

    private sealed class Client(Action<DBusMessage> onStart) : DBusInterfaceHandler("org.freedesktop.GeoClue2.Client")
    {
        public readonly Dictionary<string, DBusValue> Props = new() { ["Location"] = DBusValue.FromObjectPath("/") };
        public readonly List<string> Calls = [];

        public override DBusValue[]? HandleMethodCall(DBusMessage message)
        {
            Calls.Add(message.Member!);
            if (message.Member == "Start")
            {
                onStart(message);
            }

            return message.Member is "Start" or "Stop" ? [] : null;
        }

        public override DBusValue? GetProperty(string name) => Props.GetValueOrDefault(name);

        public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() => Props;

        public override bool SetProperty(string name, DBusValue value)
        {
            Props[name] = value;
            return true;
        }
    }

    private static Dictionary<string, DBusValue> LocationProps(double lat, double lon, double alt = -1.7976931348623157e308) => new()
    {
        ["Latitude"] = DBusValue.FromDouble(lat),
        ["Longitude"] = DBusValue.FromDouble(lon),
        ["Accuracy"] = DBusValue.FromDouble(25),
        ["Altitude"] = DBusValue.FromDouble(alt),
        ["Speed"] = DBusValue.FromDouble(-1),
        ["Heading"] = DBusValue.FromDouble(-1),
        ["Description"] = DBusValue.FromString(""),
        ["Timestamp"] = DBusValue.FromStruct(DBusValue.FromUInt64(1700000000), DBusValue.FromUInt64(250000)),
    };

    private (DBusConnection Geo, Client Client) Serve(Action<DBusMessage, DBusConnection>? onStart = null)
    {
        _bus.RequireBus();
        var geo = _bus.Connect();
        geo.RequestName(Service);
        var client = new Client(m => onStart?.Invoke(m, geo));
        geo.Export("/org/freedesktop/GeoClue2/Manager", new FakeInterface(Service + ".Manager", m => m.Member switch
        {
            "GetClient" => [DBusValue.FromObjectPath(ClientPath)],
            "DeleteClient" => [],
            _ => null,
        }));
        geo.Export(ClientPath, client);
        geo.Export(LocationPath, new FakeInterface(Service + ".Location", _ => null, LocationProps(48.2, 16.37)));
        return (geo, client);
    }

    [Fact]
    public async Task AFixAnnouncedByTheServiceIsDelivered()
    {
        var (geo, client) = Serve((_, c) => Task.Run(async () =>
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            c.EmitSignal(ClientPath, "org.freedesktop.GeoClue2.Client", "LocationUpdated", DBusValue.FromObjectPath("/"), DBusValue.FromObjectPath(LocationPath));
        }, TestContext.Current.CancellationToken));
        using var g = geo;
        Geolocation.Backend = new GeoClueGeolocation(_bus.Address);
        var p = await Geolocation.GetCurrentAsync(new GeolocationOptions { MaximumAge = TimeSpan.FromDays(10000), EnableHighAccuracy = true, DesktopId = "demo" }, TestContext.Current.CancellationToken);
        Assert.Equal(48.2, p.Latitude);
        Assert.Equal(16.37, p.Longitude);
        Assert.Equal(25, p.Accuracy);
        Assert.Null(p.Altitude);
        Assert.Null(p.Speed);
        Assert.Null(p.Heading);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).AddTicks(2_500_000), p.Timestamp);
        Assert.Equal("demo", client.Props["DesktopId"].GetString());
        Assert.Equal(8u, client.Props["RequestedAccuracyLevel"].GetUInt32());
        Assert.Contains("Start", client.Calls);
    }

    [Fact]
    public async Task AFixTheServiceAlreadyHasIsDelivered()
    {
        var (geo, client) = Serve();
        using var g = geo;
        client.Props["Location"] = DBusValue.FromObjectPath(LocationPath);
        Geolocation.Backend = new GeoClueGeolocation(_bus.Address);
        var p = await Geolocation.GetCurrentAsync(new GeolocationOptions { MaximumAge = TimeSpan.FromDays(10000) }, TestContext.Current.CancellationToken);
        Assert.Equal(48.2, p.Latitude);
        Assert.Equal(5u, client.Props["RequestedAccuracyLevel"].GetUInt32());
    }

    [Fact]
    public async Task ARefusedAppIsAPermissionError()
    {
        var (geo, _) = Serve((_, _) => throw new DBusErrorException("org.freedesktop.DBus.Error.AccessDenied", "not allowed"));
        using var g = geo;
        Geolocation.Backend = new GeoClueGeolocation(_bus.Address);
        var e = await Assert.ThrowsAsync<PermissionDeniedException>(() => Geolocation.GetCurrentAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(PermissionKind.Location, e.Permission);
    }

    [Fact]
    public async Task NoGeoClueIsATypedNotAvailable()
    {
        _bus.RequireBus();
        Geolocation.Backend = new GeoClueGeolocation(_bus.Address);
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => Geolocation.GetCurrentAsync(new GeolocationOptions { Timeout = TimeSpan.FromSeconds(20) }, TestContext.Current.CancellationToken));
        Assert.Contains("GeoClue2", e.Message);
    }

    [Fact]
    public async Task NoBusAtAllIsATypedNotAvailable()
    {
        Geolocation.Backend = new GeoClueGeolocation("unix:path=/nonexistent/oneplatform-bus");
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => Geolocation.GetCurrentAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Contains("GeoClue2", e.Message);
    }

    [Fact]
    public async Task StoppingAWatchStopsTheClient()
    {
        var (geo, client) = Serve();
        using var g = geo;
        Geolocation.Backend = new GeoClueGeolocation(_bus.Address);
        using (Geolocation.Watch(_ => { }))
        {
            for (var i = 0; i < 100 && !client.Calls.Contains("Start"); i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        for (var i = 0; i < 100 && !client.Calls.Contains("Stop"); i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Contains("Stop", client.Calls);
    }
}
