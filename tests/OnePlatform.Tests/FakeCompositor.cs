using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.Tests;

internal static unsafe partial class WlServer
{
    private const string Lib = "libwayland-server.so.0";

    [LibraryImport(Lib, EntryPoint = "wl_display_create")]
    public static partial nint DisplayCreate();

    [LibraryImport(Lib, EntryPoint = "wl_display_destroy")]
    public static partial void DisplayDestroy(nint display);

    [LibraryImport(Lib, EntryPoint = "wl_display_destroy_clients")]
    public static partial void DisplayDestroyClients(nint display);

    [LibraryImport(Lib, EntryPoint = "wl_display_get_event_loop")]
    public static partial nint DisplayGetEventLoop(nint display);

    [LibraryImport(Lib, EntryPoint = "wl_display_add_socket_fd")]
    public static partial int DisplayAddSocketFd(nint display, int fd);

    [LibraryImport(Lib, EntryPoint = "wl_display_flush_clients")]
    public static partial void DisplayFlushClients(nint display);

    [LibraryImport(Lib, EntryPoint = "wl_event_loop_dispatch")]
    public static partial int EventLoopDispatch(nint loop, int timeout);

    [LibraryImport(Lib, EntryPoint = "wl_global_create")]
    public static partial nint GlobalCreate(nint display, nint @interface, int version, void* data, delegate* unmanaged<nint, void*, uint, uint, void> bind);

    [LibraryImport(Lib, EntryPoint = "wl_resource_create")]
    public static partial nint ResourceCreate(nint client, nint @interface, int version, uint id);

    [LibraryImport(Lib, EntryPoint = "wl_resource_set_dispatcher")]
    public static partial void ResourceSetDispatcher(nint resource, delegate* unmanaged<void*, void*, uint, void*, ulong*, int> dispatcher, void* implementation, void* data, void* destroy);

    [LibraryImport(Lib, EntryPoint = "wl_resource_destroy")]
    public static partial void ResourceDestroy(nint resource);

    [LibraryImport(Lib, EntryPoint = "wl_resource_get_client")]
    public static partial nint ResourceGetClient(nint resource);

    [LibraryImport(Lib, EntryPoint = "wl_resource_get_version")]
    public static partial int ResourceGetVersion(nint resource);

    [LibraryImport(Lib, EntryPoint = "wl_resource_post_event_array")]
    public static partial void ResourcePostEventArray(nint resource, uint opcode, ulong* args);
}

internal static unsafe partial class XkbText
{
    [LibraryImport("libxkbcommon.so.0", EntryPoint = "xkb_keymap_get_as_string")]
    public static partial byte* KeymapGetAsString(nint keymap, int format);
}

/// <summary>
/// A minimal Wayland compositor for tests, built on libwayland-server: just enough of wl_compositor, xdg-shell and wl_seat to host one
/// window and send it exact pointer and keyboard events on the real wire protocol. Weston's headless backend has no input devices.
/// </summary>
internal sealed unsafe partial class FakeCompositor : IDisposable
{
    private const int F_DUPFD_CLOEXEC = 1030;

    [LibraryImport("libc", EntryPoint = "fcntl")]
    internal static partial int Fcntl(int fd, int command, int argument);

    private readonly nint _display;
    private readonly nint _loop;
    private readonly Socket _listener;
    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _work = new();
    private volatile bool _stop;
    private uint _serial = 100;

    private nint _surface, _pointer, _keyboard, _toplevel, _xdgSurface;

    // Clipboard: every data device, the sources clients created (with the types they offer) and the one that is the current selection.
    private readonly List<nint> _dataDevices = [];
    private readonly Dictionary<nint, List<string>> _sourceMimes = [];
    private readonly Dictionary<nint, nint> _offerSource = [];
    private nint _selectionSource;

    // Text input: the text-input object of the first client that asked, and what it has sent us.
    private nint _textInput;
    private uint _textInputSerial;
    private readonly ConcurrentQueue<string> _textInputLog = new();
    private bool _toplevelReady;

