namespace OnePlatform;

/// <summary>One connected screen as a program can know it; see <see cref="PlatformApp.GetDisplays"/>.</summary>
/// <param name="Name">The output's name where the system gives one (<c>DP-1</c>), else its description or a number.</param>
/// <param name="Bounds">
/// Where the screen sits on the desktop, in the desktop's logical units (the units window positions use, not physical pixels): one scaled
/// pixel on a screen with a scale of 2 covers two device pixels. Multiply the size by <paramref name="Scale"/> for the device pixels.
/// </param>
/// <param name="WorkArea">
/// The part of <paramref name="Bounds"/> not covered by panels and docks, or null where the system does not tell programs (Wayland: no
/// protocol reports the space compositors reserve for panels). Treat null as "the whole screen".
/// </param>
/// <param name="Scale">Device pixels per logical unit: 1, 2, or fractional on a screen scaled by the compositor. Never below 1/4 or above 16.</param>
/// <param name="IsPrimary">Whether this is the primary screen. Wayland has no primary screen: the compositor's first output is reported as primary so exactly one is.</param>
public sealed record PlatformDisplay(string Name, ScreenRect Bounds, ScreenRect? WorkArea, float Scale, bool IsPrimary);
