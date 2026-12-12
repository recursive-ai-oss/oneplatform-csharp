using OnePlatform.Cocoa;
using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>
/// The UIKit side of the iOS backend: the app and scene delegates, the view controller and the app's view, as Objective-C classes
/// registered at start-up with managed functions as their methods. Everything here runs on the main thread and only queues events for
/// the app thread (see <see cref="IosAppHost"/>). Behaviour follows Apple's UIKit documentation: the scene lifecycle
/// (UIWindowSceneDelegate), touch handling (UIResponder), hardware keyboard presses (UIPress, UIKey) and safe area (UIView.safeAreaInsets).
/// </summary>
internal static unsafe class IosUi
{
    internal const string AppDelegateClass = "OnePlatformAppDelegate";
    private const string SceneDelegateClass = "OnePlatformSceneDelegate";

    private static readonly Dictionary<nint, int> TouchSlots = [];
    private static readonly HashSet<int> KeysDown = [];
    private static nint _viewClass;
    private static nint _textClass;
    private static nint _window;
    private static nint _view;
    private static nint _textView;
    private static nint _scene;
    private static IosEvent _posted;

    /// <summary>The app's view (main thread).</summary>
    internal static nint View => _view;

    /// <summary>The hidden view that takes text input (main thread).</summary>
    internal static nint TextView => _textView;

    /// <summary>The scene's window (main thread).</summary>
    internal static nint Window => _window;

    /// <summary>The window scene (main thread).</summary>
    internal static nint Scene => _scene;

    internal static void Register()
    {
        DefineClassesOnce();
    }

    private static bool _defined;