    // Pointer cursor: what the client asked for through cursor-shape-v1 or wl_pointer.set_cursor, oldest first.
    private readonly ConcurrentQueue<string> _cursorLog = new();
    private nint _previousSurface;
    private readonly Dictionary<nint, string> _bufferSizes = [];
    private readonly Dictionary<nint, nint> _attached = [];
    private readonly Dictionary<nint, int> _surfaceScale = [];

    /// <param name="socketPath">Where to listen.</param>
    /// <param name="cursorShape">Offer wp_cursor_shape_manager_v1, as KDE and GNOME do; without it a client draws its own cursor.</param>
    /// <param name="shm">Offer wl_shm.</param>
    /// <param name="gestures">Offer zwp_pointer_gestures_v1 at this version (1 to 3); 0 leaves it out.</param>
    public FakeCompositor(string socketPath, bool cursorShape = false, bool shm = false, int gestures = 0)
    {
        SocketPath = socketPath;
        _display = WlServer.DisplayCreate();
        _loop = WlServer.DisplayGetEventLoop(_display);
        File.Delete(socketPath);
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        _listener.Listen(8);

        // The display closes the descriptor it is given in wl_display_destroy, so it gets a copy of its own. Handing it the socket's number
        // would leave two owners, and the second close would hit whatever another thread had been given that number for in between.
        var given = Fcntl((int)_listener.SafeHandle.DangerousGetHandle(), F_DUPFD_CLOEXEC, 0);
        if (given < 0 || WlServer.DisplayAddSocketFd(_display, given) != 0)
        {
            throw new InvalidOperationException("the compositor would not take the listening socket");
        }

        ListenerDescriptor = given;

        Global(WlCompositor.Name, 4);
        Global(XdgWmBase.Name, 5);
        Global(WlSeat.Name, 7);
        Global(WlDataDeviceManager.Name, 3);
        Global(ZwpTextInputManagerV3.Name, 1);
        if (cursorShape)
        {
            Global(WpCursorShapeManagerV1.Name, 1);
        }

        if (gestures > 0)
        {
            Global(ZwpPointerGesturesV1.Name, gestures);
        }

        if (shm)
        {
            Global(WlShm.Name, 1);
        }

        _thread = new Thread(Loop) { IsBackground = true, Name = "fake-compositor" };
        _thread.Start();
    }

    public string SocketPath { get; }

    /// <summary>The number of the listening descriptor that the display owns and closes when it is destroyed.</summary>
    internal int ListenerDescriptor { get; }

    /// <summary>Called by <see cref="Dispose"/> once the display has closed its descriptors, whose numbers are then free for reuse.</summary>
    internal Action? DisplayDestroyed { get; set; }

    /// <summary>Runs <paramref name="action"/> on the compositor thread and waits for it.</summary>
    public void Run(Action action)
    {
        using var done = new ManualResetEventSlim();
        Exception? error = null;
        _work.Enqueue(() =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait(5000);
        if (error is not null)
        {
            throw new InvalidOperationException("compositor action failed", error);
        }
    }

    public bool WaitForWindow(int milliseconds)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end)
        {
            if (_toplevelReady && _pointer != 0 && _keyboard != 0)
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return false;
    }

    // Event senders: call them through Run.
    public void KeyboardEnter() => Post(_keyboard, WlKeyboard.Event.Enter, [Serial(), (ulong)_surface, (ulong)EmptyArray()]);

    public void PointerEnter(double x, double y)
    {
        LastEnterSerial = (uint)Serial();
        Post(_pointer, WlPointer.Event.Enter, [LastEnterSerial, (ulong)_surface, Fixed(x), Fixed(y)]);
    }

    public void PointerLeave() => Post(_pointer, WlPointer.Event.Leave, [Serial(), (ulong)_surface]);

