using System.Runtime.InteropServices;
using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

internal static class GestureText
{
    public static List<PlatformEvent> Gestures(IEnumerable<PlatformEvent> events) => events.Where(e => e.Kind == PlatformEventKind.TouchpadGesture).ToList();

    public static string Describe(PlatformEvent e) =>
        $"{e.Gesture} {e.GesturePhase} fingers={e.Fingers} scale={e.GestureScale:0.###} rot={e.GestureRotation:0.###} d={e.DeltaX:0.###},{e.DeltaY:0.###} at={e.X},{e.Y}";
}

/// <summary>The headless backend: the injector's gesture events travel the same queue as real ones, and every gesture is advertised.</summary>
public class GestureHeadlessTests
{
    [Fact]
    public void InjectedGesturesArriveWithTheirTotalsAtThePointer()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var window = app.CreateWindow();
        Assert.Equal(GestureSupport.Pinch | GestureSupport.Swipe | GestureSupport.Hold | GestureSupport.SmartMagnify, window.TouchpadGestures);

        app.Injector.PointerMove(window.Id, 120, 80);
        app.Injector.Gesture(window.Id, GestureKind.Pinch, GesturePhase.Begin);
        app.Injector.Gesture(window.Id, GestureKind.Pinch, GesturePhase.Update, scale: 1.5f, rotation: 10f);
        app.Injector.Gesture(window.Id, GestureKind.Pinch, GesturePhase.End, scale: 1.5f, rotation: 10f);

        var seen = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            seen.Add(e);
        }

        Assert.Equal(
            ["Pinch Begin fingers=2 scale=1 rot=0 d=0,0 at=120,80", "Pinch Update fingers=2 scale=1.5 rot=10 d=0,0 at=120,80", "Pinch End fingers=2 scale=1.5 rot=10 d=0,0 at=120,80"],
            GestureText.Gestures(seen).Select(GestureText.Describe));
    }
}

/// <summary>The Wayland backend against a scripted compositor that sends zwp_pointer_gestures_v1 events on the real wire protocol.</summary>
public sealed class GestureWaylandTests
{
    private static string NewSocket() => Path.Combine(Path.GetTempPath(), $"oneplatform-fake-{Environment.ProcessId}-{Guid.NewGuid():N}");

    private static (FakeCompositor Server, PlatformApp App, Window Window)? Start(int gestures)
    {
        FakeCompositor server;
        try
        {
            server = new FakeCompositor(NewSocket(), gestures: gestures);
        }
        catch (DllNotFoundException)
        {
            return null;
        }

        var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = server.SocketPath, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "wayland gestures", Width = 320, Height = 200 });
        Pump.For(app, 100);
        Assert.True(server.WaitForWindow(2000));
        server.Run(() => server.PointerEnter(40, 30));
        Pump.For(app, 100);
        return (server, app, window);
    }

    private static List<string> Drain(PlatformApp app)
    {
        return GestureText.Gestures(Pump.For(app, 100)).Select(GestureText.Describe).ToList();
    }

    [Fact]
    public void APinchCarriesScaleTotalsAndAccumulatedRotation()
    {
        var env = Start(3);
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, window) = env.Value;
        using var _ = app;
        using var __ = server;
        Assert.Equal(GestureSupport.Pinch | GestureSupport.Swipe | GestureSupport.Hold, window.TouchpadGestures);
        Assert.True(server.HasGestureObjects);

        server.Run(() =>
        {
            server.PinchBegin(2);
            server.PinchUpdate(2, -1, 1.25, 5);
            server.PinchUpdate(0, 0, 1.5, 7.5);
            server.PinchEnd(false);
        });
        Assert.Equal(
            [
                "Pinch Begin fingers=2 scale=1 rot=0 d=0,0 at=40,30",
                "Pinch Update fingers=2 scale=1.25 rot=5 d=2,-1 at=40,30",
                "Pinch Update fingers=2 scale=1.5 rot=12.5 d=0,0 at=40,30",
                "Pinch End fingers=2 scale=1.5 rot=12.5 d=0,0 at=40,30",
            ],
            Drain(app));
    }

    [Fact]
    public void ACancelledPinchSaysCancelAndAnUpdateWithoutABeginIsDropped()
    {
        var env = Start(3);
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, _) = env.Value;
        using var _ = app;
        using var __ = server;

        server.Run(() =>
        {
            server.PinchUpdate(0, 0, 2, 0);
            server.PinchBegin(2);
            server.PinchUpdate(0, 0, 0.5, 0);
            server.PinchEnd(true);
            server.PinchEnd(false);
        });
        Assert.Equal(
            ["Pinch Begin fingers=2 scale=1 rot=0 d=0,0 at=40,30", "Pinch Update fingers=2 scale=0.5 rot=0 d=0,0 at=40,30", "Pinch Cancel fingers=2 scale=0.5 rot=0 d=0,0 at=40,30"],
            Drain(app));
    }

    [Fact]
    public void SwipeAndHoldReportFingersAndMovement()
    {
        var env = Start(3);
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, _) = env.Value;
        using var _ = app;
        using var __ = server;
        Assert.True(server.HasHoldObject);

        server.Run(() =>
        {
            server.SwipeBegin(3);
            server.SwipeUpdate(-12, 4);
            server.SwipeEnd(false);
            server.HoldBegin(2);
            server.HoldEnd(true);
        });
        Assert.Equal(
            [
                "Swipe Begin fingers=3 scale=1 rot=0 d=0,0 at=40,30",
                "Swipe Update fingers=3 scale=1 rot=0 d=-12,4 at=40,30",
                "Swipe End fingers=3 scale=1 rot=0 d=0,0 at=40,30",
                "Hold Begin fingers=2 scale=1 rot=0 d=0,0 at=40,30",
                "Hold Cancel fingers=2 scale=1 rot=0 d=0,0 at=40,30",
            ],
            Drain(app));
    }

    [Fact]
    public void VersionTwoOffersNoHoldAndNoProtocolOffersNothing()
    {
        var env = Start(2);
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        {
            var (server, app, window) = env.Value;
            using var _ = app;
            using var __ = server;
            Assert.Equal(GestureSupport.Pinch | GestureSupport.Swipe, window.TouchpadGestures);
            Assert.False(server.HasHoldObject);
        }

        var none = Start(0)!.Value;
        using var ___ = none.App;
        using var ____ = none.Server;
        Assert.Equal(GestureSupport.None, none.Window.TouchpadGestures);
        Assert.False(none.Server.HasGestureObjects);
    }
}

