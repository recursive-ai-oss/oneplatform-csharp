using System.Threading.Tasks;

namespace OnePlatform;

public abstract partial class Window
{
    private readonly object _menuLock = new();
    private TaskCompletionSource<ContextMenuResult>? _menuTask;
    private IReadOnlyList<NativeMenuItem>? _menuItems;
    private CancellationTokenRegistration _menuCancel;
    private TextEditMenu? _textMenu;

    /// <summary>
    /// Test and harness access to the menus this window has open: list their items and pick one without a click or a touch. Not for app code.
    /// </summary>
    public WindowTestHooks TestHooks => _testHooks ??= new WindowTestHooks(this);

    private WindowTestHooks? _testHooks;

    /// <summary>
    /// Whether <see cref="ShowContextMenuAsync"/> shows the operating system's own popup menu: true on Windows and macOS. False on X11, Wayland,
    /// Android, iOS and in a browser, where no such service exists; the app draws its own menu there, and the call throws
    /// <see cref="ContextMenuUnavailableException"/>.
    /// </summary>
    public virtual bool IsContextMenuSupported => false;

    /// <summary>
    /// Shows the system's popup menu with its top-left corner at a point and completes with the item the user picked, or
    /// <see cref="ContextMenuResult.Dismissed"/>. The call returns at once; the menu opens on the app's next event-loop turn and the task
    /// completes on the app thread's synchronization context. While the menu is open the system's menu loop runs inside the window's
    /// message dispatch (Windows) or the app's event pump (macOS): events still arrive, but the app should not expect to draw. Open it from a
    /// <see cref="PlatformEventKind.ContextMenuRequested"/> event or a click. Call on the app thread.
    /// </summary>
    /// <param name="items">The menu. At least one item, ids above 0 and unique, submenus at most <see cref="NativeMenuItem.MaxDepth"/> deep.</param>
    /// <param name="x">Left edge in window pixels, the same space as pointer event positions.</param>
    /// <param name="y">Top edge in window pixels.</param>
    /// <param name="cancel">Cancelling closes the menu and the task completes with <see cref="ContextMenuResult.Dismissed"/> (a token that is already cancelled shows nothing).</param>
    /// <returns>The pick. It also completes as dismissed when the window closes while the menu is open.</returns>
    /// <exception cref="ContextMenuUnavailableException">The platform has no popup menu service; see <see cref="IsContextMenuSupported"/>.</exception>
    /// <exception cref="ArgumentException">The menu is empty, an id is not above 0 or repeats, or submenus nest too deep.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="x"/> or <paramref name="y"/> is not a finite number.</exception>
    /// <exception cref="InvalidOperationException">The window is closed, or a menu is already open on it.</exception>
    public Task<ContextMenuResult> ShowContextMenuAsync(IReadOnlyList<NativeMenuItem> items, float x, float y, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (!IsContextMenuSupported)
        {
            throw new ContextMenuUnavailableException(ContextMenuUnavailableReason);
        }

        NativeMenuItem.Validate(items);
        if (!float.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "The position must be a finite number.");
        }

