using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>Where a Linux session learns that the user went quiet: the compositor on Wayland, the screen saver extension on X11.</summary>
internal abstract class LinuxIdleSource : IDisposable
{
    /// <summary>Whether this session can report idleness at all.</summary>
    public abstract bool Available { get; }

    /// <summary>Starts (null stops) reporting; <paramref name="changed"/> gets true when the threshold passes quietly and false on activity. May run on any thread.</summary>
    public abstract void Watch(TimeSpan? threshold, Action<bool> changed);

    /// <summary>Time since the last input, or null when this source cannot say on demand.</summary>
    public virtual TimeSpan? IdleTime => null;

    public abstract void Dispose();
}

/// <summary>
/// Power on Linux, from the buses the desktop already runs: logind on the system bus for sleep (<c>PrepareForSleep</c>), the session's
/// <c>Lock</c> and <c>Unlock</c> and the sleep and idle inhibitors; UPower for mains or battery; the session bus's screen saver interface for
/// the lock screen (KDE and GNOME announce their own lock there); and the session's idle source. Each part is optional: a bus or service that is
/// missing leaves its capability off.
/// </summary>
internal sealed class LinuxPower : PowerProvider
{
    private const string Login = "org.freedesktop.login1", LoginPath = "/org/freedesktop/login1";
    private const string UPower = "org.freedesktop.UPower", UPowerPath = "/org/freedesktop/UPower", DisplayDevicePath = "/org/freedesktop/UPower/devices/DisplayDevice";
    private const string ScreenSaver = "org.freedesktop.ScreenSaver";

    private readonly PlatformApp _app;
    private readonly LinuxIdleSource? _idle;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly object _gate = new();
    private DBusConnection? _system, _session;
    private PowerCapabilities _caps;
    private bool _disposed;