/// <summary>XInput 2.4 gesture events: the client structs decoded from bytes laid out as XInput2.h declares them, and the capability against Xvfb.</summary>
public sealed unsafe class GestureX11Tests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public GestureX11Tests(XvfbFixture xvfb) => _xvfb = xvfb;

    private static byte[] PinchBytes(int evtype, nuint window, double x, double y, double dx, double dy, double scale, double angle, int fingers, int flags, int effectiveMods)
    {
        var b = new byte[192];
        fixed (byte* p = b)
        {
            *(int*)(p + 36) = evtype;
            *(int*)(p + 56) = fingers;
            *(nuint*)(p + 72) = window;
            *(double*)(p + 104) = x;
            *(double*)(p + 112) = y;
            *(double*)(p + 120) = dx;
            *(double*)(p + 128) = dy;
            *(double*)(p + 152) = scale;
            *(double*)(p + 160) = angle;
            *(int*)(p + 168) = flags;
            *(int*)(p + 184) = effectiveMods;
        }

        return b;
    }

    [Fact]
    public void APinchUpdateIsReadFromItsFields()
    {
        var bytes = PinchBytes(28, 0x1234, 10.5, 20.25, 1.5, -2, 1.75, -3, 2, 0, 4);
        fixed (byte* p = bytes)
        {
            Assert.True(X11GestureEvent.TryDecode(p, 28, out var e));
            Assert.Equal((GestureKind.Pinch, GesturePhase.Update, (nuint)0x1234), (e.Kind, e.Phase, e.Window));
            Assert.Equal((10.5, 20.25, 1.5, -2.0, 1.75, -3.0, 2, 4), (e.X, e.Y, e.DeltaX, e.DeltaY, e.Scale, e.Angle, e.Fingers, e.State));
        }
    }

    [Fact]
    public void ACancelledEndAndASwipeUseTheirOwnFlagOffsets()
    {
        var pinchEnd = PinchBytes(29, 1, 0, 0, 0, 0, 1, 0, 2, 1, 0);
        fixed (byte* p = pinchEnd)
        {
            Assert.True(X11GestureEvent.TryDecode(p, 29, out var e));
            Assert.Equal(GesturePhase.Cancel, e.Phase);
        }

        // A swipe event has no scale and angle, so its flags and modifiers sit 16 bytes earlier.
        var swipe = new byte[192];
        fixed (byte* p = swipe)
        {
            *(int*)(p + 56) = 3;
            *(nuint*)(p + 72) = 9;
            *(double*)(p + 120) = -6;
            *(int*)(p + 152) = 1;
            *(int*)(p + 168) = 1;
            Assert.True(X11GestureEvent.TryDecode(p, 32, out var e));
            Assert.Equal((GestureKind.Swipe, GesturePhase.Cancel, 3, -6.0, 1), (e.Kind, e.Phase, e.Fingers, e.DeltaX, e.State));
            Assert.False(X11GestureEvent.TryDecode(p, 26, out _));
        }
    }

    [Fact]
    public void AWindowAdvertisesGesturesOnlyWhenTheServerHasXInput24()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "x11 gestures", Width = 200, Height = 120 });
        // The result depends on the server: Xvfb from X.Org 1.21 has XInput 2.4. Either answer is typed; None never claims a gesture.
        var support = window.TouchpadGestures;
        Assert.True(support is GestureSupport.None or (GestureSupport.Pinch | GestureSupport.Swipe), support.ToString());
        Console.WriteLine("x11 touchpad gestures: " + support);
    }
}

