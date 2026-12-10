using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>
/// The floating text-selection menu on iOS 16 and later: a <c>UIEditMenuInteraction</c> on the app's view (UIKit reference, "UIEditMenuInteraction"
/// and "UIEditMenuInteractionDelegate"). Everything here runs on the main thread; a pick is handed to the app thread as queued work.
/// </summary>
internal static unsafe class IosEditMenu
{
    // Ids the menu's actions carry: the standard ones, then the app's own (100 and up).
    internal const int Cut = 1, Copy = 2, Paste = 3, SelectAll = 4, Share = 5, LookUp = 6;

    private static nint s_delegateClass;
    private static nint s_delegate;
    private static nint s_interaction;
    private static bool s_shown;
    private static int s_standard;
    private static (int Id, string Label)[] s_extras = [];
    private static CGRect s_anchor;
    private static int s_choice; // set by an action's handler; read by the dismissal that follows it
    private static IosAppHost? s_host;
    private static Action<int>? s_chosen;
    private static Action? s_dismissed;
    private static readonly Dictionary<int, nint> s_blocks = new();
    private static readonly Dictionary<int, nint> s_actions = new();

    internal static bool IsSupported => OperatingSystem.IsIOSVersionAtLeast(16) && IosObjc.Cls("UIEditMenuInteraction") != 0;

    internal static void Show(IosAppHost host, int standard, (int Id, string Label)[] extras, CGRect anchorPoints, Action<int> chosen, Action dismissed)
    {
        s_host = host;
        s_chosen = chosen;
        s_dismissed = dismissed;
        s_standard = standard;
        s_extras = extras;
        s_anchor = anchorPoints;
        var view = IosUi.View;
        if (view == 0)
        {
            return;
        }

        Ensure(view);
        if (s_shown)
        {
            // Already up: new actions and a new place without closing the menu.
            IosObjc.Void(s_interaction, IosObjc.Sel("reloadVisibleMenu"));
            IosObjc.Void(s_interaction, IosObjc.Sel("updateVisibleMenuPositionAnimated:"), (byte)1);
            return;
        }

        var source = new CGPoint { X = anchorPoints.Origin.X + (anchorPoints.Size.Width / 2), Y = anchorPoints.Origin.Y };
        var config = IosObjc.Obj(IosObjc.Cls("UIEditMenuConfiguration"), IosObjc.Sel("configurationWithIdentifier:sourcePoint:"), (nint)0, source);
        if (config == 0)
        {
            return;
        }

        s_choice = 0;
        s_shown = true;
        IosObjc.Void(s_interaction, IosObjc.Sel("presentEditMenuWithConfiguration:"), config);
    }

    internal static void Hide()
    {
        if (!s_shown || s_interaction == 0)
        {
            return;
        }

        // The app asked for this, so the dismissal that follows is not reported.
        s_shown = false;
        s_dismissed = null;
        s_chosen = null;
        IosObjc.Void(s_interaction, IosObjc.Sel("dismissMenu"));
    }

    private static void Ensure(nint view)
    {
        if (s_interaction != 0)
        {
            return;
        }

        s_delegateClass = IosObjc.DefineClass("OnePlatformEditMenuDelegate", "NSObject", ["UIEditMenuInteractionDelegate"],
        [
            new("editMenuInteraction:menuForConfiguration:suggestedActions:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint>)&MenuFor, "@@:@@@"),
            new("editMenuInteraction:targetRectForConfiguration:", (nint)(delegate* unmanaged<nint, nint, nint, nint, CGRect>)&TargetRect, "{CGRect={CGPoint=dd}{CGSize=dd}}@:@@"),
            new("editMenuInteraction:willDismissMenuForConfiguration:animator:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&WillDismiss, "v@:@@@"),
            new("oneplatformDismissed", (nint)(delegate* unmanaged<nint, nint, void>)&DismissedLater, "v@:"),
        ]);
        s_delegate = IosObjc.Obj(IosObjc.Alloc(s_delegateClass), IosObjc.Sel("init"));
        s_interaction = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIEditMenuInteraction")), IosObjc.Sel("initWithDelegate:"), s_delegate);
        IosObjc.Void(view, IosObjc.Sel("addInteraction:"), s_interaction);
    }

    // UIKit's own words for the standard actions, so the menu is in the user's language; English when the bundle has no entry.
    private static string Localized(string key)
    {
        var bundle = IosObjc.Obj(IosObjc.Cls("NSBundle"), IosObjc.Sel("bundleForClass:"), IosObjc.Cls("UIView"));
        var text = bundle == 0 ? 0 : IosObjc.Obj(bundle, IosObjc.Sel("localizedStringForKey:value:table:"), IosObjc.NSString(key), IosObjc.NSString(key), (nint)0);
        return text == 0 ? key : IosObjc.ToManaged(text);
    }

    private static nint Action(string title, int id)
    {
        if (!s_blocks.TryGetValue(id, out var block))
        {
            // One block per id for the life of the process; the id rides in the block's context.
            block = OnePlatform.Cocoa.ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, void>)&ActionInvoked, id);
            s_blocks[id] = block;
        }

        var action = IosObjc.Obj(IosObjc.Cls("UIAction"), IosObjc.Sel("actionWithTitle:image:identifier:handler:"), IosObjc.NSString(title), (nint)0, (nint)0, block);

        // Kept so a test can run the same handler a tap would (see Drive).
        if (s_actions.Remove(id, out var old))
        {
            IosObjc.objc_release(old);
        }

        s_actions[id] = IosObjc.objc_retain(action);
        return action;
    }

