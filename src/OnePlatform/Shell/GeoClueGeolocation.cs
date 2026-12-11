using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// Position on Linux from the GeoClue2 service on the system bus, written from its D-Bus interface description: ask the Manager for a
/// client, name the app and the accuracy wanted, start it, and read the <c>Location</c> object it announces. A system without GeoClue
/// gives a typed "not available"; a user who refuses the app gives <see cref="PermissionDeniedException"/>.
/// </summary>
internal sealed class GeoClueGeolocation : GeolocationBackend
{
    private const string Service = "org.freedesktop.GeoClue2";
    private const string ManagerPath = "/org/freedesktop/GeoClue2/Manager";
    private const string ClientInterface = "org.freedesktop.GeoClue2.Client";
    private const string LocationInterface = "org.freedesktop.GeoClue2.Location";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    // GeoClue's accuracy levels (GClueAccuracyLevel): neighbourhood is enough for "where am I", exact asks for GPS.
    private const uint Neighborhood = 5;
    private const uint Exact = 8;

    // Values GeoClue uses for "unknown": the smallest double for altitude and -1 for speed and heading.
    private const double UnknownAltitude = -1e300;

    private readonly string? _busAddress;

    /// <param name="busAddress">The system bus address; the standard one when null. Tests give a private bus.</param>
    public GeoClueGeolocation(string? busAddress) => _busAddress = busAddress;

    public override IDisposable Start(GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error)
    {
        var run = new Run();
        _ = Task.Run(() => Begin(run, options, position, error));
        return run;
    }

    private sealed class Run : IDisposable
    {
        private readonly object _gate = new();
        private DBusConnection? _connection;
        private string? _client;
        private bool _stopped;

        public bool Stopped
        {
            get
            {
                lock (_gate)
                {
                    return _stopped;
                }
            }
        }

        public bool Attach(DBusConnection connection)
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return false;
                }

                _connection = connection;
                return true;
            }
        }

        public void SetClient(string path)
        {
            lock (_gate)
            {
                _client = path;
            }
        }

        public void Dispose()
        {
            DBusConnection? c;
            string? client;
            lock (_gate)
            {
                _stopped = true;
                c = _connection;
                client = _client;
                _connection = null;
            }

            if (c is null)
            {
                return;
            }

            try
            {
                if (client is not null)
                {
                    c.Call(Service, client, ClientInterface, "Stop");
                    c.Call(Service, ManagerPath, Service + ".Manager", "DeleteClient", DBusValue.FromObjectPath(client));
                }
            }
            catch (Exception e) when (e is DBusException or TimeoutException)
            {
                // The service is gone or has already dropped the client; closing the connection ends it either way.
            }

            c.Dispose();
        }
    }

    private void Begin(Run run, GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error)
    {
        DBusConnection? connection = null;
        try
        {
            connection = DBusConnection.Connect(_busAddress ?? LogindWatcher.Address());
            if (!run.Attach(connection))
            {
                connection.Dispose();
                return;
            }

            string client;
            try
            {
                client = connection.Call(Service, ManagerPath, Service + ".Manager", "GetClient").Body[0].GetString();
            }
            catch (DBusErrorException e) when (e.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner" or "org.freedesktop.DBus.Error.UnknownMethod")
            {
                throw Missing(e);
            }

            run.SetClient(client);
            var id = options.DesktopId ?? DefaultDesktopId();
            Set(connection, client, "DesktopId", DBusValue.FromString(id));
            Set(connection, client, "RequestedAccuracyLevel", DBusValue.FromUInt32(options.EnableHighAccuracy ? Exact : Neighborhood));
            var subscription = connection.Subscribe(new DBusMatchRule { Interface = ClientInterface, Member = "LocationUpdated", Path = client }, m =>
            {
                if (!run.Stopped && m.Body.Count >= 2)
                {
                    // Reading the location object is a call, which a signal handler on the bus's own thread must not make.
                    var path = m.Body[1].GetString();
                    _ = Task.Run(() => Deliver(connection, path, position));
                }
            });
            try
            {
                connection.Call(Service, client, ClientInterface, "Start");
            }
            catch (DBusErrorException e) when (e.ErrorName == "org.freedesktop.DBus.Error.AccessDenied")
            {
                subscription.Dispose();
                throw new PermissionDeniedException(PermissionKind.Location, PermissionStatus.Denied);
            }

            // A fix the service already has comes without a signal.
            var current = connection.Call(Service, client, PropertiesInterface, "Get", DBusValue.FromString(ClientInterface), DBusValue.FromString("Location")).Body[0].GetVariant().GetString();
            if (current.Length > 1)
            {
                Deliver(connection, current, position);
            }
        }
        catch (Exception e)
        {
            // Whatever went wrong, the caller hears of it: this runs on a worker thread, where an unobserved failure would look like a hang.
            if (!run.Stopped)
            {
                error(e as PermissionDeniedException ?? e as ShellUnavailableException ?? Missing(e));
            }

            run.Dispose();
        }
    }

    private static ShellUnavailableException Missing(Exception e) =>
        new("Geolocation", "the GeoClue2 location service is not running on the system bus (install geoclue and start it)", e);

    private static string DefaultDesktopId()
    {
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        return string.IsNullOrEmpty(name) ? "app" : name;
    }

    private static void Set(DBusConnection c, string client, string property, DBusValue value) =>
        c.Call(Service, client, PropertiesInterface, "Set", DBusValue.FromString(ClientInterface), DBusValue.FromString(property), DBusValue.FromVariant(value));

    private static void Deliver(DBusConnection c, string path, Action<GeoPosition> position)
    {
        try
        {
            var all = c.Call(Service, path, PropertiesInterface, "GetAll", DBusValue.FromString(LocationInterface)).Body[0].GetOptions();
            if (Read(all) is { } p)
            {
                position(p);
            }
        }
        catch (Exception e) when (e is DBusException or TimeoutException or InvalidCastException)
        {
            // The service dropped the location object between the signal and the read; the next update follows.
        }
    }

    /// <summary>Reads GeoClue's <c>Location</c> properties; null when the fix is unusable.</summary>
    internal static GeoPosition? Read(Dictionary<string, DBusValue> all)
    {
        double? Number(string name) => all.TryGetValue(name, out var v) && v.Signature == "d" && double.IsFinite(v.GetDouble()) ? v.GetDouble() : null;

        if (Number("Latitude") is not { } lat || Number("Longitude") is not { } lon || lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            return null;
        }

        var when = DateTimeOffset.UtcNow;
        if (all.TryGetValue("Timestamp", out var t) && t.Signature == "(tt)" && t.Items.Count == 2)
        {
            var seconds = t.Items[0].GetUInt64();
            if (seconds is > 0 and < (ulong)long.MaxValue / 1000)
            {
                when = DateTimeOffset.FromUnixTimeSeconds((long)seconds).AddTicks((long)Math.Min(t.Items[1].GetUInt64(), 999_999) * 10);
            }
        }

        var altitude = Number("Altitude") is { } a && a > UnknownAltitude ? a : (double?)null;
        var heading = Number("Heading") is { } h and >= 0 and <= 360 ? h : (double?)null;
        var speed = Number("Speed") is { } s and >= 0 ? s : (double?)null;
        return new GeoPosition(lat, lon, Math.Max(0, Number("Accuracy") ?? 0), altitude, null, heading, speed, when);
    }
}