/// <summary>macOS: the responder methods AppKit calls on the content view, fed by a stand-in for NSEvent that answers the selectors the window reads.</summary>
public sealed class GestureCocoaTests
{
    private static double s_magnification, s_rotation, s_deltaX, s_deltaY;
    private static ulong s_phase;
    private static ulong s_flags;

    [UnmanagedCallersOnly]
    private static ulong Phase(nint self, nint cmd) => s_phase;

    [UnmanagedCallersOnly]
    private static double Magnification(nint self, nint cmd) => s_magnification;

    [UnmanagedCallersOnly]
    private static float Rotation(nint self, nint cmd) => (float)s_rotation;

    [UnmanagedCallersOnly]
    private static double DeltaX(nint self, nint cmd) => s_deltaX;

    [UnmanagedCallersOnly]
    private static double DeltaY(nint self, nint cmd) => s_deltaY;

    [UnmanagedCallersOnly]
    private static ulong Flags(nint self, nint cmd) => s_flags;

    private static unsafe nint FakeEvent()
    {
        var cls = ObjC.DefineClass(
            "OnePlatformFakeGestureEvent",
            "NSObject",
            [
                ("phase", (nint)(delegate* unmanaged<nint, nint, ulong>)&Phase, "Q@:"),
                ("magnification", (nint)(delegate* unmanaged<nint, nint, double>)&Magnification, "d@:"),
                ("rotation", (nint)(delegate* unmanaged<nint, nint, float>)&Rotation, "f@:"),
                ("deltaX", (nint)(delegate* unmanaged<nint, nint, double>)&DeltaX, "d@:"),
                ("deltaY", (nint)(delegate* unmanaged<nint, nint, double>)&DeltaY, "d@:"),
                ("modifierFlags", (nint)(delegate* unmanaged<nint, nint, ulong>)&Flags, "Q@:"),
            ]);
        return ObjC.Send(ObjC.Send(cls, "alloc"), "init");
    }

    private static List<string> Events(PlatformApp app)
    {
        for (var i = 0; i < 3; i++)
        {
            app.PumpEvents();
        }

        var list = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            list.Add(e);
        }

        return GestureText.Gestures(list).Select(GestureText.Describe).ToList();
    }

    [Fact]
    public void MagnifyRotateSwipeAndSmartMagnifyReachTheWindowThroughTheView() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "cocoa gestures", Width = 320, Height = 200 });
        Events(app);
        Assert.Equal(GestureSupport.Pinch | GestureSupport.Swipe | GestureSupport.SmartMagnify, w.TouchpadGestures);
        s_flags = 0;
        var fake = FakeEvent();

        void Send(string selector, ulong phase, double magnification = 0, double rotation = 0)
        {
            (s_phase, s_magnification, s_rotation) = (phase, magnification, rotation);
            Msg.Void(w.ViewObject, ObjC.Sel(selector), fake);
        }

        // Magnify and rotate are two streams that fold into one pinch; counterclockwise rotation becomes clockwise.
        Send("magnifyWithEvent:", 1, 0.25);
        Send("rotateWithEvent:", 1, 0, 10);
        Send("magnifyWithEvent:", 4, 0.2);
        Send("magnifyWithEvent:", 8);
        Send("rotateWithEvent:", 8);
        Assert.Equal(
            [
                "Pinch Begin fingers=0 scale=1 rot=0 d=0,0 at=0,0",
                "Pinch Update fingers=0 scale=1.25 rot=0 d=0,0 at=0,0",
                "Pinch Update fingers=0 scale=1.25 rot=-10 d=0,0 at=0,0",
                "Pinch Update fingers=0 scale=1.5 rot=-10 d=0,0 at=0,0",
                "Pinch End fingers=0 scale=1.5 rot=-10 d=0,0 at=0,0",
            ],
            Events(app));

        // AppKit's swipe deltas name the direction the content moves (1 is left, -1 is right, 1 is up); the event reports where the fingers went.
        (s_deltaX, s_deltaY) = (1, 0);
        Msg.Void(w.ViewObject, ObjC.Sel("swipeWithEvent:"), fake);
        Msg.Void(w.ViewObject, ObjC.Sel("smartMagnifyWithEvent:"), fake);
        Assert.Equal(
            ["Swipe Update fingers=0 scale=1 rot=0 d=-1,0 at=0,0", "SmartMagnify Update fingers=0 scale=1 rot=0 d=0,0 at=0,0"],
            Events(app));
    });
}

