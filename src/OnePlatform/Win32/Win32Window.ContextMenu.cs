using OnePlatform.Shell;

namespace OnePlatform;

// The system popup menu: TrackPopupMenuEx (Microsoft Learn, "TrackPopupMenuEx"). The call runs the menu's own modal loop and returns when the
// menu closes, so it is made from a message posted to the window rather than inside ShowContextMenuAsync: the caller gets its task back at once.
// While the loop runs, messages for the window still reach OnMessage, so input events keep flowing.
internal sealed unsafe partial class Win32Window
{
    // Private window messages (WM_APP range): open the pending menu; end the open menu, or the pending one, with a given pick.
    private const uint WmContextMenuOpen = 0x8000 + 0x31, WmContextMenuForce = 0x8000 + 0x32;
    private const int NoForce = -1, ForceDismiss = 0;

    private (IReadOnlyList<NativeMenuItem> Items, float X, float Y)? _pendingMenu;
    private bool _menuTracking;
    private int _forced = NoForce;

    public override bool IsContextMenuSupported => true;

    private protected override void ShowContextMenuCore(IReadOnlyList<NativeMenuItem> items, float x, float y)
    {
        _forced = NoForce;
        _pendingMenu = (items, x, y);
        _ = Win32Native.PostMessage(_hwnd, WmContextMenuOpen, 0, 0);
    }

    // Any thread: the posted message is handled on the thread that owns the window, inside the menu loop when one is running.
    private protected override void CloseContextMenuCore() =>
        _ = Win32Native.PostMessage(_hwnd, WmContextMenuForce, (nuint)ForceDismiss, 0);

    private protected override void ChooseContextMenuCore(int id) =>
        _ = Win32Native.PostMessage(_hwnd, WmContextMenuForce, (nuint)id, 0);

    private void OnContextMenuMessage(uint message, nuint wParam)
    {
        if (message == WmContextMenuForce)
        {
            _forced = (int)wParam;
            if (_menuTracking)
            {
                _ = Win32Native.EndMenu();
            }
            else if (_pendingMenu is not null)
            {
                // The pick arrived before the menu opened: finish without showing it.
                _pendingMenu = null;
                FinishContextMenu(Result(_forced));
            }

            return;
        }

        if (_pendingMenu is not { } pending || OpenContextMenuItems is null)
        {
            _pendingMenu = null;
            return;
        }

        _pendingMenu = null;
        nint menu = 0;
        var picked = 0;
        try
        {
            menu = Build(pending.Items);
            var at = new Win32Native.Point { X = (int)Math.Round(pending.X), Y = (int)Math.Round(pending.Y) };
            Win32Native.ClientToScreen(_hwnd, &at);

            // The window must be the foreground window or the menu does not close when the user clicks elsewhere (the call's remarks).
            _ = Win32Native.SetForegroundWindow(_hwnd);
            _menuTracking = true;
            picked = ShellNative.TrackPopupMenuEx(menu, ShellNative.TpmReturnCmd | ShellNative.TpmRightButton | ShellNative.TpmNoNotify, at.X, at.Y, _hwnd, 0);

            // A WM_NULL afterwards lets the menu close properly when the app is not the foreground.
            _ = Win32Native.PostMessage(_hwnd, 0, 0, 0);
        }
        finally
        {
            _menuTracking = false;
            if (menu != 0)
            {
                _ = ShellNative.DestroyMenu(menu);
            }
        }

        FinishContextMenu(Result(_forced != NoForce ? _forced : picked));
    }

    private static ContextMenuResult Result(int id) => id > 0 ? new ContextMenuResult(ContextMenuResultKind.Chosen, id) : ContextMenuResult.Dismissed;

    private static nint Build(IReadOnlyList<NativeMenuItem> items)
    {
        var menu = ShellNative.CreatePopupMenu();
        if (menu == 0)
        {
            throw new ContextMenuUnavailableException("Windows could not create a menu");
        }

        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                _ = ShellNative.AppendMenu(menu, ShellNative.MfSeparator, 0, null);
                continue;
            }

            // An ampersand would make the next letter a mnemonic; labels are literal.
            var text = item.Label.Replace("&", "&&", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(item.Accelerator))
            {
                text += "\t" + item.Accelerator;
            }

            var flags = ShellNative.MfString | (item.Enabled ? 0u : ShellNative.MfGrayed) | (item.Checked ? ShellNative.MfChecked : 0u);
            if (item.Submenu is { } sub)
            {
                _ = ShellNative.AppendMenu(menu, flags | ShellNative.MfPopup, (nuint)Build(sub), text);
            }
            else
            {
                _ = ShellNative.AppendMenu(menu, flags, (nuint)item.Id, text);
            }
        }

        return menu;
    }
}
