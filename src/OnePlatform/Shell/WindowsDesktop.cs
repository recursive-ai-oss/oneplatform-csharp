using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>
/// The Windows desktop services, written against Microsoft's documented Win32 Shell APIs and shaped like their counterparts on the other
/// systems in this namespace (<see cref="MacDesktop"/>, <see cref="TrayIcon"/>, <see cref="FileChooserPortal"/>,
/// <see cref="NotificationService"/>, <see cref="GlobalShortcutsSession"/>): a notification-area icon with a menu
/// (<c>Shell_NotifyIcon</c>, <c>TrackPopupMenuEx</c>), balloon/toast notifications, the Common Item Dialog for files and folders,
/// <c>RegisterHotKey</c> hotkeys with release reporting, a menu bar with accelerators on a window, and screenshots.
/// </summary>
/// <remarks>
/// <para>
/// Every member must be called on the thread that created the Win32 <see cref="PlatformApp"/> and pumps it
/// (<see cref="PlatformApp.PumpEvents(int)"/>): Windows delivers the tray, hotkey and menu messages to that thread. Events are handed to the
/// <c>post</c> delegate given to the constructor, which runs them on the thread of your choice (usually the same one, later in the frame).
/// A service Windows will not give the app as it is throws <see cref="ShellUnavailableException"/> naming what is missing.
/// </para>
/// <para>
/// In menu labels and menu bar titles a single <c>&amp;</c> marks the mnemonic letter (<c>&amp;File</c> is opened by Alt+F) and <c>&amp;&amp;</c> is
/// a literal ampersand, as in every Windows menu.
/// </para>
/// </remarks>
public sealed unsafe class WindowsDesktop : IDisposable
{
    private const string ClassName = "OnePlatformShellWindow";
    private const uint TrayCallback = ShellNative.WmApp + 1;
    private const uint TrayVersion = 4;
    private const uint TrayId = 1, NoteId = 2;
    private const uint HotkeyTimerBase = 0x100;
    private const int FirstCommand = 100, LastCommand = 0xFFF0;

    private static bool s_classRegistered;

    private readonly Action<Action> _post;
    private readonly nint _hwnd;
    private readonly uint _taskbarCreated;
    private GCHandle _self;
    private bool _disposed;

    // tray
    private bool _trayShown;
    private nint _trayIcon;
    private bool _trayIconOwned;
    private string _trayTip = "";
    private IReadOnlyList<TrayMenuItem> _trayMenu = [];

    // notifications
    private bool _noteIconTemporary;
    private string? _noteId;
    private string? _noteAction;
    private readonly Dictionary<string, WindowsToast.Entry> _toasts = new(StringComparer.Ordinal);

    // hotkeys
    private readonly Dictionary<int, (string Id, ushort Key)> _hotkeys = [];
    private readonly Dictionary<string, int> _hotkeyIds = new(StringComparer.Ordinal);
    private readonly HashSet<int> _held = [];
    private int _nextHotkey = 1;

    // menu bars
    private readonly Dictionary<nint, MenuBar> _bars = [];
    private readonly Dictionary<int, Action?> _commands = [];
    private int _nextCommand = FirstCommand;

    // region picker
    private nint _pickWindow;
    private TaskCompletionSource<ScreenshotImage?>? _pick;
    private Win32Native.Point _pickStart, _pickNow;
    private bool _picking;

    private sealed class MenuBar
    {
        public nint Menu;
        public nint Accelerators;
        public Win32Window? Window;
        public readonly List<int> Ids = [];
    }

    /// <summary>True on Windows, the only place these services exist.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>Creates the services for the running application.</summary>
    /// <param name="post">Runs an action on the application's thread; events reach the app through it. It may be called from any thread.</param>
    /// <exception cref="ArgumentNullException"><paramref name="post"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">This is not Windows, or Windows would not create the services' hidden window.</exception>
    public WindowsDesktop(Action<Action> post)
    {
        ArgumentNullException.ThrowIfNull(post);
        if (!IsSupported)
        {
            throw new ShellUnavailableException("The Windows desktop services", "they need Windows");
        }

        _post = post;
        var instance = Win32Native.GetModuleHandle(0);
        if (!s_classRegistered)
        {
            var wc = new Win32Native.WndClassEx
            {
                Size = (uint)sizeof(Win32Native.WndClassEx),
                WndProc = &ShellProc,
                Instance = instance,
                ClassName = Marshal.StringToHGlobalUni(ClassName),
            };
            if (Win32Native.RegisterClassEx(&wc) == 0 && Marshal.GetLastPInvokeError() != 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
            {
                throw new ShellUnavailableException("The Windows desktop services", $"the window class could not be registered (error {Marshal.GetLastPInvokeError()})");
            }

            s_classRegistered = true;
        }

        // A hidden top-level window rather than a message-only one: the shell broadcasts "TaskbarCreated" to top-level windows only, and
        // that is how the tray icon comes back after the shell restarts.
        _hwnd = Win32Native.CreateWindowEx(0, ClassName, "", ShellNative.WsPopup, 0, 0, 0, 0, 0, 0, instance, 0);
        if (_hwnd == 0)
        {
            throw new ShellUnavailableException("The Windows desktop services", $"the hidden window could not be created (error {Marshal.GetLastPInvokeError()})");
        }

        _self = GCHandle.Alloc(this);
        Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GwlpUserData, GCHandle.ToIntPtr(_self));
        _taskbarCreated = ShellNative.RegisterWindowMessage("TaskbarCreated");
    }

    // ---- message routing --------------------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static nint ShellProc(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        var data = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GwlpUserData);
        if (data != 0)
        {
            try
            {
                if (GCHandle.FromIntPtr(data).Target is WindowsDesktop self && self.OnMessage(hwnd, message, wParam, lParam, out var result))
                {
                    return result;
                }
            }
            catch (Exception e)
            {
                Win32Backend.PendingException = e;
            }
        }

