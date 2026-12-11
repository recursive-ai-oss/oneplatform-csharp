using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Power on Android: the battery's sticky broadcast for mains or battery and the charge (read on demand, no events), and the window's
/// keep-screen-on flag for <see cref="PowerInhibit.Idle"/>. Android offers no hold on system sleep without the wake-lock permission, which
/// an application grants itself in its manifest and which this library does not take on its behalf.
/// </summary>
internal sealed class AndroidPower : PowerProvider
{
    private readonly AndroidActivityHost _host;
    private int _holds;

    public AndroidPower(PlatformApp app, AndroidActivityHost host)
        : base(app) => _host = host;

    public override PowerCapabilities Capabilities =>
        _host.HasActivityHooks ? PowerCapabilities.PowerSourceQuery | PowerCapabilities.PreventIdle : PowerCapabilities.None;

    public override PowerStatus Status
    {
        get
        {
            if (_host.ReadPower() is not { } text)
            {
                return base.Status;
            }

            var plugged = false;
            var percent = -1;
            foreach (var part in text.Split(';'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var value = part[(eq + 1)..];
                switch (part[..eq])
                {
                    case "plugged":
                        plugged = value == "1";
                        break;
                    case "percent" when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 0 and <= 100:
                        percent = p;
                        break;
                }
            }

            return new PowerStatus(plugged ? PowerSource.Mains : PowerSource.Battery, percent);
        }
    }

    public override IDisposable Prevent(PowerInhibit what, string reason)
    {
        if ((what & PowerInhibit.Sleep) != 0)
        {
            throw new ShellUnavailableException("Sleep prevention", "a system that lets an app hold off sleep; Android only keeps the screen on (PowerInhibit.Idle)");
        }

        if (!_host.KeepScreenOn(true))
        {
            throw new ShellUnavailableException("Sleep prevention", "the platform activity (OnePlatformActivity.dex) with the keep-screen-on hook");
        }

        Interlocked.Increment(ref _holds);
        return new Hold(this);
    }

    public override void Dispose()
    {
    }

    private sealed class Hold(AndroidPower owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0 && Interlocked.Decrement(ref owner._holds) == 0)
            {
                _ = owner._host.KeepScreenOn(false);
            }
        }
    }
}

/// <summary>
/// Power on iOS: <c>UIDevice</c>'s battery state and level (read on demand) and <c>UIApplication.idleTimerDisabled</c> for
/// <see cref="PowerInhibit.Idle"/>. iOS lets an app that is in the foreground keep the screen on, and gives it no way to hold off sleep;
/// it reports no suspend, lock or idle events of the device (an app learns of backgrounding through <see cref="AppLifecycleState"/>).
/// </summary>
internal sealed class IosPower(PlatformApp app) : PowerProvider(app)
{
    private int _holds;

    public override PowerCapabilities Capabilities => PowerCapabilities.PowerSourceQuery | PowerCapabilities.PreventIdle;

    public override PowerStatus Status
    {
        get
        {
            var result = base.Status;
            IosObjc.OnMainWait(() =>
            {
                var device = IosObjc.Obj(IosObjc.Cls("UIDevice"), IosObjc.Sel("currentDevice"));
                IosObjc.Void(device, IosObjc.Sel("setBatteryMonitoringEnabled:"), (byte)1);
                // UIDeviceBatteryState: 0 unknown, 1 unplugged, 2 charging, 3 full.
                var state = (int)IosObjc.Int(device, IosObjc.Sel("batteryState"));
                var level = IosObjc.Float(device, IosObjc.Sel("batteryLevel"));
                var percent = level >= 0 ? (int)Math.Clamp(Math.Round(level * 100), 0, 100) : -1;
                result = state switch
                {
                    1 => new PowerStatus(PowerSource.Battery, percent),
                    2 or 3 => new PowerStatus(PowerSource.Mains, percent),
                    _ => new PowerStatus(PowerSource.Unknown, percent),
                };
            });
            return result;
        }
    }

    public override IDisposable Prevent(PowerInhibit what, string reason)
    {
        if ((what & PowerInhibit.Sleep) != 0)
        {
            throw new ShellUnavailableException("Sleep prevention", "a system that lets an app hold off sleep; iOS only keeps the screen on (PowerInhibit.Idle)");
        }

        if (Interlocked.Increment(ref _holds) == 1)
        {
            SetIdleTimerDisabled(true);
        }

        return new Hold(this);
    }

    private static void SetIdleTimerDisabled(bool disabled) =>
        IosObjc.OnMainWait(() =>
        {
            var application = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            IosObjc.Void(application, IosObjc.Sel("setIdleTimerDisabled:"), (byte)(disabled ? 1 : 0));
        });

    public override void Dispose()
    {
    }

    private sealed class Hold(IosPower owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0 && Interlocked.Decrement(ref owner._holds) == 0)
            {
                SetIdleTimerDisabled(false);
            }
        }
    }
}
