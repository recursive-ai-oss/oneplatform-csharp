using System.IO.Pipes;
using OnePlatform.DBus;
using OnePlatform.Tests.DBus;

namespace OnePlatform.Tests;

public class HeadlessPowerTests
{
    private static PlatformApp Headless() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

    private static List<PlatformEvent> Drain(PlatformApp app)
    {
        app.PumpEvents();
        var list = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            list.Add(e);
        }

        return list;
    }

    [Fact]
    public void SimulatedEventsArriveInOrderAndRepeatsAreDropped()
    {
        using var app = Headless();
        var power = app.Power;
        power.Simulate(PowerEventKind.Suspending);
        power.Simulate(PowerEventKind.Suspending);
        power.Simulate(PowerEventKind.Resumed);
        power.Simulate(PowerEventKind.ScreenLocked);
        power.Simulate(PowerEventKind.PowerSourceChanged, PowerSource.Battery);
        power.Simulate(PowerEventKind.PowerSourceChanged, PowerSource.Battery);
        var seen = Drain(app).Where(e => e.Kind == PlatformEventKind.Power).Select(e => (e.PowerKind, e.PowerSource)).ToArray();
        Assert.Equal(
            [(PowerEventKind.Suspending, PowerSource.Unknown), (PowerEventKind.Resumed, PowerSource.Unknown), (PowerEventKind.ScreenLocked, PowerSource.Unknown), (PowerEventKind.PowerSourceChanged, PowerSource.Battery)],
            seen);
        Assert.Equal(PowerSource.Battery, power.Status.Source);
    }

    [Fact]
    public void IdleEventsFollowTheThreshold()
    {
        using var app = Headless();
        app.Power.Simulate(PowerEventKind.UserIdle);
        Assert.Empty(Drain(app));
        app.Power.SetIdleThreshold(TimeSpan.FromMinutes(1));
        app.Power.Simulate(PowerEventKind.UserIdle);
        app.Power.Simulate(PowerEventKind.UserActive);
        Assert.Equal([PowerEventKind.UserIdle, PowerEventKind.UserActive], Drain(app).Select(e => e.PowerKind));
        Assert.Throws<ArgumentOutOfRangeException>(() => app.Power.SetIdleThreshold(TimeSpan.FromMilliseconds(10)));
    }

    [Fact]
    public void HoldsNeedAReasonAndSomethingToHold()
    {
        using var app = Headless();
        Assert.Throws<ArgumentException>(() => app.Power.PreventSleep(0, "x"));
        Assert.Throws<ArgumentException>(() => app.Power.PreventSleep(PowerInhibit.Sleep, " "));
        Assert.Throws<OnePlatform.Shell.ShellUnavailableException>(() => app.Power.PreventSleep(PowerInhibit.Sleep, "recording"));
    }
}

/// <summary>
/// The Linux provider against stand-ins for logind, UPower and the screen saver service on two private buses, written from their D-Bus
/// documentation. Signals are injected as the real services send them.
/// </summary>
public sealed class LinuxPowerTests : IClassFixture<PrivateBus>
{
    private const string Login = "org.freedesktop.login1", LoginPath = "/org/freedesktop/login1", SessionPath = "/org/freedesktop/login1/session/_31";
    private readonly PrivateBus _system;

    public LinuxPowerTests(PrivateBus system) => _system = system;

    private sealed class Rig : IDisposable
    {
        public required PrivateBus Session;
        public required DBusConnection Logind, Desktop;
        public required PlatformApp App;
        public required LinuxPower Power;
        public readonly List<(string What, string Why)> Inhibits = [];
        public readonly List<AnonymousPipeServerStream> Pipes = [];
        public readonly List<uint> Cookies = [];
        public readonly List<uint> Released = [];

        public void Dispose()
        {
            Power.Dispose();
            App.Dispose();
            Logind.Dispose();
            Desktop.Dispose();
            foreach (var p in Pipes)
            {
                p.Dispose();
            }

            Session.Dispose();
        }
    }