        return Win32Native.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private bool OnMessage(nint hwnd, uint message, nuint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (hwnd == _pickWindow && _pickWindow != 0)
        {
            return OnPickerMessage(hwnd, message, wParam, lParam, out result);
        }

        if (message == TrayCallback)
        {
            OnTray((uint)(lParam & 0xFFFF), (uint)((lParam >> 16) & 0xFFFF), (short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
            return true;
        }

        if (message == _taskbarCreated && _taskbarCreated != 0)
        {
            // The shell restarted and forgot its icons.
            if (_trayShown)
            {
                AddTrayIcon();
            }

            return true;
        }

        switch (message)
        {
            case ShellNative.WmHotkey:
                OnHotkey((int)wParam);
                return true;
            case ShellNative.WmTimer when wParam >= HotkeyTimerBase:
                OnHotkeyTimer((int)(wParam - HotkeyTimerBase));
                return true;
        }

        return false;
    }

    private void Raise(Action action) => _post(action);

    // ---- tray icon ---------------------------------------------------------------------------------------------------------------------

    /// <summary>Raised, through <c>post</c>, when the user clicks the tray icon with the left button or selects it with the keyboard.</summary>
    public event Action? TrayActivated;

    /// <summary>
    /// Shows an icon in the notification area with a tooltip and a context menu. Only one icon exists at a time; a second call replaces the first.
    /// </summary>
    /// <param name="tooltip">Text shown on hover (at most 127 characters; the rest is cut).</param>
    /// <param name="iconPath">The path of an <c>.ico</c> or <c>.png</c> file, or null for the system's default application icon.</param>
    /// <param name="menu">The context menu, shown on a right click. Items run their <see cref="TrayMenuItem.Click"/> through <c>post</c>; checkmarks, separators, submenus and shortcut text are drawn.</param>
    /// <returns>Removes the icon when disposed.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ShellUnavailableException">Windows refused the icon (no taskbar is running) or the image file could not be read.</exception>
    /// <remarks>
    /// Windows 11 puts new icons in the overflow flyout of the taskbar until the user (or the app's installer) promotes them; an app
    /// cannot override that.
    /// </remarks>
    public IDisposable ShowTrayIcon(string tooltip, string? iconPath, IReadOnlyList<TrayMenuItem> menu)
    {
        ArgumentNullException.ThrowIfNull(tooltip);
        ArgumentNullException.ThrowIfNull(menu);
        ThrowIfDisposed();
        var icon = LoadIcon(iconPath, out var owned);
        if (_trayShown)
        {
            RemoveTrayIcon();
        }

        _trayTip = tooltip;
        _trayMenu = menu;
        _trayIcon = icon;
        _trayIconOwned = owned;
        if (!AddTrayIcon())
        {
            DestroyTrayImage();
            throw new ShellUnavailableException("Tray icon", "Windows did not accept the icon; the taskbar may not be running");
        }

        _trayShown = true;
        return new TrayHandle(this);
    }

    /// <summary>Replaces the tray icon's menu. Does nothing when no icon is shown.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="menu"/> is null.</exception>
    public void SetTrayMenu(IReadOnlyList<TrayMenuItem> menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        _trayMenu = menu;
    }

    /// <summary>The screen rectangle of the tray icon, for placing a window beside it, or null when it is not shown or is hidden in the overflow flyout.</summary>
    public (int X, int Y, int Width, int Height)? GetTrayBounds()
    {
        if (!_trayShown)
        {
            return null;
        }

        var id = new ShellNative.NotifyIconIdentifier { Size = (uint)sizeof(ShellNative.NotifyIconIdentifier), Hwnd = _hwnd, Id = TrayId };
        Win32Native.Rect r;
        if (ShellNative.ShellNotifyIconGetRect(&id, &r) != 0 || r.Right <= r.Left)
        {
            return null;
        }

        return (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    private sealed class TrayHandle(WindowsDesktop owner) : IDisposable
    {
        public void Dispose() => owner.RemoveTrayIcon();
    }

    private ShellNative.NotifyIconData NewData(uint id)
    {
        var d = new ShellNative.NotifyIconData { Size = (uint)sizeof(ShellNative.NotifyIconData), Hwnd = _hwnd, Id = id };
        return d;
    }

    private static void CopyTo(char* destination, int capacity, string text)
    {
        var n = Math.Min(text.Length, capacity - 1);
        for (var i = 0; i < n; i++)
        {
            destination[i] = text[i];
        }

        destination[n] = '\0';
    }

    private bool AddTrayIcon()
    {
        var d = NewData(TrayId);
        d.Flags = ShellNative.NifMessage | ShellNative.NifIcon | ShellNative.NifTip | ShellNative.NifShowTip;
        d.CallbackMessage = TrayCallback;
        d.Icon = _trayIcon;
        CopyTo(d.Tip, 128, _trayTip);
        if (!ShellNative.ShellNotifyIcon(ShellNative.NimAdd, &d))
        {
            return false;
        }

        d.TimeoutOrVersion = TrayVersion;
        _ = ShellNative.ShellNotifyIcon(ShellNative.NimSetVersion, &d);
        return true;
    }

    private void RemoveTrayIcon()
    {
        if (!_trayShown)
        {
            return;
        }

        var d = NewData(TrayId);
        _ = ShellNative.ShellNotifyIcon(ShellNative.NimDelete, &d);
        _trayShown = false;
        DestroyTrayImage();
    }

    private void DestroyTrayImage()
    {
        if (_trayIconOwned && _trayIcon != 0)
        {
            _ = ShellNative.DestroyIcon(_trayIcon);
        }

        _trayIcon = 0;
        _trayIconOwned = false;
    }

    // An .ico file loads with LoadImage; a .png goes through CreateIconFromResourceEx, which reads PNG data (Windows Vista and later).
    private static nint LoadIcon(string? path, out bool owned)
    {
        owned = false;
        if (string.IsNullOrEmpty(path))
        {
            return ShellNative.LoadIcon(0, 32512 /* IDI_APPLICATION */);
        }

        try
        {
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = File.ReadAllBytes(path);
                fixed (byte* p = bytes)
                {
                    var png = ShellNative.CreateIconFromResourceEx(p, (uint)bytes.Length, 1, 0x00030000, 0, 0, 0);
                    owned = png != 0;
                    return png != 0 ? png : throw new ShellUnavailableException("Tray icon", $"'{path}' is not a PNG Windows can use as an icon");
                }
            }

            var icon = ShellNative.LoadImage(0, path, 1 /* IMAGE_ICON */, 0, 0, 0x10 | 0x40 /* LR_LOADFROMFILE | LR_DEFAULTSIZE */);
            owned = icon != 0;
            return icon != 0 ? icon : throw new ShellUnavailableException("Tray icon", $"'{path}' is not an icon file Windows can load");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("Tray icon", $"'{path}' could not be read ({e.Message})");
        }
    }

    private void OnTray(uint evt, uint id, int x, int y)
    {
        switch (evt)
        {
            case ShellNative.NinSelect or ShellNative.NinKeySelect when id == TrayId:
                Raise(() => TrayActivated?.Invoke());
                break;
            case ShellNative.WmContextMenu when id == TrayId:
                ShowTrayMenu(x, y);
                break;
            case ShellNative.NinBalloonUserClick:
                if (_noteId is { } note)
                {
                    var action = _noteAction ?? "default";
                    EndNotification();
                    Raise(() => ActionInvoked?.Invoke(note, action));
                }

                break;
            case ShellNative.NinBalloonTimeout or ShellNative.NinBalloonHide:
                EndNotification();
                break;
        }
    }

    private void ShowTrayMenu(int x, int y)
    {
        if (_trayMenu.Count == 0)
        {
            return;
        }

        var actions = new Dictionary<int, Action?>();
        var next = 1;
        var menu = BuildMenu(_trayMenu, popup: true, actions, ref next, null);
        try
        {
            // The window that owns a popup menu must be the foreground window, or the menu stays open when the user clicks elsewhere
            // (Microsoft Learn, "TrackPopupMenu" remarks); a WM_NULL afterwards lets the menu close properly.
            _ = Win32Native.SetForegroundWindow(_hwnd);
            var chosen = ShellNative.TrackPopupMenuEx(menu, ShellNative.TpmReturnCmd | ShellNative.TpmRightButton | ShellNative.TpmBottomAlign | ShellNative.TpmRightAlign, x, y, _hwnd, 0);
            _ = Win32Native.PostMessage(_hwnd, 0, 0, 0);
            if (chosen > 0 && actions.TryGetValue(chosen, out var click) && click is not null)
            {
                Raise(click);
            }
        }
        finally
        {
            _ = ShellNative.DestroyMenu(menu);
        }
    }

    /// <summary>
    /// Runs the tray menu item at the given label path without showing the menu, as if it were clicked; returns its label, or null when the
    /// path names no enabled item. For tests of an app's own menu wiring.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public string? ChooseTrayItem(IReadOnlyList<string> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Choose(_trayMenu, path, 0);
    }

    private string? Choose(IReadOnlyList<TrayMenuItem> items, IReadOnlyList<string> path, int depth)
    {
        if (depth >= path.Count)
        {
            return null;
        }

        foreach (var item in items)
        {
            if (item.IsSeparator || !item.Visible || !string.Equals(Plain(item.Label), path[depth], StringComparison.Ordinal))
            {
                continue;
            }

            if (depth == path.Count - 1)
            {
                if (!item.Enabled || item.Click is null)
                {
                    return null;
                }

                Raise(item.Click);
                return path[depth];
            }

            return Choose(item.Children, path, depth + 1);
        }

        return null;
    }

    // The label without its mnemonic marker.
    private static string Plain(string label)
    {
        var sb = new System.Text.StringBuilder(label.Length);
        for (var i = 0; i < label.Length; i++)
        {
            if (label[i] == '&' && i + 1 < label.Length)
            {
                i++;
            }

            sb.Append(label[i]);
        }

        return sb.ToString();
    }

    // ---- menus -------------------------------------------------------------------------------------------------------------------------

    private static nint BuildMenu(IReadOnlyList<TrayMenuItem> items, bool popup, Dictionary<int, Action?> actions, ref int nextId, List<ShellNative.Accel>? accelerators)
    {
        var menu = popup ? ShellNative.CreatePopupMenu() : ShellNative.CreateMenu();
        if (menu == 0)
        {
            throw new ShellUnavailableException("Menus", "Windows could not create a menu");
        }

        foreach (var item in items)
        {
            if (!item.Visible)
            {
                continue;
            }

            if (item.IsSeparator)
            {
                _ = ShellNative.AppendMenu(menu, ShellNative.MfSeparator, 0, null);
                continue;
            }

            var flags = ShellNative.MfString | (item.Enabled ? 0 : ShellNative.MfGrayed) | (item.Checked == true ? ShellNative.MfChecked : 0);
            var text = item.Label;
            if (item.Shortcut is { Length: > 0 } shortcut)
            {
                var (key, mods, shown) = WinShortcut.Parse(shortcut, "Menus");
                text += "\t" + shown;
                if (accelerators is not null && item.Children.Count == 0 && item.Enabled && nextId <= LastCommand)
                {
                    accelerators.Add(new ShellNative.Accel
                    {
                        Virt = (byte)(ShellNative.FVirtKey | ((mods & WinShortcut.ModControl) != 0 ? ShellNative.FControl : 0) | ((mods & WinShortcut.ModAlt) != 0 ? ShellNative.FAlt : 0) | ((mods & WinShortcut.ModShift) != 0 ? ShellNative.FShift : 0)),
                        Key = key,
                        Cmd = (ushort)nextId,
                    });
                }
            }

            if (item.Children.Count > 0)
            {
                var sub = BuildMenu(item.Children, popup: true, actions, ref nextId, accelerators);
                _ = ShellNative.AppendMenu(menu, flags | ShellNative.MfPopup, (nuint)sub, text);
                continue;
            }

            if (nextId > LastCommand)
            {
                throw new ShellUnavailableException("Menus", "the menus have more items than Windows has command numbers for");
            }

            var id = nextId++;
            actions[id] = item.Click;
            _ = ShellNative.AppendMenu(menu, flags, (nuint)id, text);
        }

        return menu;
    }

    // ---- menu bar ----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Replaces the window's menu bar. Each <see cref="NativeMenu"/> is a drop-down in the bar; items show their
    /// <see cref="TrayMenuItem.Shortcut"/> at the right and, when enabled, the shortcut works whenever the window has the keyboard focus. Alt, or Alt plus
    /// a mnemonic letter (see the class remarks), opens the bar from the keyboard. A menu bar is not live: to change a checkmark or enable an
    /// item, call this again. The window's client area keeps its size; the frame grows by the bar.
    /// </summary>
    /// <param name="window">A decorated window of the Win32 backend.</param>
    /// <param name="menus">The menus, left to right.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ShellUnavailableException">The window has no system frame to hold a bar (a frameless, overlay or popup window), is not a Win32 window, or a shortcut is not understood.</exception>
    public void SetMenuBar(Window window, IReadOnlyList<NativeMenu> menus)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(menus);
        ThrowIfDisposed();
        var win = RequireWindow(window);
        if (window.Role != WindowRole.Toplevel && window.Role != WindowRole.Dialog || window.Decoration != DecorationKind.ServerSide)
        {
            throw new ShellUnavailableException("Menu bar", "only a window with the system frame can carry one");
        }

        var bar = new MenuBar();
        var actions = new Dictionary<int, Action?>();
        var accelerators = new List<ShellNative.Accel>();
        var next = _nextCommand;
        var top = ShellNative.CreateMenu();
        try
        {
            foreach (var m in menus)
            {
                var sub = BuildMenu(m.Items, popup: true, actions, ref next, accelerators);
                _ = ShellNative.AppendMenu(top, ShellNative.MfPopup, (nuint)sub, m.Title);
            }

            if (accelerators.Count > 0)
            {
                var array = accelerators.ToArray();
                fixed (ShellNative.Accel* p = array)
                {
                    bar.Accelerators = ShellNative.CreateAcceleratorTable(p, array.Length);
                }
            }
        }
        catch
        {
            _ = ShellNative.DestroyMenu(top);
            throw;
        }

        bar.Menu = top;
        bar.Window = win;
        _nextCommand = next;
        foreach (var (id, click) in actions)
        {
            _commands[id] = click;
            bar.Ids.Add(id);
        }

        var hwnd = window.NativeHandle.Window;
        var previous = _bars.GetValueOrDefault(hwnd);
        _bars[hwnd] = bar;
        win.MenuCommand = id =>
        {
            if (_commands.TryGetValue(id, out var click) && click is not null)
            {
                Raise(click);
            }
        };
        win.AttachMenu(top, bar.Accelerators);
        Release(previous);
    }

    /// <summary>Takes the menu bar off the window. Does nothing when it has none.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
    public void ClearMenuBar(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var hwnd = window.NativeHandle.Window;
        if (_bars.Remove(hwnd, out var bar))
        {
            RequireWindow(window).AttachMenu(0, 0);
            Release(bar);
        }
    }

    private void Release(MenuBar? bar)
    {
        if (bar is null)
        {
            return;
        }

        foreach (var id in bar.Ids)
        {
            _commands.Remove(id);
        }

        if (bar.Accelerators != 0)
        {
            _ = ShellNative.DestroyAcceleratorTable(bar.Accelerators);
        }

        if (bar.Menu != 0)
        {
            _ = ShellNative.DestroyMenu(bar.Menu);
        }
    }

    private static Win32Window RequireWindow(Window window) =>
        window as Win32Window ?? throw new ShellUnavailableException("Windows desktop services", "the window does not belong to the Win32 backend");

    // ---- notifications -----------------------------------------------------------------------------------------------------------------

    /// <summary>Raised, through <c>post</c>, when the user clicks a notification: its id and its <see cref="DesktopNotification.DefaultAction"/> (or "default").</summary>
    public event Action<string, string>? ActionInvoked;

    /// <summary>
    /// Shows a notification. One with <see cref="DesktopNotification.Buttons"/> is a toast, which needs the process to have a package identity
    /// (an MSIX package or a sparse package); Windows delivers a click on the toast or a button by starting the app with the toast's arguments, which
    /// <see cref="TryParseToastActivation"/> reads; <see cref="ActionInvoked"/> is raised too when Windows reports the click to the running process. One without buttons is a shell balloon, which Windows 10 and 11 draw as a toast. It comes from the tray icon when one is shown;
    /// otherwise a notification-only icon appears for as long as the toast is up. A balloon replaces the current balloon; a toast with the same id replaces that toast.
    /// </summary>
    /// <param name="notification">Title (cut to 63 characters) and body (cut to 255). Clicking it raises <see cref="ActionInvoked"/>.</param>
    /// <returns>A task that completes when Windows has accepted the notification.</returns>
    /// <exception cref="ShellUnavailableException">
    /// Thrown through the task when the notification has <see cref="DesktopNotification.Buttons"/> and the process has no package identity (a balloon
    /// has no buttons), or when Windows refuses it.
    /// </exception>
    /// <exception cref="NotificationsDisabledException">
    /// Thrown through the task when Windows will not show the app's notifications and says so: the user turned them off for the app or the account,
    /// a group policy did, or the manifest does not allow them (<see cref="NotificationsDisabledException.Setting"/> says which). Windows only
    /// answers this for an app with a package identity; for an unpackaged app it exposes no setting, so the balloon is sent and Windows may still
    /// drop it. Focus assist or "do not disturb" can also hold a notification back without an error.
    /// </exception>
    public Task ShowAsync(DesktopNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        try
        {
            ThrowIfDisposed();
            var path = NotificationPaths.Choose(HasPackageIdentity, notification.Buttons.Count > 0);
            if (ToastSettingProbe.Read() is int setting && NotificationsDisabledException.FromValue(setting) is { } disabled)
            {
                throw disabled;
            }

            if (path == NotificationPath.Toast)
            {
                ShowToast(notification);
                return Task.CompletedTask;
            }

            var id = _trayShown ? TrayId : NoteId;
            var d = NewData(id);
            d.CallbackMessage = TrayCallback;
            if (!_trayShown)
            {
                d.Flags = ShellNative.NifMessage | ShellNative.NifIcon | ShellNative.NifTip;
                d.Icon = ShellNative.LoadIcon(0, 32512);
                if (!ShellNative.ShellNotifyIcon(ShellNative.NimAdd, &d))
                {
                    throw new ShellUnavailableException("Notifications", "Windows did not accept the notification icon; the taskbar may not be running");
                }

                d.TimeoutOrVersion = TrayVersion;
                _ = ShellNative.ShellNotifyIcon(ShellNative.NimSetVersion, &d);
                _noteIconTemporary = true;
            }

            d.Flags = ShellNative.NifInfo;
            CopyTo(d.InfoTitle, 64, notification.Title);
            CopyTo(d.Info, 256, notification.Body ?? "");
            d.InfoFlags = ShellNative.NiifInfo | (notification.Priority == NotificationPriority.Low ? ShellNative.NiifNoSound : 0);
            if (!ShellNative.ShellNotifyIcon(ShellNative.NimModify, &d))
            {
                throw new ShellUnavailableException("Notifications", "Windows did not accept the notification");
            }

            _noteId = notification.Id;
            _noteAction = notification.DefaultAction;
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    /// <summary>
    /// Reads a toast activation from a command line. Windows starts a packaged app that is not the listener for a toast (or whose toast is
    /// clicked after it was closed and reopened) with the toast's argument string as an argument; this finds it and says which notification and
    /// which action it stands for, the same pair <see cref="ActionInvoked"/> raises. A running app learns of it through its single-instance
    /// channel, which carries the new process's arguments.
    /// </summary>
    /// <param name="arguments">The process's command-line arguments.</param>
    /// <param name="notificationId">The <see cref="DesktopNotification.Id"/> of the notification, or empty.</param>
    /// <param name="action">The button's action, or the notification's <see cref="DesktopNotification.DefaultAction"/> (or "default"), or empty.</param>
    /// <returns>True when one of the arguments is a toast activation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is null.</exception>
    public static bool TryParseToastActivation(IEnumerable<string> arguments, out string notificationId, out string action)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var a in arguments)
        {
            if (WindowsToast.TryParseArguments(a, out notificationId, out action))
            {
                return true;
            }
        }

        notificationId = action = "";
        return false;
    }

    /// <summary>
    /// True when this process has a package identity on Windows: it runs from an MSIX package or has a sparse package granted to its exe
    /// (<c>GetCurrentPackageFullName</c> finds a name). Only such an app can show a notification with <see cref="DesktopNotification.Buttons"/>
    /// (<see cref="ShowAsync"/> uses this same answer). False on every other system and for an unpackaged Windows process. The identity is fixed for
    /// the life of the process. Safe to call from any thread.
    /// </summary>
    public static bool HasPackageIdentity => s_packaged.Value;

    private static readonly Lazy<bool> s_packaged = new(WindowsToast.IsPackaged);

    private const int MaxToasts = 16;

    // A toast stays in the action center after it leaves the screen, and a click there still reaches the app while it runs, so the
    // listeners are kept (the newest few) until the toast is replaced or closed.
    private void ShowToast(DesktopNotification notification)
    {
        if (_toasts.Remove(notification.Id, out var old))
        {
            WindowsToast.Hide(old);
        }

        var entry = WindowsToast.Show(notification, (id, action) =>
        {
            if (!_disposed)
            {
                Raise(() => ActionInvoked?.Invoke(id, action));
            }
        });
        _toasts[notification.Id] = entry;
        while (_toasts.Count > MaxToasts)
        {
            var first = _toasts.Keys.First();
            _toasts.Remove(first, out var dropped);
            dropped!.Detach();
        }
    }

    /// <summary>Takes the notification with this id off the screen. Does nothing when it is not the one showing.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
    public Task CloseAsync(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_toasts.Remove(id, out var toast))
        {
            WindowsToast.Hide(toast);
        }

        if (_noteId == id)
        {
            var d = NewData(_noteIconTemporary ? NoteId : TrayId);
            d.Flags = ShellNative.NifInfo; // an empty balloon text removes the balloon
            _ = ShellNative.ShellNotifyIcon(ShellNative.NimModify, &d);
            EndNotification();
        }

        return Task.CompletedTask;
    }

