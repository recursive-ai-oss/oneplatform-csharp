using System.Globalization;

namespace OnePlatform;

/// <summary>The colour scheme the user chose for apps (Media Queries 5, <c>prefers-color-scheme</c>).</summary>
public enum ColorScheme : byte
{
    /// <summary>Dark text on a light background. Also what a system with no preference reports.</summary>
    Light,

    /// <summary>Light text on a dark background.</summary>
    Dark,
}

/// <summary>The contrast the user asked for (Media Queries 5, <c>prefers-contrast</c>).</summary>
public enum ContrastPreference : byte
{
    /// <summary>No preference.</summary>
    NoPreference,

    /// <summary>The user wants more contrast between text and background.</summary>
    More,

    /// <summary>The user wants less contrast.</summary>
    Less,

    /// <summary>The user chose their own colours (a high-contrast theme), which <see cref="SystemAppearance.ForcedColors"/> reports in full.</summary>
    Custom,
}

/// <summary>How precisely a pointing device can aim (Media Queries 4, <c>pointer</c> and <c>any-pointer</c>). Combine the flags for <c>any-pointer</c>.</summary>
[Flags]
public enum PointerPrecision : byte
{
    /// <summary>No pointing device.</summary>
    None = 0,

    /// <summary>A finger on a touch screen: aiming is approximate.</summary>
    Coarse = 1,

    /// <summary>A mouse, trackpad or pen: aiming is exact.</summary>
    Fine = 2,
}

/// <summary>An opaque colour in sRGB, each channel 0 to 255.</summary>
public readonly record struct SystemColor(byte R, byte G, byte B)
{
    /// <summary>The colour as <c>#rrggbb</c>, the form CSS takes.</summary>
    public string ToHex() => string.Create(CultureInfo.InvariantCulture, $"#{R:x2}{G:x2}{B:x2}");

    /// <summary>Reads <c>rrggbb</c> or <c>#rrggbb</c>; false for anything else.</summary>
    public static bool TryParse(string? text, out SystemColor color)
    {
        color = default;
        if (text is null)
        {
            return false;
        }

        var s = text.AsSpan().Trim();
        if (s.Length > 0 && s[0] == '#')
        {
            s = s[1..];
        }

        if (s.Length != 6 || !int.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
        {
            return false;
        }

        color = new SystemColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }
}

/// <summary>
/// The colours a high-contrast or forced-colors theme assigns to the roles CSS names (CSS Color 4, "System Colors"). Only the roles
/// the operating system defines are here; the others are derived from them.
/// </summary>
/// <param name="Canvas">Page background (<c>Canvas</c>); also the field background (<c>Field</c>).</param>
/// <param name="CanvasText">Text on the page (<c>CanvasText</c>); also field text (<c>FieldText</c>).</param>
/// <param name="LinkText">Links (<c>LinkText</c>).</param>
/// <param name="GrayText">Disabled text (<c>GrayText</c>).</param>
/// <param name="Highlight">Selected items' background (<c>Highlight</c>).</param>
/// <param name="HighlightText">Selected items' text (<c>HighlightText</c>).</param>
/// <param name="ButtonFace">Button background (<c>ButtonFace</c>).</param>
/// <param name="ButtonText">Button text (<c>ButtonText</c>).</param>
public sealed record ForcedColorPalette(
    SystemColor Canvas,
    SystemColor CanvasText,
    SystemColor LinkText,
    SystemColor GrayText,
    SystemColor Highlight,
    SystemColor HighlightText,
    SystemColor ButtonFace,
    SystemColor ButtonText);

/// <summary>
/// A snapshot of how the user set up their system: the values CSS media features report, the accent colour and the text size, and what
/// pointing devices the machine has. Read it from <see cref="PlatformApp.Appearance"/>; it is immutable, and a new snapshot replaces it
/// when the system changes (<see cref="PlatformEventKind.AppearanceChanged"/>). The defaults are what a system with no preferences reports.
/// </summary>
public sealed record SystemAppearance
{
    /// <summary>What a desktop with no preferences set reports: light, no reduced motion, normal text, a mouse.</summary>
    public static SystemAppearance Default { get; } = new();

    /// <summary><c>prefers-color-scheme</c>.</summary>
    public ColorScheme ColorScheme { get; init; }

    /// <summary><c>prefers-reduced-motion: reduce</c>: the user asked for less animation.</summary>
    public bool ReducedMotion { get; init; }

    /// <summary><c>prefers-reduced-transparency: reduce</c>: the user asked for opaque surfaces.</summary>
    public bool ReducedTransparency { get; init; }

    /// <summary><c>prefers-contrast</c>.</summary>
    public ContrastPreference Contrast { get; init; }

    /// <summary><c>forced-colors: active</c>: the system overrides the app's colours with <see cref="ForcedPalette"/>.</summary>
    public bool ForcedColors { get; init; }

    /// <summary>The system colours while <see cref="ForcedColors"/> is on, when the system tells them; otherwise null.</summary>
    public ForcedColorPalette? ForcedPalette { get; init; }

    /// <summary>The user's accent colour (CSS <c>AccentColor</c>), or null when the system has none.</summary>
    public SystemColor? AccentColor { get; init; }

    private readonly double _textScale = 1;

    /// <summary>
    /// How much larger than normal the user wants text: 1 is normal, 1.3 is 130%. Always finite and between 0.5 and 4; a value outside that
    /// range is clamped and a non-number becomes 1.
    /// </summary>
    public double TextScale
    {
        get => _textScale;
        init => _textScale = double.IsFinite(value) ? Math.Clamp(value, 0.5, 4) : 1;
    }

    /// <summary><c>pointer</c>: the primary pointing device's precision (one value, never a combination).</summary>
    public PointerPrecision PrimaryPointer { get; init; } = PointerPrecision.Fine;

    /// <summary><c>any-pointer</c>: every precision some attached device has.</summary>
    public PointerPrecision AnyPointer { get; init; } = PointerPrecision.Fine;

    /// <summary><c>hover</c>: whether the primary pointer can hover over elements without pressing.</summary>
    public bool Hover { get; init; } = true;

    /// <summary><c>any-hover</c>: whether any attached pointer can hover.</summary>
    public bool AnyHover { get; init; } = true;
}

/// <summary>Where a <see cref="SystemAppearance"/> comes from on this system and whether it follows the system's changes.</summary>
/// <param name="IsLive">True when the values are read from the system and changes arrive; false when they are defaults or an override.</param>
/// <param name="Source">A short name of the system service the values come from, for logs (for example <c>xdg-desktop-portal</c>).</param>
/// <param name="Reason">When <paramref name="IsLive"/> is false because the system could not be asked, why, in words that name the fix; otherwise null.</param>
public sealed record AppearanceAvailability(bool IsLive, string Source, string? Reason);
