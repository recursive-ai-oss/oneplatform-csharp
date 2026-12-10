using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>
/// Windows: the documented per-user registry values for the app theme, transparency and text size, <c>SystemParametersInfo</c> for
/// animations and high contrast, <c>GetSysColor</c> for the high-contrast palette, the DWM colorization colour for the accent, and
/// <c>GetSystemMetrics</c> for the pointing devices. Changes arrive as <c>WM_SETTINGCHANGE</c>, <c>WM_THEMECHANGED</c> and
/// <c>WM_SYSCOLORCHANGE</c> in an app window, which <see cref="AppearanceHints"/> carries to the tracker.
/// </summary>
internal sealed unsafe partial class WindowsAppearanceSource : IAppearanceSource
{
    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private const uint RrfRtRegDword = 0x10;
    private const uint SpiGetHighContrast = 0x0042, SpiGetClientAreaAnimation = 0x1042;
    private const uint HcfHighContrastOn = 0x1;

    // GetSystemMetrics indexes (Microsoft Learn, "GetSystemMetrics").
    private const int SmMousePresent = 19, SmDigitizer = 94, SmMaximumTouches = 95;
    private const int NidIntegratedTouch = 0x1, NidExternalTouch = 0x2, NidReady = 0x80;

    // GetSysColor indexes.
    private const int ColorWindow = 5, ColorWindowText = 8, ColorHighlight = 13, ColorHighlightText = 14, ColorBtnFace = 15,
        ColorGrayText = 17, ColorBtnText = 18, ColorHotlight = 26;

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        public uint Size;
        public uint Flags;
        public nint DefaultScheme;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "RegGetValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValue(nint key, string subKey, string value, uint flags, nint type, out uint data, ref uint size);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, ref HighContrast value, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, out int value, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetSysColor")]
    private static partial uint GetSysColor(int index);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetColorizationColor")]
    private static partial int DwmGetColorizationColor(out uint color, [MarshalAs(UnmanagedType.Bool)] out bool opaque);

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static partial int GetSystemMetrics(int index);

    /// <summary>What Windows says, before it is mapped to a <see cref="SystemAppearance"/>. A null registry value is one that is not set.</summary>
    internal readonly record struct Values(
        uint? AppsUseLightTheme,
        uint? EnableTransparency,
        uint? TextScalePercent,
        bool? ClientAreaAnimation,
        bool HighContrast,
        uint? AccentArgb,
        ForcedColorPalette? Palette,
        bool MousePresent,
        bool TouchReady);

    public AppearanceAvailability Availability { get; } = new(true, "Windows settings", null);

    public SystemAppearance Read() => Map(ReadValues());

    // Window messages carry the changes; nothing to subscribe to here.
    public void Watch(Action changed)
    {
    }

    public void Dispose()
    {
    }

    internal static SystemAppearance Map(Values v)
    {
        var a = SystemAppearance.Default;
        a = a with
        {
            ColorScheme = v.AppsUseLightTheme == 0 ? ColorScheme.Dark : ColorScheme.Light,
            ReducedTransparency = v.EnableTransparency == 0,
            ReducedMotion = v.ClientAreaAnimation == false,
            ForcedColors = v.HighContrast,
            ForcedPalette = v.HighContrast ? v.Palette : null,
            Contrast = v.HighContrast ? ContrastPreference.Custom : ContrastPreference.NoPreference,
            TextScale = v.TextScalePercent is { } p && p > 0 ? p / 100.0 : 1,
        };
        if (v.AccentArgb is { } argb)
        {
            a = a with { AccentColor = new SystemColor((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb) };
        }

        // A mouse (or none found: a desktop) is the primary pointer; a touch screen alone makes touch primary.
        var touchOnly = v.TouchReady && !v.MousePresent;
        var any = (v.MousePresent || !v.TouchReady ? PointerPrecision.Fine : 0) | (v.TouchReady ? PointerPrecision.Coarse : 0);
        return a with
        {
            PrimaryPointer = touchOnly ? PointerPrecision.Coarse : PointerPrecision.Fine,
            AnyPointer = any,
            Hover = !touchOnly,
            AnyHover = !touchOnly,
        };
    }

    private static Values ReadValues()
    {
        const string personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        var hc = new HighContrast { Size = (uint)sizeof(HighContrast) };
        var highContrast = SystemParametersInfo(SpiGetHighContrast, hc.Size, ref hc, 0) && (hc.Flags & HcfHighContrastOn) != 0;
        bool? animation = SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var anim, 0) ? anim != 0 : null;
        uint? accent = DwmGetColorizationColor(out var color, out _) >= 0 ? color : null;
        var digitizer = GetSystemMetrics(SmDigitizer);
        var touch = GetSystemMetrics(SmMaximumTouches) > 0 && (digitizer & NidReady) != 0 && (digitizer & (NidIntegratedTouch | NidExternalTouch)) != 0;
        return new Values(
            Dword(personalize, "AppsUseLightTheme"),
            Dword(personalize, "EnableTransparency"),
            Dword(@"Software\Microsoft\Accessibility", "TextScaleFactor"),
            animation,
            highContrast,
            accent,
            highContrast ? Palette() : null,
            GetSystemMetrics(SmMousePresent) != 0,
            touch);
    }

    private static uint? Dword(string subKey, string name)
    {
        uint size = sizeof(uint);
        return RegGetValue(HkeyCurrentUser, subKey, name, RrfRtRegDword, 0, out var data, ref size) == 0 ? data : null;
    }

    // GetSysColor returns 0x00BBGGRR.
    private static SystemColor Sys(int index)
    {
        var c = GetSysColor(index);
        return new SystemColor((byte)c, (byte)(c >> 8), (byte)(c >> 16));
    }

    private static ForcedColorPalette Palette() => new(
        Sys(ColorWindow), Sys(ColorWindowText), Sys(ColorHotlight), Sys(ColorGrayText),
        Sys(ColorHighlight), Sys(ColorHighlightText), Sys(ColorBtnFace), Sys(ColorBtnText));
}
