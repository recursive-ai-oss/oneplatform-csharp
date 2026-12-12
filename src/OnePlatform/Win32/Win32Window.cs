using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>A Win32 window: an ordinary top-level, a dialog (owned by another window), a keep-on-top overlay, or a popup.</summary>
internal sealed unsafe partial class Win32Window : Window, IWin32MessageSink
{
    // Windows has no autofill protocol for custom-drawn controls. Password managers work through UI Automation: a password field is exposed with
    // IsPassword and a Value pattern that takes a set (see UiaBridge), which arrives as AccessibleAction.SetValue.
    public override AutofillCapabilities Autofill { get; } = new(AutofillSupport.Accessibility, 0,
        "Windows fills a password field through its UI Automation Value pattern; hints are not sent. Values arrive as AccessibleAction.SetValue.");

    private const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkCapital = 0x14, VkNumLock = 0x90, VkLWin = 0x5B, VkRWin = 0x5C;
    private const int SmCxFrame = 32, SmCxPaddedBorder = 92;

    private readonly Win32Backend _b;
    private readonly Win32Translator _translator;
    private readonly nint _hwnd;
    private const int VkF10 = 0x79;
    private const uint WmEnterMenuLoop = 0x0211, WmExitMenuLoop = 0x0212, WmEnterSizeMove = 0x0231, WmExitSizeMove = 0x0232, WmTimer = 0x0113, WmSysCommand = 0x0112;
    private const nuint ScKeyMenu = 0xF100, ModalTimerId = 0x4F50;
    private int _modalDepth;
    private bool _sizing, _inModalTick;
    private nint _menu;
    private TaskbarStatus _shownTaskbar;
    private GCHandle _handle;
    private uint _style;
    private readonly uint _exStyle;
    private readonly bool _frameless;
    private readonly bool _transparent;
    private Win32Native.Rect _windowedRect;
    private uint _windowedStyle;
    private bool _hiddenBeforeLock;
    private bool _maximizedBeforeFullscreen;
    private (int MinW, int MinH, int MaxW, int MaxH) _limits;
    private uint _solid;
    private bool _solidSet;
    private byte[]? _pixels;
    private int _pixelsWidth, _pixelsHeight;
    private Win32Window? _owner;
    private readonly List<Win32Window> _children = [];
    private bool _grabbed;

    /// <summary>An ordinary window, a dialog of <see cref="WindowOptions.Parent"/>, or an overlay.</summary>
    public Win32Window(Win32Backend backend, PlatformApp app, int id, WindowOptions o)
        : base(app, id)
    {
        _b = backend;
        _translator = new Win32Translator(this);
        var overlay = o.Overlay;
        if (o.Parent is not null and not Win32Window)
        {
            throw new ArgumentException("The parent is not a window of this application.", nameof(o));
        }

        _owner = overlay is null ? o.Parent as Win32Window : null;
        Role = overlay is not null ? WindowRole.Overlay : _owner is not null ? WindowRole.Dialog : WindowRole.Toplevel;
        _frameless = overlay is not null || o.Decorations == DecorationPreference.None;
        Decoration = _frameless ? DecorationKind.None : DecorationKind.ServerSide;
        if (_frameless)
        {
            // A popup style with a thick frame keeps the resize edges, and WM_NCCALCSIZE then gives the whole window to the client.
            _style = Win32Native.WsPopup | Win32Native.WsMinimizeBox | (o.Resizable && overlay is null ? Win32Native.WsThickFrame : 0);
        }
        else if (Role == WindowRole.Dialog)
        {
            _style = Win32Native.WsCaption | Win32Native.WsSysMenu | (o.Resizable ? Win32Native.WsThickFrame : 0);
        }
        else
        {
            _style = Win32Native.WsOverlappedWindow;
            if (!o.Resizable)
            {
                _style &= ~(Win32Native.WsThickFrame | Win32Native.WsMaximizeBox);
            }
        }

        var width = o.Width;
        var height = o.Height;
        var keyboard = overlay?.Keyboard ?? OverlayKeyboard.OnDemand;
        _exStyle = overlay is null ? 0 : Win32Native.WsExTopmost | Win32Native.WsExToolWindow | (keyboard == OverlayKeyboard.None ? Win32Native.WsExNoActivate : 0);
        if (overlay is { ClickThrough: true })
        {
            // A layered window with WS_EX_TRANSPARENT is skipped by hit testing, so the mouse goes to the window below (Microsoft Learn, "Extended Window Styles").
            _exStyle |= Win32Native.WsExTransparent | Win32Native.WsExLayered;
            ClickThrough = true;
        }

        if (o.Transparent)
        {
            // A layered window takes its whole picture, frame included, from the app (UpdateLayeredWindow), so it cannot keep the system frame.
            if (!_frameless)
            {
                throw new PlatformException("A transparent window on Windows is frameless: set WindowOptions.Decorations to DecorationPreference.None.");
            }

            _exStyle |= Win32Native.WsExLayered;
            _transparent = true;
            IsTransparent = true;
        }

        var saved = o.Placement is { HasPosition: true } p ? p : (WindowPlacement?)null;
        int x, y;
        var useDefault = unchecked((int)0x80000000); // CW_USEDEFAULT
        if (overlay is not null)
        {
            // No layer shell on Windows: a topmost tool window, placed from the anchors and margins on the primary monitor's work area,
            // so an edge-anchored overlay stays clear of the taskbar (MONITORINFO.rcWork, Microsoft Learn).
            var monitor = PrimaryWorkArea();
            var a = overlay.Anchors;
            if ((a & OverlayAnchors.Left) != 0 && (a & OverlayAnchors.Right) != 0)
            {
                width = Math.Max(1, monitor.Right - monitor.Left - overlay.MarginLeft - overlay.MarginRight);
            }

            if ((a & OverlayAnchors.Top) != 0 && (a & OverlayAnchors.Bottom) != 0)
            {
                height = Math.Max(1, monitor.Bottom - monitor.Top - overlay.MarginTop - overlay.MarginBottom);
            }

            var mw = monitor.Right - monitor.Left;
            var mh = monitor.Bottom - monitor.Top;
            x = monitor.Left + ((a & OverlayAnchors.Left) != 0 ? overlay.MarginLeft : (a & OverlayAnchors.Right) != 0 ? mw - width - overlay.MarginRight : (mw - width) / 2);
            y = monitor.Top + ((a & OverlayAnchors.Top) != 0 ? overlay.MarginTop : (a & OverlayAnchors.Bottom) != 0 ? mh - height - overlay.MarginBottom : (mh - height) / 2);
        }
        else if (saved is { } s)
        {
            x = s.X;
            y = s.Y;
        }
        else if (_owner is not null)
        {
            // Centred over the parent, as dialogs are.
            x = _owner.X + ((_owner.Width - width) / 2);
            y = _owner.Y + ((_owner.Height - height) / 2);
        }
        else
        {
            x = useDefault;
            y = useDefault;
        }

        var outer = new Win32Native.Rect { Left = x == useDefault ? 0 : x, Top = y == useDefault ? 0 : y, Right = (x == useDefault ? 0 : x) + width, Bottom = (y == useDefault ? 0 : y) + height };
        if (!_frameless)
        {
            Win32Native.AdjustWindowRectEx(&outer, _style, _menu != 0 ? 1 : 0, _exStyle);
        }

        _hwnd = Win32Native.CreateWindowEx(
            _exStyle, Win32Backend.WindowClassName, o.Title, _style, x == useDefault ? useDefault : outer.Left, y == useDefault ? useDefault : outer.Top,
            outer.Right - outer.Left, outer.Bottom - outer.Top, _owner?._hwnd ?? 0, 0, backend.Instance, 0);
        if (_hwnd == 0)
        {
            throw new PlatformException("CreateWindowEx failed (error " + Marshal.GetLastPInvokeError() + ").");
        }

        _handle = GCHandle.Alloc(this);
        Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GwlpUserData, GCHandle.ToIntPtr(_handle));
        if (backend.PowerWatch is not null)
        {
            WindowsPower.Attach(_hwnd);
        }

