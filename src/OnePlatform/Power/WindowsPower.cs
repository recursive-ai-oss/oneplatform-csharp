using System.Runtime.InteropServices;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Power on Windows: <c>WM_POWERBROADCAST</c> for sleep, wake and mains or battery, <c>WM_WTSSESSION_CHANGE</c> (after
/// <c>WTSRegisterSessionNotification</c>) for the lock screen, <c>GetLastInputInfo</c> polled once a second while idle detection is on, and
/// <c>SetThreadExecutionState</c> on a thread of its own for the hold that keeps the machine awake.
/// </summary>
internal sealed unsafe partial class WindowsPower : PowerProvider
{
    internal const uint WmPowerBroadcast = 0x0218, WmWtsSessionChange = 0x02B1;
    private const nuint PbtApmSuspend = 0x4, PbtApmResumeSuspend = 0x7, PbtApmPowerStatusChange = 0xA, PbtApmResumeAutomatic = 0x12;
    private const nuint WtsSessionLock = 0x7, WtsSessionUnlock = 0x8;
    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x1, EsDisplayRequired = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetLastInputInfo")]
    private static partial int GetLastInputInfo(LastInputInfo* info);

    [LibraryImport("kernel32.dll", EntryPoint = "GetTickCount")]
    private static partial uint GetTickCount();

    [LibraryImport("kernel32.dll", EntryPoint = "GetSystemPowerStatus")]
    private static partial int GetSystemPowerStatus(SystemPowerStatus* status);

    [LibraryImport("kernel32.dll", EntryPoint = "SetThreadExecutionState")]
    private static partial uint SetThreadExecutionState(uint flags);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSRegisterSessionNotification")]
    private static partial int WTSRegisterSessionNotification(nint hwnd, uint flags);

    private readonly object _gate = new();
    private Timer? _timer;
    private TimeSpan _threshold;
    private bool _idle;

    public WindowsPower(PlatformApp app)
        : base(app) => SeedSource(ReadStatus().Source);

    public override PowerCapabilities Capabilities =>
        PowerCapabilities.SuspendResume | PowerCapabilities.ScreenLock | PowerCapabilities.UserIdle | PowerCapabilities.PowerSourceEvents
        | PowerCapabilities.PowerSourceQuery | PowerCapabilities.IdleTimeQuery | PowerCapabilities.PreventSleep | PowerCapabilities.PreventIdle;

    /// <summary>Asks Windows to send this window the session lock and unlock notices.</summary>
    internal static void Attach(nint hwnd) => _ = WTSRegisterSessionNotification(hwnd, 0 /* NOTIFY_FOR_THIS_SESSION */);

    /// <summary>Handles a window message that concerns power; any window may pass it, since repeats are dropped.</summary>
    internal void OnMessage(uint message, nuint wParam)
    {
        if (message == WmPowerBroadcast)
        {
            switch (wParam)
            {
                case PbtApmSuspend:
                    Emit(PowerEventKind.Suspending);
                    break;
                case PbtApmResumeAutomatic:
                case PbtApmResumeSuspend:
                    Emit(PowerEventKind.Resumed);
                    break;
                case PbtApmPowerStatusChange:
                    var s = ReadStatus().Source;
                    if (s != PowerSource.Unknown)
                    {
                        Emit(PowerEventKind.PowerSourceChanged, s);
                    }

                    break;
            }
        }
        else if (message == WmWtsSessionChange)
        {
            if (wParam == WtsSessionLock)
            {
                Emit(PowerEventKind.ScreenLocked);
            }
            else if (wParam == WtsSessionUnlock)
            {
                Emit(PowerEventKind.ScreenUnlocked);
            }
        }
    }

    private static PowerStatus ReadStatus()
    {
        SystemPowerStatus st = default;
        if (GetSystemPowerStatus(&st) == 0)
        {
            return new PowerStatus(PowerSource.Unknown, -1);
        }

        var source = st.AcLineStatus switch { 0 => PowerSource.Battery, 1 => PowerSource.Mains, _ => PowerSource.Unknown };
        return new PowerStatus(source, st.BatteryLifePercent <= 100 ? st.BatteryLifePercent : -1);
    }

    public override PowerStatus Status => ReadStatus();

    public override TimeSpan? IdleTime
    {
        get
        {
            LastInputInfo info = new() { Size = (uint)sizeof(LastInputInfo) };
            // Both counters are 32-bit milliseconds since boot and wrap together, so the unsigned difference is right across the wrap.
            return GetLastInputInfo(&info) == 0 ? null : TimeSpan.FromMilliseconds(unchecked(GetTickCount() - info.Time));
        }
    }

    public override void SetIdleThreshold(TimeSpan? threshold)
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _idle = false;
            if (threshold is not { } t)
            {
                return;
            }

            _threshold = t;
            // Windows reports no event for the user going quiet; a poll once a second, only while detection is on, finds the crossing.
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void Poll()
    {
        lock (_gate)
        {
            if (_timer is null || IdleTime is not { } time)
            {
                return;
            }

            var idle = time >= _threshold;
            if (idle == _idle)
            {
                return;
            }

            _idle = idle;
            Emit(idle ? PowerEventKind.UserIdle : PowerEventKind.UserActive);
        }
    }

    // The execution state belongs to the thread that sets it and lasts while the thread lives and keeps ES_CONTINUOUS, so each hold gets a
    // thread that sets it, waits for the release, clears it and ends.
    public override IDisposable Prevent(PowerInhibit what, string reason)
    {
        var flags = EsContinuous;
        if ((what & PowerInhibit.Sleep) != 0)
        {
            flags |= EsSystemRequired;
        }

        if ((what & PowerInhibit.Idle) != 0)
        {
            flags |= EsDisplayRequired;
        }

        var release = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        var ok = false;
        var thread = new Thread(() =>
        {
            ok = SetThreadExecutionState(flags) != 0;
            started.Set();
            if (ok)
            {
                release.Wait();
                _ = SetThreadExecutionState(EsContinuous);
            }
        })
        {
            IsBackground = true,
            Name = "OnePlatform power hold",
        };
        thread.Start();
        started.Wait();
        started.Dispose();
        if (!ok)
        {
            release.Dispose();
            throw new ShellUnavailableException("Sleep prevention", "Windows to accept SetThreadExecutionState");
        }

        return new Hold(release);
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private sealed class Hold(ManualResetEventSlim release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                release.Set();
            }
        }
    }
}
