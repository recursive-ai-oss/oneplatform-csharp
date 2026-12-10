namespace OnePlatform;

/// <summary>Input settings the platform owns and apps follow so their touch feel matches the system's.</summary>
public static class PlatformInput
{
    /// <summary>The fallback used where the system has no setting: half a second, the delay Windows and iOS use.</summary>
    public static readonly TimeSpan DefaultLongPressTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long a finger or button must stay down, without moving past the touch slop, before it counts as a long press. Android answers with
    /// <c>ViewConfiguration.getLongPressTimeout</c> (the user's accessibility setting); everywhere else it is <see cref="DefaultLongPressTimeout"/>.
    /// Time the press with <see cref="PlatformEvent.TimestampMs"/>. Any thread.
    /// </summary>
    public static TimeSpan LongPressTimeout => AndroidActivityHost.Current is { } host ? host.LongPressTimeout : DefaultLongPressTimeout;
}