        if (ClickThrough)
        {
            // A layered window is not drawn until its attributes are set: fully opaque, so the content looks as it does without the style.
            _ = Win32Native.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32Native.LwaAlpha);
        }

        Parent = _owner;
        _owner?._children.Add(this);
        Title = o.Title;
        Width = width;
        Height = height;
        var dpi = Win32Native.GetDpiForWindow(_hwnd);
        Scale = dpi == 0 ? 1f : dpi / 96f;
        var origin = new Win32Native.Point();
        Win32Native.ClientToScreen(_hwnd, &origin);
        InitNormalRect(origin.X, origin.Y, width, height);
        if (o.MinWidth > 0 || o.MinHeight > 0 || o.MaxWidth > 0 || o.MaxHeight > 0)
        {
            _limits = (o.MinWidth, o.MinHeight, o.MaxWidth, o.MaxHeight);
        }

        // An input method stays off until a text field asks for it (SetTextInput), so an app's keys are never composed.
        _ = Win32Native.ImmAssociateContextEx(_hwnd, 0, 0);

        var maximize = overlay is null && o.Placement?.State == WindowState.Maximized;
        // Showing it maximized straight away keeps the normal rectangle just created as the one to restore to.
        var takesFocus = overlay is null || keyboard == OverlayKeyboard.Exclusive;
        Win32Native.ShowWindow(_hwnd, maximize ? Win32Native.SwMaximize : takesFocus ? Win32Native.SwShow : Win32Native.SwShowNoActivate);
        if (takesFocus)
        {
            Win32Native.SetFocus(_hwnd);
        }

        if (maximize)
        {
            Win32Native.Rect client;
            Win32Native.GetClientRect(_hwnd, &client);
            if (client.Right > 0 && client.Bottom > 0)
            {
                Width = client.Right;
                Height = client.Bottom;
            }
        }

        if (o.Fullscreen && overlay is null)
        {
            SetFullscreen(true);
        }
    }

    /// <summary>A popup: a borderless owned window placed against an anchor rectangle of its parent.</summary>
    public Win32Window(Win32Backend backend, PlatformApp app, int id, Win32Window parent, PopupOptions o)
        : base(app, id)
    {
        _b = backend;
        _translator = new Win32Translator(this);
        _owner = parent;
        Role = WindowRole.Popup;
        Decoration = DecorationKind.None;
        _frameless = true;
        _style = Win32Native.WsPopup;
        _exStyle = Win32Native.WsExToolWindow | (o.Grab ? 0 : Win32Native.WsExNoActivate);

        var origin = new Win32Native.Point();
        Win32Native.ClientToScreen(parent._hwnd, &origin);
        var info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
        Win32Native.GetMonitorInfo(Win32Native.MonitorFromWindow(parent._hwnd, 2 /* MONITOR_DEFAULTTONEAREST */), &info);
        var work = (info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        var placed = PopupPlacement.Place(
            (origin.X + o.AnchorX, origin.Y + o.AnchorY, o.AnchorWidth, o.AnchorHeight), o.Anchor, o.Gravity, o.OffsetX, o.OffsetY, o.Width, o.Height, o.Adjustments, work);

        _hwnd = Win32Native.CreateWindowEx(
            _exStyle, Win32Backend.WindowClassName, "", _style, placed.X, placed.Y, placed.Width, placed.Height, parent._hwnd, 0, backend.Instance, 0);
        if (_hwnd == 0)
        {
            throw new PlatformException("CreateWindowEx failed (error " + Marshal.GetLastPInvokeError() + ").");
        }

        _handle = GCHandle.Alloc(this);
        Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GwlpUserData, GCHandle.ToIntPtr(_handle));
        Parent = parent;
        parent._children.Add(this);
        Width = placed.Width;
        Height = placed.Height;
        PositionInParent = (placed.X - origin.X, placed.Y - origin.Y);
        var dpi = Win32Native.GetDpiForWindow(_hwnd);
        Scale = dpi == 0 ? 1f : dpi / 96f;
        var at = new Win32Native.Point();
        Win32Native.ClientToScreen(_hwnd, &at);
        InitNormalRect(at.X, at.Y, placed.Width, placed.Height);
        _ = Win32Native.ImmAssociateContextEx(_hwnd, 0, 0);
        if (o.Grab)
        {
            _grabbed = true;
            _b.Grabs.Add(this);
        }

        Win32Native.ShowWindow(_hwnd, o.Grab ? Win32Native.SwShow : Win32Native.SwShowNoActivate);
    }

    private static Win32Native.Rect PrimaryWorkArea()
    {
        var info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
        Win32Native.GetMonitorInfo(Win32Native.MonitorFromPoint(default, Win32Native.MonitorDefaultToPrimary), &info);
        return info.Work;
    }

    public int WindowId => Id;

    public KeyModifiers Modifiers
    {
        get
        {
            var m = KeyModifiers.None;
            if (Down(VkShift))
            {
                m |= KeyModifiers.Shift;
            }

            if (Down(VkControl))
            {
                m |= KeyModifiers.Control;
            }

            if (Down(VkMenu))
            {
                m |= KeyModifiers.Alt;
            }

            if (Down(VkLWin) || Down(VkRWin))
            {
                m |= KeyModifiers.Meta;
            }

            if ((Win32Native.GetKeyState(VkCapital) & 1) != 0)
            {
                m |= KeyModifiers.CapsLock;
            }

            if ((Win32Native.GetKeyState(VkNumLock) & 1) != 0)
            {
                m |= KeyModifiers.NumLock;
            }

            return m;
        }
    }

    public override bool CanShowTaskbarStatus => true;

    private protected override void ApplyTaskbarStatus(TaskbarStatus status)
    {
        WindowsTaskbar.Apply(_hwnd, status);
        _shownTaskbar = status;
    }

    public override NativeWindowHandle NativeHandle => new(NativeWindowKind.Win32, _b.Instance, _hwnd);

    // The form the Windows file and colour dialogs take as their owner.
    public override string GetPortalParent() => "win32:" + ((long)_hwnd).ToString("x", System.Globalization.CultureInfo.InvariantCulture);

    public override bool CanPlace => true;

    // Outer window rectangle for a client rectangle at (x, y), using the frame of this window at its monitor's dpi. A frameless window has none.
    private Win32Native.Rect OuterFor(int x, int y, int width, int height)
    {
        var outer = new Win32Native.Rect { Left = x, Top = y, Right = x + width, Bottom = y + height };
        if (_frameless)
        {
            return outer;
        }

        var dpi = Win32Native.GetDpiForWindow(_hwnd);
        if (dpi == 0 || Win32Native.AdjustWindowRectExForDpi(&outer, _style, _menu != 0 ? 1 : 0, _exStyle, dpi) == 0)
        {
            outer = new Win32Native.Rect { Left = x, Top = y, Right = x + width, Bottom = y + height };
            Win32Native.AdjustWindowRectEx(&outer, _style, _menu != 0 ? 1 : 0, _exStyle);
        }

        return outer;
    }

    public override void Maximize()
    {
        if (IsFullscreen)
        {
            SetFullscreen(false);
        }

        Win32Native.ShowWindow(_hwnd, Win32Native.SwMaximize);
    }

    public override void Restore()
    {
        if (IsFullscreen)
        {
            SetFullscreen(false);
            return;
        }

        Win32Native.ShowWindow(_hwnd, Win32Native.SwRestore);
    }

    public override void MoveTo(int x, int y)
    {
        var outer = OuterFor(x, y, Width, Height);
        Win32Native.SetWindowPos(_hwnd, 0, outer.Left, outer.Top, 0, 0, Win32Native.SwpNoSize | Win32Native.SwpNoZOrder | Win32Native.SwpNoActivate);
    }

    private protected override void PlaceNormal(WindowPlacement placement)
    {
        var outer = OuterFor(placement.HasPosition ? placement.X : X, placement.HasPosition ? placement.Y : Y, placement.Width, placement.Height);
        var flags = Win32Native.SwpNoZOrder | Win32Native.SwpNoActivate | (placement.HasPosition ? 0 : Win32Native.SwpNoMove);
        Win32Native.SetWindowPos(_hwnd, 0, outer.Left, outer.Top, outer.Right - outer.Left, outer.Bottom - outer.Top, flags);
    }

    void IWin32MessageSink.Post(in PlatformEvent e) => App.Post(e);

    public void Resized(int width, int height, bool minimized)
    {
        IsMinimized = minimized;
        if (!minimized && width > 0 && height > 0)
        {
            ApplySize(width, height);
        }
    }

    public void DpiChanged(int dpi) => ApplyScale(dpi / 96f);

    public void FocusChanged(bool focused) => ApplyFocus(focused);

    public void BeginMouseTracking()
    {
        var track = new Win32Native.TrackMouseEvent { Size = (uint)sizeof(Win32Native.TrackMouseEvent), Flags = Win32Native.TmeLeave, Hwnd = _hwnd };
        Win32Native.TrackMouse(&track);
    }

    public void CaptureMouse(bool capture)
    {
        if (capture)
        {
            _ = Win32Native.SetCapture(_hwnd);
        }
        else if (Win32Native.GetCapture() == _hwnd)
        {
            _ = Win32Native.ReleaseCapture();
        }
    }

    public string ReadComposition(bool result, out int cursor)
    {
        cursor = 0;
        var himc = Win32Native.ImmGetContext(_hwnd);
        if (himc == 0)
        {
            return "";
        }

        try
        {
            var what = result ? Win32Native.GcsResultStr : Win32Native.GcsCompStr;
            var bytes = Win32Native.ImmGetCompositionString(himc, what, null, 0);
            if (bytes <= 0 || bytes > 64 * 1024)
            {
                return "";
            }

            var chars = new char[bytes / 2];
            fixed (char* p = chars)
            {
                if (Win32Native.ImmGetCompositionString(himc, what, p, (uint)bytes) < 0)
                {
                    return "";
                }
            }

            if (!result)
            {
                cursor = Math.Max(0, Win32Native.ImmGetCompositionString(himc, Win32Native.GcsCursorPos, null, 0));
            }

            return new string(chars);
        }
        finally
        {
            _ = Win32Native.ImmReleaseContext(_hwnd, himc);
        }
    }

    // The system runs its own loops for moving, sizing and menus; WM_TIMER still reaches the window in them (Microsoft Learn, "WM_ENTERSIZEMOVE",
    // "WM_ENTERMENULOOP"), so a timer carries the program's loop through them.
    private void BeginModal()
    {
        if (_modalDepth++ == 0)
        {
            _ = Win32Native.SetTimer(_hwnd, ModalTimerId, 15, 0);
        }
    }

    private void EndModal()
    {
        if (_modalDepth > 0 && --_modalDepth == 0)
        {
            _ = Win32Native.KillTimer(_hwnd, ModalTimerId);
        }
    }

    private void ModalTick()
    {
        if (_inModalTick)
        {
            return;
        }

        _inModalTick = true;
        try
        {
            App.RunModalTick();
        }
        catch (Exception e)
        {
            Win32Backend.PendingException = e;
        }
        finally
        {
            _inModalTick = false;
        }
    }

    /// <summary>Handles a window message; returns true with the result when the default procedure must be skipped.</summary>
    public bool OnMessage(uint message, nuint wParam, nint lParam, out nint result)
    {
        result = 0;

        // WM_DISPLAYCHANGE (resolution or monitors changed) and WM_SETTINGCHANGE for SPI_SETWORKAREA (the taskbar moved or resized) go to
        // every top-level window; the application is told once, by its first window.
        if ((message == 0x007E || (message == 0x001A && wParam == 0x002F)) && App.Windows.Count > 0 && ReferenceEquals(App.Windows[0], this))
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.DisplaysChanged });
        }

        if (message is WindowsPower.WmPowerBroadcast or WindowsPower.WmWtsSessionChange && App.NativeBackend is Win32Backend { PowerWatch: { } power })
        {
            power.OnMessage(message, wParam);
            return false;
        }

        if (message == WindowsTaskbar.ButtonCreatedMessage && _shownTaskbar != default)
        {
            // Explorer made the button after progress was set (or restarted): send it again.
            try
            {
                WindowsTaskbar.Apply(_hwnd, _shownTaskbar);
            }
            catch (Shell.ShellUnavailableException)
            {
                // The button is gone again; the next change applies it.
            }

            return false;
        }

        switch (message)
        {
            case Win32Native.WmGetObject when _uia is not null && (int)lParam == UiaNative.UiaRootObjectId:
                return _uia.TryGetObject(wParam, lParam, out result) || _translator.Translate(message, wParam, lParam);
            case UiaBridge.CallMessage:
                result = UiaBridge.OnCallMessage(lParam);
                return true;
            case Win32Native.WmSetCursor when (lParam & 0xFFFF) == Win32Native.HtClient:
                Win32Native.SetCursor(ShownCursor());
                result = 1;
                return true;
            case Win32Translator.WmSysKeyDown or Win32Translator.WmSysKeyUp when (int)wParam == VkF10 && (_menu == 0 || (Modifiers & KeyModifiers.Shift) != 0):
                // F10 is a system key. Left to the default procedure it starts the keyboard menu loop (or, with Shift held, a context menu
                // message that opens the system menu), which runs modally inside the app's pump until the user presses a key. A window with
                // no menu bar has no menu for F10 to open, so the app gets the key and nothing else happens.
                _translator.Translate(message, wParam, lParam);
                result = 0;
                return true;
            case WmSysCommand when _menu == 0 && (wParam & 0xFFF0) == ScKeyMenu && lParam != ' ':
                // A lone Alt tap (lParam 0) or Alt with a letter asks for the keyboard menu loop. With no menu bar there is nothing to open,
                // and the loop would hold the pump until a key ends it. Alt+Space (lParam is the space) still opens the system menu.
                result = 0;
                return true;
            case WmEnterSizeMove:
                _sizing = true;
                BeginModal();
                return false;
            case WmExitSizeMove:
                _sizing = false;
                EndModal();
                return false;
            case WmEnterMenuLoop:
                BeginModal();
                return false;
            case WmExitMenuLoop:
                EndModal();
                return false;
            case WmTimer when wParam == ModalTimerId:
                ModalTick();
                result = 0;
                return true;
            case Win32Native.WmContextMenu when lParam == -1:
                // Shift+F10 and the Menu key: the request is already an event (see PlatformApp). Left to the default procedure, a window
                // without a handler shows its system menu in a modal loop, which would stop the app's pump until the user closes it.
                result = 0;
                return true;
            case WmDragStart:
                OnDragStartMessage();
                result = 0;
                return true;
            case WmContextMenuOpen or WmContextMenuForce:
                OnContextMenuMessage(message, wParam);
                result = 0;
                return true;
            case Win32Native.WmSize:
                // wParam says whether this is the restored, minimized or maximized size (Microsoft Learn, "WM_SIZE").
                if ((int)wParam != Win32Native.SizeMinimized)
                {
                    IsMaximized = (int)wParam == Win32Native.SizeMaximized && !IsFullscreen;
                }

                var handled = _translator.Translate(message, wParam, lParam);
                if (_sizing)
                {
                    // The edge is moving: draw this size now rather than at the next timer tick, so the content follows the pointer.
                    ModalTick();
                }

                return handled;
            case Win32Native.WmMove when Win32Native.IsIconic(_hwnd) == 0:
                // lParam holds the client area's upper-left corner in screen coordinates as two signed 16-bit words. WM_MOVE comes
                // before the WM_SIZE that says "maximized", so the live state is asked for rather than the one last recorded.
                if (Win32Native.IsZoomed(_hwnd) != 0)
                {
                    IsMaximized = true;
                }

                SetPosition((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return false;
            case Win32Native.WmPointerDown or Win32Native.WmPointerUpdate or Win32Native.WmPointerUp or Win32Native.WmPointerCaptureChanged
                when OnTouchMessage(message, (uint)(wParam & 0xFFFF)):
                return true;
            case Win32Native.WmInput:
                if (CursorLocked)
                {
                    ReadRawMouse(lParam);
                }

                return false; // WM_INPUT must still reach DefWindowProc so the system can release the data.
            case Win32Native.WmGetMinMaxInfo when _limits != default || _frameless:
                if (_frameless)
                {
                    FitMaximizedToWorkArea((Win32Native.MinMaxInfo*)lParam);
                }

                if (_limits != default)
                {
                    LimitTracking((Win32Native.MinMaxInfo*)lParam);
                }

                return true;
            case Win32Native.WmNcCalcSize when _frameless && wParam != 0:
                // The whole window is client area. A maximized window overhangs the screen by its (invisible) frame, so that much is taken back.
                if (Win32Native.IsZoomed(_hwnd) != 0)
                {
                    var dpi = Win32Native.GetDpiForWindow(_hwnd);
                    var frame = Win32Native.GetSystemMetricsForDpi(SmCxFrame, dpi) + Win32Native.GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
                    var r = (Win32Native.Rect*)lParam;
                    r->Left += frame;
                    r->Top += frame;
                    r->Right -= frame;
                    r->Bottom -= frame;
                }

                return true;
            case WmCommand when MenuCommand is not null && lParam == 0 && (wParam >> 16) <= 1:
                // A menu bar item (0) or an accelerator (1) chosen; controls send a non-zero lParam.
                MenuCommand((int)(wParam & 0xFFFF));
                return true;
            case Win32Native.WmActivateApp when wParam == 0:
                _b.AppDeactivated();
                return false;
            case Win32Native.WmPaint when _solidSet || _pixels is not null:
                Paint();
                return true;
            case Win32Native.WmEraseBkgnd when _solidSet || _pixels is not null:
                result = 1;
                return true;
            case Win32Native.WmSettingChange or Win32Native.WmThemeChanged or Win32Native.WmSysColorChange:
                // The theme, high contrast, animations or text size changed; the app reads its appearance again. The default procedure still runs.
                AppearanceHints.Raise();
                return false;
            case Win32Native.WmDpiChanged:
                // Windows suggests the rectangle that keeps the window's physical size steady on the new monitor; taking it is what the
                // documentation asks of a per-monitor aware window.
                var suggested = (Win32Native.Rect*)lParam;
                if (suggested != null && Win32Native.IsZoomed(_hwnd) == 0 && !IsFullscreen)
                {
                    Win32Native.SetWindowPos(
                        _hwnd, 0, suggested->Left, suggested->Top, suggested->Right - suggested->Left, suggested->Bottom - suggested->Top, Win32Native.SwpNoZOrder | Win32Native.SwpNoActivate);
                }

                return _translator.Translate(message, wParam, lParam);
            case Win32Native.WmImeSetContext:
                // The app draws the pre-edit itself, so the system's composition window is switched off; the candidate list stays.
                result = Win32Native.DefWindowProc(_hwnd, message, wParam, (nint)((long)lParam & ~Win32Native.IscShowUiCompositionWindow));
                return true;
            default:
                return _translator.Translate(message, wParam, lParam);
        }
    }

    // A window with no caption maximizes over the whole monitor, taskbar included. WM_GETMINMAXINFO sets the maximized rectangle instead
    // (Microsoft Learn, "MINMAXINFO": ptMaxPosition is relative to the monitor's top-left): the monitor's work area, widened by the
    // invisible frame that WM_NCCALCSIZE takes back, so the client area is exactly the work area.
    private void FitMaximizedToWorkArea(Win32Native.MinMaxInfo* info)
    {
        var monitor = Win32Native.MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var m = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
        Win32Native.GetMonitorInfo(monitor, &m);
        var work = m.Work;
        if (work.Right <= work.Left || work.Bottom <= work.Top)
        {
            return;
        }

        var dpi = Win32Native.GetDpiForWindow(_hwnd);
        var frame = Win32Native.GetSystemMetricsForDpi(SmCxFrame, dpi) + Win32Native.GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
        info->MaxPosition.X = work.Left - m.Monitor.Left - frame;
        info->MaxPosition.Y = work.Top - m.Monitor.Top - frame;
        info->MaxSize.X = work.Right - work.Left + 2 * frame;
        info->MaxSize.Y = work.Bottom - work.Top + 2 * frame;
    }

    // Track sizes are outer sizes; the limits are client sizes in pixels.
    private void LimitTracking(Win32Native.MinMaxInfo* info)
    {
        var (minW, minH, maxW, maxH) = _limits;
        if (minW > 0 || minH > 0)
        {
            var outer = OuterFor(0, 0, Math.Max(minW, 1), Math.Max(minH, 1));
            if (minW > 0)
            {
                info->MinTrackSize.X = outer.Right - outer.Left;
            }

            if (minH > 0)
            {
                info->MinTrackSize.Y = outer.Bottom - outer.Top;
            }
        }

        if (maxW > 0 || maxH > 0)
        {
            var outer = OuterFor(0, 0, Math.Max(maxW, 1), Math.Max(maxH, 1));
            if (maxW > 0)
            {
                info->MaxTrackSize.X = outer.Right - outer.Left;
            }

            if (maxH > 0)
            {
                info->MaxTrackSize.Y = outer.Bottom - outer.Top;
            }
        }
    }

    public override void SetSizeLimits(int minWidth, int minHeight, int maxWidth, int maxHeight) =>
        _limits = (Math.Max(0, minWidth), Math.Max(0, minHeight), Math.Max(0, maxWidth), Math.Max(0, maxHeight));

    public override void SetTitle(string title)
    {
        Title = title;
        Win32Native.SetWindowText(_hwnd, title);
    }

    public override void RequestSize(int width, int height)
    {
        var outer = OuterFor(0, 0, width, height);
        Win32Native.SetWindowPos(_hwnd, 0, 0, 0, outer.Right - outer.Left, outer.Bottom - outer.Top, Win32Native.SwpNoMove | Win32Native.SwpNoZOrder | Win32Native.SwpNoActivate);
    }

    // The system's own move and size loops, as a title bar or a border starts them. They run inside this call until the button is released.
    public override void StartMove()
    {
        _ = Win32Native.ReleaseCapture();
        _ = Win32Native.SendMessage(_hwnd, Win32Native.WmSysCommand, Win32Native.ScMove + 2 /* the title bar */, 0);
    }

    public override void StartResize(ResizeEdge edge)
    {
        // SC_SIZE plus 1 left, 2 right, 3 top, 4 top-left, 5 top-right, 6 bottom, 7 bottom-left, 8 bottom-right.
        var left = (edge & ResizeEdge.Left) != 0;
        var right = (edge & ResizeEdge.Right) != 0;
        var top = (edge & ResizeEdge.Top) != 0;
        var bottom = (edge & ResizeEdge.Bottom) != 0;
        var direction = (top, bottom, left, right) switch
        {
            (true, _, true, _) => 4,
            (true, _, _, true) => 5,
            (_, true, true, _) => 7,
            (_, true, _, true) => 8,
            (true, _, _, _) => 3,
            (_, true, _, _) => 6,
            (_, _, true, _) => 1,
            (_, _, _, true) => 2,
            _ => 0,
        };
        if (direction == 0)
        {
            return;
        }

        _ = Win32Native.ReleaseCapture();
        _ = Win32Native.SendMessage(_hwnd, Win32Native.WmSysCommand, Win32Native.ScSize + (nuint)direction, 0);
    }

    public override bool CanShowWindowMenu => true;

    public override void ShowWindowMenu(int x, int y)
    {
        var menu = Win32Native.GetSystemMenu(_hwnd, 0);
        if (menu == 0)
        {
            return;
        }

        var at = new Win32Native.Point { X = x, Y = y };
        Win32Native.ClientToScreen(_hwnd, &at);
        var command = Win32Native.TrackPopupMenu(menu, Win32Native.TpmReturnCmd, at.X, at.Y, 0, _hwnd, 0);
        if (command != 0)
        {
            _ = Win32Native.PostMessage(_hwnd, Win32Native.WmSysCommand, (nuint)command, 0);
        }
    }

    public override void SetFullscreen(bool fullscreen)
    {
        if (fullscreen == IsFullscreen)
        {
            return;
        }

        // Set first: the size and move messages the style change sends must not be taken for a new normal rectangle.
        IsFullscreen = fullscreen;
        if (fullscreen)
        {
            _maximizedBeforeFullscreen = IsMaximized;
            IsMaximized = false;
            fixed (Win32Native.Rect* r = &_windowedRect)
            {
                Win32Native.GetWindowRect(_hwnd, r);
            }

            _windowedStyle = _style;
            var info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
            Win32Native.GetMonitorInfo(Win32Native.MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */), &info);

            // A borderless popup covering the monitor: the window manager has no separate fullscreen mode on Windows.
            _style = Win32Native.WsPopup | Win32Native.WsVisible;
            Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GwlStyle, (nint)_style);
            // The taskbar is a topmost window. Explorer hides it behind a fullscreen window only while that window is the foreground one,
            // so a fullscreen window that is not (a click on a second monitor, a notification) would leave the taskbar drawn over it.
            // Joining the topmost band, above the taskbar, covers the screen whichever window has the focus.
            Win32Native.SetWindowPos(_hwnd, Win32Native.HwndTopmost, info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top, Win32Native.SwpFrameChanged);
        }
        else
        {
            _style = _windowedStyle;
            Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GwlStyle, (nint)(_style | Win32Native.WsVisible));
            // Back to the band the window was in before: topmost only when the program asked to keep it above.
            Win32Native.SetWindowPos(_hwnd, KeepAbove ? Win32Native.HwndTopmost : Win32Native.HwndNoTopmost, _windowedRect.Left, _windowedRect.Top, _windowedRect.Right - _windowedRect.Left, _windowedRect.Bottom - _windowedRect.Top, Win32Native.SwpFrameChanged);
            if (_maximizedBeforeFullscreen)
            {
                _maximizedBeforeFullscreen = false;
                Win32Native.ShowWindow(_hwnd, Win32Native.SwMaximize);
            }
        }
    }

    public override void Minimize() => Win32Native.ShowWindow(_hwnd, Win32Native.SwMinimize);

    public override bool CanHide => Role is WindowRole.Toplevel or WindowRole.Dialog;

    // SW_HIDE removes the window and its taskbar button; SW_SHOWNOACTIVATE brings it back in its old rectangle and state without taking focus.
    private protected override void HideCore() => Win32Native.ShowWindow(_hwnd, Win32Native.SwHide);

    private protected override void ShowCore() => Win32Native.ShowWindow(_hwnd, Win32Native.SwShowNoActivate);

    public override bool CanKeepAbove => Role is WindowRole.Toplevel or WindowRole.Dialog;

    // HWND_TOPMOST puts the window in the topmost band without moving, resizing or activating it; HWND_NOTOPMOST returns it to the normal band.
    private protected override void KeepAboveCore(bool keepAbove)
    {
        if (!CanKeepAbove)
        {
            throw new KeepAboveUnavailableException("Only an ordinary window can be kept above others.", "HWND_TOPMOST");
        }

        Win32Native.SetWindowPos(
            _hwnd, keepAbove ? Win32Native.HwndTopmost : Win32Native.HwndNoTopmost, 0, 0, 0, 0,
            Win32Native.SwpNoMove | Win32Native.SwpNoSize | Win32Native.SwpNoActivate);
        SetKeepAboveState((Win32Native.GetWindowLongPtr(_hwnd, Win32Native.GwlExStyle) & (nint)Win32Native.WsExTopmost) != 0);
    }

    private const uint WmCommand = 0x0111;

    /// <summary>Called with the command id when an item of the menu bar, or one of its accelerators, is chosen.</summary>
    internal Action<int>? MenuCommand { get; set; }

    /// <summary>
    /// Puts a menu bar and its accelerator table on the window (or takes them off with 0) and keeps the client area the size it was, since the bar takes its height
    /// from the client area. The caller owns the menu and destroys it after replacing it.
    /// </summary>
    internal void AttachMenu(nint menu, nint accelerators)
    {
        if (accelerators != 0)
        {
            _b.Accelerators[_hwnd] = accelerators;
        }
        else
        {
            _b.Accelerators.Remove(_hwnd);
        }

        var (x, y, w, h) = (X, Y, Width, Height);
        _menu = menu;
        _ = OnePlatform.Shell.ShellNative.SetMenu(_hwnd, menu);
        if (!IsMaximized && !IsFullscreen && !IsMinimized && !_frameless)
        {
            var outer = OuterFor(x, y, w, h);
            Win32Native.SetWindowPos(_hwnd, 0, outer.Left, outer.Top, outer.Right - outer.Left, outer.Bottom - outer.Top, Win32Native.SwpNoZOrder | Win32Native.SwpNoActivate);
        }
    }

    // Windows lets a process take the foreground only when it already owns it, was started by the owner, or was given the right with
    // AllowSetForegroundWindow. The first try covers those. When it fails, joining the foreground thread's input queue for a moment is
    // the documented way to make the call count as coming from that thread.
    private protected override void ActivateCore(string? activationToken)
    {
        if (Win32Native.IsIconic(_hwnd) != 0)
        {
            Win32Native.ShowWindow(_hwnd, Win32Native.SwRestore);
        }

        if (Win32Native.SetForegroundWindow(_hwnd) != 0)
        {
            return;
        }

        var foreground = Win32Native.GetForegroundWindow();
        var theirs = foreground == 0 ? 0 : Win32Native.GetWindowThreadProcessId(foreground, null);
        var ours = Win32Native.GetCurrentThreadId();
        var attached = theirs != 0 && theirs != ours && Win32Native.AttachThreadInput(ours, theirs, 1) != 0;
        _ = Win32Native.BringWindowToTop(_hwnd);
        _ = Win32Native.SetForegroundWindow(_hwnd);
        if (attached)
        {
            _ = Win32Native.AttachThreadInput(ours, theirs, 0);
        }
    }

    public override void SetCursorHidden(bool hidden)
    {
        CursorHidden = hidden;
        Win32Native.SetCursor(ShownCursor());
    }

    public override bool CursorShapesSupported => true;

    // The handle the client area shows: none while hidden or locked, else the shape's system cursor.
    private nint ShownCursor() => CursorHidden || CursorLocked ? 0 : _b.CursorHandle(Cursor);

    // Windows asks for the cursor (WM_SETCURSOR) only when the pointer moves, so a shape set while it rests applies at once, but only when
    // the pointer is over this window's client area: the resize borders and other windows keep their own.
    private protected override void ApplyCursorShape()
    {
        var point = default(Win32Native.Point);
        if (CursorHidden || CursorLocked || Win32Native.GetCursorPos(&point) == 0 || Win32Native.WindowFromPoint(point) != _hwnd)
        {
            return;
        }

        Win32Native.ScreenToClient(_hwnd, &point);
        if (point.X >= 0 && point.Y >= 0 && point.X < Width && point.Y < Height)
        {
            Win32Native.SetCursor(ShownCursor());
        }
    }

    public override void SetCursorLocked(bool locked)
    {
        if (locked == CursorLocked)
        {
            return;
        }

        CursorLocked = locked;
        if (locked)
        {
            _hiddenBeforeLock = CursorHidden;
            CursorHidden = true;
            Win32Native.SetCursor(0);

            // Pin the cursor to one pixel at the centre; raw input still reports every movement of the mouse.
            var centre = new Win32Native.Point { X = Width / 2, Y = Height / 2 };
            Win32Native.ClientToScreen(_hwnd, &centre);
            var clip = new Win32Native.Rect { Left = centre.X, Top = centre.Y, Right = centre.X + 1, Bottom = centre.Y + 1 };
            Win32Native.ClipCursor(&clip);
            var device = new Win32Native.RawInputDevice { UsagePage = 1, Usage = 2, Target = _hwnd };
            Win32Native.RegisterRawInputDevices(&device, 1, (uint)sizeof(Win32Native.RawInputDevice));
        }
        else
        {
            Win32Native.ClipCursor(null);
            var device = new Win32Native.RawInputDevice { UsagePage = 1, Usage = 2, Flags = Win32Native.RidevRemove };
            Win32Native.RegisterRawInputDevices(&device, 1, (uint)sizeof(Win32Native.RawInputDevice));
            CursorHidden = _hiddenBeforeLock;
            Win32Native.SetCursor(ShownCursor());
        }
    }

    // GDI fills the client area with one colour. A GPU swapchain that presents to the window draws over it.
    public override void FillSolid(uint argb)
    {
        if (IsClosed)
        {
            return;
        }

        _solid = argb;
        _solidSet = true;
        if (_transparent)
        {
            Win32Native.Rect r;
            Win32Native.GetWindowRect(_hwnd, &r);
            var w = Math.Max(1, r.Right - r.Left);
            var h = Math.Max(1, r.Bottom - r.Top);
            _pixels = new byte[checked(w * h * 4)];
            for (var i = 0; i < _pixels.Length; i += 4)
            {
                (_pixels[i], _pixels[i + 1], _pixels[i + 2], _pixels[i + 3]) = ((byte)argb, (byte)(argb >> 8), (byte)(argb >> 16), (byte)(argb >> 24));
            }

            (_pixelsWidth, _pixelsHeight) = (w, h);
            UpdateLayered();
            return;
        }

        var hdc = Win32Native.GetDC(_hwnd);
        if (hdc != 0)
        {
            FillClient(hdc);
            _ = Win32Native.ReleaseDC(_hwnd, hdc);
        }
    }

    public override bool CanPresentPixels => true;

    // GDI copies the image to the client area; the window keeps it so WM_PAINT can draw it again without the app.
    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height) => PresentCore(bgra, width, height, false, default);

    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height, ReadOnlySpan<PixelRect> dirty) => PresentCore(bgra, width, height, true, dirty);

    // A partial present copies and blits only the rectangles named. A layered (transparent) window shows exactly the bitmap handed to
    // UpdateLayeredWindow, so it takes the whole picture each time.
    private void PresentCore(ReadOnlySpan<byte> bgra, int width, int height, bool partial, ReadOnlySpan<PixelRect> dirty)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The image must have a positive size.");
        }

        var length = checked(width * height * 4);
        if (bgra.Length < length)
        {
            throw new ArgumentOutOfRangeException(nameof(bgra), "The pixel data is shorter than width x height x 4.");
        }

        if (IsClosed)
        {
            return;
        }

        var whole = !partial || _transparent || _pixels is null || _pixels.Length != length || _pixelsWidth != width || _pixelsHeight != height;
        if (_pixels is null || _pixels.Length != length)
        {
            _pixels = new byte[length];
        }

        _pixelsWidth = width;
        _pixelsHeight = height;
        if (whole)
        {
            bgra[..length].CopyTo(_pixels);
            PixelBytesCopied += length;
            if (_transparent)
            {
                UpdateLayered();
                return;
            }
        }

        var hdc = Win32Native.GetDC(_hwnd);
        if (hdc == 0)
        {
            return;
        }

        if (whole)
        {
            DrawPixels(hdc, PixelRect.Full(width, height));
        }
        else
        {
            foreach (var r in dirty)
            {
                var area = r.Clip(width, height);
                PixelBytesCopied += PixelRect.CopyArea(bgra, _pixels, width, area);
                DrawPixels(hdc, area);
            }
        }

        _ = Win32Native.ReleaseDC(_hwnd, hdc);
    }

    // A layered window shows exactly the bitmap given to UpdateLayeredWindow: a 32-bit DIB of premultiplied pixels blended with
    // AC_SRC_ALPHA. Fully clear pixels let the mouse through to what is behind (Microsoft Learn, "Layered Windows").
    private void UpdateLayered()
    {
        if (_pixels is null || IsClosed)
        {
            return;
        }

        var screen = Win32Native.GetDC(0);
        var memory = Win32Native.CreateCompatibleDC(screen);
        var header = new OnePlatform.Shell.ShellNative.BitmapInfoHeader
        {
            Size = (uint)sizeof(OnePlatform.Shell.ShellNative.BitmapInfoHeader),
            Width = _pixelsWidth,
            Height = -_pixelsHeight,
            Planes = 1,
            BitCount = 32,
        };
        byte* bits = null;
        var dib = Win32Native.CreateDIBSection(screen, &header, 0, &bits, 0, 0);
        if (dib != 0 && bits != null)
        {
            _pixels.CopyTo(new Span<byte>(bits, _pixels.Length));
            var old = Win32Native.SelectObject(memory, dib);
            var size = new Win32Native.Point { X = _pixelsWidth, Y = _pixelsHeight };
            var source = default(Win32Native.Point);
            var blend = new Win32Native.BlendFunction { BlendOp = 0 /* AC_SRC_OVER */, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            Win32Native.Rect now;
            Win32Native.GetWindowRect(_hwnd, &now);
            // Only a window of the picture's size takes it whole; any other size keeps the window's own and clips the picture.
            var exact = now.Right - now.Left == _pixelsWidth && now.Bottom - now.Top == _pixelsHeight;
            _ = Win32Native.UpdateLayeredWindow(_hwnd, screen, null, exact ? &size : null, memory, &source, 0, &blend, 2 /* ULW_ALPHA */);
            _ = Win32Native.SelectObject(memory, old);
        }

        if (dib != 0)
        {
            _ = Win32Native.DeleteObject(dib);
        }

        _ = Win32Native.DeleteDC(memory);
        _ = Win32Native.ReleaseDC(0, screen);
    }

    private void DrawPixels(nint hdc) => DrawPixels(hdc, PixelRect.Full(_pixelsWidth, _pixelsHeight));

    // The rows of the area are handed over as a short top-down picture of the full width, so the source origin is plain (area.X, 0) and no
    // bottom-up arithmetic is involved.
    private void DrawPixels(nint hdc, PixelRect area)
    {
        if (_pixels is null || _transparent || area.IsEmpty)
        {
            return;
        }

        var info = new OnePlatform.Shell.ShellNative.BitmapInfoHeader
        {
            Size = (uint)sizeof(OnePlatform.Shell.ShellNative.BitmapInfoHeader),
            Width = _pixelsWidth,
            Height = -area.Height, // negative: the first row is the top one
            Planes = 1,
            BitCount = 32,
        };
        fixed (byte* bits = &_pixels[area.Y * _pixelsWidth * 4])
        {
            _ = Win32Native.SetDIBitsToDevice(hdc, area.X, area.Y, (uint)area.Width, (uint)area.Height, area.X, 0, 0, (uint)area.Height, bits, &info, 0);
        }
    }

    private void Paint()
    {
        Win32Native.PaintStruct ps;
        var hdc = Win32Native.BeginPaint(_hwnd, &ps);
        if (hdc != 0)
        {
            if (_pixels is not null)
            {
                DrawPixels(hdc);
            }
            else
            {
                FillClient(hdc);
            }
        }

        _ = Win32Native.EndPaint(_hwnd, &ps);
    }

    private void FillClient(nint hdc)
    {
        Win32Native.Rect client;
        Win32Native.GetClientRect(_hwnd, &client);

        // COLORREF is 0x00BBGGRR; the colour given is 0xAARRGGBB.
        var colorRef = ((_solid & 0xFF) << 16) | (_solid & 0xFF00) | ((_solid >> 16) & 0xFF);
        var brush = Win32Native.CreateSolidBrush(colorRef);
        _ = Win32Native.FillRect(hdc, &client, brush);
        _ = Win32Native.DeleteObject(brush);
    }

    // Moves the input method's windows beside the caret and switches it on or off for this window.
    private protected override void ApplyTextInput()
    {
        if (!TextInputActive)
        {
            _ = Win32Native.ImmAssociateContextEx(_hwnd, 0, 0);
            return;
        }

        _ = Win32Native.ImmAssociateContextEx(_hwnd, 0, Win32Native.IaceDefault);
        var himc = Win32Native.ImmGetContext(_hwnd);
        if (himc == 0)
        {
            return;
        }

        var (x, y, _, h) = TextInputArea;
        var composition = new Win32Native.CompositionForm { Style = Win32Native.CfsPoint, CurrentPos = new Win32Native.Point { X = x, Y = y } };
        _ = Win32Native.ImmSetCompositionWindow(himc, &composition);
        var candidate = new Win32Native.CandidateForm { Index = 0, Style = Win32Native.CfsCandidatePos, CurrentPos = new Win32Native.Point { X = x, Y = y + h } };
        _ = Win32Native.ImmSetCandidateWindow(himc, &candidate);
        _ = Win32Native.ImmReleaseContext(_hwnd, himc);
    }

    /// <summary>A popup with a grab loses it: the application was deactivated. The app hears <see cref="PlatformEventKind.PopupDismissed"/> and the popup closes.</summary>
    internal void Dismiss()
    {
        if (IsClosed)
        {
            return;
        }

        App.Post(new PlatformEvent { Kind = PlatformEventKind.PopupDismissed, WindowId = Id });
        Close();
    }

    private UiaBridge? _uia;

    /// <summary>The UI Automation bridge, once the window's accessibility has been used.</summary>
    internal UiaBridge? Uia => _uia;

    private protected override OnePlatform.Accessibility.IAccessibilityPlatform? CreateAccessibilityPlatform(OnePlatform.Accessibility.WindowAccessibility owner) =>
        _uia = new UiaBridge(owner, _hwnd);

    private protected override void DestroyNative()
    {
        _uia = null;
        // Windows destroys the windows a window owns with it; they are closed first so the application hears of each.
        foreach (var child in _children.ToArray())
        {
            child.Close();
        }

        _owner?._children.Remove(this);
        if (_grabbed)
        {
            _grabbed = false;
            _b.Grabs.Remove(this);
        }

        if (CursorLocked)
        {
            SetCursorLocked(false);
        }

        if (Win32Native.GetCapture() == _hwnd)
        {
            _ = Win32Native.ReleaseCapture();
        }

        ReleaseDropTarget();
        Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GwlpUserData, 0);
        Win32Native.DestroyWindow(_hwnd);
        if (_handle.IsAllocated)
        {
            _handle.Free();
        }
    }

    // Touch contacts arrive as WM_POINTER messages (Microsoft Learn, "Touch Input"). Mouse and pen pointers are left to the default
    // procedure, which turns them into mouse messages. A touch is handled here and not passed on, so the system does not also
    // synthesize mouse messages from it: the platform layer makes the pointer edges itself (PlatformOptions.TouchEmulatesPointer).
    private readonly Dictionary<uint, int> _contacts = [];

    private bool OnTouchMessage(uint message, uint pointerId)
    {
        uint type = 0;
        if (Win32Native.GetPointerType(pointerId, &type) == 0 || type != Win32Native.PtTouch)
        {
            return false;
        }

        if (message == Win32Native.WmPointerCaptureChanged)
        {
            // The contact was taken away (another window captured it, or the window is going): the finger's story ends here.
            if (_contacts.Remove(pointerId, out var lost))
            {
                App.Post(new PlatformEvent { Kind = PlatformEventKind.TouchCancel, WindowId = Id, TouchId = lost, PointerType = PointerKind.Touch });
            }

            return true;
        }

        var info = new Win32Native.PointerInfo();
        if (Win32Native.GetPointerInfo(pointerId, &info) == 0)
        {
            return true;
        }

        var at = info.PixelLocation;
        Win32Native.ScreenToClient(_hwnd, &at);
        PlatformEventKind kind;
        int id;
        if (message == Win32Native.WmPointerDown)
        {
            // A finger is a small number, reused after it lifts, as PlatformEvent.TouchId defines.
            id = 0;
            while (_contacts.ContainsValue(id))
            {
                id++;
            }

            _contacts[pointerId] = id;
            kind = PlatformEventKind.TouchDown;
        }
        else if (!_contacts.TryGetValue(pointerId, out id))
        {
            return true;
        }
        else if (message == Win32Native.WmPointerUp)
        {
            _contacts.Remove(pointerId);
            kind = PlatformEventKind.TouchUp;
        }
        else
        {
            kind = PlatformEventKind.TouchMove;
        }

        App.Post(new PlatformEvent
        {
            Kind = kind,
            WindowId = Id,
            TouchId = id,
            X = at.X,
            Y = at.Y,
            Pressure = kind == PlatformEventKind.TouchUp ? 0f : 1f,
            PointerType = PointerKind.Touch,
        });
        return true;
    }

    private static bool Down(int vk) => (Win32Native.GetKeyState(vk) & 0x8000) != 0;

    private void ReadRawMouse(nint lParam)
    {
        uint size = 0;
        const uint headerSize = 24;
        if (Win32Native.GetRawInputData(lParam, Win32Native.RidInput, null, &size, headerSize) != 0 || size == 0 || size > 1024)
        {
            return;
        }

        Span<byte> buffer = stackalloc byte[(int)size];
        fixed (byte* p = buffer)
        {
            if (Win32Native.GetRawInputData(lParam, Win32Native.RidInput, p, &size, headerSize) != size)
            {
                return;
            }
        }

        if (Win32Translator.TryReadRawMouseDelta(buffer, out var dx, out var dy) && (dx != 0 || dy != 0))
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerRelativeMotion, WindowId = Id, DeltaX = dx, DeltaY = dy });
        }
    }
}