    public void PointerMotion(double x, double y) => Post(_pointer, WlPointer.Event.Motion, [Tick(), Fixed(x), Fixed(y)]);

    public void PointerButton(uint button, bool down) => Post(_pointer, WlPointer.Event.Button, [Serial(), Tick(), button, down ? 1UL : 0UL]);

    public void PointerAxisDiscrete(bool vertical, int notches) =>
        Post(_pointer, WlPointer.Event.AxisDiscrete, [vertical ? 0UL : 1UL, (uint)notches]);

    // Touchpad gestures: the objects the client made from zwp_pointer_gestures_v1, and the senders for them. Surface is the window.
    private nint _swipeGesture, _pinchGesture, _holdGesture;

    public bool HasGestureObjects => _swipeGesture != 0 && _pinchGesture != 0;

    public bool HasHoldObject => _holdGesture != 0;

    public void SwipeBegin(uint fingers) => Post(_swipeGesture, ZwpPointerGestureSwipeV1.Event.Begin, [Serial(), Tick(), (ulong)_surface, fingers]);

    public void SwipeUpdate(double dx, double dy) => Post(_swipeGesture, ZwpPointerGestureSwipeV1.Event.Update, [Tick(), Fixed(dx), Fixed(dy)]);

    public void SwipeEnd(bool cancelled) => Post(_swipeGesture, ZwpPointerGestureSwipeV1.Event.End, [Serial(), Tick(), cancelled ? 1UL : 0UL]);

    public void PinchBegin(uint fingers) => Post(_pinchGesture, ZwpPointerGesturePinchV1.Event.Begin, [Serial(), Tick(), (ulong)_surface, fingers]);

    public void PinchUpdate(double dx, double dy, double scale, double rotation) =>
        Post(_pinchGesture, ZwpPointerGesturePinchV1.Event.Update, [Tick(), Fixed(dx), Fixed(dy), Fixed(scale), Fixed(rotation)]);

    public void PinchEnd(bool cancelled) => Post(_pinchGesture, ZwpPointerGesturePinchV1.Event.End, [Serial(), Tick(), cancelled ? 1UL : 0UL]);

    public void HoldBegin(uint fingers) => Post(_holdGesture, ZwpPointerGestureHoldV1.Event.Begin, [Serial(), Tick(), (ulong)_surface, fingers]);

    public void HoldEnd(bool cancelled) => Post(_holdGesture, ZwpPointerGestureHoldV1.Event.End, [Serial(), Tick(), cancelled ? 1UL : 0UL]);

    public void Key(uint evdevCode, bool down) => Post(_keyboard, WlKeyboard.Event.Key, [Serial(), Tick(), evdevCode, down ? 1UL : 0UL]);

    public void Modifiers(uint depressed) => Post(_keyboard, WlKeyboard.Event.Modifiers, [Serial(), depressed, 0, 0, 0]);

    /// <summary>The requests the client made on its text-input object, oldest first: enable, disable, commit, content-type and cursor-rectangle lines.</summary>
    public string[] TextInputLog() => [.. _textInputLog];

    /// <summary>
    /// The pointer-cursor requests the client made, oldest first: <c>shape N</c> (cursor-shape-v1, N the protocol's shape number),
    /// <c>set_cursor none</c>, <c>set_cursor picture WxH scale S hot X,Y</c> (a client-drawn picture), each with the serial of the enter.
    /// </summary>
    public string[] CursorLog() => [.. _cursorLog];

    /// <summary>The serial the last <see cref="PointerEnter"/> carried.</summary>
    public uint LastEnterSerial { get; private set; }

    public void TextInputEnter() => Post(_textInput, ZwpTextInputV3.Event.Enter, [(ulong)_surface]);

    public void TextInputLeave() => Post(_textInput, ZwpTextInputV3.Event.Leave, [(ulong)_surface]);

