using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// Tells the app the machine is shutting down or the session is ending on Linux: logind's <c>PrepareForShutdown(true)</c> on the system bus
/// (<c>org.freedesktop.login1.Manager</c>) becomes <see cref="AppLifecycleState.SessionEnding"/>. Where the system bus or logind is missing
/// (a container, a non-systemd system) nothing is watched and nothing is reported, as a desktop with no such signal.
/// </summary>
internal sealed class LogindWatcher : IDisposable
{
    private const string Service = "org.freedesktop.login1";
    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _subscription;
    private DBusConnection? _connection;

    private LogindWatcher(PlatformApp app, string address) => _ = Task.Run(() => Watch(app, address));

    public static IDisposable? Start(PlatformApp app) =>
        Environment.GetEnvironmentVariable("ONEPLATFORM_NO_SESSION_WATCH") == "1" ? null : new LogindWatcher(app, Address());

    /// <summary>Watches the bus at <paramref name="address"/>; the tests point it at a private bus.</summary>
    internal static IDisposable StartAt(PlatformApp app, string address) => new LogindWatcher(app, address);

    /// <summary>The system bus address: the standard variable, else the well-known socket.</summary>
    internal static string Address() =>
        Environment.GetEnvironmentVariable("DBUS_SYSTEM_BUS_ADDRESS") is { Length: > 0 } a ? a : "unix:path=/run/dbus/system_bus_socket";

    /// <summary>Whether a <c>PrepareForShutdown</c> body means the system is going down now (<c>true</c>), as opposed to the shutdown being cancelled.</summary>
    internal static bool IsShuttingDown(DBusMessage m) => m.BodySignature == "b" && m.Body[0].GetBoolean();

    private async Task Watch(PlatformApp app, string address)
    {
        try
        {
            var c = DBusConnection.Connect(address);
            lock (_stop)
            {
                if (_stop.IsCancellationRequested)
                {
                    c.Dispose();
                    return;
                }

                _connection = c;
            }

            var rule = new DBusMatchRule { Sender = Service, Interface = Service + ".Manager", Member = "PrepareForShutdown", Path = "/org/freedesktop/login1" };
            var sub = await c.SubscribeAsync(rule, m =>
            {
                if (IsShuttingDown(m))
                {
                    app.PostFromAnyThread(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.SessionEnding });
                }
            }).ConfigureAwait(false);
            lock (_stop)
            {
                if (_stop.IsCancellationRequested)
                {
                    sub.Dispose();
                    return;
                }

                _subscription = sub;
            }
        }
        catch (Exception e) when (e is DBusException || e is IOException || e is System.Net.Sockets.SocketException || e is UnauthorizedAccessException || e is ArgumentException)
        {
            // No system bus here: nothing to watch.
        }
    }

    public void Dispose()
    {
        lock (_stop)
        {
            _stop.Cancel();
            _subscription?.Dispose();
            _connection?.Dispose();
        }

    }
}