        if (!float.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "The position must be a finite number.");
        }

        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (cancel.IsCancellationRequested)
        {
            return Task.FromResult(ContextMenuResult.Dismissed);
        }

        var tcs = new TaskCompletionSource<ContextMenuResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_menuLock)
        {
            if (_menuTask is not null)
            {
                throw new InvalidOperationException("A context menu is already open on this window.");
            }

            _menuTask = tcs;
            _menuItems = items;
        }

        if (cancel.CanBeCanceled)
        {
            _menuCancel = cancel.Register(static state => ((Window)state!).CloseContextMenu(), this);
        }

        try
        {
            ShowContextMenuCore(items, x, y);
        }
        catch
        {
            FinishContextMenu(ContextMenuResult.Dismissed);
            throw;
        }

        return tcs.Task;
    }

    /// <summary>Why <see cref="IsContextMenuSupported"/> is false on this platform.</summary>
    private protected virtual string ContextMenuUnavailableReason =>
        "this window system has no popup menu service for apps to call; draw the menu in the app and open it from PlatformEventKind.ContextMenuRequested";

    /// <summary>Opens the system menu. Called once per menu, on the app thread, after the checks.</summary>
    private protected virtual void ShowContextMenuCore(IReadOnlyList<NativeMenuItem> items, float x, float y) =>
        throw new ContextMenuUnavailableException(ContextMenuUnavailableReason);

    /// <summary>Closes the open menu without a pick. May run on any thread; the backend then ends the menu and calls <see cref="FinishContextMenu"/>.</summary>
    private protected virtual void CloseContextMenuCore()
    {
    }

    /// <summary>Picks an item for a test. The default finishes the menu at once, for backends whose menu has no loop of its own.</summary>
    private protected virtual void ChooseContextMenuCore(int id)
    {
        FinishContextMenu(new ContextMenuResult(ContextMenuResultKind.Chosen, id));
        CloseContextMenuCore();
    }

    /// <summary>Completes the open menu's task with <paramref name="result"/>. The backend calls it when the system menu ended. Any thread; later calls do nothing.</summary>
    private protected void FinishContextMenu(ContextMenuResult result)
    {
        TaskCompletionSource<ContextMenuResult>? tcs;
        lock (_menuLock)
        {
            tcs = _menuTask;
            _menuTask = null;
            _menuItems = null;
        }

        if (tcs is null)
        {
            return;
        }

        _menuCancel.Dispose();
        _menuCancel = default;
        tcs.TrySetResult(result);
    }

    private void CloseContextMenu()
    {
        bool open;
        lock (_menuLock)
        {
            open = _menuTask is not null;
        }

        if (!open)
        {
            return;
        }

        CloseContextMenuCore();
        FinishContextMenu(ContextMenuResult.Dismissed);
    }

    internal IReadOnlyList<NativeMenuItem>? OpenContextMenuItems
    {
        get
        {
            lock (_menuLock)
            {
                return _menuItems;
            }
        }
    }

    internal bool TestChooseContextMenuItem(int id)
    {
        IReadOnlyList<NativeMenuItem>? items;
        lock (_menuLock)
        {
            items = _menuItems;
        }

        if (items is null || NativeMenuItem.Find(items, id) is not { Enabled: true })
        {
            return false;
        }

        ChooseContextMenuCore(id);
        return true;
    }

    internal bool TestDismissContextMenu()
    {
        bool open;
        lock (_menuLock)
        {
            open = _menuTask is not null;
        }

        CloseContextMenu();
        return open;
    }

    // ---- floating text edit menu (phones) ----

    /// <summary>
    /// Whether <see cref="ShowTextEditMenu"/> shows the system's floating text-selection menu: true on Android (a floating action mode) and on
    /// iOS 16 and later (an edit menu). False on desktop, where <see cref="ShowContextMenuAsync"/> or the app's own menu does the job.
    /// </summary>
    public virtual bool IsTextEditMenuSupported => false;

    /// <summary>True while the floating text menu is showing.</summary>
    public bool TextEditMenuVisible => _textMenu is not null;

    /// <summary>Raised on the app thread when the user picks an item of the floating text menu. The menu is hidden by then.</summary>
    public event Action<TextEditChoice>? TextEditMenuChosen;

    /// <summary>Raised on the app thread when the floating text menu went away without a pick: the user tapped elsewhere or the system hid it. Not raised for <see cref="HideTextEditMenu"/>.</summary>
    public event Action? TextEditMenuDismissed;

    /// <summary>
    /// Shows the floating text menu next to a rectangle, or moves and updates it when it is already showing. Call it when a long press has
    /// selected text and again whenever the selection moves or the offered actions change. Standard actions the platform does not have
    /// (<see cref="TextEditActions.LookUp"/> on Android) are left out without an error. Call on the app thread.
    /// </summary>
    /// <param name="menu">What to offer.</param>
    /// <param name="anchor">The selection's bounds in window pixels, the same space as <see cref="ShowContextMenuAsync"/> positions. The menu sits above or below it.</param>
    /// <exception cref="TextEditMenuUnavailableException">The platform has no floating text menu; see <see cref="IsTextEditMenuSupported"/>.</exception>
    /// <exception cref="ArgumentException">A custom id is below <see cref="TextEditMenuItem.MinId"/> or repeats, a label is null, or the menu has no items at all.</exception>
    /// <exception cref="InvalidOperationException">The window is closed.</exception>
    public void ShowTextEditMenu(in TextEditMenu menu, ScreenRect anchor)
    {
        if (!IsTextEditMenuSupported)
        {
            throw new TextEditMenuUnavailableException("only Android and iOS 16 or later have a floating text menu; on desktop use ShowContextMenuAsync or draw the menu in the app");
        }

        ObjectDisposedException.ThrowIf(IsClosed, this);
        var extra = menu.Extra;
        var seen = new HashSet<int>();
        if (extra is not null)
        {
            foreach (var item in extra)
            {
                if (item.Id < TextEditMenuItem.MinId)
                {
                    throw new ArgumentException($"Custom ids start at {TextEditMenuItem.MinId}.", nameof(menu));
                }

                if (item.Label is null)
                {
                    throw new ArgumentException("A custom item needs a label.", nameof(menu));
                }

                if (!seen.Add(item.Id))
                {
                    throw new ArgumentException($"The id {item.Id} is used twice.", nameof(menu));
                }
            }
        }

        if (menu.Standard == TextEditActions.None && (extra is null || extra.Count == 0))
        {
            throw new ArgumentException("The menu has nothing to offer.", nameof(menu));
        }

        _textMenu = menu;
        ShowTextEditMenuCore(menu, anchor);
    }

    /// <summary>Hides the floating text menu; nothing happens when it is hidden. Call on the app thread.</summary>
    public void HideTextEditMenu()
    {
        if (_textMenu is null)
        {
            return;
        }

        _textMenu = null;
        HideTextEditMenuCore();
    }

    private protected virtual void ShowTextEditMenuCore(in TextEditMenu menu, ScreenRect anchor)
    {
    }

    private protected virtual void HideTextEditMenuCore()
    {
    }

    /// <summary>A backend calls this on the app thread when the user picked an item.</summary>
    private protected void ReportTextEditChoice(TextEditChoice choice)
    {
        _textMenu = null;
        TextEditMenuChosen?.Invoke(choice);
    }

    /// <summary>A backend calls this on the app thread when the system hid the menu on its own.</summary>
    private protected void ReportTextEditDismissed()
    {
        if (_textMenu is null)
        {
            return;
        }

        _textMenu = null;
        TextEditMenuDismissed?.Invoke();
    }

    internal TextEditMenu? OpenTextEditMenuState => _textMenu;

    internal bool TestChooseTextEditAction(TextEditChoice choice)
    {
        if (_textMenu is not { } menu)
        {
            return false;
        }

        var offered = choice.Action switch
        {
            TextEditAction.Custom => HasExtra(menu, choice.CustomId),
            TextEditAction.Cut => menu.Standard.HasFlag(TextEditActions.Cut),
            TextEditAction.Copy => menu.Standard.HasFlag(TextEditActions.Copy),
            TextEditAction.Paste => menu.Standard.HasFlag(TextEditActions.Paste),
            TextEditAction.SelectAll => menu.Standard.HasFlag(TextEditActions.SelectAll),
            TextEditAction.Share => menu.Standard.HasFlag(TextEditActions.Share),
            TextEditAction.LookUp => menu.Standard.HasFlag(TextEditActions.LookUp),
            _ => false,
        };
        if (!offered)
        {
            return false;
        }

        HideTextEditMenuCore();
        ReportTextEditChoice(choice);
        return true;
    }

    private static bool HasExtra(in TextEditMenu menu, int id)
    {
        if (menu.Extra is { } extra)
        {
            foreach (var item in extra)
            {
                if (item.Id == id)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal bool TestDismissTextEditMenu()
    {
        if (_textMenu is null)
        {
            return false;
        }

        HideTextEditMenuCore();
        ReportTextEditDismissed();
        return true;
    }

    /// <summary>Called when the window is destroyed: a menu still open is dismissed so no caller waits forever.</summary>
    private void EndMenus()
    {
        _textMenu = null;
        CloseContextMenu();
    }
}