    /// <summary>Sends one batch the way an input method does: optional pre-edit, optional commit, then done.</summary>
    public void TextInputBatch(string? preedit, int begin, int end, string? commit)
    {
        if (preedit is not null)
        {
            Post(_textInput, ZwpTextInputV3.Event.PreeditString, [(ulong)Utf8(preedit), (ulong)(uint)begin, (ulong)(uint)end]);
        }

        if (commit is not null)
        {
            Post(_textInput, ZwpTextInputV3.Event.CommitString, [(ulong)Utf8(commit)]);
        }

        Post(_textInput, ZwpTextInputV3.Event.Done, [++_textInputSerial]);
    }

    private static nint Utf8(string text) => Marshal.StringToCoTaskMemUTF8(text);

    /// <summary>Sends the window a configure (any size) with the activated state or without it, then the surface configure that applies it.</summary>
    public void ConfigureToplevel(bool activated)
    {
        var states = (uint*)NativeMemory.AllocZeroed(4);
        states[0] = XdgToplevel.StateEnum.Activated;
        var array = (nint*)NativeMemory.AllocZeroed(24);
        array[0] = activated ? 4 : 0;
        array[1] = 4;
        array[2] = (nint)states;
        Post(_toplevel, XdgToplevel.Event.Configure, [0, 0, (ulong)array]);
        Post(_xdgSurface, XdgSurface.Event.Configure, [Serial()]);
        NativeMemory.Free(states);
        NativeMemory.Free(array);
    }

    /// <summary>Announces which window-management requests this compositor honours (xdg_toplevel.wm_capabilities).</summary>
    public void SendWmCapabilities(params uint[] capabilities)
    {
        var data = (uint*)NativeMemory.AllocZeroed((nuint)Math.Max(4, capabilities.Length * 4));
        for (var i = 0; i < capabilities.Length; i++)
        {
            data[i] = capabilities[i];
        }

        var array = (nint*)NativeMemory.AllocZeroed(24);
        array[0] = capabilities.Length * 4;
        array[1] = capabilities.Length * 4;
        array[2] = (nint)data;
        Post(_toplevel, XdgToplevel.Event.WmCapabilities, [(ulong)array]);
        NativeMemory.Free(data);
        NativeMemory.Free(array);
    }

    /// <summary>How many xdg_toplevel.set_minimized requests have arrived.</summary>
    public int MinimizeRequests => _minimizeRequests;

    private int _minimizeRequests;

    public void CloseToplevel() => Post(_toplevel, XdgToplevel.Event.Close, []);

    public void Dispose()
    {
        _stop = true;
        _thread.Join(2000);
        WlServer.DisplayDestroyClients(_display);
        WlServer.DisplayDestroy(_display);
        DisplayDestroyed?.Invoke();
        _listener.Dispose();
        File.Delete(SocketPath);
    }

    private static ulong Fixed(double v) => (uint)(int)Math.Round(v * 256);

    private ulong Serial() => ++_serial;

    private static ulong Tick() => (uint)Environment.TickCount;

    // An empty wl_array { size, alloc, data } that stays valid for the process lifetime.
    private static nint EmptyArray() => s_emptyArray;

    private static readonly nint s_emptyArray = (nint)NativeMemory.AllocZeroed(24);

    private void Loop()
    {
        while (!_stop)
        {
            while (_work.TryDequeue(out var a))
            {
                a();
            }

            _ = WlServer.EventLoopDispatch(_loop, 10);
            WlServer.DisplayFlushClients(_display);
        }
    }

    private static void Post(nint resource, int opcode, ReadOnlySpan<ulong> args)
    {
        Span<ulong> copy = stackalloc ulong[Math.Max(1, args.Length)];
        args.CopyTo(copy);
        fixed (ulong* p = copy)
        {
            WlServer.ResourcePostEventArray(resource, (uint)opcode, p);
        }
    }

    private sealed class Obj(FakeCompositor owner, string iface, nint resource)
    {
        public FakeCompositor Owner { get; } = owner;

        public string Iface { get; } = iface;

        public nint Resource { get; set; } = resource;
    }

