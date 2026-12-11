namespace OnePlatform;

// User idle time from the compositor: ext-idle-notify-v1 (staging). The notification fires when the seat has had no input for the
// timeout, and again when input returns. Inhibitors (a video playing) are honoured by the compositor as it sees fit.
internal sealed unsafe partial class WaylandBackend
{
    private WlObject? _idleNotifier, _idleNotification;

    /// <summary>Whether the compositor offers ext-idle-notify-v1.</summary>
    internal bool HasIdleNotifier => _idleNotifier is not null && _seat is not null;

    /// <summary>
    /// Starts (or with null stops) watching for the seat going quiet for <paramref name="timeout"/>; <paramref name="changed"/> gets true when it
    /// does and false when input returns. Call from the thread that pumps the display.
    /// </summary>
    internal void WatchIdle(TimeSpan? timeout, Action<bool> changed)
    {
        _idleNotification?.Destroy(ExtIdleNotificationV1.Request.Destroy);
        _idleNotification = null;
        if (timeout is not { } t || _idleNotifier is not { } notifier || _seat is not { } seat)
        {
            _ = WlClient.DisplayFlush(_display);
            return;
        }

        var ms = (uint)Math.Clamp(t.TotalMilliseconds, 1, uint.MaxValue);
        var made = notifier.Create(ExtIdleNotifierV1.Request.GetIdleNotification, ExtIdleNotificationV1.Info, notifier.Version, [0, ms, WlObject.Arg(seat)]);
        made.Handler = (_, opcode, _) =>
        {
            if (opcode == ExtIdleNotificationV1.Event.Idled)
            {
                changed(true);
            }
            else if (opcode == ExtIdleNotificationV1.Event.Resumed)
            {
                changed(false);
            }
        };
        _idleNotification = made;
        _ = WlClient.DisplayFlush(_display);
    }

    internal override PowerProvider CreatePower(PlatformApp app) => new LinuxPower(app, new WaylandIdleSource(this));
}

/// <summary>The idle source of a Wayland session.</summary>
internal sealed class WaylandIdleSource(WaylandBackend backend) : LinuxIdleSource
{
    public override bool Available => backend.HasIdleNotifier;

    public override void Watch(TimeSpan? threshold, Action<bool> changed) => backend.WatchIdle(threshold, changed);

    public override void Dispose() => backend.WatchIdle(null, static _ => { });
}
