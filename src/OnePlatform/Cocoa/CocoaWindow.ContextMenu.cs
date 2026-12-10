using System.Runtime.InteropServices;
using OnePlatform.Shell;

namespace OnePlatform.Cocoa;

// The system popup menu: NSMenu popUpMenuPositioningItem:atLocation:inView: (AppKit reference, "NSMenu"). It runs the menu-tracking loop
// inside the call and returns when the menu closes, so the call is made from the backend's pump after ShowContextMenuAsync returned.
internal sealed unsafe partial class CocoaWindow
{
    private static nint s_menuTarget;
    private static CocoaWindow? s_menuWindow;

    // Menu item tags are the app's ids; the picked one is remembered here until the tracking loop ends.
    private int _menuPick;
    private bool _menuOpen;

    public override bool IsContextMenuSupported => true;

    private protected override void ShowContextMenuCore(IReadOnlyList<NativeMenuItem> items, float x, float y)
    {
        _menuPick = 0;
        _backend.Defer(() => PopUp(items, x, y));
    }

    // Thread-safe: AppKit calls that touch a menu in tracking run on the main thread, which is where the app loop is.
    private protected override void CloseContextMenuCore() => PerformOnMainThread("oneplatformCancelMenu:");

    private protected override void ChooseContextMenuCore(int id)
    {
        _menuPick = id;
        if (_menuOpen)
        {
            PerformOnMainThread("oneplatformCancelMenu:");
        }
        else
        {
            // The menu has not opened yet: the queued pop-up sees the pick and finishes without showing it.
            _backend.Defer(() => FinishContextMenu(new ContextMenuResult(ContextMenuResultKind.Chosen, id)));
        }
    }

    private static void PerformOnMainThread(string selector)
    {
        using var pool = new Pool();
        var modes = Msg.Obj(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), ObjC.FoundationString("NSRunLoopCommonModes"));
        Msg.Void(Target(), ObjC.Sel("performSelectorOnMainThread:withObject:waitUntilDone:modes:"), ObjC.Sel(selector), (nint)0, (byte)0, modes);
    }

    private static nint Target()
    {
        if (s_menuTarget == 0)
        {
            var cls = ObjC.DefineClass("OnePlatformContextMenuTarget", "NSObject",
            [
                ("oneplatformPick:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Picked, "v@:@"),
                ("oneplatformCancelMenu:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Cancel, "v@:@"),
            ]);
            s_menuTarget = ObjC.Send(ObjC.Send(cls, "alloc"), "init");
        }

        return s_menuTarget;
    }

    [UnmanagedCallersOnly]
    private static void Picked(nint self, nint cmd, nint sender)
    {
        if (s_menuWindow is { } w)
        {
            w._menuPick = (int)Msg.Obj(sender, ObjC.Sel("tag"));
        }
    }

    [UnmanagedCallersOnly]
    private static void Cancel(nint self, nint cmd, nint sender)
    {
        if (s_menuWindow is { _menuOpen: true } w)
        {
            // The pick (if a test chose one) stays; cancelTracking only ends the loop.
            Msg.Void(w._openMenu, ObjC.Sel("cancelTracking"));
        }
    }

    private nint _openMenu;

    private void PopUp(IReadOnlyList<NativeMenuItem> items, float x, float y)
    {
        if (OpenContextMenuItems is null || IsClosed)
        {
            return;
        }

        if (_menuPick > 0)
        {
            FinishContextMenu(new ContextMenuResult(ContextMenuResultKind.Chosen, _menuPick));
            return;
        }

        using var pool = new Pool();
        var menu = Build(string.Empty, items);
        _openMenu = menu;
        s_menuWindow = this;
        _menuOpen = true;
        try
        {
            // The view is flipped, so a point measured from the top left in points is the location in the view.
            var at = new CGPoint { X = x / Scale, Y = y / Scale };
            _ = Msg.Flag(menu, ObjC.Sel("popUpMenuPositioningItem:atLocation:inView:"), (nint)0, at, _view);
        }
        finally
        {
            _menuOpen = false;
            s_menuWindow = null;
            _openMenu = 0;
            ObjC.objc_release(menu);
        }

        var pick = _menuPick;
        _menuPick = 0;
        FinishContextMenu(pick > 0 ? new ContextMenuResult(ContextMenuResultKind.Chosen, pick) : ContextMenuResult.Dismissed);
    }

    private static nint Build(string title, IReadOnlyList<NativeMenuItem> items)
    {
        var menu = Msg.Obj(ObjC.Send(ObjC.Class("NSMenu"), "alloc"), ObjC.Sel("initWithTitle:"), ObjC.NSString(title));

        // Enabled state comes from the app, not from the responder chain.
        Msg.Void(menu, ObjC.Sel("setAutoenablesItems:"), (byte)0);
        foreach (var it in items)
        {
            if (it.IsSeparator)
            {
                Msg.Void(menu, ObjC.Sel("addItem:"), ObjC.Send(ObjC.Class("NSMenuItem"), "separatorItem"));
                continue;
            }

            var item = Msg.Obj(ObjC.Send(ObjC.Class("NSMenuItem"), "alloc"), ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.NSString(it.Label),
                it.Submenu is null ? ObjC.Sel("oneplatformPick:") : 0, ObjC.NSString(""));
            Msg.Void(item, ObjC.Sel("setTarget:"), Target());
            Msg.Void(item, ObjC.Sel("setTag:"), (nint)it.Id);
            Msg.Void(item, ObjC.Sel("setEnabled:"), (byte)(it.Enabled ? 1 : 0));
            Msg.Void(item, ObjC.Sel("setState:"), (nint)(it.Checked ? 1 : 0));
            if (it.Submenu is { } sub)
            {
                var child = Build(it.Label, sub);
                Msg.Void(item, ObjC.Sel("setSubmenu:"), child);
                ObjC.objc_release(child);
            }

            Msg.Void(menu, ObjC.Sel("addItem:"), item);
            ObjC.objc_release(item);
        }

        return menu;
    }
}
