using OnePlatform.Shell;
namespace OnePlatform;

/// <summary>What <see cref="PlatformEventKind.Power"/> reports. See <see cref="PlatformPower"/>.</summary>
public enum PowerEventKind : byte
{
    /// <summary>The machine is about to sleep (suspend or hibernate). Save state and stop network work now; the system will not wait long.</summary>
    Suspending,

    /// <summary>The machine woke up. Connections made before <see cref="Suspending"/> are probably dead and clocks have jumped.</summary>
    Resumed,

    /// <summary>The screen was locked: the lock screen or the secure desktop is showing.</summary>
    ScreenLocked,

    /// <summary>The user unlocked the screen.</summary>
    ScreenUnlocked,

    /// <summary>The user has not touched the keyboard or pointer for <see cref="PlatformPower.IdleThreshold"/>.</summary>
    UserIdle,

    /// <summary>The user is back after <see cref="UserIdle"/>.</summary>
    UserActive,

    /// <summary>The machine moved between mains and battery power; <see cref="PlatformEvent.PowerSource"/> says which.</summary>
    PowerSourceChanged,
}

/// <summary>Where the machine's power comes from.</summary>
public enum PowerSource : byte
{
    /// <summary>The system cannot say, or the machine has no battery to tell the difference.</summary>
    Unknown,

    /// <summary>Wall power.</summary>
    Mains,

    /// <summary>The battery.</summary>
    Battery,
}

/// <summary>What a system can tell about power. Read from <see cref="PlatformPower.Capabilities"/>; a system that lacks a part leaves its flag off and that event never arrives.</summary>
[Flags]
public enum PowerCapabilities : ushort
{
    /// <summary>Nothing: the headless backend, or a system with no way to ask.</summary>
    None = 0,

    /// <summary><see cref="PowerEventKind.Suspending"/> and <see cref="PowerEventKind.Resumed"/> arrive.</summary>
    SuspendResume = 1 << 0,

    /// <summary><see cref="PowerEventKind.ScreenLocked"/> and <see cref="PowerEventKind.ScreenUnlocked"/> arrive.</summary>
    ScreenLock = 1 << 1,

    /// <summary><see cref="PowerEventKind.UserIdle"/> and <see cref="PowerEventKind.UserActive"/> arrive once a threshold is set.</summary>
    UserIdle = 1 << 2,

    /// <summary><see cref="PowerEventKind.PowerSourceChanged"/> arrives.</summary>
    PowerSourceEvents = 1 << 3,

    /// <summary><see cref="PlatformPower.Status"/> reads the power source.</summary>
    PowerSourceQuery = 1 << 4,

    /// <summary><see cref="PlatformPower.IdleTime"/> reads how long the user has been away.</summary>
    IdleTimeQuery = 1 << 5,

    /// <summary><see cref="PlatformPower.PreventSleep"/> can stop the machine from sleeping.</summary>
    PreventSleep = 1 << 6,

    /// <summary><see cref="PlatformPower.PreventSleep"/> can keep the display from blanking or the idle action from running.</summary>
    PreventIdle = 1 << 7,
}

/// <summary>What <see cref="PlatformPower.PreventSleep"/> holds back.</summary>
[Flags]
public enum PowerInhibit : byte
{
    /// <summary>The machine does not suspend on its own (a lid close or a power button still does).</summary>
    Sleep = 1,

    /// <summary>The display stays on and the idle action (blank, lock, sleep after a quiet spell) does not run.</summary>
    Idle = 2,
}

/// <summary>Where the power comes from and how full the battery is.</summary>
/// <param name="Source">Mains or battery; <see cref="PowerSource.Unknown"/> when the system cannot say.</param>
/// <param name="BatteryPercent">The battery's charge from 0 to 100, or -1 when there is no battery or the system does not say.</param>
public readonly record struct PowerStatus(PowerSource Source, int BatteryPercent);

/// <summary>
/// Power and presence: sleep and wake, the lock screen, the user going idle and coming back, mains or battery, and a hold that keeps the
/// machine awake. Events arrive as <see cref="PlatformEventKind.Power"/> from <see cref="PlatformApp.PumpEvents"/>; none are delivered until
/// the application first reads <see cref="PlatformApp.Power"/>, so an app that does not care costs nothing. Which events a system can send is
/// <see cref="Capabilities"/>. Use it from the thread that pumps events unless a member says otherwise.
/// </summary>
public sealed class PlatformPower : IDisposable
{
    private readonly PlatformApp _app;
    private readonly PowerProvider _provider;
    private TimeSpan? _threshold;

