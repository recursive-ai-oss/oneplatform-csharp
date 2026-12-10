using System.Runtime.InteropServices;
using OnePlatform.Cocoa;

namespace OnePlatform;

/// <summary>
/// macOS: <c>NSApplication.effectiveAppearance</c> for the colour scheme, <c>NSColor.controlAccentColor</c> for the accent,
/// <c>NSWorkspace</c>'s accessibility display options for reduced motion, transparency and contrast. The notification centers tell of
/// changes. macOS has no system text scale, no forced-colors mode, and always a trackpad or mouse, so those stay at their defaults.
/// </summary>
internal sealed unsafe class MacAppearanceSource : IAppearanceSource
{
    private const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";
    private static nint s_observerClass;
    private nint _observer;

    public AppearanceAvailability Availability { get; } = new(true, "AppKit", null);

    public SystemAppearance Read()
    {
        using var pool = new Pool();
        var a = SystemAppearance.Default;
        if (IsDark())
        {
            a = a with { ColorScheme = ColorScheme.Dark };
        }

        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        a = a with
        {
            ReducedMotion = Msg.Flag(workspace, ObjC.Sel("accessibilityDisplayShouldReduceMotion")) != 0,
            ReducedTransparency = Msg.Flag(workspace, ObjC.Sel("accessibilityDisplayShouldReduceTransparency")) != 0,
            Contrast = Msg.Flag(workspace, ObjC.Sel("accessibilityDisplayShouldIncreaseContrast")) != 0 ? ContrastPreference.More : ContrastPreference.NoPreference,
            AccentColor = Accent(),
        };
        return a;
    }

    // An app asks its application object, whose effective appearance is what its windows draw in. Without one (a tool reading the
    // settings, which must not create the application object and with it a dock entry) the user default the system keeps for the
    // light/dark choice answers: "Dark" while dark, absent while light.
    private static bool IsDark()
    {
        var app = ExistingApplication();
        if (app != 0)
        {
            var appearance = ObjC.Send(app, "effectiveAppearance");
            if (appearance == 0)
            {
                return false;
            }

            var names = stackalloc nint[2] { ObjC.NSString("NSAppearanceNameAqua"), ObjC.NSString("NSAppearanceNameDarkAqua") };
            var list = Msg.Obj(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObjects:count:"), (nint)names, (nuint)2);
            var best = Msg.Obj(appearance, ObjC.Sel("bestMatchFromAppearancesWithNames:"), list);
            return best != 0 && ObjC.ToManaged(best) == "NSAppearanceNameDarkAqua";
        }

        var defaults = ObjC.Send(ObjC.Class("NSUserDefaults"), "standardUserDefaults");
        var style = Msg.Obj(defaults, ObjC.Sel("stringForKey:"), ObjC.NSString("AppleInterfaceStyle"));
        return style != 0 && ObjC.ToManaged(style) == "Dark";
    }

    // The NSApp global is set once NSApplication.sharedApplication has run; reading it creates nothing.
    private static nint ExistingApplication() =>
        NativeLibrary.TryLoad(AppKitPath, out var lib) && NativeLibrary.TryGetExport(lib, "NSApp", out var p) ? *(nint*)p : 0;

    // controlAccentColor is a dynamic colour; it is converted to sRGB to read its components.
    private static SystemColor? Accent()
    {
        var accent = ObjC.Send(ObjC.Class("NSColor"), "controlAccentColor");
        var space = ObjC.Send(ObjC.Class("NSColorSpace"), "sRGBColorSpace");
        if (accent == 0 || space == 0)
        {
            return null;
        }

        var rgb = Msg.Obj(accent, ObjC.Sel("colorUsingColorSpace:"), space);
        if (rgb == 0)
        {
            return null;
        }

        byte Channel(string name) => (byte)Math.Clamp((int)Math.Round(Msg.Dbl(rgb, ObjC.Sel(name)) * 255), 0, 255);
        return new SystemColor(Channel("redComponent"), Channel("greenComponent"), Channel("blueComponent"));
    }

    public void Watch(Action changed)
    {
        if (_observer != 0)
        {
            return;
        }

        if (s_observerClass == 0)
        {
            s_observerClass = ObjC.DefineClass("OnePlatformAppearanceObserver", "NSObject",
                [("appearanceChanged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Changed, "v@:@")]);
        }

        _observer = Msg.Obj(Msg.Obj(s_observerClass, ObjC.Sel("alloc")), ObjC.Sel("init"));
        var add = ObjC.Sel("addObserver:selector:name:object:");
        var selector = ObjC.Sel("appearanceChanged:");
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        var workspaceCenter = ObjC.Send(workspace, "notificationCenter");
        Msg.Void(workspaceCenter, add, _observer, selector, AppKitGlobal("NSWorkspaceAccessibilityDisplayOptionsDidChangeNotification"), (nint)0);

        // The system posts these to every app when the user flips light and dark or picks an accent colour.
        var distributed = ObjC.Send(ObjC.Class("NSDistributedNotificationCenter"), "defaultCenter");
        if (distributed != 0)
        {
            Msg.Void(distributed, add, _observer, selector, ObjC.NSString("AppleInterfaceThemeChangedNotification"), (nint)0);
            Msg.Void(distributed, add, _observer, selector, ObjC.NSString("AppleColorPreferencesChangedNotification"), (nint)0);
        }
    }

    private static nint AppKitGlobal(string symbol)
    {
        if (NativeLibrary.TryLoad(AppKitPath, out var lib) && NativeLibrary.TryGetExport(lib, symbol, out var p))
        {
            return *(nint*)p;
        }

        return ObjC.NSString(symbol);
    }

    [UnmanagedCallersOnly]
    private static void Changed(nint self, nint cmd, nint notification) => AppearanceHints.Raise();

    public void Dispose()
    {
        if (_observer == 0)
        {
            return;
        }

        var remove = ObjC.Sel("removeObserver:");
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        Msg.Void(ObjC.Send(workspace, "notificationCenter"), remove, _observer);
        var distributed = ObjC.Send(ObjC.Class("NSDistributedNotificationCenter"), "defaultCenter");
        if (distributed != 0)
        {
            Msg.Void(distributed, remove, _observer);
        }

        ObjC.Release(ref _observer);
    }
}