    /// <summary>
    /// The control command <c>edit_menu</c>, for tests on a simulator that cannot tap: <c>state</c> says whether the menu is up and which actions
    /// it offers, <c>choose:&lt;id&gt;</c> runs the handler of that action as UIKit does when it is tapped (<c>UIMenuLeaf performWithSender:target:</c>).
    /// </summary>
    internal static string Drive(string argument)
    {
        var result = "{}";
        IosObjc.OnMainWait(() =>
        {
            if (argument == "state")
            {
                var keys = new List<int>(s_actions.Keys);
                keys.Sort();
                var ids = string.Join(",", keys);
                result = $"{{\"shown\":{(s_shown ? "true" : "false")},\"actions\":[{ids}]}}";
            }
            else if (argument.StartsWith("choose:", StringComparison.Ordinal) && int.TryParse(argument.AsSpan(7), out var id) && s_actions.TryGetValue(id, out var action))
            {
                IosObjc.Void(action, IosObjc.Sel("performWithSender:target:"), (nint)0, (nint)0);
                result = "{\"chosen\":" + id + "}";
            }
            else
            {
                throw new PlatformException("edit_menu is state or choose:<id> (an id of an action the menu offered).");
            }
        });
        return result;
    }

    [UnmanagedCallersOnly]
    private static nint MenuFor(nint self, nint cmd, nint interaction, nint configuration, nint suggested)
    {
        try
        {
            var children = new List<nint>();
            void Add(int id, string key, string fallback)
            {
                if ((s_standard & (1 << id)) != 0)
                {
                    var title = Localized(key);
                    children.Add(Action(title.Length == 0 ? fallback : title, id));
                }
            }

            Add(Cut, "Cut", "Cut");
            Add(Copy, "Copy", "Copy");
            Add(Paste, "Paste", "Paste");
            Add(SelectAll, "Select All", "Select All");
            Add(LookUp, "Look Up", "Look Up");
            Add(Share, "Share…", "Share");
            foreach (var (id, label) in s_extras)
            {
                children.Add(Action(label, id));
            }

            var array = OnePlatform.Cocoa.ObjC.NSArray(children);
            return IosObjc.Obj(IosObjc.Cls("UIMenu"), IosObjc.Sel("menuWithChildren:"), array);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("oneplatform: edit menu failed: " + e.Message);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static CGRect TargetRect(nint self, nint cmd, nint interaction, nint configuration) => s_anchor;

    [UnmanagedCallersOnly]
    private static void ActionInvoked(nint block, nint action)
    {
        var id = (int)OnePlatform.Cocoa.ObjC.BlockContext(block);
        s_choice = id;
        var host = s_host;
        var chosen = s_chosen;
        s_shown = false;
        if (host is not null && chosen is not null)
        {
            host.Post(new IosEvent { Kind = IosEventKind.Work, Work = () => chosen(id) });
        }
    }

    // UIKit calls this when the menu is about to close, for a pick and for a tap elsewhere alike; the pick's handler may run after it, so
    // whether the user chose something is decided a moment later.
    [UnmanagedCallersOnly]
    private static void WillDismiss(nint self, nint cmd, nint interaction, nint configuration, nint animator) =>
        IosObjc.Void(self, IosObjc.Sel("performSelector:withObject:afterDelay:"), IosObjc.Sel("oneplatformDismissed"), (nint)0, 0.3);

    [UnmanagedCallersOnly]
    private static void DismissedLater(nint self, nint cmd)
    {
        var wasShown = s_shown;
        s_shown = false;
        if (wasShown && s_choice == 0 && s_host is { } host && s_dismissed is { } dismissed)
        {
            host.Post(new IosEvent { Kind = IosEventKind.Work, Work = dismissed });
        }
    }
}
