using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>
/// iOS: the main screen's <c>userInterfaceStyle</c>, the application's <c>preferredContentSizeCategory</c> for the text scale, and the
/// UIAccessibility switches for reduced motion, darker colours and reduced transparency. A phone's pointer is a coarse finger that
/// cannot hover; <c>GCMouse.mice</c> lists a connected mouse or trackpad, which then counts for any-pointer and any-hover.
/// The accessibility notifications and the view's trait changes tell of changes.
/// </summary>
internal sealed unsafe partial class IosAppearanceSource : IAppearanceSource
{
    private const string UIKit = "/System/Library/Frameworks/UIKit.framework/UIKit";
    private static readonly string[] NotificationNames =
    [
        "UIAccessibilityReduceMotionStatusDidChangeNotification",
        "UIAccessibilityDarkerSystemColorsStatusDidChangeNotification",
        "UIAccessibilityReduceTransparencyStatusDidChangeNotification",
        "UIContentSizeCategoryDidChangeNotification",
        "GCMouseDidConnectNotification",
        "GCMouseDidDisconnectNotification",
    ];

    private static nint s_observerClass;
    private nint _observer;

    [LibraryImport(UIKit)]
    private static partial byte UIAccessibilityIsReduceMotionEnabled();

    [LibraryImport(UIKit)]
    private static partial byte UIAccessibilityDarkerSystemColorsEnabled();

    [LibraryImport(UIKit)]
    private static partial byte UIAccessibilityIsReduceTransparencyEnabled();

    public AppearanceAvailability Availability { get; } = new(true, "UIKit", null);

    public SystemAppearance Read()
    {
        SystemAppearance a = SystemAppearance.Default;
        IosObjc.OnMainWait(() =>
        {
            var screen = IosObjc.Obj(IosObjc.Cls("UIScreen"), IosObjc.Sel("mainScreen"));
            var traits = IosObjc.Obj(screen, IosObjc.Sel("traitCollection"));
            var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            var category = app == 0 ? 0 : IosObjc.Obj(app, IosObjc.Sel("preferredContentSizeCategory"));
            var indirect = MouseAttached();
            a = Map(
                // UIUserInterfaceStyle: 0 unspecified, 1 light, 2 dark.
                IosObjc.Int(traits, IosObjc.Sel("userInterfaceStyle")) == 2,
                category == 0 ? null : IosObjc.ToManaged(category),
                UIAccessibilityIsReduceMotionEnabled() != 0,
                UIAccessibilityDarkerSystemColorsEnabled() != 0,
                UIAccessibilityIsReduceTransparencyEnabled() != 0,
                indirect);
        });
        return a;
    }

    // GameController's GCMouse lists the mice and trackpads connected to an iPad or Mac; a phone has none.
    private static bool MouseAttached()
    {
        var mouse = IosObjc.Cls("GCMouse");
        if (mouse == 0)
        {
            return false;
        }

        var mice = IosObjc.Obj(mouse, IosObjc.Sel("mice"));
        return mice != 0 && IosObjc.Int(mice, IosObjc.Sel("count")) > 0;
    }

    internal static SystemAppearance Map(bool dark, string? sizeCategory, bool reduceMotion, bool darker, bool reduceTransparency, bool indirectPointer) =>
        SystemAppearance.Default with
        {
            ColorScheme = dark ? ColorScheme.Dark : ColorScheme.Light,
            TextScale = TextScaleOf(sizeCategory),
            ReducedMotion = reduceMotion,
            ReducedTransparency = reduceTransparency,
            Contrast = darker ? ContrastPreference.More : ContrastPreference.NoPreference,
            PrimaryPointer = PointerPrecision.Coarse,
            AnyPointer = indirectPointer ? PointerPrecision.Coarse | PointerPrecision.Fine : PointerPrecision.Coarse,
            Hover = false,
            AnyHover = indirectPointer,
        };

    /// <summary>
    /// The body text size of a content size category over the default (Large) one, from the sizes Apple publishes in the Human Interface
    /// Guidelines' typography table (14, 15, 16, 17, 19, 21, 23 and the five accessibility sizes 28 to 53 points against 17).
    /// </summary>
    internal static double TextScaleOf(string? category) => category switch
    {
        "UICTContentSizeCategoryXS" => 14 / 17.0,
        "UICTContentSizeCategoryS" => 15 / 17.0,
        "UICTContentSizeCategoryM" => 16 / 17.0,
        "UICTContentSizeCategoryXL" => 19 / 17.0,
        "UICTContentSizeCategoryXXL" => 21 / 17.0,
        "UICTContentSizeCategoryXXXL" => 23 / 17.0,
        "UICTContentSizeCategoryAccessibilityM" => 28 / 17.0,
        "UICTContentSizeCategoryAccessibilityL" => 33 / 17.0,
        "UICTContentSizeCategoryAccessibilityXL" => 40 / 17.0,
        "UICTContentSizeCategoryAccessibilityXXL" => 47 / 17.0,
        "UICTContentSizeCategoryAccessibilityXXXL" => 53 / 17.0,
        _ => 1, // Large, unspecified, or a category this version does not know
    };

    public void Watch(Action changed)
    {
        IosObjc.OnMainWait(() =>
        {
            if (_observer != 0)
            {
                return;
            }

            if (s_observerClass == 0)
            {
                s_observerClass = IosObjc.DefineClass("OnePlatformAppearanceObserver", "NSObject", [],
                    [new("appearanceChanged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Changed, "v@:@")]);
            }

            _observer = IosObjc.Obj(IosObjc.Alloc(s_observerClass), IosObjc.Sel("init"));
            var center = IosObjc.Obj(IosObjc.Cls("NSNotificationCenter"), IosObjc.Sel("defaultCenter"));
            var add = IosObjc.Sel("addObserver:selector:name:object:");
            var selector = IosObjc.Sel("appearanceChanged:");
            foreach (var name in NotificationNames)
            {
                IosObjc.Void(center, add, _observer, selector, NotificationName(name), (nint)0);
            }
        });
    }

    // The names are NSString constants UIKit exports; the symbol is read so the exact string is Apple's, with the symbol name as a fallback.
    private static nint NotificationName(string symbol)
    {
        if (NativeLibrary.TryLoad(UIKit, out var lib) && NativeLibrary.TryGetExport(lib, symbol, out var p))
        {
            return *(nint*)p;
        }

        return IosObjc.NSString(symbol);
    }

    [UnmanagedCallersOnly]
    private static void Changed(nint self, nint cmd, nint notification) => AppearanceHints.Raise();

    public void Dispose()
    {
        var observer = _observer;
        _observer = 0;
        if (observer != 0)
        {
            IosObjc.OnMain(() =>
            {
                var center = IosObjc.Obj(IosObjc.Cls("NSNotificationCenter"), IosObjc.Sel("defaultCenter"));
                IosObjc.Void(center, IosObjc.Sel("removeObserver:"), observer);
                IosObjc.objc_release(observer);
            });
        }
    }
}
