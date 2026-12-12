using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>Win32: one window class, windows driven by a message pump on the thread that created them.</summary>
internal sealed unsafe class Win32Backend : PlatformBackend
{
    private const string ClassName = "OnePlatformWindow";
    private const nint IdcArrow = 32512;

    private readonly nint _instance;

    public Win32Backend(PlatformApp app)
        : base(app)
    {
        // Per-monitor v2 awareness makes Windows report real pixels and send WM_DPICHANGED instead of scaling the window bitmap.
        Win32Native.SetProcessDpiAwarenessContext(Win32Native.DpiAwarenessPerMonitorV2);
        _instance = Win32Native.GetModuleHandle(0);
        Arrow = Win32Native.LoadCursor(0, IdcArrow);

        var wc = new Win32Native.WndClassEx
        {
            Size = (uint)sizeof(Win32Native.WndClassEx),
            WndProc = &WindowProc,
            Instance = _instance,
            Cursor = Arrow,
            ClassName = Marshal.StringToHGlobalUni(ClassName),
        };
        if (Win32Native.RegisterClassEx(&wc) == 0 && Marshal.GetLastPInvokeError() != 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
        {
            throw new PlatformException("Could not register the window class (error " + Marshal.GetLastPInvokeError() + ").");
        }
    }

    private nint _wakeEvent = Win32Native.CreateEvent(0, 0, 0, 0);

    public override void Wake()
    {
        var handle = Volatile.Read(ref _wakeEvent);
        if (handle != 0)
        {
            _ = Win32Native.SetEvent(handle);
        }
    }

    public override void Dispose()
    {
        var handle = Interlocked.Exchange(ref _wakeEvent, 0);
        if (handle != 0)
        {
            _ = Win32Native.CloseHandle(handle);
        }

        base.Dispose();
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Win32;

    internal static string WindowClassName => ClassName;

    internal nint Instance => _instance;

    internal nint Arrow { get; }

    private readonly nint[] _shapeCursors = new nint[Enum.GetValues<SystemCursor>().Length];

    /// <summary>The shared system cursor handle for a shape (never destroyed: <c>LoadCursor</c> of a predefined cursor is shared).</summary>
    internal nint CursorHandle(SystemCursor shape)
    {
        var i = (int)shape;
        if (_shapeCursors[i] == 0)
        {
            // A system without the resource (none is known) answers 0; the arrow keeps the pointer visible.
            var handle = Win32Native.LoadCursor(0, CursorMaps.Win32Resource(shape));
            _shapeCursors[i] = handle != 0 ? handle : Arrow;
        }

        return _shapeCursors[i];
    }

    internal static Exception? PendingException { get; set; }

    public override Window CreateWindow(WindowOptions options, int id) => new Win32Window(this, App, id, options);

    // A new window opens on the primary monitor (CW_USEDEFAULT) and a dialog on its parent's: the scale of that monitor.
    public override string? TransparencyUnavailable() => null;

    public override float? LogicalSizeScale(WindowOptions options)
    {
        if (options.Parent is { } parent)
        {
            return parent.Scale;
        }

        var monitor = Win32Native.MonitorFromPoint(default, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        return Win32Native.GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96f : 1f;
    }

    public override Window CreatePopup(Window parent, PopupOptions options, int id)
    {
        if (parent is not Win32Window p)
        {
            throw new ArgumentException("The parent is not a window of this application.", nameof(parent));
        }

        return new Win32Window(this, App, id, p, options);
    }

    // Popups with a grab are dismissed when the application loses the foreground (a click on the desktop or on another program), which is
    // when Windows tells every window of the application WM_ACTIVATEAPP with a false wParam. A click on one of our own windows keeps it
    // active and is the application's input.
    internal List<Win32Window> Grabs { get; } = [];

    // Accelerator tables of windows with a menu bar, by window handle; the pump offers each key message to its window's table first.
    internal Dictionary<nint, nint> Accelerators { get; } = [];

    internal void AppDeactivated()
    {
        foreach (var popup in Grabs.ToArray())
        {
            popup.Dismiss();
        }
    }

    // Work areas exclude the taskbar; the primary monitor comes first (MONITORINFOF_PRIMARY, Microsoft Learn "MONITORINFO").
    public override IReadOnlyList<ScreenRect> WorkAreas()
    {
        var found = new List<(ScreenRect Area, bool Primary)>();
        var handle = GCHandle.Alloc(found);
        try
        {
            _ = Win32Native.EnumDisplayMonitors(0, null, &MonitorFound, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        var areas = new List<ScreenRect>(found.Count);
        foreach (var (area, primary) in found)
        {
            areas.Insert(primary ? 0 : areas.Count, area);
        }

        return areas;
    }

    [UnmanagedCallersOnly]
    private static int MonitorFound(nint monitor, nint hdc, Win32Native.Rect* rect, nint data)
    {
        var info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
        Win32Native.GetMonitorInfo(monitor, &info);
        if (GCHandle.FromIntPtr(data).Target is List<(ScreenRect, bool)> list)
        {
            var w = info.Work;
            list.Add((new ScreenRect(w.Left, w.Top, w.Right - w.Left, w.Bottom - w.Top), (info.Flags & 1) != 0));
        }

        return 1;
    }

    // EnumDisplayMonitors lists the monitors in the virtual screen's pixels, the units window positions use. The scale is the monitor's
    // effective DPI over 96 (GetDpiForMonitor), and the work area leaves out the taskbar.
    public override IReadOnlyList<PlatformDisplay> Displays()
    {
        var found = new List<PlatformDisplay>();
        var handle = GCHandle.Alloc(found);
        try
        {
            _ = Win32Native.EnumDisplayMonitors(0, null, &DisplayFound, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        // The primary monitor comes first.
        var primary = found.FindIndex(static d => d.IsPrimary);
        if (primary > 0)
        {
            (found[0], found[primary]) = (found[primary], found[0]);
        }

        return found;
    }

    [UnmanagedCallersOnly]
    private static int DisplayFound(nint monitor, nint hdc, Win32Native.Rect* rect, nint data)
    {
        var info = new Win32Native.MonitorInfoEx { Info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfoEx) } };
        if (Win32Native.GetMonitorInfoEx(monitor, &info) == 0 || GCHandle.FromIntPtr(data).Target is not List<PlatformDisplay> list)
        {
            return 1;
        }

        var m = info.Info.Monitor;
        var w = info.Info.Work;
        var name = new string(info.Device);
        var scale = Win32Native.GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0 && dpiX > 0 ? Math.Clamp(dpiX / 96f, 0.25f, 16f) : 1f;
        list.Add(new PlatformDisplay(
            name.Length > 0 ? name : "Display " + (list.Count + 1),
            new ScreenRect(m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top),
            new ScreenRect(w.Left, w.Top, w.Right - w.Left, w.Bottom - w.Top),
            scale,
            (info.Info.Flags & 1 /* MONITORINFOF_PRIMARY */) != 0));
        return 1;
    }

    // CF_UNICODETEXT (Microsoft Learn, "Standard Clipboard Formats"): UTF-16 with CR LF line ends and a terminating NUL, in a movable global block.
    public override bool ClipboardAvailable => App.Windows.Count > 0;

    private nint ClipboardOwner => App.Windows.Count > 0 ? App.Windows[0].NativeHandle.Window : 0;

    // Another program may hold the clipboard open for a moment, so opening is retried briefly.
    private bool OpenClipboardWithRetry()
    {
        for (var i = 0; i < 10; i++)
        {
            if (Win32Native.OpenClipboard(ClipboardOwner) != 0)
            {
                return true;
            }

            System.Threading.Thread.Sleep(5);
        }

        return false;
    }

    public override string? ClipboardGet(ClipboardSelection selection) =>
        ClipboardGetData(selection, ClipboardFormats.Text) is { } b ? System.Text.Encoding.UTF8.GetString(b) : null;

    // The system format a media type is stored under. HTML, files and text have registered or standard ids; the rest are registered by name.
    private static uint FormatId(string mime) =>
        mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) ? Win32Native.CfUnicodeText
        : mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase) ? Win32Native.RegisterClipboardFormat("HTML Format")
        : mime.Equals(ClipboardFormats.UriList, StringComparison.OrdinalIgnoreCase) ? Win32Native.CfHdrop
        : mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase) ? Win32Native.RegisterClipboardFormat("PNG")
        : Win32Native.RegisterClipboardFormat(mime.ToLowerInvariant());

    // An image is a registered "PNG" block when the program that copied it wrote one, else a device-independent bitmap, which the system also
    // derives from every other bitmap format.
    public override bool ClipboardHas(ClipboardSelection selection, string mime) =>
        mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase)
            ? Win32Native.IsClipboardFormatAvailable(FormatId(mime)) != 0 || Win32Native.IsClipboardFormatAvailable(Win32Native.CfDibV5) != 0 || Win32Native.IsClipboardFormatAvailable(Win32Native.CfDib) != 0
            : Win32Native.IsClipboardFormatAvailable(FormatId(mime)) != 0;

    private byte[]? ClipboardGetImage()
    {
        if (ReadBlock(FormatId(ClipboardFormats.Png)) is { } png && ImageFormats.LooksLikePng(png))
        {
            return png;
        }

        foreach (var id in new[] { Win32Native.CfDibV5, Win32Native.CfDib })
        {
            if (ReadBlock(id) is { } dib && ImageFormats.TryDecodeDib(dib, out var w, out var h, out var rgba))
            {
                return ImageFormats.EncodePng(w, h, rgba);
            }
        }

        return null;
    }

    // The raw bytes of one clipboard format, or null.
    private byte[]? ReadBlock(uint id)
    {
        if (id == 0 || Win32Native.IsClipboardFormatAvailable(id) == 0 || !OpenClipboardWithRetry())
        {
            return null;
        }

        try
        {
            var handle = Win32Native.GetClipboardData(id);
            var size = handle == 0 ? 0 : Win32Native.GlobalSize(handle);
            if (size == 0 || size > (nuint)PlatformClipboard.MaxDataBytes)
            {
                return null;
            }

            var p = (byte*)Win32Native.GlobalLock(handle);
            if (p == null)
            {
                return null;
            }

            try
            {
                return new ReadOnlySpan<byte>(p, (int)size).ToArray();
            }
            finally
            {
                _ = Win32Native.GlobalUnlock(handle);
            }
        }
        finally
        {
            _ = Win32Native.CloseClipboard();
        }
    }

    public override byte[]? ClipboardGetData(ClipboardSelection selection, string mime)
    {
        if (mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase))
        {
            return ClipboardGetImage();
        }

        var id = FormatId(mime);
        if (id == 0 || Win32Native.IsClipboardFormatAvailable(id) == 0 || !OpenClipboardWithRetry())
        {
            return null;
        }

        try
        {
            var handle = Win32Native.GetClipboardData(id);
            if (handle == 0)
            {
                return null;
            }

            var size = Win32Native.GlobalSize(handle);
            // The limits are on the shared form's length, as on the other systems; a wild block is not copied at all.
            if (size > (nuint)PlatformClipboard.MaxDataBytes * 2)
            {
                return null;
            }

            var p = (byte*)Win32Native.GlobalLock(handle);
            if (p == null)
            {
                return null;
            }

            try
            {
                var block = new ReadOnlySpan<byte>(p, (int)size);
                if (id == Win32Native.CfUnicodeText)
                {
                    var chars = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(block[..(block.Length & ~1)]);
                    var nul = chars.IndexOf('\0');
                    var text = ClipboardText.FromCrLf(new string(nul >= 0 ? chars[..nul] : chars));
                    var utf8 = System.Text.Encoding.UTF8.GetBytes(text);
                    return utf8.Length > PlatformClipboard.MaxTextBytes ? null : utf8;
                }

                if (id == Win32Native.CfHdrop)
                {
                    var paths = DragUri.ParseHdrop(block);
                    return paths.Count == 0 ? null : System.Text.Encoding.UTF8.GetBytes(DragUri.FormatList(paths, []));
                }

                if (mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase))
                {
                    return DragUri.ParseHtmlFormat(block) is { } html ? System.Text.Encoding.UTF8.GetBytes(html) : null;
                }

                return block.ToArray();
            }
            finally
            {
                _ = Win32Native.GlobalUnlock(handle);
            }
        }
        finally
        {
            _ = Win32Native.CloseClipboard();
        }
    }

    public override void OpenUrl(string url) => OnePlatform.Shell.OpenUrlShell.OpenWithShellExecute(url);

    public override System.Threading.Tasks.Task<ShareResult> ShareAsync(ShareRequest request, Window? owner, System.Threading.CancellationToken cancellation)
    {
        var hwnd = (owner as Win32Window)?.NativeHandle.Window ?? 0;
        foreach (var w in App.Windows)
        {
            if (hwnd == 0 && w is Win32Window win)
            {
                hwnd = win.NativeHandle.Window;
            }
        }

        return WindowsShare.ShareAsync(hwnd, request, cancellation);
    }

    // Power: the provider is made on the application's first read of Power; windows pass it their power messages.
    internal WindowsPower? PowerWatch { get; private set; }

    internal override PowerProvider CreatePower(PlatformApp app)
    {
        var power = new WindowsPower(app);
        PowerWatch = power;
        foreach (var w in app.Windows)
        {
            if (w is Win32Window win && win.NativeHandle.Window != 0)
            {
                WindowsPower.Attach(win.NativeHandle.Window);
            }
        }

        return power;
    }

    public override bool ClipboardSet(ClipboardSelection selection, string text) =>
        ClipboardSetFormats(selection, [new ClipboardFormat(ClipboardFormats.Text, System.Text.Encoding.UTF8.GetBytes(text))]);

    // A movable global block holding the bytes; the system owns it once SetClipboardData accepts it.
    private static nint AllocBlock(ReadOnlySpan<byte> bytes)
    {
        var memory = Win32Native.GlobalAlloc(Win32Native.GmemMoveable, (nuint)bytes.Length);
        if (memory == 0)
        {
            return 0;
        }

        var p = (byte*)Win32Native.GlobalLock(memory);
        if (p == null)
        {
            _ = Win32Native.GlobalFree(memory);
            return 0;
        }

        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        _ = Win32Native.GlobalUnlock(memory);
        return memory;
    }

    public override bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats)
    {
        // Blocks are built before the clipboard is opened, so it is held only briefly.
        var blocks = new List<(uint Id, nint Memory)>();
        foreach (var f in formats)
        {
            var id = FormatId(f.Mime);
            byte[]? bytes;
            if (f.Mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase))
            {
                // The PNG keeps its transparency for programs that read it; the bitmap is for the ones that only know bitmaps. The system
                // derives CF_DIB and CF_BITMAP from CF_DIBV5.
                if (AllocBlock(f.Data) is var png && png != 0)
                {
                    blocks.Add((id, png));
                }

                if (ImageFormats.TryDecodePng(f.Data, out var w, out var h, out var rgba) && AllocBlock(ImageFormats.EncodeDibV5(w, h, rgba)) is var dibMemory && dibMemory != 0)
                {
                    blocks.Add((Win32Native.CfDibV5, dibMemory));
                }

                continue;
            }

            if (id == Win32Native.CfUnicodeText)
            {
                var wide = ClipboardText.ToCrLf(System.Text.Encoding.UTF8.GetString(f.Data));
                bytes = new byte[(wide.Length + 1) * 2];
                System.Text.Encoding.Unicode.GetBytes(wide, bytes);
            }
            else if (id == Win32Native.CfHdrop)
            {
                var files = DragUri.ParseList(f.Data).Files;
                bytes = files.Count == 0 ? null : DragUri.FormatHdrop(files);
            }
            else if (f.Mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase))
            {
                bytes = DragUri.FormatHtml(System.Text.Encoding.UTF8.GetString(f.Data));
            }
            else
            {
                bytes = f.Data;
            }

            if (id == 0 || bytes is null)
            {
                continue;
            }

            if (AllocBlock(bytes) is var memory && memory != 0)
            {
                blocks.Add((id, memory));
            }
        }

        if (blocks.Count == 0 || !OpenClipboardWithRetry())
        {
            foreach (var (_, memory) in blocks)
            {
                _ = Win32Native.GlobalFree(memory);
            }

            return false;
        }

        var any = false;
        try
        {
            _ = Win32Native.EmptyClipboard();
            foreach (var (id, memory) in blocks)
            {
                // On success the system owns the block; on failure it is still ours to free.
                if (Win32Native.SetClipboardData(id, memory) == 0)
                {
                    _ = Win32Native.GlobalFree(memory);
                }
                else
                {
                    any = true;
                }
            }

            return any;
        }
        finally
        {
            _ = Win32Native.CloseClipboard();
        }
    }

    public override void Pump(int timeoutMilliseconds)
    {
        Win32Native.Msg msg;
        if (timeoutMilliseconds > 0 && Win32Native.PeekMessage(&msg, 0, 0, 0, 0 /* PM_NOREMOVE */) == 0)
        {
            // The auto-reset event is signalled by Wake from any thread; it stays set until a wait consumes it, so a wake that came
            // before this wait is not lost.
            var wake = _wakeEvent;
            Win32Native.MsgWaitForMultipleObjects(1, &wake, 0, (uint)timeoutMilliseconds, Win32Native.QsAllInput);
        }

        while (Win32Native.PeekMessage(&msg, 0, 0, 0, Win32Native.PmRemove) != 0)
        {
            if (Accelerators.Count > 0 && Accelerators.TryGetValue(msg.Hwnd, out var table) && Shell.ShellNative.TranslateAccelerator(msg.Hwnd, table, &msg) != 0)
            {
                continue;
            }

            Win32Native.TranslateMessage(&msg);
            Win32Native.DispatchMessage(&msg);
        }

        if (PendingException is { } e)
        {
            PendingException = null;
            throw new PlatformException("A window message handler failed: " + e.Message, e);
        }
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        var data = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GwlpUserData);
        if (data != 0)
        {
            try
            {
                if (GCHandle.FromIntPtr(data).Target is Win32Window window && window.OnMessage(message, wParam, lParam, out var result))
                {
                    return result;
                }
            }
            catch (Exception e)
            {
                PendingException = e;
            }
        }

        return Win32Native.DefWindowProc(hwnd, message, wParam, lParam);
    }
}
