using System.Diagnostics;
using OnePlatform.DBus;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// A private <c>dbus-daemon</c> for one test class. It is started with the session bus variables removed from its environment and its
/// address is passed explicitly, so no test can reach the user's bus. Tests skip when the daemon is not installed.
/// </summary>
public sealed class PrivateBus : IDisposable
{
    private readonly Process? _daemon;
    private readonly string _config;
    private readonly List<DBusConnection> _connections = new();

    public PrivateBus()
    {
        // A minimal configuration with no service directories: the stock session configuration would activate the machine's real
        // portal and other services when a test asks for a name that is not on the private bus.
        _config = Path.Combine(Path.GetTempPath(), "oneplatform-bus-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(_config, """
            <busconfig>
              <type>session</type>
              <listen>unix:tmpdir=/tmp</listen>
              <auth>EXTERNAL</auth>
              <policy context="default">
                <allow send_destination="*" eavesdrop="true"/>
                <allow eavesdrop="true"/>
                <allow own="*"/>
              </policy>
            </busconfig>
            """);
        var info = new ProcessStartInfo("dbus-daemon", "--config-file=" + _config + " --nofork --print-address=1")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var v in new[] { "DBUS_SESSION_BUS_ADDRESS", "DISPLAY", "WAYLAND_DISPLAY" })
        {
            info.Environment.Remove(v);
        }

        try
        {
            _daemon = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return;
        }

        Address = _daemon!.StandardOutput.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(Address))
        {
            throw new InvalidOperationException("dbus-daemon did not print an address.");
        }
    }

    public string? Address { get; }

    public bool Available => Address is not null;

    public void RequireBus() => Assert.SkipUnless(Available, "dbus-daemon is not installed");

    public DBusConnection Connect(Action<Action>? dispatcher = null)
    {
        RequireBus();
        var c = DBusConnection.Connect(Address!, dispatcher);
        lock (_connections)
        {
            _connections.Add(c);
        }

        return c;
    }

    public DBusConnection ConnectWithUnixFds()
    {
        RequireBus();
        var c = DBusConnection.ConnectWithUnixFds(Address!);
        lock (_connections)
        {
            _connections.Add(c);
        }

        return c;
    }

    public void Dispose()
    {
        foreach (var c in _connections)
        {
            c.Dispose();
        }

        if (_daemon is { HasExited: false })
        {
            _daemon.Kill();
            _daemon.WaitForExit(5000);
        }

        _daemon?.Dispose();
        File.Delete(_config);
    }
}