    /// <param name="app">The application the events go to.</param>
    /// <param name="idle">The session's idle source, or null.</param>
    /// <param name="systemBus">The system bus address; the standard one when null. Tests give a private bus.</param>
    /// <param name="sessionBus">The session bus address; <c>DBUS_SESSION_BUS_ADDRESS</c> when null.</param>
    public LinuxPower(PlatformApp app, LinuxIdleSource? idle, string? systemBus = null, string? sessionBus = null)
        : base(app)
    {
        _app = app;
        _idle = idle;
        if (idle is { Available: true })
        {
            _caps |= PowerCapabilities.UserIdle;
        }

        try
        {
            ConnectSystem(systemBus ?? Shell.LogindWatcher.Address());
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            // No system bus (a container): no sleep or battery news.
        }

        try
        {
            ConnectSession(sessionBus ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"));
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            // No session bus: the lock screen is announced by logind alone.
        }
    }

    // The probes made when the app starts watching power wait this long for a service that is activatable but never answers, instead of the
    // bus's 25 s default, so a dead logind or UPower does not hold the app's start.
    private static readonly TimeSpan ProbeBound = TimeSpan.FromSeconds(5);

    private static bool IsBusFailure(Exception e) =>
        e is DBusException or IOException or System.Net.Sockets.SocketException or UnauthorizedAccessException or ArgumentException or TimeoutException or InvalidOperationException;

    public override PowerCapabilities Capabilities => _caps;

    private void ConnectSystem(string address)
    {
        var c = DBusConnection.ConnectWithUnixFds(address);
        _system = c;
        if (c.NameHasOwner(Login) || ActivatesLogin(c))
        {
            _subscriptions.Add(c.Subscribe(new DBusMatchRule { Sender = Login, Interface = Login + ".Manager", Member = "PrepareForSleep", Path = LoginPath }, m =>
            {
                if (m.BodySignature == "b")
                {
                    Emit(m.Body[0].GetBoolean() ? PowerEventKind.Suspending : PowerEventKind.Resumed);
                }
            }));
            _caps |= PowerCapabilities.SuspendResume | PowerCapabilities.PreventSleep | PowerCapabilities.PreventIdle;
            if (OwnSession(c) is { } session)
            {
                _subscriptions.Add(c.Subscribe(new DBusMatchRule { Sender = Login, Interface = Login + ".Session", Member = "Lock", Path = session }, _ => Emit(PowerEventKind.ScreenLocked)));
                _subscriptions.Add(c.Subscribe(new DBusMatchRule { Sender = Login, Interface = Login + ".Session", Member = "Unlock", Path = session }, _ => Emit(PowerEventKind.ScreenUnlocked)));
                _caps |= PowerCapabilities.ScreenLock;
            }
        }

        // UPower starts on demand, so the probe is a read: an error means there is no UPower to ask.
        try
        {
            var onBattery = ReadProperty(c, UPowerPath, UPower, "OnBattery").GetBoolean();
            SeedSource(onBattery ? PowerSource.Battery : PowerSource.Mains);
            _subscriptions.Add(c.Subscribe(new DBusMatchRule { Sender = UPower, Interface = "org.freedesktop.DBus.Properties", Member = "PropertiesChanged", Path = UPowerPath }, m =>
            {
                if (m.BodySignature == "sa{sv}as" && m.Body[0].GetString() == UPower && m.Body[1].GetOptions().TryGetValue("OnBattery", out var v) && v.Signature == "b")
                {
                    Emit(PowerEventKind.PowerSourceChanged, v.GetBoolean() ? PowerSource.Battery : PowerSource.Mains);
                }
            }));
            _caps |= PowerCapabilities.PowerSourceEvents | PowerCapabilities.PowerSourceQuery;
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            // No UPower.
        }
    }

    private static bool ActivatesLogin(DBusConnection c)
    {
        try
        {
            _ = c.Call(DBusMessage.MethodCall(Login, LoginPath, "org.freedesktop.DBus.Peer", "Ping"), ProbeBound);
            return true;
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            return false;
        }
    }

    // The object path of this process's login session, or null. GetSessionByPID names the session the process belongs to even when the
    // environment carries no session id.
    private static string? OwnSession(DBusConnection c)
    {
        try
        {
            return c.Call(DBusMessage.MethodCall(Login, LoginPath, Login + ".Manager", "GetSessionByPID", DBusValue.FromUInt32((uint)Environment.ProcessId)), ProbeBound).Body[0].GetString();
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            return null;
        }
    }

    private static DBusValue ReadProperty(DBusConnection c, string path, string iface, string name) =>
        c.Call(DBusMessage.MethodCall(UPower, path, "org.freedesktop.DBus.Properties", "Get", DBusValue.FromString(iface), DBusValue.FromString(name)), ProbeBound).Body[0].GetVariant();

    private void ConnectSession(string? address)
    {
        if (string.IsNullOrEmpty(address))
        {
            return;
        }

        var c = DBusConnection.Connect(address);
        _session = c;
        // KDE announces its lock screen as ScreenSaver.ActiveChanged, GNOME as org.gnome.ScreenSaver.ActiveChanged; both mean "locked" here.
        foreach (var iface in new[] { ScreenSaver, "org.gnome.ScreenSaver" })
        {
            _subscriptions.Add(c.Subscribe(new DBusMatchRule { Interface = iface, Member = "ActiveChanged" }, m =>
            {
                if (m.BodySignature == "b")
                {
                    Emit(m.Body[0].GetBoolean() ? PowerEventKind.ScreenLocked : PowerEventKind.ScreenUnlocked);
                }
            }));
        }

        _caps |= PowerCapabilities.ScreenLock | PowerCapabilities.PreventIdle;
    }

    public override PowerStatus Status
    {
        get
        {
            if (_system is not { } c || (_caps & PowerCapabilities.PowerSourceQuery) == 0)
            {
                return base.Status;
            }

            try
            {
                var source = ReadProperty(c, UPowerPath, UPower, "OnBattery").GetBoolean() ? PowerSource.Battery : PowerSource.Mains;
                var percent = -1;
                try
                {
                    // The display device summarises every battery; a desktop has none and the read fails.
                    if (ReadProperty(c, DisplayDevicePath, UPower + ".Device", "IsPresent").GetBoolean())
                    {
                        percent = (int)Math.Clamp(Math.Round(ReadProperty(c, DisplayDevicePath, UPower + ".Device", "Percentage").GetDouble()), 0, 100);
                    }
                }
                catch (Exception e) when (IsBusFailure(e))
                {
                    // No battery to report.
                }

                return new PowerStatus(source, percent);
            }
            catch (Exception e) when (IsBusFailure(e))
            {
                return base.Status;
            }
        }
    }

    public override TimeSpan? IdleTime => _idle?.IdleTime;

    public override void SetIdleThreshold(TimeSpan? threshold)
    {
        base.SetIdleThreshold(threshold);
        if (_idle is null)
        {
            return;
        }

        // Going from idle to a new threshold ends the old idle spell: the user has not been seen to return.
        _idle.Watch(threshold, idle => Emit(idle ? PowerEventKind.UserIdle : PowerEventKind.UserActive));
    }

    public override IDisposable Prevent(PowerInhibit what, string reason)
    {
        var who = _app.Options.DisplayName ?? (Environment.ProcessPath is { } p ? Path.GetFileNameWithoutExtension(p) : "application");
        var releases = new List<Action>();
        try
        {
            if ((what & PowerInhibit.Sleep) != 0)
            {
                releases.Add(InhibitLogind("sleep", who, reason));
            }

            if ((what & PowerInhibit.Idle) != 0)
            {
                releases.Add(InhibitIdle(who, reason));
            }
        }
        catch
        {
            foreach (var r in releases)
            {
                r();
            }

            throw;
        }

        return new Hold(() =>
        {
            foreach (var r in releases)
            {
                r();
            }
        });
    }

    // logind's Inhibit returns a file descriptor; the inhibitor lasts as long as any copy of it is open, so closing ours releases it.
    private Action InhibitLogind(string what, string who, string why)
    {
        if (_system is not { } c || (_caps & PowerCapabilities.PreventSleep) == 0)
        {
            throw new ShellUnavailableException("Sleep prevention", "logind on the system bus (org.freedesktop.login1)");
        }

        try
        {
            var reply = c.Call(Login, LoginPath, Login + ".Manager", "Inhibit", DBusValue.FromString(what), DBusValue.FromString(who), DBusValue.FromString(why), DBusValue.FromString("block"));
            if (reply.UnixFds.Count == 0)
            {
                throw new ShellUnavailableException("Sleep prevention", "logind to hand back an inhibitor descriptor");
            }

            var fd = reply.UnixFds[0];
            return fd.Dispose;
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            throw new ShellUnavailableException("Sleep prevention", "logind to accept the inhibitor: " + e.Message, e);
        }
    }

    // Keeping the display on is the desktop's screen saver service (freedesktop.org ScreenSaver, answered by KDE and GNOME); logind's "idle"
    // inhibitor is the fallback for a desktop without it.
    private Action InhibitIdle(string who, string why)
    {
        if (_session is { } s)
        {
            try
            {
                var cookie = s.Call(ScreenSaver, "/ScreenSaver", ScreenSaver, "Inhibit", DBusValue.FromString(who), DBusValue.FromString(why)).Body[0].GetUInt32();
                return () =>
                {
                    try
                    {
                        s.Call(ScreenSaver, "/ScreenSaver", ScreenSaver, "UnInhibit", DBusValue.FromUInt32(cookie));
                    }
                    catch (Exception e) when (IsBusFailure(e) || e is ObjectDisposedException)
                    {
                        // The service or the bus is gone, and its inhibitors with it.
                    }
                };
            }
            catch (Exception e) when (IsBusFailure(e))
            {
                // Fall through to logind.
            }
        }

        return InhibitLogind("idle", who, why);
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _idle?.Dispose();
        foreach (var s in _subscriptions)
        {
            s.Dispose();
        }

        _session?.Dispose();
        _system?.Dispose();
    }

    private sealed class Hold(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