    private void EndNotification()
    {
        _noteId = null;
        _noteAction = null;
        if (_noteIconTemporary)
        {
            var d = NewData(NoteId);
            _ = ShellNative.ShellNotifyIcon(ShellNative.NimDelete, &d);
            _noteIconTemporary = false;
        }
    }

    // ---- file dialogs ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Asks the user to pick one or more files with the Windows open dialog. The dialog runs on its own thread, so the app keeps pumping
    /// (and its windows keep painting) while it is open; the task completes, on a thread-pool thread, when the user answers.
    /// </summary>
    /// <param name="options">Title, filters (their glob patterns; MIME types have no meaning here), multi-select, start folder and button text. <see cref="FileChooserOptions.ParentWindow"/> is <c>win32:&lt;hex&gt;</c>, the window handle from <see cref="Window.NativeHandle"/> in hex, or empty for no owner.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">Thrown through the task when the owner is not a Windows window or Windows cannot show the dialog.</exception>
    public Task<FileChooserResult> OpenFileAsync(FileChooserOptions options) => Dialog(options, save: false, folder: false);

    /// <summary>Asks the user to pick a folder. Same rules as <see cref="OpenFileAsync"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public Task<FileChooserResult> OpenFolderAsync(FileChooserOptions options) => Dialog(options, save: false, folder: true);

