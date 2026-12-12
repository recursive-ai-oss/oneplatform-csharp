using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using OnePlatform.Cocoa;

namespace OnePlatform.Shell;

/// <summary>One menu of the macOS menu bar: its title and its items.</summary>
/// <param name="Title">The title shown in the bar.</param>
/// <param name="Items">The items, with separators (<see cref="TrayMenuItem.Separator"/>), checkmarks, key equivalents (<see cref="TrayMenuItem.Shortcut"/>) and submenus.</param>
public sealed record NativeMenu(string Title, IReadOnlyList<TrayMenuItem> Items);

/// <summary>
/// The macOS desktop services, written against Apple's documented APIs and shaped like their Linux counterparts in this namespace:
/// NSMenu for the menu bar and the status item's menu (<see cref="TrayIcon"/>), NSOpenPanel and NSSavePanel for file dialogs
/// (<see cref="FileChooserPortal"/>), UserNotifications for notifications (<see cref="NotificationService"/>) and Carbon's
/// <c>RegisterEventHotKey</c> for global hotkeys (<see cref="GlobalShortcutsSession"/>), the one hotkey API that needs no privacy permission.
/// </summary>
/// <remarks>
/// Every member must be called on the process's main thread, which is the thread running <see cref="PlatformApp.PumpEvents(int)"/>; AppKit
/// allows nothing else. Events AppKit raises (a menu item chosen, a notification answered, a hotkey pressed) are handed to the
/// <c>post</c> delegate given to the constructor, which runs them on that thread. Create the Cocoa <see cref="PlatformApp"/> first: its
/// application menu is the one this class names after the bundle and adds the other menus to. A service the system will not give the app as
/// it is (a permission, an unsigned or missing app bundle) throws <see cref="ShellUnavailableException"/> naming the requirement.
/// </remarks>
public sealed unsafe partial class MacDesktop : IDisposable
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

    private static MacDesktop? s_current;

    private readonly Action<Action> _post;
    private readonly Dictionary<nint, Action> _actions = [];
    private readonly List<nint> _barTags = [];
    private readonly Dictionary<string, string> _notificationActions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, nint> _categories = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, (string Id, nint Ref)> _hotkeys = [];
    private readonly Dictionary<string, uint> _hotkeyIds = new(StringComparer.Ordinal);
    private readonly nint _app;
    private nint _target;
    private nint _nextTag = 1;
    private nint _center;
    private nint _hotkeyHandler;
    private uint _nextHotkey = 1;
    private nint _panel;
    private nint _status;
    private bool _disposed;

    /// <summary>True on Apple silicon macOS, the only place these services exist.</summary>
    public static bool IsSupported => ObjC.IsSupported;

    /// <summary>Creates the services for the running application.</summary>
    /// <param name="post">Runs an action on the main thread; AppKit callbacks reach the app through it. It may be called from any thread.</param>
    /// <exception cref="ArgumentNullException"><paramref name="post"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">This is not Apple silicon macOS.</exception>
    public MacDesktop(Action<Action> post)
    {
        ArgumentNullException.ThrowIfNull(post);
        if (!ObjC.IsSupported)
        {
            throw new ShellUnavailableException("The macOS desktop services", "they need macOS on Apple silicon");
        }

        _post = post;
        ObjC.LoadShellFrameworks();
        s_current = this;
        _app = ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication");
        _target = ObjC.Send(ObjC.Send(Class(), "alloc"), "init");
        NameApplicationMenu();
    }

    // The platform layer builds the application menu with the process's file name ("Quit shelldemo"). Inside a bundle the menu should carry the
    // name the app is known by (CFBundleName, which Finder and the Dock show), so titles and the bar read "Quit Shell Demo".
    private void NameApplicationMenu()
    {
        using var pool = new Pool();
        var main = ObjC.Send(_app, "mainMenu");
        var processName = ObjC.ToManaged(ObjC.Send(ObjC.Send(ObjC.Class("NSProcessInfo"), "processInfo"), "processName"));
        var bundleName = ObjC.ToManaged(Msg.Obj(ObjC.Send(ObjC.Class("NSBundle"), "mainBundle"), ObjC.Sel("objectForInfoDictionaryKey:"), ObjC.NSString("CFBundleName")));
        if (main == 0 || bundleName.Length == 0 || Msg.Obj(main, ObjC.Sel("numberOfItems")) < 1)
        {
            return;
        }

        var appItem = Msg.Obj(main, ObjC.Sel("itemAtIndex:"), (nint)0);
        Msg.Void(appItem, ObjC.Sel("setTitle:"), ObjC.NSString(bundleName));
        var sub = ObjC.Send(appItem, "submenu");
        if (sub == 0)
        {
            return;
        }

        var n = (int)Msg.Obj(sub, ObjC.Sel("numberOfItems"));
        for (var i = 0; i < n; i++)
        {
            var item = Msg.Obj(sub, ObjC.Sel("itemAtIndex:"), (nint)i);
            var title = ObjC.ToManaged(ObjC.Send(item, "title"));
            if (processName.Length > 0 && title.EndsWith(" " + processName, StringComparison.Ordinal))
            {
                Msg.Void(item, ObjC.Sel("setTitle:"), ObjC.NSString(title[..^processName.Length] + bundleName));
            }
        }
    }

    private static nint Class() => ObjC.DefineClass(
        "OnePlatformShellTarget",
        "NSObject",
        [
            ("oneplatformAction:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&MenuAction, "v@:@"),
            ("userNotificationCenter:willPresentNotification:withCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&WillPresent, "v@:@@@"),
            ("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DidReceive, "v@:@@@"),
        ]);

    // ---- menu bar -----------------------------------------------------------------------------------------------------------------

    /// <summary>Replaces every menu after the application's own with the given ones. Choosing an item runs its <see cref="TrayMenuItem.Click"/> through <c>post</c>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="menus"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">The application has no main menu to add to (no Cocoa <see cref="PlatformApp"/> exists).</exception>
    public void SetMenuBar(IReadOnlyList<NativeMenu> menus)
    {
        ArgumentNullException.ThrowIfNull(menus);
        using var pool = new Pool();
        var main = ObjC.Send(_app, "mainMenu");
        if (main == 0)
        {
            throw new ShellUnavailableException("Menu bar", "the application has no main menu to add to; create the Cocoa PlatformApp first");
        }

        foreach (var tag in _barTags)
        {
            _actions.Remove(tag);
        }

        _barTags.Clear();
        while (Msg.Obj(main, ObjC.Sel("numberOfItems")) > 1)
        {
            Msg.Void(main, ObjC.Sel("removeItemAtIndex:"), (nint)1);
        }

        foreach (var menu in menus)
        {
            var item = Msg.Obj(ObjC.Send(ObjC.Class("NSMenuItem"), "alloc"), ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.NSString(menu.Title), (nint)0, ObjC.NSString(""));
            var submenu = BuildMenu(menu.Title, menu.Items, _barTags);
            Msg.Void(item, ObjC.Sel("setSubmenu:"), submenu);
            Msg.Void(main, ObjC.Sel("addItem:"), item);
            ObjC.objc_release(submenu);
            ObjC.objc_release(item);
        }
    }

    /// <summary>
    /// The menu bar as JSON: an array of items, each <c>{"separator":bool,"title","enabled","key","checked","items":[…]}</c> (the last
    /// four only where they apply), starting with the application's own menu.
    /// </summary>
    public string DescribeMenuBar()
    {
        using var pool = new Pool();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            WriteMenu(w, ObjC.Send(_app, "mainMenu"));
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteMenu(Utf8JsonWriter w, nint menu)
    {
        w.WriteStartArray();
        if (menu != 0)
        {
            var n = (int)Msg.Obj(menu, ObjC.Sel("numberOfItems"));
            for (var i = 0; i < n; i++)
            {
                var item = Msg.Obj(menu, ObjC.Sel("itemAtIndex:"), (nint)i);
                w.WriteStartObject();
                var separator = Msg.Flag(item, ObjC.Sel("isSeparatorItem")) != 0;
                w.WriteBoolean("separator", separator);
                if (!separator)
                {
                    w.WriteString("title", ObjC.ToManaged(ObjC.Send(item, "title")));
                    w.WriteBoolean("enabled", Msg.Flag(item, ObjC.Sel("isEnabled")) != 0);
                    var key = ObjC.ToManaged(ObjC.Send(item, "keyEquivalent"));
                    if (key.Length > 0)
                    {
                        w.WriteString("key", key);
                    }

                    if (Msg.Obj(item, ObjC.Sel("state")) == 1)
                    {
                        w.WriteBoolean("checked", true);
                    }

                    if (ObjC.Send(item, "submenu") is var sub and not 0)
                    {
                        w.WritePropertyName("items");
                        WriteMenu(w, sub);
                    }
                }

                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
    }

    /// <summary>
    /// Chooses a menu item by the titles leading to it, as a click would: its action runs and the menu does not need to open. A path whose
    /// first title is <c>tray</c> goes into the status item's menu.
    /// </summary>
    /// <param name="path">The titles from the bar down, such as <c>["File", "Open…"]</c>.</param>
    /// <returns>The item's title, or null when no enabled item has that path.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public string? ChooseMenuItem(IReadOnlyList<string> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var pool = new Pool();
        var menu = ObjC.Send(_app, "mainMenu");
        var start = 0;
        if (path.Count > 1 && path[0] == "tray" && _status != 0)
        {
            menu = ObjC.Send(_status, "menu");
            start = 1;
        }

        for (var depth = start; depth < path.Count && menu != 0; depth++)
        {
            var n = (int)Msg.Obj(menu, ObjC.Sel("numberOfItems"));
            var found = -1;
            for (var i = 0; i < n && found < 0; i++)
            {
                var item = Msg.Obj(menu, ObjC.Sel("itemAtIndex:"), (nint)i);
                if (Msg.Flag(item, ObjC.Sel("isSeparatorItem")) == 0 && string.Equals(ObjC.ToManaged(ObjC.Send(item, "title")), path[depth], StringComparison.Ordinal))
                {
                    found = i;
                }
            }

            if (found < 0)
            {
                return null;
            }

            var chosen = Msg.Obj(menu, ObjC.Sel("itemAtIndex:"), (nint)found);
            if (depth == path.Count - 1)
            {
                if (Msg.Flag(chosen, ObjC.Sel("isEnabled")) == 0)
                {
                    return null;
                }

                Msg.Void(menu, ObjC.Sel("performActionForItemAtIndex:"), (nint)found);
                return path[depth];
            }

            menu = ObjC.Send(chosen, "submenu");
        }

        return null;
    }

    private nint BuildMenu(string title, IReadOnlyList<TrayMenuItem> items, List<nint> tags)
    {
        var menu = Msg.Obj(ObjC.Send(ObjC.Class("NSMenu"), "alloc"), ObjC.Sel("initWithTitle:"), ObjC.NSString(title));
        Msg.Void(menu, ObjC.Sel("setAutoenablesItems:"), (byte)0);
        foreach (var it in items)
        {
            if (!it.Visible)
            {
                continue;
            }

            if (it.IsSeparator)
            {
                Msg.Void(menu, ObjC.Sel("addItem:"), ObjC.Send(ObjC.Class("NSMenuItem"), "separatorItem"));
                continue;
            }

            var (key, mask) = MacShortcut.ParseKeyEquivalent(it.Shortcut);
            var hasAction = it.Click is not null;
            var item = Msg.Obj(ObjC.Send(ObjC.Class("NSMenuItem"), "alloc"), ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.NSString(it.Label), hasAction ? ObjC.Sel("oneplatformAction:") : 0, ObjC.NSString(key));
            if (hasAction)
            {
                var tag = _nextTag++;
                _actions[tag] = it.Click!;
                tags.Add(tag);
                Msg.Void(item, ObjC.Sel("setTarget:"), _target);
                Msg.Void(item, ObjC.Sel("setTag:"), tag);
            }

            if (mask != 0)
            {
                Msg.Void(item, ObjC.Sel("setKeyEquivalentModifierMask:"), (nuint)mask);
            }

            Msg.Void(item, ObjC.Sel("setEnabled:"), (byte)(it.Enabled ? 1 : 0));
            Msg.Void(item, ObjC.Sel("setState:"), (nint)(it.Checked == true ? 1 : 0));
            if (it.Children.Count > 0)
            {
                var sub = BuildMenu(it.Label, it.Children, tags);
                Msg.Void(item, ObjC.Sel("setSubmenu:"), sub);
                ObjC.objc_release(sub);
            }

            Msg.Void(menu, ObjC.Sel("addItem:"), item);
            ObjC.objc_release(item);
        }

        return menu;
    }

    [UnmanagedCallersOnly]
    private static void MenuAction(nint self, nint sel, nint sender)
    {
        try
        {
            var shell = s_current;
            var tag = Msg.Obj(sender, ObjC.Sel("tag"));
            if (shell is not null && shell._actions.TryGetValue(tag, out var click))
            {
                shell._post(click);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: menu action failed: " + ex.Message);
        }
    }

    // ---- status item --------------------------------------------------------------------------------------------------------------

    /// <summary>Puts an item with a menu in the status area of the system menu bar.</summary>
    /// <param name="title">The tooltip, and the button's text when no image can be found.</param>
    /// <param name="icon">An image file path, else the name of a named system image; the application's icon when neither exists. Drawn 18 points high.</param>
    /// <param name="menu">The menu shown when the item is clicked.</param>
    /// <returns>Dispose removes the item from the bar.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public IDisposable ShowStatusItem(string title, string icon, IReadOnlyList<TrayMenuItem> menu)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(icon);
        ArgumentNullException.ThrowIfNull(menu);
        using var pool = new Pool();
        var bar = ObjC.Send(ObjC.Class("NSStatusBar"), "systemStatusBar");
        var item = ObjC.objc_retain(Msg.Obj(bar, ObjC.Sel("statusItemWithLength:"), -1.0));
        var button = ObjC.Send(item, "button");
        nint img = 0;
        if (File.Exists(icon))
        {
            img = Msg.Obj(ObjC.Send(ObjC.Class("NSImage"), "alloc"), ObjC.Sel("initWithContentsOfFile:"), ObjC.NSString(Path.GetFullPath(icon)));
        }

        if (img == 0)
        {
            img = Msg.Obj(ObjC.Class("NSImage"), ObjC.Sel("imageNamed:"), ObjC.NSString(icon));
        }

        if (img == 0)
        {
            img = ObjC.Send(_app, "applicationIconImage");
        }

        if (img != 0)
        {
            // The status area is 22 points high; an image drawn larger would be cut off.
            var copy = ObjC.Send(img, "copy");
            Msg.Void(copy, ObjC.Sel("setSize:"), new CGSize { Width = 18, Height = 18 });
            Msg.Void(button, ObjC.Sel("setImage:"), copy);
            ObjC.objc_release(copy);
        }
        else
        {
            Msg.Void(button, ObjC.Sel("setTitle:"), ObjC.NSString(title));
        }

        Msg.Void(button, ObjC.Sel("setToolTip:"), ObjC.NSString(title));
        var tags = new List<nint>();
        var nsMenu = BuildMenu(title, menu, tags);
        Msg.Void(item, ObjC.Sel("setMenu:"), nsMenu);
        ObjC.objc_release(nsMenu);
        _status = item;
        return new StatusItem(this, bar, item, tags);
    }

    /// <summary>
    /// Where the status item sits, as JSON: <c>{"visible":bool,"hasWindow":bool,"frame":[x,y,w,h],"items":[…]}</c> (the frame of its window in
    /// screen points, the items as in <see cref="DescribeMenuBar"/>), or null when none is shown.
    /// </summary>
    public string? DescribeStatusItem()
    {
        if (_status == 0)
        {
            return null;
        }

        using var pool = new Pool();
        var window = ObjC.Send(ObjC.Send(_status, "button"), "window");
        var frame = window == 0 ? default : Msg.Ret<CGRect>(window, ObjC.Sel("frame"));
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("visible", Msg.Flag(_status, ObjC.Sel("isVisible")) != 0);
            w.WriteBoolean("hasWindow", window != 0);
            w.WriteStartArray("frame");
            w.WriteNumberValue(frame.Origin.X);
            w.WriteNumberValue(frame.Origin.Y);
            w.WriteNumberValue(frame.Size.Width);
            w.WriteNumberValue(frame.Size.Height);
            w.WriteEndArray();
            w.WritePropertyName("items");
            WriteMenu(w, ObjC.Send(_status, "menu"));
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private sealed class StatusItem(MacDesktop owner, nint bar, nint item, List<nint> tags) : IDisposable
    {
        private bool _removed;

        public void Dispose()
        {
            if (_removed)
            {
                return;
            }

            _removed = true;
            using var pool = new Pool();
            if (owner._status == item)
            {
                owner._status = 0;
            }

            Msg.Void(bar, ObjC.Sel("removeStatusItem:"), item);
            ObjC.objc_release(item);
            foreach (var tag in tags)
            {
                owner._actions.Remove(tag);
            }
        }
    }

    // ---- file panels --------------------------------------------------------------------------------------------------------------

    /// <summary>Shows an open panel for files. Uses <see cref="FileChooserOptions.Title"/> (as the panel's message), <c>Multiple</c>, <c>Filters</c> (patterns of the form <c>*.ext</c>), <c>CurrentFolder</c> and <c>AcceptLabel</c>.</summary>
    /// <returns>The chosen files, or a cancelled result. The task completes when the panel closes; the loop must keep pumping meanwhile.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">A filter pattern is not of the form <c>*.ext</c> (thrown through the task).</exception>
    /// <exception cref="InvalidOperationException">A panel is already open (thrown through the task).</exception>
    public Task<FileChooserResult> OpenFileAsync(FileChooserOptions options) => RunPanel(options, save: false, folder: false);

    /// <summary>Shows an open panel that chooses a folder; see <see cref="OpenFileAsync"/>.</summary>
    /// <inheritdoc cref="OpenFileAsync"/>
    public Task<FileChooserResult> OpenFolderAsync(FileChooserOptions options) => RunPanel(options, save: false, folder: true);

    /// <summary>Shows a save panel; <see cref="FileChooserOptions.CurrentName"/> is the suggested file name.</summary>
    /// <inheritdoc cref="OpenFileAsync"/>
    public Task<FileChooserResult> SaveFileAsync(FileChooserOptions options) => RunPanel(options, save: true, folder: false);

    private Task<FileChooserResult> RunPanel(FileChooserOptions options, bool save, bool folder)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            return StartPanel(options, save, folder);
        }
        catch (Exception ex)
        {
            return Task.FromException<FileChooserResult>(ex);
        }
    }

    private Task<FileChooserResult> StartPanel(FileChooserOptions options, bool save, bool folder)
    {
        using var pool = new Pool();
        if (_panel != 0)
        {
            throw new InvalidOperationException("A file dialog is already open.");
        }

        var types = ContentTypes(options.Filters);
        var panel = ObjC.objc_retain(ObjC.Send(ObjC.Class(save ? "NSSavePanel" : "NSOpenPanel"), save ? "savePanel" : "openPanel"));
        if (options.Title is { } title)
        {
            Msg.Void(panel, ObjC.Sel("setMessage:"), ObjC.NSString(title));
        }

        if (options.AcceptLabel is { } accept)
        {
            Msg.Void(panel, ObjC.Sel("setPrompt:"), ObjC.NSString(accept));
        }

        if (options.CurrentFolder is { Length: > 0 } dir)
        {
            Msg.Void(panel, ObjC.Sel("setDirectoryURL:"), ObjC.NSUrl(dir));
        }

        if (save)
        {
            if (options.CurrentName is { } name)
            {
                Msg.Void(panel, ObjC.Sel("setNameFieldStringValue:"), ObjC.NSString(name));
            }
        }
        else
        {
            Msg.Void(panel, ObjC.Sel("setCanChooseFiles:"), (byte)(folder ? 0 : 1));
            Msg.Void(panel, ObjC.Sel("setCanChooseDirectories:"), (byte)(folder ? 1 : 0));
            Msg.Void(panel, ObjC.Sel("setAllowsMultipleSelection:"), (byte)(options.Multiple ? 1 : 0));
        }

        if (types != 0)
        {
            Msg.Void(panel, ObjC.Sel("setAllowedContentTypes:"), types);
        }

        var done = new TaskCompletionSource<FileChooserResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _panel = panel;
        var block = Block1(response =>
        {
            // NSModalResponseOK is 1; anything else is the user cancelling.
            var uris = new List<string>();
            if (response == 1)
            {
                if (save)
                {
                    uris.Add(UriOf(ObjC.Send(ObjC.Send(panel, "URL"), "path")));
                }
                else
                {
                    var urls = ObjC.Send(panel, "URLs");
                    var n = (int)Msg.Obj(urls, ObjC.Sel("count"));
                    for (var i = 0; i < n; i++)
                    {
                        uris.Add(UriOf(ObjC.Send(Msg.Obj(urls, ObjC.Sel("objectAtIndex:"), (nint)i), "path")));
                    }
                }
            }

            _panel = 0;
            ObjC.objc_release(panel);
            done.SetResult(new FileChooserResult(uris.Count == 0, uris));
        });
        Msg.Void(panel, ObjC.Sel("beginWithCompletionHandler:"), block);
        return done.Task;
    }

    private static string UriOf(nint nsPath) => new Uri(ObjC.ToManaged(nsPath)).AbsoluteUri;

    // An NSArray of UTType for the simple "*.ext" patterns the options carry.
    private static nint ContentTypes(IReadOnlyList<FileFilter> filters)
    {
        var typeClass = ObjC.Class("UTType");
        var list = new List<nint>();
        foreach (var filter in filters)
        {
            foreach (var glob in filter.Globs)
            {
                if (glob.Length < 3 || !glob.StartsWith("*.", StringComparison.Ordinal) || glob.AsSpan(2).IndexOfAny("*?[]") >= 0)
                {
                    throw new ArgumentException($"The pattern '{glob}' cannot be a macOS file filter: use patterns of the form *.ext.", nameof(filters));
                }

                var type = typeClass == 0 ? 0 : Msg.Obj(typeClass, ObjC.Sel("typeWithFilenameExtension:"), ObjC.NSString(glob[2..]));
                if (type != 0)
                {
                    list.Add(type);
                }
            }
        }

        return list.Count == 0 ? 0 : ObjC.NSArray(list);
    }

    /// <summary>True while a file panel is open.</summary>
    public bool IsPanelOpen => _panel != 0;

    /// <summary>Ends the open panel as its Cancel (or Open/Save) button would; the pending task then completes once the loop pumps.</summary>
    /// <returns>False when no panel is open.</returns>
    public bool EndPanel(bool accept)
    {
        if (_panel == 0)
        {
            return false;
        }

        using var pool = new Pool();
        Msg.Void(_panel, ObjC.Sel(accept ? "ok:" : "cancel:"), (nint)0);
        return true;
    }

    // ---- notifications ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Shows a notification through <c>UNUserNotificationCenter</c>. Uses <see cref="DesktopNotification.Id"/>, <c>Title</c>, <c>Body</c>,
    /// <c>Buttons</c> and <c>DefaultAction</c>; the user's choice raises <see cref="ActionInvoked"/>. The first call may make the system
    /// ask the user for permission, which only the user can answer.
    /// </summary>
    /// <returns>A task that completes when the system has accepted the notification.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="notification"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">
    /// The program is not in an app bundle with a bundle identifier, or the user has not allowed notifications (thrown through the task).
    /// </exception>
    public Task ShowAsync(DesktopNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        try
        {
            return Show(notification);
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    private Task Show(DesktopNotification notification)
    {
        using var pool = new Pool();
        var id = notification.Id;
        var center = Center();
        foreach (var key in _notificationActions.Keys.Where(k => k.StartsWith(id + "\n", StringComparison.Ordinal)).ToArray())
        {
            _notificationActions.Remove(key);
        }

        var category = "";
        if (notification.Buttons.Count > 0)
        {
            category = "oneplatform." + id;
            var actions = new List<nint>();
            for (var i = 0; i < notification.Buttons.Count; i++)
            {
                var action = "button" + i.ToString(CultureInfo.InvariantCulture);
                actions.Add(Msg.Obj(ObjC.Class("UNNotificationAction"), ObjC.Sel("actionWithIdentifier:title:options:"), ObjC.NSString(action), ObjC.NSString(notification.Buttons[i].Label), (nuint)0));
                _notificationActions[id + "\n" + action] = notification.Buttons[i].Action;
            }

            var cat = Msg.Obj(ObjC.Class("UNNotificationCategory"), ObjC.Sel("categoryWithIdentifier:actions:intentIdentifiers:options:"), ObjC.NSString(category), ObjC.NSArray(actions), ObjC.NSArray([]), (nuint)0);
            if (_categories.Remove(category, out var old))
            {
                ObjC.objc_release(old);
            }

            _categories[category] = ObjC.objc_retain(cat);
            Msg.Void(center, ObjC.Sel("setNotificationCategories:"), Msg.Obj(ObjC.Class("NSSet"), ObjC.Sel("setWithArray:"), ObjC.NSArray([.. _categories.Values])));
        }

        if (notification.DefaultAction is { } defaultAction)
        {
            _notificationActions[id + "\ndefault"] = defaultAction;
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Add()
        {
            using var inner = new Pool();
            var content = ObjC.Send(ObjC.Send(ObjC.Class("UNMutableNotificationContent"), "alloc"), "init");
            Msg.Void(content, ObjC.Sel("setTitle:"), ObjC.NSString(notification.Title));
            Msg.Void(content, ObjC.Sel("setBody:"), ObjC.NSString(notification.Body ?? ""));
            if (category.Length > 0)
            {
                Msg.Void(content, ObjC.Sel("setCategoryIdentifier:"), ObjC.NSString(category));
            }

            if (!notification.ShowWhileAppInFront)
            {
                Msg.Void(content, ObjC.Sel("setUserInfo:"), Msg.Obj(ObjC.Class("NSDictionary"), ObjC.Sel("dictionaryWithObject:forKey:"), ObjC.NSString("1"), ObjC.NSString("oneplatform.hidden")));
            }

            var request = Msg.Obj(ObjC.Class("UNNotificationRequest"), ObjC.Sel("requestWithIdentifier:content:trigger:"), ObjC.NSString(id), content, (nint)0);
            ObjC.objc_release(content);
            Msg.Void(center, ObjC.Sel("addNotificationRequest:withCompletionHandler:"), request, Block1(error =>
            {
                if (error != 0)
                {
                    done.SetException(new ShellUnavailableException("Notifications", "the system refused the notification: " + ObjC.ToManaged(ObjC.Send(error, "localizedDescription"))));
                }
                else
                {
                    done.SetResult();
                }
            }));
        }

        // The status is read before asking: a user who has said no is not asked again, and the answer names where to change it.
        Msg.Void(center, ObjC.Sel("getNotificationSettingsWithCompletionHandler:"), Block1(settings =>
        {
            try
            {
                var status = Msg.Obj(settings, ObjC.Sel("authorizationStatus"));
                if (status == 1)
                {
                    done.SetException(Denied("macOS reports notifications for this app as denied"));
                }
                else if (status == 0)
                {
                    // Alert | Sound: the system shows its permission prompt to the user; the app never answers it.
                    Msg.Void(center, ObjC.Sel("requestAuthorizationWithOptions:completionHandler:"), (nuint)6, Block2((granted, error) =>
                    {
                        if ((granted & 0xff) == 0)
                        {
                            var why = error == 0 ? "the request for permission was not granted" : "the system answered the request for permission with '" + ObjC.ToManaged(ObjC.Send(error, "localizedDescription")) + "'";
                            done.SetException(Denied(why));
                        }
                        else
                        {
                            _post(Add);
                        }
                    }));
                }
                else
                {
                    _post(Add);
                }
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        }));
        return done.Task;
    }

    /// <summary>Removes a delivered or pending notification.</summary>
    /// <exception cref="ShellUnavailableException">The program is not in an app bundle with a bundle identifier (thrown through the task).</exception>
    public Task CloseAsync(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        try
        {
            using var pool = new Pool();
            var center = Center();
            var ids = ObjC.NSArray([ObjC.NSString(id)]);
            Msg.Void(center, ObjC.Sel("removeDeliveredNotificationsWithIdentifiers:"), ids);
            Msg.Void(center, ObjC.Sel("removePendingNotificationRequestsWithIdentifiers:"), ids);
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    /// <summary>Raised, through <c>post</c>, when the user chooses a notification's button or the notification itself: the notification id and the button's <see cref="NotificationButton.Action"/> (or <see cref="DesktopNotification.DefaultAction"/>).</summary>
    public event Action<string, string>? ActionInvoked;

    private static ShellUnavailableException Denied(string how) =>
        new("Notifications", how + ": the user has to allow them in System Settings, Notifications, which the app cannot do for them");

    // The notification center throws an Objective-C exception, which would end the process, for a program that is not in an app bundle.
    private nint Center()
    {
        if (_center != 0)
        {
            return _center;
        }

        if (!AppBundle.IsApp() || ObjC.Class("UNUserNotificationCenter") == 0)
        {
            throw new ShellUnavailableException("Notifications", "the program is not running from an app bundle (an .app folder whose Info.plist sets CFBundleIdentifier), as a program started with the dotnet host is not");
        }

        _center = ObjC.objc_retain(ObjC.Send(ObjC.Class("UNUserNotificationCenter"), "currentNotificationCenter"));
        Msg.Void(_center, ObjC.Sel("setDelegate:"), _target);
        return _center;
    }

    [UnmanagedCallersOnly]
    private static void WillPresent(nint self, nint sel, nint center, nint notification, nint handler)
    {
        // Banner | List: a notification shows even while the app is in front, which is what a person who just asked for it expects,
        // unless the app said otherwise for this one.
        var info = ObjC.Send(ObjC.Send(ObjC.Send(notification, "request"), "content"), "userInfo");
        var hidden = info != 0 && Msg.Obj(info, ObjC.Sel("objectForKey:"), ObjC.NSString("oneplatform.hidden")) != 0;
        ObjC.CallBlock(handler, hidden ? 0 : (1 << 4) | (1 << 3));
    }

    [UnmanagedCallersOnly]
    private static void DidReceive(nint self, nint sel, nint center, nint response, nint handler)
    {
        try
        {
            var shell = s_current;
            if (shell is not null)
            {
                var action = ObjC.ToManaged(ObjC.Send(response, "actionIdentifier"));
                var id = ObjC.ToManaged(ObjC.Send(ObjC.Send(ObjC.Send(response, "notification"), "request"), "identifier"));
                if (action == "com.apple.UNNotificationDefaultActionIdentifier")
                {
                    action = "default";
                }

                // The notification list is read on the main thread: the system calls this from its own queue.
                shell._post(() =>
                {
                    if (shell._notificationActions.TryGetValue(id + "\n" + action, out var name))
                    {
                        shell.ActionInvoked?.Invoke(id, name);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: notification response failed: " + ex.Message);
        }
        finally
        {
            ObjC.CallBlock(handler, 0);
        }
    }

    // ---- global hotkeys -----------------------------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTypeSpec
    {
        public uint EventClass;
        public uint EventKind;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventHotKeyId
    {
        public uint Signature;
        public uint Id;
    }

    private const uint HotKeySignature = 0x6F6E6170; // 'onap'

    [LibraryImport(Carbon)]
    private static partial nint GetApplicationEventTarget();

    [LibraryImport(Carbon, EntryPoint = "InstallEventHandler")]
    private static partial int InstallEventHandler(nint target, nint handler, nuint count, EventTypeSpec* types, nint userData, nint* handlerRef);

    [LibraryImport(Carbon)]
    private static partial int RemoveEventHandler(nint handlerRef);

    [LibraryImport(Carbon)]
    private static partial int RegisterEventHotKey(uint keyCode, uint modifiers, EventHotKeyId id, nint target, uint options, nint* hotKeyRef);

    [LibraryImport(Carbon)]
    private static partial int UnregisterEventHotKey(nint hotKeyRef);

    [LibraryImport(Carbon)]
    private static partial int GetEventParameter(nint evt, uint name, uint type, nint actualType, nuint size, nint actualSize, EventHotKeyId* data);

    [LibraryImport(Carbon)]
    private static partial int CreateEvent(nint allocator, uint eventClass, uint eventKind, double when, uint attributes, nint* evt);

    [LibraryImport(Carbon)]
    private static partial int SetEventParameter(nint evt, uint name, uint type, nuint size, EventHotKeyId* data);

    [LibraryImport(Carbon)]
    private static partial void ReleaseEvent(nint evt);

    [LibraryImport(Carbon)]
    private static partial int SendEventToEventTarget(nint evt, nint target);

    /// <summary>
    /// Registers global hotkeys with the keys in each <see cref="GlobalShortcut.PreferredTrigger"/> (portal syntax such as <c>CTRL+ALT+d</c>,
    /// where <c>CTRL</c> is the Control key, <c>ALT</c> Option and <c>LOGO</c>, <c>META</c>, <c>CMD</c> and <c>SUPER</c> Command). Binding an
    /// id again replaces its keys. Presses raise <see cref="Activated"/>.
    /// </summary>
    /// <returns>The shortcuts as bound, with <see cref="GlobalShortcut.TriggerDescription"/> spelled the way macOS shows it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shortcuts"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">
    /// A shortcut has no trigger (macOS has no shortcut chooser), names a key macOS cannot bind, or another application holds its keys (thrown
    /// through the task).
    /// </exception>
    public Task<IReadOnlyList<GlobalShortcut>> BindAsync(IEnumerable<GlobalShortcut> shortcuts)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);
        try
        {
            var bound = new List<GlobalShortcut>();
            foreach (var s in shortcuts)
            {
                bound.Add(Bind(s));
            }

            return Task.FromResult<IReadOnlyList<GlobalShortcut>>(bound);
        }
        catch (Exception ex)
        {
            return Task.FromException<IReadOnlyList<GlobalShortcut>>(ex);
        }
    }

    private GlobalShortcut Bind(GlobalShortcut hotkey)
    {
        if (hotkey.PreferredTrigger is not { Length: > 0 } trigger)
        {
            throw new ShellUnavailableException("Global hotkeys", $"macOS has no shortcut chooser, so '{hotkey.Id}' needs a PreferredTrigger such as CTRL+ALT+d");
        }

        var (code, modifiers, shown) = MacShortcut.ParseHotkey(trigger);
        EnsureHotkeyHandler();
        if (_hotkeyIds.Remove(hotkey.Id, out var previous) && _hotkeys.Remove(previous, out var old))
        {
            // Binding an id again replaces its keys.
            _ = UnregisterEventHotKey(old.Ref);
        }

        var id = _nextHotkey++;
        nint reference = 0;
        var status = RegisterEventHotKey(code, modifiers, new EventHotKeyId { Signature = HotKeySignature, Id = id }, GetApplicationEventTarget(), 0, &reference);
        if (status == -9878)
        {
            throw new ShellUnavailableException("Global hotkeys", $"another application already uses {shown}");
        }

        if (status != 0)
        {
            throw new ShellUnavailableException("Global hotkeys", $"the system refused {shown} (error {status})");
        }

        _hotkeys[id] = (hotkey.Id, reference);
        _hotkeyIds[hotkey.Id] = id;
        return new GlobalShortcut { Id = hotkey.Id, Description = hotkey.Description, PreferredTrigger = trigger, TriggerDescription = shown };
    }

    /// <summary>Raised, through <c>post</c>, when a bound hotkey is pressed anywhere on the desktop: the shortcut id and a timestamp (always 0; the system's hotkey event carries none).</summary>
    public event Action<string, ulong>? Activated;

    private void EnsureHotkeyHandler()
    {
        if (_hotkeyHandler != 0)
        {
            return;
        }

        var spec = new EventTypeSpec { EventClass = 0x6B657962 /* 'keyb' */, EventKind = 5 /* kEventHotKeyPressed */ };
        nint handler = 0;
        var status = InstallEventHandler(GetApplicationEventTarget(), (nint)(delegate* unmanaged<nint, nint, nint, int>)&HotKeyPressed, 1, &spec, 0, &handler);
        if (status != 0)
        {
            throw new ShellUnavailableException("Global hotkeys", $"the system would not take the event handler (error {status})");
        }

        _hotkeyHandler = handler;
    }

    [UnmanagedCallersOnly]
    private static int HotKeyPressed(nint next, nint evt, nint userData)
    {
        try
        {
            EventHotKeyId id = default;
            // kEventParamDirectObject '----' of type 'hkid'.
            if (GetEventParameter(evt, 0x2D2D2D2D, 0x686B6964, 0, (nuint)sizeof(EventHotKeyId), 0, &id) == 0 && id.Signature == HotKeySignature)
            {
                var shell = s_current;
                if (shell is not null && shell._hotkeys.TryGetValue(id.Id, out var h))
                {
                    var shortcut = h.Id;
                    shell._post(() => shell.Activated?.Invoke(shortcut, 0));
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: hotkey failed: " + ex.Message);
        }

        return 0;
    }

    /// <summary>Sends the system event a pressed hotkey produces to the application, so the registration and the handler are exercised without a keyboard.</summary>
    /// <returns>False when no hotkey has that id.</returns>
    public bool PressHotkey(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!_hotkeyIds.TryGetValue(id, out var number))
        {
            return false;
        }

        nint evt = 0;
        var data = new EventHotKeyId { Signature = HotKeySignature, Id = number };
        if (CreateEvent(0, 0x6B657962, 5, 0, 0, &evt) != 0 || SetEventParameter(evt, 0x2D2D2D2D, 0x686B6964, (nuint)sizeof(EventHotKeyId), &data) != 0)
        {
            return false;
        }

        var status = SendEventToEventTarget(evt, GetApplicationEventTarget());
        ReleaseEvent(evt);
        return status == 0;
    }

    // ---- blocks -------------------------------------------------------------------------------------------------------------------

    internal static nint Block1(Action<nint> handler) =>
        ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, void>)&Invoke1, GCHandle.ToIntPtr(GCHandle.Alloc(handler)));

    private static nint Block2(Action<nint, nint> handler) =>
        ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, nint, void>)&Invoke2, GCHandle.ToIntPtr(GCHandle.Alloc(handler)));

    [UnmanagedCallersOnly]
    private static void Invoke1(nint block, nint a)
    {
        try
        {
            ((Action<nint>)GCHandle.FromIntPtr(ObjC.BlockContext(block)).Target!)(a);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: completion handler failed: " + ex.Message);
        }
    }

    [UnmanagedCallersOnly]
    private static void Invoke2(nint block, nint a, nint b)
    {
        try
        {
            ((Action<nint, nint>)GCHandle.FromIntPtr(ObjC.BlockContext(block)).Target!)(a, b);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("oneplatform: completion handler failed: " + ex.Message);
        }
    }

    /// <summary>Unregisters the hotkeys and stops delivering events. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var (_, (_, reference)) in _hotkeys)
        {
            _ = UnregisterEventHotKey(reference);
        }

        _hotkeys.Clear();
        _hotkeyIds.Clear();
        if (_hotkeyHandler != 0)
        {
            _ = RemoveEventHandler(_hotkeyHandler);
            _hotkeyHandler = 0;
        }

        if (s_current == this)
        {
            s_current = null;
        }
    }
}