/// <summary>
/// A real window on a nested KWin that shows the pinch it receives: a square that follows the gesture's scale and rotation. KWin has no way to
/// make a touchpad gesture from a program, so the compositor is asked what it offers and the gestures come from <see cref="InputInjector.Gesture"/>.
/// Captures go to ONEPLATFORM_TEST_CAPTURE_DIR when the nested compositor's capture program is configured.
/// </summary>
[Collection("nested compositor")]
public sealed class GestureKwinTests : IClassFixture<NestedKwinFixture>
{
    private readonly NestedKwinFixture _kwin;

    public GestureKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    private static byte[] Draw(int width, int height, float scale, float degrees, bool active)
    {
        var bgra = new byte[width * height * 4];
        var (sin, cos) = MathF.SinCos(-degrees * MathF.PI / 180f);
        var half = 60f * scale;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // Rotate the pixel back into the square's own frame (degrees are clockwise, y points down).
                float dx = x - (width / 2f), dy = y - (height / 2f);
                var u = (dx * cos) + (dy * sin);
                var v = (-dx * sin) + (dy * cos);
                var inside = MathF.Abs(u) <= half && MathF.Abs(v) <= half;
                var mark = inside && u < 0 && v < -half * 0.6f; // a notch on one side so rotation is visible
                var i = ((y * width) + x) * 4;
                (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = mark ? ((byte)255, (byte)255, (byte)255, (byte)255)
                    : inside ? (active ? ((byte)220, (byte)120, (byte)40, (byte)255) : ((byte)150, (byte)150, (byte)150, (byte)255))
                    : ((byte)40, (byte)34, (byte)30, (byte)255);
            }
        }

        return bgra;
    }

    [Fact]
    public void ARealWindowFollowsAnInjectedPinchAndKWinOffersTheProtocol()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "gesture proof", Width = 480, Height = 360 });
        Pump.For(app, 300);
        Assert.True(window.CanPresentPixels);
        var support = window.TouchpadGestures;
        Console.WriteLine("nested compositor touchpad gestures: " + support);
        Assert.True(support.HasFlag(GestureSupport.Pinch) && support.HasFlag(GestureSupport.Swipe), support.ToString());

        float scale = 1f, degrees = 0f;
        var active = false;
        var log = new List<string>();

        void Show()
        {
            window.PresentPixels(Draw(window.Width, window.Height, scale, degrees, active), window.Width, window.Height);
            Pump.For(app, 120);
        }

        void Step(GesturePhase phase, float s, float r)
        {
            app.Injector.Gesture(window.Id, GestureKind.Pinch, phase, 2, s, r);
            foreach (var e in GestureText.Gestures(Pump.For(app, 40)))
            {
                log.Add(GestureText.Describe(e));
                (scale, degrees, active) = (e.GestureScale, e.GestureRotation, e.GesturePhase is GesturePhase.Begin or GesturePhase.Update);
            }

            Show();
        }

        Show();
        NestedKwinFixture.Capture("gesture-0-idle");
        Step(GesturePhase.Begin, 1f, 0f);
        Step(GesturePhase.Update, 1.4f, 15f);
        Step(GesturePhase.Update, 1.8f, 35f);
        NestedKwinFixture.Capture("gesture-1-pinching");
        Step(GesturePhase.End, 1.8f, 35f);
        NestedKwinFixture.Capture("gesture-2-ended");

        Assert.Equal(4, log.Count);
        Assert.Equal(1.8f, scale);
        Assert.Equal(35f, degrees);
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "gesture-events.txt"), log);
        }
    }
}
