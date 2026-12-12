# System appearance

`PlatformApp.Appearance` is a snapshot of how the user set up the system, in the terms CSS media queries use, so a page or an app can follow it: dark or light, less motion, more contrast, a forced-colors theme, bigger text, and which pointing devices there are.

```csharp
var a = app.Appearance;
if (a.ColorScheme == ColorScheme.Dark) UseDarkTheme();
if (a.ReducedMotion) TurnOffAnimations();
Scale(a.TextScale);                       // 1.0 normal, 1.3 is 130%

while (app.TryGetEvent(out var e))
{
    if (e.Kind == PlatformEventKind.AppearanceChanged) Apply(app.Appearance);
}
```

The first read starts watching the system. When the user changes a setting, `PumpEvents` queues `PlatformEventKind.AppearanceChanged` and `Appearance` holds the new snapshot. Snapshots are immutable and compare by value; a change that leaves every value as it was queues nothing. Use `Appearance` from the thread that pumps events.

On Linux the portal is asked on a worker thread, never on the caller's: the first `Appearance` holds the locally known values (the defaults and the pointing devices) and the portal's answer, within 5 seconds or never, arrives as `AppearanceChanged`. A desktop with a dead portal backend costs the app no start-up time.

| Property | CSS media feature | Notes |
|---|---|---|
| `ColorScheme` | `prefers-color-scheme` | Light when the system has no preference. |
| `ReducedMotion` | `prefers-reduced-motion: reduce` | |
| `ReducedTransparency` | `prefers-reduced-transparency: reduce` | |
| `Contrast` | `prefers-contrast` | `NoPreference`, `More`, `Less`, `Custom` (a high-contrast theme). |
| `ForcedColors`, `ForcedPalette` | `forced-colors: active` | The palette holds the system colours (`Canvas`, `CanvasText`, `LinkText`, `GrayText`, `Highlight`, `HighlightText`, `ButtonFace`, `ButtonText`) where the system tells them (Windows). |
| `AccentColor` | `AccentColor` system colour | Null when the system has none. |
| `TextScale` | none: the user's text size | 1 is normal. Always between 0.5 and 4. |
| `PrimaryPointer`, `AnyPointer` | `pointer`, `any-pointer` | `None`, `Coarse` (a finger), `Fine` (mouse, trackpad, pen). `AnyPointer` combines the flags. |
| `Hover`, `AnyHover` | `hover`, `any-hover` | |

`PlatformApp.AppearanceSource` says where the values come from and whether they follow the system. When the system cannot be asked (no session bus, no portal) it is not live, the values are `SystemAppearance.Default` and the reason names what to install.

`PlatformApp.OverrideAppearance(snapshot)` replaces what the system says until called with `null`. A test or tool uses it to see an app in dark mode, with reduced motion or on a touch screen without touching the machine's settings. The headless backend never reads the machine it runs on; its values are the defaults until overridden.

## Where each system's values come from

| System | Source | Changes |
|---|---|---|
| Linux (Wayland, X11) | The XDG Desktop Portal `org.freedesktop.portal.Settings` interface (`ReadAll`): `org.freedesktop.appearance` `color-scheme`, `accent-color`, `contrast` and `reduced-motion`; the GNOME `org.gnome.desktop.interface` `text-scaling-factor` and `enable-animations`; the KDE `forceFontDPI` (text size as DPI over 96) and `AnimationDurationFactor` (0 turns animations off), where the portal publishes them. Pointing devices from the kernel's input device list: a device with `INPUT_PROP_DIRECT` is a touch screen, one with a `mouse` handler a mouse or touchpad; with nothing found the desktop default (a mouse) stands. | The portal's `SettingChanged` signal. Pointing devices are read again on every change but plugging one in is not itself a change. |
| Windows | Per-user registry values `AppsUseLightTheme`, `EnableTransparency` and `TextScaleFactor`; `SystemParametersInfo` for client-area animation and high contrast; `GetSysColor` for the high-contrast palette; the DWM colorization colour for the accent; `GetSystemMetrics` for mouse and touch. | `WM_SETTINGCHANGE`, `WM_THEMECHANGED` and `WM_SYSCOLORCHANGE` in an app window. |
| macOS | The application's `effectiveAppearance` (the `AppleInterfaceStyle` default before an application object exists); `NSColor.controlAccentColor`; `NSWorkspace` `accessibilityDisplayShouldReduceMotion`, `...ReduceTransparency`, `...IncreaseContrast`. No system text scale, no forced colors; a trackpad or mouse is always there. | Workspace accessibility-options notification; the distributed `AppleInterfaceThemeChangedNotification` and `AppleColorPreferencesChangedNotification`. |
| Android | The platform activity (`OnePlatformActivity`, see [Mobile apps](mobile.md)) reads `Configuration.uiMode` (night mode) and `fontScale`, the animator duration scale (0 means reduced motion), `UiModeManager.getContrast` (API 34), the system accent colour (API 31) and the input devices. A phone without a mouse is coarse and cannot hover. | The configuration change callback and a return to the foreground (the animation scale has no callback of its own). |
| iOS | `UIScreen.mainScreen.traitCollection.userInterfaceStyle`; `UIApplication.preferredContentSizeCategory` mapped to the body text size Apple publishes (Large is 1, the largest accessibility size about 3.1); `UIAccessibility` reduce motion, darker system colours, reduce transparency. Touch is coarse and cannot hover; a connected mouse or trackpad (`GCMouse.mice`) adds fine, hovering pointers to `AnyPointer` and `AnyHover`. | The accessibility and content size notifications, and the view's trait changes (light and dark). |
| Browser | `matchMedia` for every feature above; the text scale is the page's root font size over 16 px (it does not change live). | The queries' `change` events. |

Windows reports high contrast as `ForcedColors` with `Contrast.Custom`; macOS reports "increase contrast" as `Contrast.More`; Android and iOS have no forced-colors mode.