    /// <summary>Asks the user for a file name to save to, with an overwrite prompt. The first filter's extension is added when the name has none. Same rules as <see cref="OpenFileAsync"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public Task<FileChooserResult> SaveFileAsync(FileChooserOptions options) => Dialog(options, save: true, folder: false);

    // The Common Item Dialog needs a single-threaded apartment with its own message loop, which an application's thread may not be (a .NET
    // thread starts in the multithreaded one, where the dialog opens but never paints). So each dialog gets a thread of its own, and the
    // application's thread keeps pumping, which also keeps the owner window responsive while the dialog is up.
    private Task<FileChooserResult> Dialog(FileChooserOptions options, bool save, bool folder)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            ThrowIfDisposed();
            options.ResolveParent();
            _ = WindowsFileDialogs.ParseOwner(options.ParentWindow); // a bad owner fails here, on the caller's thread
        }
        catch (Exception ex)
        {
            return Task.FromException<FileChooserResult>(ex);
        }

        var done = new TaskCompletionSource<FileChooserResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.TrySetResult(WindowsFileDialogs.Run(options, save, folder));
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "OnePlatform file dialog",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        return done.Task;
    }

    // ---- global hotkeys ----------------------------------------------------------------------------------------------------------------

    /// <summary>Raised, through <c>post</c>, when a bound hotkey is pressed anywhere on the desktop: the shortcut id and the time in milliseconds.</summary>
    public event Action<string, ulong>? Activated;

    /// <summary>
    /// Raised, through <c>post</c>, after a bound hotkey's main key is released. Windows reports only the press (<c>WM_HOTKEY</c>), so after each press
    /// the key's physical state is polled every 15 ms (<c>GetAsyncKeyState</c>) until it is up; a release is therefore reported within about 15 ms,
    /// and only the main key is watched, not the modifiers.
    /// </summary>
    public event Action<string, ulong>? Deactivated;

    /// <summary>
    /// Registers global hotkeys (<c>RegisterHotKey</c>, without auto-repeat). Binding an id again replaces its keys. If one cannot be bound,
    /// those bound earlier in the same call are released again.
    /// </summary>
    /// <param name="shortcuts">Each needs a <see cref="GlobalShortcut.PreferredTrigger"/> such as <c>CTRL+ALT+d</c> or <c>Ctrl+Shift+F10</c>; Windows has no shortcut chooser.</param>
    /// <returns>The shortcuts with <see cref="GlobalShortcut.TriggerDescription"/> set.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shortcuts"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">Thrown through the task when a shortcut has no trigger, names an unknown key, or another program already uses its keys.</exception>
    public Task<IReadOnlyList<GlobalShortcut>> BindAsync(IEnumerable<GlobalShortcut> shortcuts)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);
        var added = new List<int>();
        try
        {
            ThrowIfDisposed();
            var bound = new List<GlobalShortcut>();
            foreach (var s in shortcuts)
            {
                bound.Add(Bind(s, added));
            }

            return Task.FromResult<IReadOnlyList<GlobalShortcut>>(bound);
        }
        catch (Exception ex)
        {
            foreach (var id in added)
            {
                Unbind(id);
            }

            return Task.FromException<IReadOnlyList<GlobalShortcut>>(ex);
        }
    }

    private GlobalShortcut Bind(GlobalShortcut hotkey, List<int> added)
    {
        if (hotkey.PreferredTrigger is not { Length: > 0 } trigger)
        {
            throw new ShellUnavailableException("Global hotkeys", $"Windows has no shortcut chooser, so '{hotkey.Id}' needs a PreferredTrigger such as CTRL+ALT+d");
        }

        var (key, modifiers, shown) = WinShortcut.Parse(trigger, "Global hotkeys");
        if (_hotkeyIds.TryGetValue(hotkey.Id, out var previous))
        {
            Unbind(previous);
        }

        var id = _nextHotkey++;
        if (!ShellNative.RegisterHotKey(_hwnd, id, modifiers | ShellNative.ModNoRepeat, key))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new ShellUnavailableException("Global hotkeys", error == ShellNative.ErrorHotkeyAlreadyRegistered
                ? $"another application already uses {shown}"
                : $"Windows refused {shown} (error {error})");
        }

        _hotkeys[id] = (hotkey.Id, key);
        _hotkeyIds[hotkey.Id] = id;
        added.Add(id);
        return new GlobalShortcut { Id = hotkey.Id, Description = hotkey.Description, PreferredTrigger = trigger, TriggerDescription = shown };
    }

    private void Unbind(int id)
    {
        if (_hotkeys.Remove(id, out var h))
        {
            _ = ShellNative.UnregisterHotKey(_hwnd, id);
            _ = ShellNative.KillTimer(_hwnd, HotkeyTimerBase + (nuint)id);
            _held.Remove(id);
            _hotkeyIds.Remove(h.Id);
        }
    }

    private void OnHotkey(int id)
    {
        if (!_hotkeys.TryGetValue(id, out var h))
        {
            return;
        }

        var name = h.Id;
        var time = (ulong)Environment.TickCount64;
        Raise(() => Activated?.Invoke(name, time));
        if (_held.Add(id))
        {
            _ = ShellNative.SetTimer(_hwnd, HotkeyTimerBase + (nuint)id, 15, 0);
        }
    }

    private void OnHotkeyTimer(int id)
    {
        if (!_hotkeys.TryGetValue(id, out var h))
        {
            _ = ShellNative.KillTimer(_hwnd, HotkeyTimerBase + (nuint)id);
            return;
        }

        if ((Win32Native.GetAsyncKeyState(h.Key) & 0x8000) != 0)
        {
            return;
        }

        _ = ShellNative.KillTimer(_hwnd, HotkeyTimerBase + (nuint)id);
        _held.Remove(id);
        var name = h.Id;
        var time = (ulong)Environment.TickCount64;
        Raise(() => Deactivated?.Invoke(name, time));
    }

    // ---- screenshots -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes a picture of one of the app's own windows. It reads only that window (<c>PrintWindow</c>), so nothing of any other program can
    /// be in it, even where windows overlap or sit above it.
    /// </summary>
    /// <param name="window">A window of the Win32 backend that is not minimized.</param>
    /// <param name="clientAreaOnly">True for the content without the frame and title bar.</param>
    /// <returns>The picture, in the window's physical pixels.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">The window is not a Win32 window, is minimized or closed, or Windows could not draw it.</exception>
    public ScreenshotImage CaptureWindow(Window window, bool clientAreaOnly = true)
    {
        ArgumentNullException.ThrowIfNull(window);
        ThrowIfDisposed();
        _ = RequireWindow(window);
        var hwnd = window.NativeHandle.Window;
        if (window.IsClosed || window.IsMinimized || Win32Native.IsWindow(hwnd) == 0)
        {
            throw new ShellUnavailableException("Screenshot", "the window is minimized or closed");
        }

        Win32Native.Rect r;
        if (clientAreaOnly)
        {
            Win32Native.GetClientRect(hwnd, &r);
        }
        else
        {
            Win32Native.GetWindowRect(hwnd, &r);
        }

        int width = r.Right - r.Left, height = r.Bottom - r.Top;
        if (width <= 0 || height <= 0)
        {
            throw new ShellUnavailableException("Screenshot", "the window has no area");
        }

        var screen = Win32Native.GetDC(0);
        var dc = ShellNative.CreateCompatibleDC(screen);
        var bitmap = ShellNative.CreateCompatibleBitmap(screen, width, height);
        var old = ShellNative.SelectObject(dc, bitmap);
        try
        {
            // PW_CLIENTONLY (1) | PW_RENDERFULLCONTENT (2): the window's own composed content, including a GPU surface.
            if (!ShellNative.PrintWindow(hwnd, dc, (clientAreaOnly ? 1u : 0u) | 2u))
            {
                throw new ShellUnavailableException("Screenshot", "Windows could not draw the window into a picture");
            }

            return Read(dc, bitmap, width, height);
        }
        finally
        {
            _ = ShellNative.SelectObject(dc, old);
            _ = Win32Native.DeleteObject(bitmap);
            _ = ShellNative.DeleteDC(dc);
            _ = Win32Native.ReleaseDC(0, screen);
        }
    }

    private static ScreenshotImage Read(nint dc, nint bitmap, int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        var info = new ShellNative.BitmapInfoHeader
        {
            Size = (uint)sizeof(ShellNative.BitmapInfoHeader),
            Width = width,
            Height = -height, // top-down
            Planes = 1,
            BitCount = 32,
        };
        fixed (byte* p = pixels)
        {
            if (ShellNative.GetDIBits(dc, bitmap, 0, (uint)height, p, &info, 0) == 0)
            {
                throw new ShellUnavailableException("Screenshot", "Windows could not read the picture back");
            }
        }

        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255; // GDI leaves the alpha byte empty; the screen is opaque
        }

        return new ScreenshotImage(width, height, pixels);
    }

    /// <summary>
    /// Lets the user drag out a rectangle on the screen and returns what is inside it. Until the user releases the mouse button nothing on
    /// the screen is read: the picker is a dimmed see-through layer with the chosen part cleared, and the pixels are copied only after the
    /// drag ends, so no other program's content is captured without the user choosing the area. Escape, a right click or a tiny rectangle
    /// cancels. The app keeps running while the picker is up.
    /// </summary>
    /// <returns>A task that completes with the picture, or null when cancelled; it is cancelled too when the services are disposed.</returns>
    /// <exception cref="InvalidOperationException">A picker is already open.</exception>
    /// <exception cref="ShellUnavailableException">Thrown through the task when Windows cannot create the picker.</exception>
    public Task<ScreenshotImage?> CaptureRegionAsync()
    {
        ThrowIfDisposed();
        if (_pick is not null)
        {
            throw new InvalidOperationException("A region picker is already open.");
        }

        int vx = ShellNative.GetSystemMetrics(ShellNative.SmXVirtualScreen), vy = ShellNative.GetSystemMetrics(ShellNative.SmYVirtualScreen);
        int vw = ShellNative.GetSystemMetrics(ShellNative.SmCxVirtualScreen), vh = ShellNative.GetSystemMetrics(ShellNative.SmCyVirtualScreen);
        var hwnd = Win32Native.CreateWindowEx(
            ShellNative.WsExLayered | ShellNative.WsExTopmost | ShellNative.WsExToolWindow, ClassName, "", ShellNative.WsPopup, vx, vy, vw, vh, 0, 0, Win32Native.GetModuleHandle(0), 0);
        if (hwnd == 0)
        {
            return Task.FromException<ScreenshotImage?>(new ShellUnavailableException("Screenshot", "Windows could not create the region picker"));
        }

        // Dim everything by about 40%, with magenta (the colour key) fully see-through: the chosen part is painted magenta.
        _ = ShellNative.SetLayeredWindowAttributes(hwnd, 0x00FF00FF, 100, ShellNative.LwaColorKey | ShellNative.LwaAlpha);
        _pickWindow = hwnd;
        _pick = new TaskCompletionSource<ScreenshotImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _picking = false;
        Win32Native.SetWindowLongPtr(hwnd, Win32Native.GwlpUserData, GCHandle.ToIntPtr(_self));
        Win32Native.ShowWindow(hwnd, Win32Native.SwShow);
        _ = Win32Native.SetForegroundWindow(hwnd);
        Win32Native.SetFocus(hwnd);
        return _pick.Task;
    }

    private bool OnPickerMessage(nint hwnd, uint message, nuint wParam, nint lParam, out nint result)
    {
        result = 0;
        switch (message)
        {
            case ShellNative.WmSetCursor:
                Win32Native.SetCursor(ShellNative.LoadCursor(0, 32515 /* IDC_CROSS */));
                result = 1;
                return true;
            case ShellNative.WmEraseBkgnd:
                result = 1;
                return true;
            case ShellNative.WmPaint:
                PaintPicker(hwnd);
                return true;
            case ShellNative.WmLButtonDown:
                _pickStart = _pickNow = PointOf(lParam);
                _picking = true;
                _ = Win32Native.SetCapture(hwnd);
                return true;
            case ShellNative.WmMouseMove when _picking:
                _pickNow = PointOf(lParam);
                _ = Win32Native.InvalidateRect(hwnd, null, 0);
                return true;
            case ShellNative.WmLButtonUp when _picking:
                _pickNow = PointOf(lParam);
                FinishPick(true);
                return true;
            case 0x0204 /* WM_RBUTTONDOWN */:
                FinishPick(false);
                return true;
            case ShellNative.WmKeyDown when (int)wParam == 0x1B:
                FinishPick(false);
                return true;
        }

        return false;
    }

    private static Win32Native.Point PointOf(nint lParam) => new() { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };

    private Win32Native.Rect PickRect() => new()
    {
        Left = Math.Min(_pickStart.X, _pickNow.X),
        Top = Math.Min(_pickStart.Y, _pickNow.Y),
        Right = Math.Max(_pickStart.X, _pickNow.X),
        Bottom = Math.Max(_pickStart.Y, _pickNow.Y),
    };

    private void PaintPicker(nint hwnd)
    {
        Win32Native.PaintStruct ps;
        var dc = Win32Native.BeginPaint(hwnd, &ps);
        Win32Native.Rect all;
        Win32Native.GetClientRect(hwnd, &all);
        var dim = Win32Native.CreateSolidBrush(0x00000000);
        _ = Win32Native.FillRect(dc, &all, dim);
        _ = Win32Native.DeleteObject(dim);
        if (_picking)
        {
            var sel = PickRect();
            var key = Win32Native.CreateSolidBrush(0x00FF00FF);
            _ = Win32Native.FillRect(dc, &sel, key);
            _ = Win32Native.DeleteObject(key);
        }

        _ = Win32Native.EndPaint(hwnd, &ps);
    }

    private void FinishPick(bool accepted)
    {
        var hwnd = _pickWindow;
        var pick = _pick;
        var rect = PickRect();
        _picking = false;
        _ = Win32Native.ReleaseCapture();
        _pickWindow = 0;
        _pick = null;
        if (hwnd != 0)
        {
            Win32Native.ShowWindow(hwnd, 0 /* SW_HIDE */);
            Win32Native.DestroyWindow(hwnd);
        }

        if (pick is null)
        {
            return;
        }

        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (!accepted || width < 4 || height < 4)
        {
            pick.TrySetResult(null);
            return;
        }

        // The picker is gone from the screen before the first pixel is read: wait for the compositor to show the change.
        _ = DwmFlush();
        _ = DwmFlush();
        try
        {
            var vx = ShellNative.GetSystemMetrics(ShellNative.SmXVirtualScreen);
            var vy = ShellNative.GetSystemMetrics(ShellNative.SmYVirtualScreen);
            var screen = Win32Native.GetDC(0);
            var dc = ShellNative.CreateCompatibleDC(screen);
            var bitmap = ShellNative.CreateCompatibleBitmap(screen, width, height);
            var old = ShellNative.SelectObject(dc, bitmap);
            try
            {
                if (!ShellNative.BitBlt(dc, 0, 0, width, height, screen, vx + rect.Left, vy + rect.Top, ShellNative.Srccopy | ShellNative.CaptureBlt))
                {
                    throw new ShellUnavailableException("Screenshot", "Windows could not copy the screen");
                }

                pick.TrySetResult(Read(dc, bitmap, width, height));
            }
            finally
            {
                _ = ShellNative.SelectObject(dc, old);
                _ = Win32Native.DeleteObject(bitmap);
                _ = ShellNative.DeleteDC(dc);
                _ = Win32Native.ReleaseDC(0, screen);
            }
        }
        catch (Exception e)
        {
            pick.TrySetException(e);
        }
    }

    private static int DwmFlush() => ShellNative.DwmFlush();

    // ---- lifetime ----------------------------------------------------------------------------------------------------------------------

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Removes the tray icon and any notification, releases the hotkeys, menu bars and the hidden window.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_pick is not null)
        {
            FinishPick(false);
        }

        EndNotification();
        foreach (var toast in _toasts.Values)
        {
            toast.Detach();
        }

        _toasts.Clear();
        RemoveTrayIcon();
        foreach (var id in _hotkeys.Keys.ToArray())
        {
            Unbind(id);
        }

        foreach (var (hwnd, bar) in _bars.ToArray())
        {
            if (bar.Window is { IsClosed: false } open && Win32Native.IsWindow(hwnd) != 0)
            {
                // The windows belong to the app and may still be open: take the bar off them before it is destroyed.
                open.AttachMenu(0, 0);
            }

            Release(bar);
        }

        _bars.Clear();
        Win32Native.DestroyWindow(_hwnd);
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }
}