    internal PlatformPower(PlatformApp app, PowerProvider provider)
    {
        _app = app;
        _provider = provider;
    }

    /// <summary>Which of the parts this system supports.</summary>
    public PowerCapabilities Capabilities => _provider.Capabilities;

    /// <summary>Whether the machine runs on mains or battery and the charge. Reads the system, so it can wait a few milliseconds on the bus.</summary>
    /// <returns>An unknown source and -1 when <see cref="PowerCapabilities.PowerSourceQuery"/> is off.</returns>
    public PowerStatus Status => _provider.Status;

    /// <summary>
    /// How long the user has gone without touching the keyboard or pointer, or null when the system cannot say
    /// (<see cref="PowerCapabilities.IdleTimeQuery"/> is off; on Wayland only <see cref="PowerEventKind.UserIdle"/> events tell).
    /// </summary>
    public TimeSpan? IdleTime => _provider.IdleTime;

    /// <summary>The quiet time after which <see cref="PowerEventKind.UserIdle"/> is sent, or null when idle detection is off (the default).</summary>
    public TimeSpan? IdleThreshold => _threshold;

    /// <summary>
    /// Turns idle detection on or off. After <paramref name="threshold"/> of no input a <see cref="PowerEventKind.UserIdle"/> event is queued, and
    /// <see cref="PowerEventKind.UserActive"/> when the user returns. The wait is the system's own timer where there is one, so an app that is not
    /// drawing still wakes for it.
    /// </summary>
    /// <param name="threshold">Between one second and 24 hours, or null to turn detection off.</param>
    /// <exception cref="ArgumentOutOfRangeException">The threshold is outside that range.</exception>
    public void SetIdleThreshold(TimeSpan? threshold)
    {
        if (threshold is { } t && (t < TimeSpan.FromSeconds(1) || t > TimeSpan.FromHours(24)))
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), "The idle threshold is between one second and 24 hours.");
        }

        _threshold = threshold;
        _provider.SetIdleThreshold(threshold);
    }

    /// <summary>
    /// Holds the machine awake until the returned object is disposed (or the process ends, which releases it on every system).
    /// Use it while recording or transferring, and release it as soon as the work stops.
    /// </summary>
    /// <param name="what">What to hold back.</param>
    /// <param name="reason">A short sentence the system may show the user ("Recording a meeting").</param>
    /// <returns>The hold; dispose it to release. Disposing twice is harmless and may be done from any thread.</returns>
    /// <exception cref="ShellUnavailableException">The system has no way to hold back what was asked (see <see cref="Capabilities"/>), or refused.</exception>
    /// <exception cref="ArgumentException"><paramref name="what"/> holds nothing, or <paramref name="reason"/> is empty or over 256 characters.</exception>
    public IDisposable PreventSleep(PowerInhibit what, string reason)
    {
        if ((what & (PowerInhibit.Sleep | PowerInhibit.Idle)) == 0)
        {
            throw new ArgumentException("Name what to hold back.", nameof(what));
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 256)
        {
            throw new ArgumentException("The reason is a short sentence.", nameof(reason));
        }

        return _provider.Prevent(what, reason);
    }

    /// <summary>
    /// Queues a power event as though the system had sent it. Only the headless backend takes it, so tests and harnesses can drive a program's
    /// handling of sleep, lock and idle without touching the machine.
    /// </summary>
    /// <param name="kind">The event.</param>
    /// <param name="source">For <see cref="PowerEventKind.PowerSourceChanged"/>, the new source; it also becomes <see cref="Status"/>.</param>
    /// <exception cref="InvalidOperationException">The application runs on a real backend.</exception>
    public void Simulate(PowerEventKind kind, PowerSource source = PowerSource.Unknown)
    {
        if (_provider is not HeadlessPower headless)
        {
            throw new InvalidOperationException("Power events can be simulated on the headless backend only.");
        }

        headless.Raise(kind, source);
    }

    /// <summary>Stops watching. The application does this when it is disposed.</summary>
    public void Dispose() => _provider.Dispose();

    internal PlatformApp App => _app;
}