    private sealed class GlobalData(FakeCompositor owner, string iface)
    {
        public FakeCompositor Owner { get; } = owner;

        public string Iface { get; } = iface;
    }

    private void Global(string iface, int version)
    {
        var handle = GCHandle.Alloc(new GlobalData(this, iface));
        WlServer.GlobalCreate(_display, WlInterfaces.Get(iface), version, (void*)GCHandle.ToIntPtr(handle), &OnBind);
    }

    [UnmanagedCallersOnly]
    private static void OnBind(nint client, void* data, uint version, uint id)
    {
        var g = (GlobalData)GCHandle.FromIntPtr((nint)data).Target!;
        var o = g.Owner.NewResource(client, g.Iface, (int)version, id);
        if (g.Iface == WlSeat.Name)
        {
            // Pointer and keyboard.
            Post(o.Resource, WlSeat.Event.Capabilities, [3]);
        }
    }

    private Obj NewResource(nint client, string iface, int version, uint id)
    {
        var resource = WlServer.ResourceCreate(client, WlInterfaces.Get(iface), version, id);
        var obj = new Obj(this, iface, resource);
        var handle = GCHandle.Alloc(obj);
        WlServer.ResourceSetDispatcher(resource, &OnRequest, (void*)GCHandle.ToIntPtr(handle), null, null);
        return obj;
    }

    [UnmanagedCallersOnly]
    private static int OnRequest(void* implementation, void* resource, uint opcode, void* message, ulong* args)
    {
        var o = (Obj)GCHandle.FromIntPtr((nint)implementation).Target!;
        o.Owner.Handle(o, (int)opcode, args);
        return 0;
    }