    private static void DefineClassesOnce()
    {
        if (_defined)
        {
            return;
        }

        _defined = true;
        IosObjc.DefineClass(AppDelegateClass, "UIResponder", ["UIApplicationDelegate"],
        [
            new("application:didFinishLaunchingWithOptions:", (nint)(delegate* unmanaged<nint, nint, nint, nint, byte>)&AppDidFinishLaunching, "B@:@@"),
            new("applicationDidReceiveMemoryWarning:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&AppMemoryWarning, "v@:@"),
            new("application:openURL:options:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, byte>)&AppOpenUrl, "B@:@@@"),
            new("application:didRegisterForRemoteNotificationsWithDeviceToken:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&AppPushToken, "v@:@@"),
            new("application:didFailToRegisterForRemoteNotificationsWithError:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&AppPushFailure, "v@:@@"),
            new("application:didReceiveRemoteNotification:fetchCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&AppPushMessage, "v@:@@@"),
        ]);

        IosObjc.DefineClass(SceneDelegateClass, "UIResponder", ["UIWindowSceneDelegate"],
        [
            new("scene:willConnectToSession:options:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&SceneWillConnect, "v@:@@@"),
            new("scene:openURLContexts:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&SceneOpenUrls, "v@:@@"),
            new("sceneDidBecomeActive:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SceneDidBecomeActive, "v@:@"),
            new("sceneWillResignActive:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SceneWillResignActive, "v@:@"),
            new("sceneDidEnterBackground:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SceneDidEnterBackground, "v@:@"),
            new("sceneWillEnterForeground:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SceneWillEnterForeground, "v@:@"),
            new("window", (nint)(delegate* unmanaged<nint, nint, nint>)&SceneWindow, "@@:"),
            new("setWindow:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SceneSetWindow, "v@:@"),
        ]);

        IosObjc.DefineClass("OnePlatformViewController", "UIViewController", [],
        [
            new("preferredStatusBarStyle", (nint)(delegate* unmanaged<nint, nint, nint>)&StatusBarStyle, "q@:"),
            new("prefersStatusBarHidden", (nint)(delegate* unmanaged<nint, nint, byte>)&BarsHidden, "B@:"),
            new("prefersHomeIndicatorAutoHidden", (nint)(delegate* unmanaged<nint, nint, byte>)&BarsHidden, "B@:"),
            new("preferredScreenEdgesDeferringSystemGestures", (nint)(delegate* unmanaged<nint, nint, nint>)&DeferredEdges, "Q@:"),
        ]);

        _viewClass = IosObjc.DefineClass("OnePlatformView", "UIView", [],
        [
            new("touchesBegan:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&TouchesBegan, "v@:@@"),
            new("touchesMoved:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&TouchesMoved, "v@:@@"),
            new("touchesEnded:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&TouchesEnded, "v@:@@"),
            new("touchesCancelled:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&TouchesCancelled, "v@:@@"),
            new("layoutSubviews", (nint)(delegate* unmanaged<nint, nint, void>)&LayoutSubviews, "v@:"),
            new("safeAreaInsetsDidChange", (nint)(delegate* unmanaged<nint, nint, void>)&SafeAreaChanged, "v@:"),
            new("traitCollectionDidChange:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&TraitsChanged, "v@:@"),
            new("canBecomeFirstResponder", (nint)(delegate* unmanaged<nint, nint, byte>)&ReturnYes, "B@:"),
            new("accessibilityElements", (nint)(delegate* unmanaged<nint, nint, nint>)&AccessibilityElements, "@@:"),
            new("pressesBegan:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&PressesBegan, "v@:@@"),
            new("pressesEnded:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&PressesEnded, "v@:@@"),
            new("pressesCancelled:withEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&PressesEnded, "v@:@@"),
        ],
        [
            new("layerClass", (nint)(delegate* unmanaged<nint, nint, nint>)&LayerClass, "#@:"),
        ]);

        IosAccessibility.DefineElementClass();
        _textClass = IosText.Define();
        _observerClass = IosObjc.DefineClass("OnePlatformObserver", "NSObject", [],
        [
            new("keyboardFrameChanged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyboardFrameChanged, "v@:@"),
            new("keyboardWillHide:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyboardWillHide, "v@:@"),
            new("keyboardDidHide:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyboardWillHide, "v@:@"),
            new("keyboardHideSettled:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyboardHideSettled, "v@:@"),
            new("autofillTextChanged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&AutofillTextChanged, "v@:@"),
        ]);
    }

    private static nint _observerClass;
    private static nint _observer;
    private static readonly PixelLayerState Pixels = new();

    // UIKit tells every keyboard change by notification (UIKeyboardWillChangeFrameNotification and UIKeyboardWillHideNotification); the end
    // frame is in screen coordinates and is turned into how far it covers the app's view from the bottom.
    private static void ObserveKeyboard()
    {
        if (_observer != 0)
        {
            return;
        }

        _observer = IosObjc.Obj(IosObjc.Alloc(_observerClass), IosObjc.Sel("init"));
        var center = IosObjc.Obj(IosObjc.Cls("NSNotificationCenter"), IosObjc.Sel("defaultCenter"));
        var add = IosObjc.Sel("addObserver:selector:name:object:");
        IosObjc.Void(center, add, _observer, IosObjc.Sel("keyboardFrameChanged:"), IosObjc.NSString("UIKeyboardWillChangeFrameNotification"), (nint)0);
        IosObjc.Void(center, add, _observer, IosObjc.Sel("keyboardWillHide:"), IosObjc.NSString("UIKeyboardWillHideNotification"), (nint)0);
        IosObjc.Void(center, add, _observer, IosObjc.Sel("keyboardDidHide:"), IosObjc.NSString("UIKeyboardDidHideNotification"), (nint)0);
        IosObjc.Void(center, add, _observer, IosObjc.Sel("autofillTextChanged:"), IosObjc.NSString("UITextFieldTextDidChangeNotification"), (nint)0);
    }

    [UnmanagedCallersOnly]
    private static void KeyboardFrameChanged(nint self, nint cmd, nint notification)
    {
        try
        {
            var info = IosObjc.Obj(notification, IosObjc.Sel("userInfo"));
            var value = IosObjc.Obj(info, IosObjc.Sel("objectForKey:"), IosObjc.NSString("UIKeyboardFrameEndUserInfoKey"));
            if (value == 0 || _view == 0)
            {
                return;
            }

            var end = IosObjc.Ret<CGRect>(value, IosObjc.Sel("CGRectValue"));
            var window = IosObjc.Obj(_view, IosObjc.Sel("window"));
            var screen = window != 0 ? IosObjc.Obj(window, IosObjc.Sel("screen")) : 0;
            if (screen == 0)
            {
                screen = IosObjc.Obj(IosObjc.Cls("UIScreen"), IosObjc.Sel("mainScreen"));
            }

            // Both rectangles in the screen's coordinate space, which turns with the interface orientation.
            var space = IosObjc.Obj(screen, IosObjc.Sel("coordinateSpace"));
            var bounds = IosObjc.Ret<CGRect>(_view, IosObjc.Sel("bounds"));
            var viewInScreen = IosObjc.Ret<CGRect, CGRect, nint>(_view, IosObjc.Sel("convertRect:toCoordinateSpace:"), bounds, space);
            var covered = IosKeyboardCover.Height(Tuple(end), Tuple(viewInScreen));
            var scale = IosObjc.Dbl(_view, IosObjc.Sel("contentScaleFactor"));
            if (Environment.GetEnvironmentVariable("ONEPLATFORM_LOG_KEYBOARD") is { Length: > 0 })
            {
                var old = IosObjc.Ret<CGRect, CGRect, nint>(_view, IosObjc.Sel("convertRect:fromCoordinateSpace:"), end, space);
                var screenBounds = IosObjc.Ret<CGRect>(space, IosObjc.Sel("bounds"));
                var fixedSpace = IosObjc.Obj(screen, IosObjc.Sel("fixedCoordinateSpace"));
                var fixedBounds = IosObjc.Ret<CGRect>(fixedSpace, IosObjc.Sel("bounds"));
                var inWindow = window != 0 ? IosObjc.Ret<CGRect>(window, IosObjc.Sel("bounds")) : default;
                Console.Error.WriteLine($"oneplatform keyboard: end={Text(end)} view bounds={Text(bounds)} view in screen={Text(viewInScreen)} end in view (converted)={Text(old)} " +
                    $"screen bounds={Text(screenBounds)} fixed={Text(fixedBounds)} window={Text(inWindow)} scale={scale} covered={covered}pt");
            }

            _lastCovered = (int)Math.Round(covered * scale);
            if (_lastCovered <= 0 && _wantKeyboard)
            {
                // The keyboard slid away under a field the app still types in (see KeyboardWillHide).
                ScheduleHideCheck();
                return;
            }

            IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Keyboard, Height = _lastCovered });
            IosAutofill.Scan();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: keyboard frame failed: " + ex);
        }
    }

    private static (double, double, double, double) Tuple(CGRect r) => (r.Origin.X, r.Origin.Y, r.Size.Width, r.Size.Height);

    private static string Text(CGRect r) => $"({r.Origin.X:0.#},{r.Origin.Y:0.#} {r.Size.Width:0.#}x{r.Size.Height:0.#})";

    // The view is the accessibility container of the provider's elements; nil (no elements) until an app gives a provider.
    [UnmanagedCallersOnly]
    private static nint AccessibilityElements(nint self, nint cmd) => IosAccessibility.Instance?.ElementsForSystem() ?? 0;

    [UnmanagedCallersOnly]
    private static void AutofillTextChanged(nint self, nint cmd, nint notification) => IosAutofill.Scan();

    // UIKit hides the keyboard while the credential sheet or another system panel is up over a field the app still wants to type in, and shows it
    // again afterwards. That is not the app or the user putting the keyboard away, so the app is not told the keyboard is gone while a panel is up
    // (it would let go of the field, and what the sheet then types would have nowhere to go). A hide the app asked for (it gave up the field) is
    // reported at once. While the text view is still the first responder UIKit will bring the keyboard back, so nothing is reported; if it let
    // go, the hide is reported once no panel is presented over the window and the keyboard has not come back.
    private static volatile bool _wantKeyboard;
    private static int _lastCovered;
    private static int _hideCheck;

    [UnmanagedCallersOnly]
    private static void KeyboardWillHide(nint self, nint cmd, nint notification)
    {
        _lastCovered = 0;
        if (!_wantKeyboard)
        {
            ReportKeyboardHidden();
            return;
        }

        ScheduleHideCheck();
    }

    private static void ReportKeyboardHidden()
    {
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_LOG_KEYBOARD") is { Length: > 0 })
        {
            Console.Error.WriteLine("oneplatform keyboard: hide covered=0pt");
        }

        IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Keyboard, Height = 0 });
    }

    private static void ScheduleHideCheck()
    {
        // The text view still being the first responder means UIKit moved the keyboard aside (a sheet, a prompt) and will bring it back; it
        // resigns when the keyboard is dismissed for good, which is when the app is told.
        if (_textView != 0 && IosObjc.Flag(_textView, IosObjc.Sel("isFirstResponder")))
        {
            return;
        }

        var generation = ++_hideCheck;
        IosObjc.Void(_observer, IosObjc.Sel("performSelector:withObject:afterDelay:"), IosObjc.Sel("keyboardHideSettled:"), IosObjc.NSString(generation.ToString(System.Globalization.CultureInfo.InvariantCulture)), 1.0);
    }

    [UnmanagedCallersOnly]
    private static void KeyboardHideSettled(nint self, nint cmd, nint generation)
    {
        try
        {
            if (!int.TryParse(IosObjc.ToManaged(generation), out var g) || g != _hideCheck || _lastCovered > 0)
            {
                return;
            }

            if (_wantKeyboard && (PanelIsUp() || IosObjc.Flag(_textView, IosObjc.Sel("isFirstResponder"))))
            {
                ScheduleHideCheck();
                return;
            }

            ReportKeyboardHidden();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: keyboard hide check failed: " + ex);
        }
    }

    // A view controller presented over the window (the credential sheet, a share sheet), or the app not active (an authentication prompt).
    private static bool PanelIsUp()
    {
        var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
        if (IosObjc.Int(app, IosObjc.Sel("applicationState")) != 0)
        {
            return true;
        }

        var root = _window == 0 ? 0 : IosObjc.Obj(_window, IosObjc.Sel("rootViewController"));
        return root != 0 && IosObjc.Obj(root, IosObjc.Sel("presentedViewController")) != 0;
    }

    // ---- delegates ----

    [UnmanagedCallersOnly]
    private static byte AppDidFinishLaunching(nint self, nint cmd, nint application, nint options)
    {
        // Set while the app launches, so a notification that started it is delivered to the shared delegate.
        IosMobileShell.EnsureCenterDelegate();
        return 1;
    }

    [UnmanagedCallersOnly]
    private static void AppPushToken(nint self, nint cmd, nint application, nint token) => IosPush.TokenArrived(token);

    [UnmanagedCallersOnly]
    private static void AppPushFailure(nint self, nint cmd, nint application, nint error) => IosPush.FailureArrived(error);

    // UIBackgroundFetchResultNewData (0) tells the system the app took the data.
    [UnmanagedCallersOnly]
    private static void AppPushMessage(nint self, nint cmd, nint application, nint userInfo, nint completion)
    {
        try
        {
            IosPush.SilentArrived(userInfo);
        }
        finally
        {
            ObjC.CallBlock(completion, 0);
        }
    }

    [UnmanagedCallersOnly]
    private static void AppMemoryWarning(nint self, nint cmd, nint application) =>
        IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.LowMemory });

    [UnmanagedCallersOnly]
    private static byte ReturnYes(nint self, nint cmd) => 1;

    private static volatile bool _barsHidden;

    [UnmanagedCallersOnly]
    private static byte BarsHidden(nint self, nint cmd) => _barsHidden ? (byte)1 : (byte)0;

    // UIRectEdgeAll (15) while the bars are hidden, so a swipe from an edge shows them first; none while the app shows its bars.
    [UnmanagedCallersOnly]
    private static nint DeferredEdges(nint self, nint cmd) => _barsHidden ? 15 : 0;

    private static volatile int _statusBarStyle;

    // UIStatusBarStyle: 0 default (the system's choice), 1 light content, 3 dark content.
    [UnmanagedCallersOnly]
    private static nint StatusBarStyle(nint self, nint cmd) => _statusBarStyle;

    /// <summary>Sets the status bar's icon colour and asks the view controller to apply it. Any thread.</summary>
    internal static void SetStatusBarStyle(SystemBarStyle style)
    {
        _statusBarStyle = style switch { SystemBarStyle.LightContent => 1, SystemBarStyle.DarkContent => 3, _ => 0 };
        IosObjc.OnMain(() =>
        {
            var controller = _window == 0 ? 0 : IosObjc.Obj(_window, IosObjc.Sel("rootViewController"));
            if (controller != 0)
            {
                IosObjc.Void(controller, IosObjc.Sel("setNeedsStatusBarAppearanceUpdate"));
            }
        });
    }

    /// <summary>Shows or hides the status bar and home indicator and defers (or not) the edge gestures. Any thread.</summary>
    internal static void SetSystemBars(bool hidden)
    {
        _barsHidden = hidden;
        IosObjc.OnMain(() =>
        {
            var controller = _window == 0 ? 0 : IosObjc.Obj(_window, IosObjc.Sel("rootViewController"));
            if (controller == 0)
            {
                return;
            }

            IosObjc.Void(controller, IosObjc.Sel("setNeedsStatusBarAppearanceUpdate"));
            IosObjc.Void(controller, IosObjc.Sel("setNeedsUpdateOfHomeIndicatorAutoHidden"));
            IosObjc.Void(controller, IosObjc.Sel("setNeedsUpdateOfScreenEdgesDeferringSystemGestures"));
        });
    }

    [UnmanagedCallersOnly]
    private static nint LayerClass(nint self, nint cmd) => IosObjc.Cls("CAMetalLayer");

    [UnmanagedCallersOnly]
    private static nint SceneWindow(nint self, nint cmd) => _window;

    [UnmanagedCallersOnly]
    private static void SceneSetWindow(nint self, nint cmd, nint window)
    {
    }

    [UnmanagedCallersOnly]
    private static void SceneWillConnect(nint self, nint cmd, nint scene, nint session, nint options)
    {
        try
        {
            if (_window != 0 || !IosObjc.Flag(scene, IosObjc.Sel("isKindOfClass:"), IosObjc.Cls("UIWindowScene")))
            {
                return;
            }

            // A link that launched the app comes with the connection options.
            if (options != 0)
            {
                PostContexts(IosObjc.Obj(options, IosObjc.Sel("URLContexts")));
            }

            _scene = IosObjc.objc_retain(scene);
            var window = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIWindow")), IosObjc.Sel("initWithWindowScene:"), scene);
            var bounds = IosObjc.Ret<CGRect>(window, IosObjc.Sel("bounds"));
            var view = IosObjc.Obj(IosObjc.Alloc(_viewClass), IosObjc.Sel("initWithFrame:"), bounds);
            IosObjc.Void(view, IosObjc.Sel("setMultipleTouchEnabled:"), (byte)1);
            IosObjc.Void(view, IosObjc.Sel("setOpaque:"), (byte)1);
            IosObjc.Void(view, IosObjc.Sel("setBackgroundColor:"), IosObjc.Obj(IosObjc.Cls("UIColor"), IosObjc.Sel("blackColor")));
            var layer = IosObjc.Obj(view, IosObjc.Sel("layer"));
            IosObjc.Void(layer, IosObjc.Sel("setOpaque:"), (byte)1);

            var text = IosObjc.Obj(IosObjc.Alloc(_textClass), IosObjc.Sel("initWithFrame:"), new CGRect { Size = new CGSize { Width = 1, Height = 1 } });
            IosObjc.Void(text, IosObjc.Sel("setAlpha:"), 0.0);
            IosObjc.Void(text, IosObjc.Sel("setUserInteractionEnabled:"), (byte)0);
            IosObjc.Void(view, IosObjc.Sel("addSubview:"), text);

            var controller = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("OnePlatformViewController")), IosObjc.Sel("init"));
            IosObjc.Void(controller, IosObjc.Sel("setView:"), view);
            IosObjc.Void(window, IosObjc.Sel("setRootViewController:"), controller);
            IosObjc.Void(window, IosObjc.Sel("makeKeyAndVisible"));

            _window = window;
            _view = view;
            _textView = text;
            // Hardware keyboard presses reach the first responder; the soft keyboard stays away because the app's view takes no text input.
            IosObjc.Flag(view, IosObjc.Sel("becomeFirstResponder"));

            ObserveKeyboard();
            var host = IosAppHost.Current!;
            host.Layer = layer;
            PostLayout(view);
            host.SceneConnected();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: scene setup failed: " + ex);
        }
    }

    // A link: <c>application:openURL:options:</c> for an app without scenes, <c>scene:openURLContexts:</c> for the scene (a set of UIOpenURLContext).
    [UnmanagedCallersOnly]
    private static byte AppOpenUrl(nint self, nint cmd, nint app, nint url, nint options)
    {
        PostUrl(url);
        return 1;
    }

    [UnmanagedCallersOnly]
    private static void SceneOpenUrls(nint self, nint cmd, nint scene, nint contexts) => PostContexts(contexts);

    // An NSSet of UIOpenURLContext: each has a URL.
    internal static void PostContexts(nint contexts)
    {
        if (contexts == 0)
        {
            return;
        }

        var all = IosObjc.Obj(contexts, IosObjc.Sel("allObjects"));
        var count = (int)Math.Min(IosObjc.Obj(all, IosObjc.Sel("count")), 16);
        for (var i = 0; i < count; i++)
        {
            var context = IosObjc.Obj(all, IosObjc.Sel("objectAtIndex:"), (nint)i);
            PostUrl(context == 0 ? 0 : IosObjc.Obj(context, IosObjc.Sel("URL")));
        }
    }

    private static void PostUrl(nint nsUrl)
    {
        // A file ("Open in…", Share, a file shown in Files) is a document: the URL is kept so its security scope can be opened on the app thread.
        if (nsUrl != 0 && IosObjc.Flag(nsUrl, IosObjc.Sel("isFileURL")))
        {
            IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Document, Handle = IosObjc.objc_retain(nsUrl) });
            return;
        }

        var text = nsUrl == 0 ? 0 : IosObjc.Obj(nsUrl, IosObjc.Sel("absoluteString"));
        if (text != 0)
        {
            IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Url, Text = IosObjc.ToManaged(text) });
        }
    }

    [UnmanagedCallersOnly]
    private static void SceneDidBecomeActive(nint self, nint cmd, nint scene)
    {
        IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Focus, Flag = true });
        IosAutofill.Scan();
    }

    [UnmanagedCallersOnly]
    private static void SceneWillResignActive(nint self, nint cmd, nint scene) =>
        IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Focus, Flag = false });

    [UnmanagedCallersOnly]
    private static void SceneDidEnterBackground(nint self, nint cmd, nint scene)
    {
        var host = IosAppHost.Current;
        if (host is null)
        {
            return;
        }

        host.Post(new IosEvent { Kind = IosEventKind.Paused });
        // The system stops the GPU for an app in the background, and work that is still queued then ends the process. Hold the callback
        // (which is when the app is allowed to finish up) until the app has seen the pause and stopped submitting frames.
        host.WaitForGamePump(1000);
    }

    [UnmanagedCallersOnly]
    private static void SceneWillEnterForeground(nint self, nint cmd, nint scene) =>
        IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Resumed });

    // ---- layout ----

    [UnmanagedCallersOnly]
    private static void LayoutSubviews(nint self, nint cmd)
    {
        try
        {
            IosObjc.SuperVoid(self, _viewClass, cmd);
            PostLayout(self);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: layout failed: " + ex);
        }
    }

    // The light or dark style, the content size category and the pointer capabilities arrive as trait changes; the app reads them again.
    [UnmanagedCallersOnly]
    private static void TraitsChanged(nint self, nint cmd, nint previous)
    {
        try
        {
            IosObjc.SuperVoid(self, _viewClass, cmd, previous);
            AppearanceHints.Raise();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: appearance update failed: " + ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void SafeAreaChanged(nint self, nint cmd)
    {
        try
        {
            IosObjc.SuperVoid(self, _viewClass, cmd);
            PostLayout(self);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: safe area update failed: " + ex);
        }
    }

    internal static void PostLayout(nint view)
    {
        // A view whose layer is a CAMetalLayer keeps contentScaleFactor 1 unless told otherwise, which would make a 3x screen draw 1x pixels.
        // The screen's native scale is what makes the drawable as sharp as the display.
        var hosting = IosObjc.Obj(view, IosObjc.Sel("window"));
        var screen = hosting == 0 ? 0 : IosObjc.Obj(hosting, IosObjc.Sel("screen"));
        screen = screen == 0 ? IosObjc.Obj(IosObjc.Cls("UIScreen"), IosObjc.Sel("mainScreen")) : screen;
        var native = IosObjc.Dbl(screen, IosObjc.Sel("nativeScale"));
        if (native >= 1 && Math.Abs(IosObjc.Dbl(view, IosObjc.Sel("contentScaleFactor")) - native) > 0.001)
        {
            IosObjc.Void(view, IosObjc.Sel("setContentScaleFactor:"), native);
            IosObjc.Void(IosObjc.Obj(view, IosObjc.Sel("layer")), IosObjc.Sel("setContentsScale:"), native);
        }

        var bounds = IosObjc.Ret<CGRect>(view, IosObjc.Sel("bounds"));
        var scale = IosObjc.Dbl(view, IosObjc.Sel("contentScaleFactor"));
        var inset = IosObjc.Ret<UIEdgeInsets>(view, IosObjc.Sel("safeAreaInsets"));
        var e = new IosEvent
        {
            Kind = IosEventKind.Layout,
            Width = (int)Math.Round(bounds.Size.Width * scale),
            Height = (int)Math.Round(bounds.Size.Height * scale),
            Scale = (float)scale,
            Insets = new EdgeInsets((int)Math.Round(inset.Left * scale), (int)Math.Round(inset.Top * scale), (int)Math.Round(inset.Right * scale), (int)Math.Round(inset.Bottom * scale)),
            Orientation = _scene == 0 ? ScreenOrientation.Unknown : IosOrientation.FromInterface((int)IosObjc.Int(_scene, IosObjc.Sel("interfaceOrientation"))),
            // Points per inch: 163 on a phone and 132 on a tablet (UIKit's layout unit); the screen's scale makes them pixels per inch.
            Dpi = (float)(scale * (IosObjc.Int(IosObjc.Obj(IosObjc.Cls("UIDevice"), IosObjc.Sel("currentDevice")), IosObjc.Sel("userInterfaceIdiom")) == 1 ? 132 : 163)),
        };
        if (e.Width <= 0 || e.Height <= 0 || (_posted.Kind == IosEventKind.Layout && _posted.Width == e.Width && _posted.Height == e.Height && _posted.Scale == e.Scale && _posted.Insets == e.Insets && _posted.Orientation == e.Orientation))
        {
            return;
        }

        _posted = e;
        IosAppHost.Current?.Post(e);
    }

    // ---- touches ----

    [UnmanagedCallersOnly]
    private static void TouchesBegan(nint self, nint cmd, nint touches, nint ev) => Touches(self, touches, IosEventKind.TouchDown);

    [UnmanagedCallersOnly]
    private static void TouchesMoved(nint self, nint cmd, nint touches, nint ev) => Touches(self, touches, IosEventKind.TouchMove);

    [UnmanagedCallersOnly]
    private static void TouchesEnded(nint self, nint cmd, nint touches, nint ev) => Touches(self, touches, IosEventKind.TouchUp);

    [UnmanagedCallersOnly]
    private static void TouchesCancelled(nint self, nint cmd, nint touches, nint ev) => Touches(self, touches, IosEventKind.TouchCancel);

    private static void Touches(nint view, nint touches, IosEventKind kind)
    {
        try
        {
            var host = IosAppHost.Current;
            if (host is null)
            {
                return;
            }

            var scale = IosObjc.Dbl(view, IosObjc.Sel("contentScaleFactor"));
            foreach (var touch in IosObjc.Items(touches))
            {
                if (!TouchSlots.TryGetValue(touch, out var id))
                {
                    if (kind != IosEventKind.TouchDown)
                    {
                        continue;
                    }

                    id = FreeSlot();
                    TouchSlots[touch] = id;
                }

                var p = IosObjc.Ret<CGPoint, nint>(touch, IosObjc.Sel("locationInView:"), view);
                var pressure = 1f;
                var max = IosObjc.Dbl(touch, IosObjc.Sel("maximumPossibleForce"));
                if (max > 0)
                {
                    pressure = (float)Math.Clamp(IosObjc.Dbl(touch, IosObjc.Sel("force")) / max, 0.0, 1.0);
                    pressure = Math.Max(pressure, 0.01f);
                }

                // UITouch.type: direct (finger) 0, indirect (a remote) 1, pencil 2, indirect pointer (trackpad or mouse on iPad) 3.
                var type = (int)IosObjc.Int(touch, IosObjc.Sel("type"));
                host.Post(new IosEvent
                {
                    Kind = kind,
                    Id = id,
                    X = (float)(p.X * scale),
                    Y = (float)(p.Y * scale),
                    Pressure = kind is IosEventKind.TouchUp or IosEventKind.TouchCancel ? 0f : pressure,
                    Pointer = type switch { 2 => PointerKind.Pen, 3 => PointerKind.Mouse, _ => PointerKind.Touch },
                    Flag = type == 3,
                });
                if (kind is IosEventKind.TouchUp or IosEventKind.TouchCancel)
                {
                    TouchSlots.Remove(touch);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: touch handling failed: " + ex);
        }
    }

    // The lowest finger number not in use: fingers are small integers, as everywhere else in the platform layer.
    private static int FreeSlot()
    {
        for (var i = 0; ; i++)
        {
            if (!TouchSlots.ContainsValue(i))
            {
                return i;
            }
        }
    }

    // ---- hardware keyboard ----

    [UnmanagedCallersOnly]
    private static void PressesBegan(nint self, nint cmd, nint presses, nint ev) => Presses(self, cmd, presses, ev, true, _viewClass);

    [UnmanagedCallersOnly]
    private static void PressesEnded(nint self, nint cmd, nint presses, nint ev) => Presses(self, cmd, presses, ev, false, _viewClass);

    /// <summary>
    /// Posts the key events of UIPresses. In the text view the typed characters arrive through the text input protocol instead
    /// (<paramref name="textMode"/>), so printable keys, Enter and Backspace are left to it.
    /// </summary>
    internal static bool Presses(nint self, nint cmd, nint presses, nint ev, bool down, nint cls, bool textMode = false)
    {
        var any = false;
        try
        {
            var host = IosAppHost.Current;
            foreach (var press in IosObjc.Items(presses))
            {
                var key = IosObjc.Obj(press, IosObjc.Sel("key"));
                if (key == 0 || host is null)
                {
                    continue;
                }

                var usage = (int)IosObjc.Int(key, IosObjc.Sel("keyCode"));
                var flags = (int)IosObjc.Int(key, IosObjc.Sel("modifierFlags"));
                var k = IosKeys.ToKey(usage);
                if (k == Key.Unknown)
                {
                    continue;
                }

                any = true;
                var mods = IosKeys.ToModifiers(flags);
                var repeat = down && !KeysDown.Add(usage);
                if (!down)
                {
                    KeysDown.Remove(usage);
                }

                if (textMode && (IosKeys.IsPrintable(usage) || usage is 40 or 42 or 88))
                {
                    continue;
                }

                host.Post(new IosEvent { Kind = down ? IosEventKind.KeyDown : IosEventKind.KeyUp, Key = k, Modifiers = mods, Repeat = repeat });
                if (!textMode && down && !repeat && IosKeys.IsPrintable(usage) && (mods & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0)
                {
                    var chars = IosObjc.ToManaged(IosObjc.Obj(key, IosObjc.Sel("characters")));
                    if (IsTypedText(chars))
                    {
                        host.Post(new IosEvent { Kind = IosEventKind.Text, Text = chars, Modifiers = mods });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: key handling failed: " + ex);
        }

        if (!any || textMode)
        {
            IosObjc.SuperVoid(self, cls, cmd, presses, ev);
        }

        return any;
    }

    private static bool IsTypedText(string text)
    {
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7f)
            {
                return false;
            }
        }

        return text.Length > 0;
    }

    // ---- requests from the app thread ----

    /// <summary>Shows or hides the soft keyboard by moving first-responder status between the text view and the app's view.</summary>
    internal static void SetTextInput(bool active, int x, int y, int width, int height, TextInputOptions options)
    {
        IosObjc.OnMain(() =>
        {
            if (_textView == 0)
            {
                return;
            }

            IosText.SetCaretArea(x, y, width, height);
            _wantKeyboard = active;
            if (active)
            {
                IosText.SetTraits(options);
                IosObjc.Flag(_textView, IosObjc.Sel("becomeFirstResponder"));
                IosObjc.Void(_textView, IosObjc.Sel("reloadInputViews"));
            }
            else
            {
                IosObjc.Flag(_textView, IosObjc.Sel("resignFirstResponder"));
                IosObjc.Flag(_view, IosObjc.Sel("becomeFirstResponder"));
            }
        });
    }

    /// <summary>Asks the system to rotate the scene to the given orientations (UIInterfaceOrientationMask bits). Only orientations the app's Info.plist lists can be reached.</summary>
    internal static string RequestOrientation(int mask)
    {
        string result = "requested";
        IosObjc.OnMainWait(() =>
        {
            var cls = IosObjc.Cls("UIWindowSceneGeometryPreferencesIOS");
            if (cls == 0 || _scene == 0)
            {
                result = "unsupported";
                return;
            }

            var prefs = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(cls), IosObjc.Sel("initWithInterfaceOrientations:"), (nint)mask));
            IosObjc.Void(_scene, IosObjc.Sel("requestGeometryUpdateWithPreferences:errorHandler:"), prefs, (nint)0);
            var controller = IosObjc.Obj(_window, IosObjc.Sel("rootViewController"));
            IosObjc.Void(controller, IosObjc.Sel("setNeedsUpdateOfSupportedInterfaceOrientations"));
        });
        return result;
    }

    /// <summary>The application state (0 active, 1 inactive, 2 background).</summary>
    internal static int ApplicationState()
    {
        var state = 0;
        IosObjc.OnMainWait(() =>
        {
            var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            state = (int)IosObjc.Int(app, IosObjc.Sel("applicationState"));
        });
        return state;
    }

    /// <summary>The scene's interface orientation (UIInterfaceOrientation: 1 portrait, 2 upside down, 3 landscape right, 4 landscape left).</summary>
    internal static int Orientation()
    {
        var value = 0;
        IosObjc.OnMainWait(() =>
        {
            if (_scene != 0)
            {
                value = (int)IosObjc.Int(_scene, IosObjc.Sel("interfaceOrientation"));
            }
        });
        return value;
    }
}