    private Rig Start()
    {
        Assert.SkipWhen(_system.Address is null, "dbus-daemon is not installed");
        var session = new PrivateBus();
        var rig = new Rig
        {
            Session = session,
            Logind = DBusConnection.ConnectWithUnixFds(_system.Address!),
            Desktop = DBusConnection.Connect(session.Address!),
            App = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false }),
            Power = null!,
        };
        rig.Logind.RequestName(Login);
        rig.Logind.Export(LoginPath, new FakeInterface(Login + ".Manager", m =>
        {
            switch (m.Member)
            {
                case "GetSessionByPID":
                    return [DBusValue.FromObjectPath(SessionPath)];
                case "Inhibit":
                    rig.Inhibits.Add((m.Body[0].GetString(), m.Body[2].GetString()));
                    var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
                    rig.Pipes.Add(pipe);
                    m.ReplyUnixFds = [new Microsoft.Win32.SafeHandles.SafeFileHandle(pipe.ClientSafePipeHandle.DangerousGetHandle(), ownsHandle: false)];
                    return [DBusValue.FromUnixFd(0)];
            }

            return null;
        }));
        rig.Logind.RequestName("org.freedesktop.UPower");
        rig.Logind.Export("/org/freedesktop/UPower", new FakeInterface("org.freedesktop.UPower", _ => null, new() { ["OnBattery"] = DBusValue.FromBoolean(false) }));
        rig.Logind.Export("/org/freedesktop/UPower/devices/DisplayDevice", new FakeInterface("org.freedesktop.UPower.Device", _ => null, new() { ["IsPresent"] = DBusValue.FromBoolean(true), ["Percentage"] = DBusValue.FromDouble(81.6) }));
        rig.Desktop.RequestName("org.freedesktop.ScreenSaver");
        uint next = 100;
        rig.Desktop.Export("/ScreenSaver", new FakeInterface("org.freedesktop.ScreenSaver", m =>
        {
            switch (m.Member)
            {
                case "Inhibit":
                    rig.Cookies.Add(next);
                    return [DBusValue.FromUInt32(next++)];
                case "UnInhibit":
                    rig.Released.Add(m.Body[0].GetUInt32());
                    return [];
            }

            return null;
        }));
        rig.Power = new LinuxPower(rig.App, null, _system.Address, session.Address);
        return rig;
    }

    private static List<PowerEventKind> Collect(PlatformApp app, int count, int timeoutMs = 3000)
    {
        var seen = new List<PowerEventKind>();
        var end = Environment.TickCount64 + timeoutMs;
        while (seen.Count < count && Environment.TickCount64 < end)
        {
            app.PumpEvents(20);
            while (app.TryGetEvent(out var e))
            {
                if (e.Kind == PlatformEventKind.Power)
                {
                    seen.Add(e.PowerKind);
                }
            }
        }

        return seen;
    }

    [Fact]
    public void SleepLockAndTheLockScreenAreReported()
    {
        using var rig = Start();
        Assert.Equal(
            PowerCapabilities.SuspendResume | PowerCapabilities.ScreenLock | PowerCapabilities.PreventSleep | PowerCapabilities.PreventIdle | PowerCapabilities.PowerSourceEvents | PowerCapabilities.PowerSourceQuery,
            rig.Power.Capabilities);
        rig.Logind.EmitSignal(LoginPath, Login + ".Manager", "PrepareForSleep", DBusValue.FromBoolean(true));
        rig.Logind.EmitSignal(LoginPath, Login + ".Manager", "PrepareForSleep", DBusValue.FromBoolean(false));
        rig.Logind.EmitSignal(SessionPath, Login + ".Session", "Lock");
        rig.Logind.EmitSignal("/org/freedesktop/login1/session/_99", Login + ".Session", "Unlock"); // another session: ignored
        rig.Logind.EmitSignal(SessionPath, Login + ".Session", "Unlock");
        Assert.Equal([PowerEventKind.Suspending, PowerEventKind.Resumed, PowerEventKind.ScreenLocked, PowerEventKind.ScreenUnlocked], Collect(rig.App, 4));

        // The desktop's own lock screen speaks on the session bus, a different connection, so it is checked on its own.
        rig.Desktop.EmitSignal("/ScreenSaver", "org.freedesktop.ScreenSaver", "ActiveChanged", DBusValue.FromBoolean(true));
        Assert.Equal([PowerEventKind.ScreenLocked], Collect(rig.App, 1));
        rig.Desktop.EmitSignal("/ScreenSaver", "org.freedesktop.ScreenSaver", "ActiveChanged", DBusValue.FromBoolean(true));
        rig.Desktop.EmitSignal("/ScreenSaver", "org.freedesktop.ScreenSaver", "ActiveChanged", DBusValue.FromBoolean(false));
        Assert.Equal([PowerEventKind.ScreenUnlocked], Collect(rig.App, 2, 1000));
    }

    [Fact]
    public void MainsAndBatteryAreReadAndFollowed()
    {
        using var rig = Start();
        var status = rig.Power.Status;
        Assert.Equal(PowerSource.Mains, status.Source);
        Assert.Equal(82, status.BatteryPercent);
        rig.Logind.EmitPropertiesChanged("/org/freedesktop/UPower", "org.freedesktop.UPower", [new("OnBattery", DBusValue.FromBoolean(true))]);
        var seen = new List<PlatformEvent>();
        var end = Environment.TickCount64 + 3000;
        while (!seen.Any(e => e.Kind == PlatformEventKind.Power) && Environment.TickCount64 < end)
        {
            rig.App.PumpEvents(20);
            while (rig.App.TryGetEvent(out var e))
            {
                seen.Add(e);
            }
        }

        var power = Assert.Single(seen, e => e.Kind == PlatformEventKind.Power);
        Assert.Equal((PowerEventKind.PowerSourceChanged, PowerSource.Battery), (power.PowerKind, power.PowerSource));
    }

    [Fact]
    public async Task ASleepHoldIsTheInhibitorDescriptorAndReleasingClosesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rig = Start();
        var hold = rig.Power.Prevent(PowerInhibit.Sleep, "Recording a meeting");
        Assert.Equal([("sleep", "Recording a meeting")], rig.Inhibits);
        // The stand-in keeps only the read end; the write end it handed over is now the app's alone.
        rig.Pipes[0].DisposeLocalCopyOfClientHandle();
        var read = rig.Pipes[0].ReadAsync(new byte[1], ct).AsTask();
        Assert.NotSame(read, await Task.WhenAny(read, Task.Delay(300, ct)));
        hold.Dispose();
        hold.Dispose();
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(3000, ct)));
        Assert.Equal(0, await read);
    }

    [Fact]
    public void AnIdleHoldGoesThroughTheScreenSaverService()
    {
        using var rig = Start();
        var hold = rig.Power.Prevent(PowerInhibit.Idle, "Presenting");
        Assert.Equal([100u], rig.Cookies);
        Assert.Empty(rig.Released);
        hold.Dispose();
        hold.Dispose();
        Assert.Equal([100u], rig.Released);
    }

    [Fact]
    public void WithoutAnyBusNothingIsReportedAndHoldsAreTyped()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        using var power = new LinuxPower(app, null, "unix:path=/nonexistent/oneplatform-test-bus", "unix:path=/nonexistent/oneplatform-test-bus");
        Assert.Equal(PowerCapabilities.None, power.Capabilities);
        Assert.Equal(PowerSource.Unknown, power.Status.Source);
        Assert.Throws<OnePlatform.Shell.ShellUnavailableException>(() => power.Prevent(PowerInhibit.Sleep, "x"));
        Assert.Throws<OnePlatform.Shell.ShellUnavailableException>(() => power.SetIdleThreshold(TimeSpan.FromMinutes(1)));
    }
}
