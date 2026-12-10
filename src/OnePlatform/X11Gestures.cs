using System.Runtime.InteropServices;

namespace OnePlatform;

// Touchpad gestures on X11 from XInput 2.4 (the X Input Extension 2.4 protocol: XI_GesturePinch* and XI_GestureSwipe*). The server only
// sends them to clients that asked for version 2.4 and selected the events on a window. Hold gestures do not exist in the protocol.
internal sealed unsafe partial class X11Backend
{
    private const int GenericEvent = 35;
    private const int XiGesturePinchBegin = 27, XiGesturePinchEnd = 29, XiGestureSwipeBegin = 30, XiGestureSwipeEnd = 32;
    private const int XiAllMasterDevices = 1;

    // The major opcode of the XInputExtension, and 2.4 negotiated; -1 until the server says it has the extension at that version.
    private int _xiOpcode = -1;
    private GestureStream? _pinch, _swipe;

    /// <summary>What the server can deliver: pinch and swipe when XInput 2.4 was negotiated.</summary>
    internal GestureSupport TouchpadGestures => _xiOpcode >= 0 ? GestureSupport.Pinch | GestureSupport.Swipe : GestureSupport.None;

    private void InitGestures()
    {
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_X11_GESTURES") == "off")
        {
            return;
        }

        try
        {
            int opcode, firstEvent, firstError;
            if (XInput2.QueryExtension(_display, "XInputExtension"u8, &opcode, &firstEvent, &firstError) == 0)
            {
                return;
            }

            int major = 2, minor = 4;
            if (XInput2.QueryVersion(_display, &major, &minor) != 0 || major < 2 || (major == 2 && minor < 4))
            {
                return;
            }

            _xiOpcode = opcode;
            _pinch = new GestureStream(App, GestureKind.Pinch);
            _swipe = new GestureStream(App, GestureKind.Swipe);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // No libXi: no gestures, and the windows say so through TouchpadGestures.
        }
    }

    // Asks for the gesture events of the master pointers on one window.
    private void SelectGestures(nuint window)
    {
        if (_xiOpcode < 0)
        {
            return;
        }

        // The mask is one bit per event type, little end first: types 27 to 32 are bits 3 to 8 of the fourth and fifth bytes.
        var mask = stackalloc byte[5];
        for (var type = XiGesturePinchBegin; type <= XiGestureSwipeEnd; type++)
        {
            mask[type >> 3] |= (byte)(1 << (type & 7));
        }

        var selection = new XInput2.EventMask { DeviceId = XiAllMasterDevices, MaskLength = 5, Mask = mask };
        _ = XInput2.SelectEvents(_display, window, &selection, 1);
    }

    // True when the event was ours (a generic event of the input extension), handled or not.
    private bool HandleGenericEvent(Xlib.XEvent* e)
    {
        if (e->Type != GenericEvent || _xiOpcode < 0 || Xlib.At<int>(e, 32) != _xiOpcode)
        {
            return false;
        }

        if (XInput2.GetEventData(_display, e) == 0)
        {
            return true;
        }

        try
        {
            var data = Xlib.At<nint>(e, 48);
            var evtype = Xlib.At<int>(e, 36);
            if (data != 0 && evtype is >= XiGesturePinchBegin and <= XiGestureSwipeEnd && X11GestureEvent.TryDecode((byte*)data, evtype, out var g)
                && _windows.TryGetValue(g.Window, out var w))
            {
                Apply(g, w.Id);
            }
        }
        finally
        {
            XInput2.FreeEventData(_display, e);
        }

        return true;
    }

    private void Apply(in X11GestureEvent g, int windowId)
    {
        var stream = g.Kind == GestureKind.Pinch ? _pinch! : _swipe!;
        var mods = ModifiersFromState((uint)g.State);
        switch (g.Phase)
        {
            case GesturePhase.Begin:
                stream.Begin(windowId, g.Fingers, mods);
                break;
            case GesturePhase.Update:
                if (g.Kind == GestureKind.Pinch)
                {
                    stream.Scale = g.Scale > 0 && double.IsFinite(g.Scale) ? (float)g.Scale : stream.Scale;
                    stream.Rotation += double.IsFinite(g.Angle) ? (float)g.Angle : 0f;
                }

                stream.Update((float)g.DeltaX, (float)g.DeltaY, mods);
                break;
            default:
                stream.End(g.Phase == GesturePhase.Cancel, mods);
                break;
        }
    }

    private static unsafe partial class XInput2
    {
        private const string Lib = "libXi.so.6";

        [StructLayout(LayoutKind.Sequential)]
        public struct EventMask
        {
            public int DeviceId;
            public int MaskLength;
            public byte* Mask;
        }

        [LibraryImport("libX11.so.6", EntryPoint = "XQueryExtension")]
        public static partial int QueryExtension(nint display, ReadOnlySpan<byte> name, int* opcode, int* firstEvent, int* firstError);

        [LibraryImport(Lib, EntryPoint = "XIQueryVersion")]
        public static partial int QueryVersion(nint display, int* major, int* minor);

        [LibraryImport(Lib, EntryPoint = "XISelectEvents")]
        public static partial int SelectEvents(nint display, nuint window, EventMask* masks, int count);

        [LibraryImport("libX11.so.6", EntryPoint = "XGetEventData")]
        public static partial int GetEventData(nint display, Xlib.XEvent* cookie);

        [LibraryImport("libX11.so.6", EntryPoint = "XFreeEventData")]
        public static partial void FreeEventData(nint display, Xlib.XEvent* cookie);
    }
}

/// <summary>One XInput 2.4 gesture event, read from the client-side structs XIGesturePinchEvent and XIGestureSwipeEvent (64-bit layout).</summary>
internal readonly record struct X11GestureEvent(
    GestureKind Kind, GesturePhase Phase, nuint Window, double X, double Y, double DeltaX, double DeltaY, double Scale, double Angle, int Fingers, int State)
{
    /// <summary>
    /// Reads one event. <paramref name="data"/> is the cookie's data pointer: at least 176 bytes for a pinch, 160 for a swipe. Returns false for a type
    /// that is not a gesture. A cancelled end has the flag bit 0 set. Values are taken as they are; the caller checks them for finiteness.
    /// </summary>
    public static unsafe bool TryDecode(byte* data, int evtype, out X11GestureEvent e)
    {
        e = default;
        var pinch = evtype is >= 27 and <= 29;
        var swipe = evtype is >= 30 and <= 32;
        if (!pinch && !swipe)
        {
            return false;
        }

        var phase = (evtype - (pinch ? 27 : 30)) switch { 0 => GesturePhase.Begin, 1 => GesturePhase.Update, _ => GesturePhase.End };
        var flagsAt = pinch ? 168 : 152;
        if ((phase == GesturePhase.End) && (*(int*)(data + flagsAt) & 1) != 0)
        {
            phase = GesturePhase.Cancel;
        }

        e = new X11GestureEvent(
            pinch ? GestureKind.Pinch : GestureKind.Swipe,
            phase,
            *(nuint*)(data + 72),
            *(double*)(data + 104),
            *(double*)(data + 112),
            *(double*)(data + 120),
            *(double*)(data + 128),
            pinch ? *(double*)(data + 152) : 1.0,
            pinch ? *(double*)(data + 160) : 0.0,
            *(int*)(data + 56),
            *(int*)(data + flagsAt + 4 + 12));
        return true;
    }
}