    private void Handle(Obj o, int opcode, ulong* args)
    {
        var client = WlServer.ResourceGetClient(o.Resource);
        var version = WlServer.ResourceGetVersion(o.Resource);
        switch (o.Iface)
        {
            case WlCompositor.Name when opcode == WlCompositor.Request.CreateSurface:
                var surface = NewResource(client, WlSurface.Name, version, (uint)args[0]);
                _previousSurface = _surface;
                _surface = surface.Resource;
                break;
            case WpCursorShapeManagerV1.Name when opcode == WpCursorShapeManagerV1.Request.GetPointer:
                NewResource(client, WpCursorShapeDeviceV1.Name, version, (uint)args[0]);
                break;
            case WpCursorShapeDeviceV1.Name when opcode == WpCursorShapeDeviceV1.Request.SetShape:
                _cursorLog.Enqueue($"shape {(uint)args[1]} serial {(uint)args[0]}");
                break;
            case WlShm.Name when opcode == WlShm.Request.CreatePool:
                NewResource(client, WlShmPool.Name, version, (uint)args[0]);
                break;
            case WlShmPool.Name when opcode == WlShmPool.Request.CreateBuffer:
                var buffer = NewResource(client, WlBuffer.Name, version, (uint)args[0]);
                _bufferSizes[buffer.Resource] = $"{(int)args[2]}x{(int)args[3]}";
                break;
            case WlShmPool.Name when opcode == WlShmPool.Request.Destroy:
                WlServer.ResourceDestroy(o.Resource);
                break;
            case WlSurface.Name when opcode == WlSurface.Request.Attach:
                _attached[o.Resource] = (nint)args[0];
                break;
            case WlSurface.Name when opcode == WlSurface.Request.SetBufferScale:
                _surfaceScale[o.Resource] = (int)args[0];
                break;
            case WlPointer.Name when opcode == WlPointer.Request.SetCursor:
                var cursorSurface = (nint)args[1];
                if (cursorSurface == 0)
                {
                    _cursorLog.Enqueue($"set_cursor none serial {(uint)args[0]}");
                    break;
                }

                // The picture is a surface of its own; it is not the window, so the window stays the surface pointer events name.
                if (cursorSurface == _surface)
                {
                    _surface = _previousSurface;
                }

                var size = _attached.TryGetValue(cursorSurface, out var attached) && _bufferSizes.TryGetValue(attached, out var wh) ? wh : "?";
                _cursorLog.Enqueue($"set_cursor picture {size} scale {_surfaceScale.GetValueOrDefault(cursorSurface, 1)} hot {(int)args[2]},{(int)args[3]} serial {(uint)args[0]}");
                break;
            case XdgWmBase.Name when opcode == XdgWmBase.Request.GetXdgSurface:
                _xdgSurface = NewResource(client, XdgSurface.Name, version, (uint)args[0]).Resource;
                break;
            case XdgSurface.Name when opcode == XdgSurface.Request.GetToplevel:
                var top = NewResource(client, XdgToplevel.Name, version, (uint)args[0]);
                _toplevel = top.Resource;
                Post(top.Resource, XdgToplevel.Event.Configure, [0, 0, (ulong)EmptyArray()]);
                Post(o.Resource, XdgSurface.Event.Configure, [Serial()]);
                _toplevelReady = true;
                break;
            case ZwpPointerGesturesV1.Name when opcode == ZwpPointerGesturesV1.Request.GetSwipeGesture:
                _swipeGesture = NewResource(client, ZwpPointerGestureSwipeV1.Name, version, (uint)args[0]).Resource;
                break;
            case ZwpPointerGesturesV1.Name when opcode == ZwpPointerGesturesV1.Request.GetPinchGesture:
                _pinchGesture = NewResource(client, ZwpPointerGesturePinchV1.Name, version, (uint)args[0]).Resource;
                break;
            case ZwpPointerGesturesV1.Name when opcode == ZwpPointerGesturesV1.Request.GetHoldGesture:
                _holdGesture = NewResource(client, ZwpPointerGestureHoldV1.Name, version, (uint)args[0]).Resource;
                break;
            case WlSeat.Name when opcode == WlSeat.Request.GetPointer:
                _pointer = NewResource(client, WlPointer.Name, version, (uint)args[0]).Resource;
                break;
            case WlSeat.Name when opcode == WlSeat.Request.GetKeyboard:
                _keyboard = NewResource(client, WlKeyboard.Name, version, (uint)args[0]).Resource;
                SendKeymap(_keyboard);
                break;
            case WlDataDeviceManager.Name when opcode == WlDataDeviceManager.Request.CreateDataSource:
                _sourceMimes[NewResource(client, WlDataSource.Name, version, (uint)args[0]).Resource] = [];
                break;
            case WlDataDeviceManager.Name when opcode == WlDataDeviceManager.Request.GetDataDevice:
                var device = NewResource(client, WlDataDevice.Name, version, (uint)args[0]).Resource;
                _dataDevices.Add(device);
                SendSelection(device);
                break;
            case WlDataSource.Name when opcode == WlDataSource.Request.Offer:
                _sourceMimes[o.Resource].Add(Marshal.PtrToStringUTF8((nint)args[0])!);
                break;
            case WlDataSource.Name when opcode == WlDataSource.Request.Destroy:
                _sourceMimes.Remove(o.Resource);
                if (_selectionSource == o.Resource)
                {
                    _selectionSource = 0;
                    _dataDevices.ForEach(SendSelection);
                }

                WlServer.ResourceDestroy(o.Resource);
                break;
            case WlDataDevice.Name when opcode == WlDataDevice.Request.SetSelection:
                var source = (nint)args[0];
                if (_selectionSource != 0 && _selectionSource != source)
                {
                    Post(_selectionSource, WlDataSource.Event.Cancelled, []);
                }

                _selectionSource = source;
                _dataDevices.ForEach(SendSelection);
                break;
            case WlDataOffer.Name when opcode == WlDataOffer.Request.Receive:
                if (_offerSource.TryGetValue(o.Resource, out var from))
                {
                    Post(from, WlDataSource.Event.Send, [args[0], args[1]]);
                }

                // The descriptor that came with the request belongs to the compositor; the owner got its own copy.
                _ = Libc.Close((int)args[1]);

                break;
            case WlDataOffer.Name when opcode == WlDataOffer.Request.Destroy:
                _offerSource.Remove(o.Resource);
                WlServer.ResourceDestroy(o.Resource);
                break;
            case ZwpTextInputManagerV3.Name when opcode == ZwpTextInputManagerV3.Request.GetTextInput:
                _textInput = NewResource(client, ZwpTextInputV3.Name, version, (uint)args[0]).Resource;
                break;
            case ZwpTextInputV3.Name:
                _textInputLog.Enqueue(opcode switch
                {
                    ZwpTextInputV3.Request.Enable => "enable",
                    ZwpTextInputV3.Request.Disable => "disable",
                    ZwpTextInputV3.Request.Commit => "commit",
                    ZwpTextInputV3.Request.SetContentType => "content-type",
                    ZwpTextInputV3.Request.SetCursorRectangle => $"rect {(int)args[0]} {(int)args[1]} {(int)args[2]} {(int)args[3]}",
                    _ => "other",
                });
                break;
            case WlSurface.Name when opcode == WlSurface.Request.Destroy:
            case XdgSurface.Name when opcode == XdgSurface.Request.Destroy:
            case XdgToplevel.Name when opcode == XdgToplevel.Request.SetMinimized:
                _minimizeRequests++;
                break;
            case XdgToplevel.Name when opcode == XdgToplevel.Request.Destroy:
                WlServer.ResourceDestroy(o.Resource);
                break;
        }
    }