/// <summary>
/// What a backend gives <see cref="PlatformPower"/>. Providers report from any thread through <see cref="Emit"/>, which drops repeats: a lock
/// that is already reported locked, and so on.
/// </summary>
internal abstract class PowerProvider : IDisposable
{
    private readonly PlatformApp _app;
    private readonly object _gate = new();
    private bool _locked, _idle, _suspended;
    private PowerSource _source;

    protected PowerProvider(PlatformApp app) => _app = app;

    public abstract PowerCapabilities Capabilities { get; }

    public virtual PowerStatus Status => new(PowerSource.Unknown, -1);

    public virtual TimeSpan? IdleTime => null;

    public virtual void SetIdleThreshold(TimeSpan? threshold)
    {
        if (threshold is not null && (Capabilities & PowerCapabilities.UserIdle) == 0)
        {
            throw new ShellUnavailableException("Idle detection", "a system that reports user activity: Windows, macOS, X11 with the screen saver extension, or a Wayland compositor with ext-idle-notify-v1");
        }
    }

    public virtual IDisposable Prevent(PowerInhibit what, string reason) =>
        throw new ShellUnavailableException("Sleep prevention", "a system with a way to hold the machine awake (logind, Windows, macOS)");

    /// <summary>Queues an event, once per change of state.</summary>
    protected void Emit(PowerEventKind kind, PowerSource source = PowerSource.Unknown)
    {
        lock (_gate)
        {
            switch (kind)
            {
                case PowerEventKind.Suspending when _suspended:
                case PowerEventKind.Resumed when !_suspended:
                case PowerEventKind.ScreenLocked when _locked:
                case PowerEventKind.ScreenUnlocked when !_locked:
                case PowerEventKind.UserIdle when _idle:
                case PowerEventKind.UserActive when !_idle:
                case PowerEventKind.PowerSourceChanged when source == _source:
                    return;
            }

            switch (kind)
            {
                case PowerEventKind.Suspending: _suspended = true; break;
                case PowerEventKind.Resumed: _suspended = false; break;
                case PowerEventKind.ScreenLocked: _locked = true; break;
                case PowerEventKind.ScreenUnlocked: _locked = false; break;
                case PowerEventKind.UserIdle: _idle = true; break;
                case PowerEventKind.UserActive: _idle = false; break;
                case PowerEventKind.PowerSourceChanged: _source = source; break;
            }
        }

        _app.PostFromAnyThread(new PlatformEvent { Kind = PlatformEventKind.Power, PowerKind = kind, PowerSource = source });
    }

    /// <summary>Sets the source a later <see cref="PowerEventKind.PowerSourceChanged"/> is compared against, without an event.</summary>
    protected void SeedSource(PowerSource source)
    {
        lock (_gate)
        {
            _source = source;
        }
    }

    public abstract void Dispose();
}

/// <summary>The provider of a system that reports nothing.</summary>
internal sealed class NoPower(PlatformApp app) : PowerProvider(app)
{
    public override PowerCapabilities Capabilities => PowerCapabilities.None;

    public override void Dispose()
    {
    }
}

/// <summary>The headless backend's provider: it reports what a test makes it report.</summary>
internal sealed class HeadlessPower(PlatformApp app) : PowerProvider(app)
{
    private PowerSource _now;
    private TimeSpan? _threshold;

    public override PowerCapabilities Capabilities =>
        PowerCapabilities.SuspendResume | PowerCapabilities.ScreenLock | PowerCapabilities.UserIdle | PowerCapabilities.PowerSourceEvents | PowerCapabilities.PowerSourceQuery;

    public override PowerStatus Status => new(_now, -1);

    public override void SetIdleThreshold(TimeSpan? threshold) => _threshold = threshold;

    public void Raise(PowerEventKind kind, PowerSource source)
    {
        // Idle events follow the threshold, as a real system's do: with detection off none arrive.
        if (kind is PowerEventKind.UserIdle or PowerEventKind.UserActive && _threshold is null)
        {
            return;
        }

        if (kind == PowerEventKind.PowerSourceChanged)
        {
            _now = source;
        }

        Emit(kind, source);
    }

    public override void Dispose()
    {
    }
}