    // Tells a data device what the selection is: a new offer carrying the source's types, or none.
    private void SendSelection(nint device)
    {
        if (_selectionSource == 0)
        {
            Post(device, WlDataDevice.Event.Selection, [0]);
            return;
        }

        var client = WlServer.ResourceGetClient(device);
        var offer = WlServer.ResourceCreate(client, WlInterfaces.Get(WlDataOffer.Name), WlServer.ResourceGetVersion(device), 0);
        var handle = GCHandle.Alloc(new Obj(this, WlDataOffer.Name, offer));
        WlServer.ResourceSetDispatcher(offer, &OnRequest, (void*)GCHandle.ToIntPtr(handle), null, null);
        _offerSource[offer] = _selectionSource;
        Post(device, WlDataDevice.Event.DataOffer, [(ulong)offer]);
        foreach (var mime in _sourceMimes[_selectionSource])
        {
            Post(offer, WlDataOffer.Event.Offer, [(ulong)Utf8(mime)]);
        }

        Post(device, WlDataDevice.Event.Selection, [(ulong)offer]);
    }

    private static void SendKeymap(nint keyboard)
    {
        // The compositor sends its layout as keymap text in a shared-memory file; here it is the default US layout.
        var context = XkbNative.ContextNew(0);
        var keymap = XkbNative.KeymapNewFromNames(context, null, 0);
        var text = Marshal.PtrToStringUTF8((nint)XkbText.KeymapGetAsString(keymap, 1))!;
        var bytes = Encoding.UTF8.GetBytes(text + "\0");

        int fd;
        fixed (byte* name = "keymap\0"u8)
        {
            fd = Libc.MemfdCreate(name, 1);
        }

        _ = Libc.Ftruncate(fd, bytes.Length);
        var map = Libc.Mmap(null, (nuint)bytes.Length, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
        bytes.CopyTo(new Span<byte>(map, bytes.Length));
        _ = Libc.Munmap(map, (nuint)bytes.Length);

        Post(keyboard, WlKeyboard.Event.Keymap, [1, (ulong)fd, (ulong)bytes.Length]);
        Post(keyboard, WlKeyboard.Event.RepeatInfo, [0, 0]);
        _ = Libc.Close(fd);
        XkbNative.KeymapUnref(keymap);
        XkbNative.ContextUnref(context);
    }
}
