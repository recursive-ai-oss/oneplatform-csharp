using System.Runtime.InteropServices;
using System.Diagnostics;
using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

/// <summary>The parts of the Cocoa backend that are plain logic: key tables, text filtering and the controller mapping. They run on any host.</summary>
public class CocoaLogicTests
{
    // Uses a private named pasteboard, so the user's clipboard is never touched and no window or application object is needed.
    [Fact]
    public void ThePasteboardCarriesHtmlFilesAndCustomFormats()
    {
        Assert.SkipUnless(ObjC.IsSupported, "needs macOS on Apple silicon");
        ObjC.LoadFrameworks();
        var name = "oneplatform.test." + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("ONEPLATFORM_PASTEBOARD", name);
        try
        {
            var content = new ClipboardContent { Text = "t \u00e9", Html = "<b>\u00e9</b>", Files = ["/tmp/oneplatform a.txt", "/tmp/oneplatform b.txt"] };
            content.SetData("application/x-oneplatform-test", [7, 8, 9]);
            Assert.True(CocoaPasteboard.SetFormats(ClipboardFormats.Encode(content)));
            Assert.Equal("t \u00e9", CocoaPasteboard.GetText());
            Assert.Equal("<b>\u00e9</b>", ClipboardFormats.DecodeHtml(CocoaPasteboard.GetData("text/html")!));
            Assert.Equal(content.Files, ClipboardFormats.DecodeFiles(CocoaPasteboard.GetData("text/uri-list")!));
            Assert.Equal([7, 8, 9], CocoaPasteboard.GetData("application/x-oneplatform-test"));
            Assert.True(CocoaPasteboard.Has("text/html"));
            Assert.False(CocoaPasteboard.Has("application/x-missing"));
        }
        finally
        {
            using var pool = new Pool();
            var board = Msg.Obj(ObjC.Class("NSPasteboard"), ObjC.Sel("pasteboardWithName:"), ObjC.NSString(name));
            Msg.Void(board, ObjC.Sel("releaseGlobally"));
            Environment.SetEnvironmentVariable("ONEPLATFORM_PASTEBOARD", null);
        }
    }

    [Fact]
    public void AnImageIsWrittenAsPngAndTiffAndATiffAloneIsReadAsPng()
    {
        Assert.SkipUnless(ObjC.IsSupported, "needs macOS on Apple silicon");
        ObjC.LoadFrameworks();
        var name = "oneplatform.test." + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("ONEPLATFORM_PASTEBOARD", name);
        try
        {
            var pixels = new byte[6 * 4 * 4];
            new Random(11).NextBytes(pixels);
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }

            var png = ImageFormats.EncodePng(6, 4, pixels);
            Assert.True(CocoaPasteboard.SetFormats(ClipboardFormats.Encode(new ClipboardContent { ImagePng = png })));
            Assert.Equal(png, CocoaPasteboard.GetData("image/png"));
            Assert.True(CocoaPasteboard.Has("image/png"));

            // The TIFF the same write offered is what older programs read; make a board with only that and read it as PNG.
            using var pool = new Pool();
            var board = Msg.Obj(ObjC.Class("NSPasteboard"), ObjC.Sel("pasteboardWithName:"), ObjC.NSString(name));
            var tiff = Msg.Obj(board, ObjC.Sel("dataForType:"), ObjC.NSString("public.tiff"));
            Assert.NotEqual(0, tiff);
            Msg.UL(board, ObjC.Sel("clearContents"));
            Assert.NotEqual(0, Msg.Flag(board, ObjC.Sel("setData:forType:"), tiff, ObjC.NSString("public.tiff")));
            Assert.True(CocoaPasteboard.Has("image/png"));
            var converted = CocoaPasteboard.GetData("image/png");
            Assert.NotNull(converted);
            Assert.True(ImageFormats.TryDecodePng(converted, out var w, out var h, out var back));
            Assert.Equal((6, 4), (w, h));
            Assert.Equal(pixels, back);
        }
        finally
        {
            using var pool = new Pool();
            var board = Msg.Obj(ObjC.Class("NSPasteboard"), ObjC.Sel("pasteboardWithName:"), ObjC.NSString(name));
            Msg.Void(board, ObjC.Sel("releaseGlobally"));
            Environment.SetEnvironmentVariable("ONEPLATFORM_PASTEBOARD", null);
        }
    }

    [Theory]
    [InlineData(0x00, Key.A)]
    [InlineData(0x0D, Key.W)]
    [InlineData(0x01, Key.S)]
    [InlineData(0x02, Key.D)]
    [InlineData(0x12, Key.Digit1)]
    [InlineData(0x1D, Key.Digit0)]
    [InlineData(0x24, Key.Enter)]
    [InlineData(0x33, Key.Backspace)]
    [InlineData(0x35, Key.Escape)]
    [InlineData(0x31, Key.Space)]
    [InlineData(0x7E, Key.ArrowUp)]
    [InlineData(0x7A, Key.F1)]
    [InlineData(0x75, Key.Delete)]
    [InlineData(0x37, Key.LeftMeta)]
    [InlineData(0x52, Key.Keypad0)]
    [InlineData(0x7F, Key.Unknown)]
    [InlineData(0x200, Key.Unknown)]
    public void VirtualKeyCodesNameThePhysicalKey(int code, Key expected) => Assert.Equal(expected, CocoaKeys.FromVirtualKey(code));

    [Fact]
    public void EveryLetterAndDigitKeyIsReachable()
    {
        var seen = new HashSet<Key>();
        for (var code = 0; code < 0x80; code++)
        {
            seen.Add(CocoaKeys.FromVirtualKey(code));
        }

        for (var k = Key.A; k <= Key.Z; k++)
        {
            Assert.Contains(k, seen);
        }

        for (var k = Key.Digit1; k <= Key.Digit0; k++)
        {
            Assert.Contains(k, seen);
        }
    }

    [Fact]
    public void ModifierFlagsBecomeKeyModifiers()
    {
        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Meta, CocoaKeys.ModifiersFromFlags((1UL << 17) | (1UL << 20)));
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.CapsLock, CocoaKeys.ModifiersFromFlags((1UL << 18) | (1UL << 19) | (1UL << 16)));
        Assert.Equal(KeyModifiers.None, CocoaKeys.ModifiersFromFlags(0));
    }

    [Fact]
    public void ModifierKeysAreToldApartBySide()
    {
        // Both shifts down, then the left one released: the general bit stays set for the right one, the device bits say which.
        const ulong shift = 1UL << 17;
        Assert.True(CocoaKeys.IsDown(Key.LeftShift, shift | 0x2 | 0x4));
        Assert.True(CocoaKeys.IsDown(Key.RightShift, shift | 0x2 | 0x4));
        Assert.False(CocoaKeys.IsDown(Key.LeftShift, shift | 0x4));
        Assert.True(CocoaKeys.IsDown(Key.RightShift, shift | 0x4));
        Assert.False(CocoaKeys.IsDown(Key.RightControl, 0x2000 ^ 0x2000));

        // A source that sets only the general bit is read from it.
        Assert.True(CocoaKeys.IsDown(Key.LeftMeta, 1UL << 20));
        Assert.False(CocoaKeys.IsDown(Key.LeftMeta, 0));
        Assert.True(CocoaKeys.IsDown(Key.CapsLock, 1UL << 16));
    }

    [Theory]
    [InlineData("a", KeyModifiers.None, "a")]
    [InlineData("A", KeyModifiers.Shift, "A")]
    [InlineData("é", KeyModifiers.Alt, "é")]
    [InlineData("😀", KeyModifiers.None, "😀")]
    [InlineData("c", KeyModifiers.Meta, null)]
    [InlineData("c", KeyModifiers.Control, null)]
    [InlineData("\r", KeyModifiers.None, null)]
    [InlineData("\u001b", KeyModifiers.None, null)]
    [InlineData("\u007f", KeyModifiers.None, null)]
    [InlineData("\uF700", KeyModifiers.None, null)]
    [InlineData("", KeyModifiers.None, null)]
    public void TypedTextDropsShortcutsAndControlCodes(string text, KeyModifiers modifiers, string? expected) =>
        Assert.Equal(expected, CocoaKeys.TypedText(text, modifiers));

    private static Func<int> NextId()
    {
        var id = 5000;
        return () => id++;
    }

    [Fact]
    public void ControllerReadingsMapOntoTheStandardLayout()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var pads = new CocoaGamepads(app, NextId());
        var pad = pads.Connect(1234, "Test Controller");
        Assert.Equal(5000, pad.Id);
        var state = app.Input.GetGamepad(pad.Id)!;
        Assert.Equal("Test Controller", state.Name);
        Assert.True(state.IsMapped);

        var reading = default(PadReading);
        reading.Set(0, true);   // buttonA is the south face button
        reading.Set(3, true);   // buttonY is the north face button
        reading.Set(10, true);  // d-pad up
        reading.Set(7, true);   // menu is Start
        reading.LeftX = 1f;
        reading.RightY = 1f;    // the framework's up is positive; the standard layout's down is
        reading.RightTrigger = 1f;
        pad.Update(reading);

        Assert.True(state.IsDown(GamepadButton.South));
        Assert.True(state.IsDown(GamepadButton.North));
        Assert.False(state.IsDown(GamepadButton.East));
        Assert.True(state.IsDown(GamepadButton.DPadUp));
        Assert.True(state.IsDown(GamepadButton.Start));
        Assert.True(state.GetAxis(GamepadAxis.LeftX) > 0.9f);
        Assert.True(state.GetAxis(GamepadAxis.RightY) < -0.9f, "up on the stick must read as negative Y");
        Assert.True(state.GetAxis(GamepadAxis.RightTrigger) > 0.9f);
        Assert.Equal(0f, state.GetAxis(GamepadAxis.LeftTrigger));

        var kinds = new List<PlatformEventKind>();
        while (app.TryGetEvent(out var e))
        {
            kinds.Add(e.Kind);
        }

        Assert.Contains(PlatformEventKind.GamepadConnected, kinds);
        Assert.Equal(4, kinds.Count(k => k == PlatformEventKind.GamepadButtonDown));

        // Releasing everything, then a stick inside the dead zone, changes nothing but the releases.
        pad.Update(new PadReading { LeftX = 0.05f });
        Assert.False(state.IsDown(GamepadButton.South));
        Assert.Equal(0f, state.GetAxis(GamepadAxis.LeftX));
        pads.Disconnect(1234);
        var last = default(PlatformEvent);
        while (app.TryGetEvent(out var e))
        {
            last = e;
        }

        Assert.Equal(PlatformEventKind.GamepadDisconnected, last.Kind);
    }
}

/// <summary>
/// The Cocoa backend on a Mac. Input is delivered the way the system delivers it: real <c>NSEvent</c> objects handed to the window,
/// and the text-input methods the input method calls, invoked through the Objective-C runtime on the real view.
/// </summary>
[Collection("cocoa")]
public class CocoaTests
{
    private static PlatformApp Start()
    {
        return PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
    }

    private static List<PlatformEvent> Drain(PlatformApp app, int pumps = 3)
    {
        for (var i = 0; i < pumps; i++)
        {
            app.PumpEvents();
        }

        var list = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            list.Add(e);
        }

        return list;
    }

    private static CocoaWindow Show(PlatformApp app, int width = 640, int height = 360) =>
        (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "cocoa test", Width = width, Height = height });

    [Fact]
    public void AWindowReportsItsGeometryAndHandsOutAMetalLayer() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        Assert.Equal(PlatformBackendKind.Cocoa, app.Backend);
        var w = Show(app);
        Drain(app);
        Assert.Equal((640, 360), (w.Width, w.Height));
        Assert.True(w.Scale >= 1f);
        var mainScale = (float)Msg.Dbl(ObjC.Send(ObjC.Class("NSScreen"), "mainScreen"), ObjC.Sel("backingScaleFactor"));
        Assert.Equal(mainScale, w.Scale);
        var h = w.NativeHandle;
        Assert.Equal(NativeWindowKind.Cocoa, h.Kind);
        Assert.Equal(w.WindowObject, h.Display);
        Assert.NotEqual(0, h.Window);
        Assert.Equal("CAMetalLayer", System.Runtime.InteropServices.Marshal.PtrToStringUTF8(ObjC.object_getClassName(h.Window)));
        Assert.Equal("cocoa test", w.Title);
        w.SetTitle("renamed");
        Assert.Equal("renamed", ObjC.ToManaged(ObjC.Send(w.WindowObject, "title")));
    });

    [Fact]
    public void ASetShapeIsTheSystemsCurrentCursorAndComesBackWhenThePointerEntersAgain() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        var cls = ObjC.Class("NSCursor");
        Assert.True(w.CursorShapesSupported);
        foreach (var shape in Enum.GetValues<SystemCursor>())
        {
            w.SetCursor(shape);
            var current = ObjC.Send(cls, "currentCursor");
            Assert.Equal(CocoaCursors.Resolve(shape), current);
        }

        // With the application running AppKit hands out its class cursors, so each named shape is that class cursor itself.
        foreach (var (shape, selector) in new[]
                 {
                     (SystemCursor.Default, "arrowCursor"), (SystemCursor.Text, "IBeamCursor"), (SystemCursor.PointingHand, "pointingHandCursor"),
                     (SystemCursor.Grab, "openHandCursor"), (SystemCursor.Grabbing, "closedHandCursor"), (SystemCursor.ColResize, "resizeLeftRightCursor"),
                     (SystemCursor.RowResize, "resizeUpDownCursor"), (SystemCursor.Crosshair, "crosshairCursor"),
                 })
        {
            w.SetCursor(shape);
            var expected = ObjC.Send(cls, selector);
            Assert.NotEqual(0, expected);
            Assert.Equal(expected, ObjC.Send(cls, "currentCursor"));
        }

        // The pointer leaves, something else takes the cursor, and the pointer returns: the window's shape is applied again.
        w.SetCursor(SystemCursor.Text);
        w.Inside(false);
        ObjC.Send(ObjC.Send(cls, "crosshairCursor"), "set");
        Assert.Equal(ObjC.Send(cls, "crosshairCursor"), ObjC.Send(cls, "currentCursor"));
        w.Inside(true);
        Assert.Equal(ObjC.Send(cls, "IBeamCursor"), ObjC.Send(cls, "currentCursor"));
        Console.WriteLine($"zoomIn selector: {Msg.Flag(cls, ObjC.Sel("respondsToSelector:"), ObjC.Sel("zoomInCursor"))}, zoomOut: {Msg.Flag(cls, ObjC.Sel("respondsToSelector:"), ObjC.Sel("zoomOutCursor"))}");
        w.Close();
        Drain(app);
    });

    [Fact]
    public void AShapeSetBeforeAnyEnterOrExitHoldsWhileAppKitRunsItsOwnCursorUpdates() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        var cls = ObjC.Class("NSCursor");
        var hand = ObjC.Send(cls, "pointingHandCursor");

        // AppKit decides the cursor from where the real pointer is, so the pointer goes over the window for the test and back after.
        var before = PointerLocation();
        var frame = Msg.Ret<CGRect>(w.WindowObject, ObjC.Sel("frame"));
        var primary = Msg.Ret<CGRect>(Msg.Obj(Msg.Obj(ObjC.Class("NSScreen"), ObjC.Sel("screens")), ObjC.Sel("firstObject")), ObjC.Sel("frame"));
        _ = CGWarpMouseCursorPosition(new CGPoint { X = frame.Origin.X + (frame.Size.Width / 2), Y = primary.Size.Height - frame.Origin.Y - (frame.Size.Height / 2) });
        try
        {
            AssertShapeHolds(app, w, cls, hand);
        }
        finally
        {
            _ = CGWarpMouseCursorPosition(before);
        }
    });

    private static CGPoint PointerLocation()
    {
        var e = CGEventCreate(0);
        var p = CGEventGetLocation(e);
        ObjC.objc_release(e);
        return p;
    }

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern int CGWarpMouseCursorPosition(CGPoint p);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGEventCreate(nint source);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern CGPoint CGEventGetLocation(nint e);

    private static void AssertShapeHolds(PlatformApp app, CocoaWindow w, nint cls, nint hand)
    {
        void Hold(string when)
        {
            // AppKit re-evaluates the window's cursor rects on its own turns of the run loop, and that is what put the arrow back.
            for (var i = 0; i < 6; i++)
            {
                app.PumpEvents(40);
            }

            Assert.True(hand == ObjC.Send(cls, "currentCursor"), $"the pointing hand did not hold {when}");
        }

        w.SetCursor(SystemCursor.PointingHand);
        Hold("after the first set");

        // The window gives up and takes back the key, as it does when another window or application is used.
        Msg.Void(w.WindowObject, ObjC.Sel("resignKeyWindow"));
        Msg.Void(w.WindowObject, ObjC.Sel("makeKeyWindow"));
        Hold("across a key change");

        Msg.Void(w.WindowObject, ObjC.Sel("orderOut:"), 0);
        Msg.Void(w.WindowObject, ObjC.Sel("makeKeyAndOrderFront:"), 0);
        Hold("after the window was hidden and shown again");

        // A new shape replaces it, and so does a window moved: both go through the same cursor rect.
        w.SetCursor(SystemCursor.Text);
        MacEvents.Mouse(w, 5, 40, 40);
        for (var i = 0; i < 6; i++)
        {
            app.PumpEvents(40);
        }

        Assert.Equal(ObjC.Send(cls, "IBeamCursor"), ObjC.Send(cls, "currentCursor"));
        w.Close();
        Drain(app);
    }

    private static readonly string[] CustomClasses = ["OnePlatformWindow", "OnePlatformOverlayWindow", "OnePlatformView", "OnePlatformDelegate"];

    [Fact]
    public void AnOverlayAsTheFirstWindowGetsAnAppKitWindowClassAndEveryCustomClassHasNSObjectBehind() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);

        // Run alone in a fresh process, this is the first window the process opens: the overlay class is the first one defined.
        using var app = Start();
        var o = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "overlay first", Width = 240, Height = 80, Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None } });
        Drain(app);
        Assert.Equal(WindowRole.Overlay, o.Role);
        var respondsInstance = ObjC.Sel("instancesRespondToSelector:");
        var needed = ObjC.Sel("methodSignatureForSelector:");
        foreach (var name in CustomClasses)
        {
            var cls = ObjC.Class(name);
            Assert.True(cls != 0, name + " is not defined");
            Assert.True(Msg.Flag(cls, respondsInstance, needed) != 0, name + " has no NSObject behind it");
        }

        Assert.Equal(ObjC.Class("OnePlatformWindow"), Msg.Obj(ObjC.Class("OnePlatformOverlayWindow"), ObjC.Sel("superclass")));
        Assert.Equal("OnePlatformOverlayWindow", System.Runtime.InteropServices.Marshal.PtrToStringUTF8(ObjC.object_getClassName(o.WindowObject)));
        o.Close();
        Drain(app);
    });

    [Fact]
    public void ABaseClassThatDoesNotExistIsAnErrorNotARootClass()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");
        var e = Assert.Throws<PlatformException>(() => ObjC.DefineClass("OnePlatformNoBaseTest", "OnePlatformNoSuchBase", []));
        Assert.Contains("OnePlatformNoSuchBase", e.Message);
        Assert.Equal(0, ObjC.Class("OnePlatformNoBaseTest"));
    }

    [Fact]
    public void StartMoveFromAPressInTheTopStripDragsABorderlessWindowWithThePointer() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "drag test", Width = 480, Height = 240, Decorations = DecorationPreference.None });
        w.Activate();
        Drain(app);
        for (var i = 0; i < 10; i++)
        {
            app.PumpEvents(30);
        }

        var primary = Msg.Ret<CGRect>(Msg.Obj(Msg.Obj(ObjC.Class("NSScreen"), ObjC.Sel("screens")), ObjC.Sel("firstObject")), ObjC.Sel("frame"));
        CGRect Frame() => Msg.Ret<CGRect>(w.WindowObject, ObjC.Sel("frame"));
        var start = Frame();

        // The pointer is moved with real mouse events at the window's top strip (screen points, origin top left).
        var homePointer = PointerLocation();
        var sx = start.Origin.X + 100;
        var sy = primary.Size.Height - start.Origin.Y - start.Size.Height + 12;
        var started = false;
        void Pump(int ms)
        {
            var until = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < until)
            {
                app.PumpEvents(15);
                while (app.TryGetEvent(out var e))
                {
                    if (!started && e.Kind == PlatformEventKind.PointerButtonDown && e.WindowId == w.Id && e.Y < 32)
                    {
                        w.StartMove();
                        started = true;
                    }
                }
            }
        }

        try
        {
            MouseEvent(5, sx, sy);
            Pump(300);
            MouseEvent(1, sx, sy);
            Pump(300);
            Assert.True(started, "the press in the top strip never reached the window");
            for (var i = 1; i <= 15; i++)
            {
                MouseEvent(6, sx + (8 * i), sy + (6 * i));
                Pump(30);
            }

            MouseEvent(2, sx + 120, sy + 90);
            Pump(300);
        }
        finally
        {
            _ = CGWarpMouseCursorPosition(homePointer);
        }

        var end = Frame();
        Console.WriteLine($"window moved from ({start.Origin.X}, {start.Origin.Y}) to ({end.Origin.X}, {end.Origin.Y}); pointer moved (+120, +90)");
        Assert.InRange(end.Origin.X - start.Origin.X, 100, 140);
        Assert.InRange(start.Origin.Y - end.Origin.Y, 70, 110); // AppKit's y axis points up, the pointer went down
        Assert.Equal((start.Size.Width, start.Size.Height), (end.Size.Width, end.Size.Height));
        w.Close();
        Drain(app);
    });

    [Fact]
    public void StartMoveWithNoPressYetDoesNothing() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "no press", Width = 200, Height = 100 });
        Drain(app);
        var before = Msg.Ret<CGRect>(w.WindowObject, ObjC.Sel("frame"));
        w.StartMove();
        Drain(app);
        Assert.Equal(before.Origin.X, Msg.Ret<CGRect>(w.WindowObject, ObjC.Sel("frame")).Origin.X);
        w.Close();
        Drain(app);
    });

    [Fact]
    public void StartResizeFromAPressAtTheBottomRightFollowsThePointerAndHonoursTheMinimum() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "resize test", Width = 480, Height = 300, Decorations = DecorationPreference.None });
        w.SetSizeLimits(320, 240, 0, 0);
        w.Activate();
        Drain(app);
        for (var i = 0; i < 10; i++)
        {
            app.PumpEvents(30);
        }

        var primary = Msg.Ret<CGRect>(Msg.Obj(Msg.Obj(ObjC.Class("NSScreen"), ObjC.Sel("screens")), ObjC.Sel("firstObject")), ObjC.Sel("frame"));
        CGRect Frame() => Msg.Ret<CGRect>(w.WindowObject, ObjC.Sel("frame"));
        var start = Frame();
        var homePointer = PointerLocation();
        // Near the bottom-right corner, in screen points with the origin at the top left. A frameless window keeps the resizable style
        // bit, and AppKit takes a press within a few points of an edge or corner for its own resize without telling the view, so the
        // press is 24 points inside, where the app's own handle would sit.
        var sx = start.Origin.X + start.Size.Width - 24;
        var sy = primary.Size.Height - start.Origin.Y - 24;
        var started = false;
        void Pump(int ms)
        {
            var until = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < until)
            {
                app.PumpEvents(15);
                while (app.TryGetEvent(out var e))
                {
                    if (!started && e.Kind == PlatformEventKind.PointerButtonDown && e.WindowId == w.Id)
                    {
                        w.StartResize(ResizeEdge.Bottom | ResizeEdge.Right);
                        started = true;
                    }
                }
            }
        }

        CGRect grown, shrunk;
        try
        {
            MouseEvent(5, sx, sy);
            Pump(300);
            MouseEvent(1, sx, sy);
            Pump(300);
            Assert.True(started, "the press at the corner never reached the window");
            for (var i = 1; i <= 10; i++)
            {
                MouseEvent(6, sx + (10 * i), sy + (8 * i));
                Pump(30);
            }

            grown = Frame();
            for (var i = 1; i <= 20; i++)
            {
                MouseEvent(6, sx + 100 - (20 * i), sy + 80 - (20 * i));
                Pump(30);
            }

            shrunk = Frame();
            MouseEvent(2, sx - 300, sy - 320);
            Pump(300);
        }
        finally
        {
            _ = CGWarpMouseCursorPosition(homePointer);
        }

        Console.WriteLine($"start {start.Size.Width}x{start.Size.Height}, dragged out {grown.Size.Width}x{grown.Size.Height}, dragged far in {shrunk.Size.Width}x{shrunk.Size.Height}");
        Assert.InRange(grown.Size.Width - start.Size.Width, 85, 115);
        Assert.InRange(grown.Size.Height - start.Size.Height, 65, 95);
        Assert.Equal(start.Origin.X, grown.Origin.X); // a bottom-right drag leaves the top-left corner where it was
        Assert.Equal(start.Origin.Y + start.Size.Height, grown.Origin.Y + grown.Size.Height);
        Assert.Equal(320d / w.Scale, shrunk.Size.Width);
        Assert.Equal(240d / w.Scale, shrunk.Size.Height);
        w.Close();
        Drain(app);
    });

    [Fact]
    public void RequestSizeBelowTheMinimumStopsAtTheMinimum() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "min", Width = 640, Height = 480 });
        w.SetSizeLimits(320, 240, 960, 720);
        Drain(app);
        w.RequestSize(100, 100);
        Assert.Equal((320, 240), (w.Width, w.Height));
        w.RequestSize(2000, 1500);
        Assert.Equal((960, 720), (w.Width, w.Height));
        w.Close();
        Drain(app);
    });

    [Fact]
    public void PlacementKeepsTheNormalRectangleAfterAFullscreenAndAZoomRoundTrip() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "placement", Width = 560, Height = 380 });
        w.Activate();
        Drain(app);
        void PumpUntil(Func<bool> done)
        {
            var until = Environment.TickCount64 + 8000;
            while (!done() && Environment.TickCount64 < until)
            {
                app.PumpEvents(30);
                Drain(app);
            }

            // The animations end a little after the state flag flips.
            var settle = Environment.TickCount64 + 800;
            while (Environment.TickCount64 < settle)
            {
                app.PumpEvents(30);
                Drain(app);
            }
        }

        PumpUntil(() => false);
        var before = w.Placement;
        Assert.Equal((560, 380), (before.Width, before.Height));

        w.SetFullscreen(true);
        PumpUntil(() => w.IsFullscreen);
        Assert.True(w.IsFullscreen);
        Assert.Equal((before.Width, before.Height), (w.Placement.Width, w.Placement.Height));
        Assert.Equal(WindowState.Fullscreen, w.Placement.State);
        w.SetFullscreen(false);
        PumpUntil(() => !w.IsFullscreen);
        Assert.False(w.IsFullscreen);
        Console.WriteLine($"after fullscreen: window {w.Width}x{w.Height}, placement {w.Placement.Width}x{w.Placement.Height} {w.Placement.State}");
        Assert.Equal((before.Width, before.Height), (w.Placement.Width, w.Placement.Height));
        Assert.Equal((before.Width, before.Height), (w.Width, w.Height));

        w.Maximize();
        PumpUntil(() => w.IsMaximized);
        Assert.True(w.IsMaximized);
        Assert.Equal((before.Width, before.Height), (w.Placement.Width, w.Placement.Height));
        w.Restore();
        PumpUntil(() => !w.IsMaximized);
        Console.WriteLine($"after zoom: window {w.Width}x{w.Height}, placement {w.Placement.Width}x{w.Placement.Height} {w.Placement.State}");
        Assert.Equal((before.Width, before.Height), (w.Placement.Width, w.Placement.Height));
        w.Close();
        Drain(app);
    });

    [Fact]
    public void HideTakesTheWindowOffTheScreenAndShowBringsItBack() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "hide", Width = 300, Height = 200 });
        w.Activate();
        Drain(app);
        Assert.True(w.CanHide);
        Assert.True(w.IsVisible);
        Assert.NotEqual(0, Msg.Flag(w.WindowObject, ObjC.Sel("isVisible")));
        w.Hide();
        Assert.False(w.IsVisible);
        Assert.Equal(0, Msg.Flag(w.WindowObject, ObjC.Sel("isVisible")));
        w.Show();
        Assert.True(w.IsVisible);
        Assert.NotEqual(0, Msg.Flag(w.WindowObject, ObjC.Sel("isVisible")));
        w.Close();
        Drain(app);
    });

    private static void MouseEvent(int type, double x, double y)
    {
        // Quartz event types: 1 left down, 2 left up, 5 moved, 6 left dragged.
        var e = CGEventCreateMouseEvent(0, (uint)type, new CGPoint { X = x, Y = y }, 0);
        CGEventPost(0, e);
        ObjC.objc_release(e);
    }

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGEventCreateMouseEvent(nint source, uint type, CGPoint position, uint button);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGEventPost(uint tap, nint e);

    [Fact]
    public void KeepAboveRaisesTheWindowLevelAndLowersItAgain() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        Assert.True(w.CanKeepAbove);
        Assert.Equal(0, Msg.Obj(w.WindowObject, ObjC.Sel("level")));

        w.SetKeepAbove(true);
        Assert.True(w.KeepAbove);
        Assert.Equal(3, Msg.Obj(w.WindowObject, ObjC.Sel("level"))); // NSFloatingWindowLevel
        Console.WriteLine($"keep above on: NSWindow level {Msg.Obj(w.WindowObject, ObjC.Sel("level"))}");

        w.SetKeepAbove(false);
        Assert.False(w.KeepAbove);
        Assert.Equal(0, Msg.Obj(w.WindowObject, ObjC.Sel("level")));
        w.Close();
        Drain(app);
    });

    [Fact]
    public void ResizingReportsTheNewPixelSize() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        w.RequestSize(480, 300);
        var events = Drain(app);
        Assert.Equal((480, 300), (w.Width, w.Height));
        var resized = Assert.Single(events, e => e.Kind == PlatformEventKind.WindowResized);
        Assert.Equal((w.Id, 480, 300), (resized.WindowId, resized.Width, resized.Height));
    });

    [Fact]
    public void ClosingTheWindowFromTheTitleBarIsOnlyARequest() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);

        // performClose: is what the close button calls; it asks the delegate first.
        Msg.Void(w.WindowObject, ObjC.Sel("performClose:"), (nint)0);
        var events = Drain(app);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.WindowCloseRequested && e.WindowId == w.Id);
        Assert.False(w.IsClosed);
        Assert.Contains(w, app.Windows);

        w.Close();
        Assert.True(w.IsClosed);
        Assert.DoesNotContain(w, app.Windows);
    });

    [Fact]
    public void TheQuitCommandBecomesAQuitRequest() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        Show(app);
        Drain(app);

        // The application delegate answers the system's terminate request (Command+Q, the Dock's Quit) without ending the process.
        var reply = Msg.UL(CocoaBackend.Current!.DelegateObject, ObjC.Sel("applicationShouldTerminate:"), CocoaBackend.Current.NSApp);
        Assert.Equal(0UL, (ulong)reply);
        Assert.Contains(Drain(app), e => e.Kind == PlatformEventKind.QuitRequested);
        Assert.True(app.QuitRequested);
    });

    [Fact]
    public void FullscreenCanBeEnteredAndLeft() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);

        // Fullscreen and key focus need the app to be frontmost, which the system refuses on a locked screen or for a process that
        // nobody launched through the Finder or `open`.
        PumpUntil(app, () => Msg.Flag(CocoaBackend.Current!.NSApp, ObjC.Sel("isActive")) != 0, 1500);
        Assert.SkipUnless(Msg.Flag(CocoaBackend.Current!.NSApp, ObjC.Sel("isActive")) != 0, "the app could not become active (locked screen, or not started through LaunchServices)");
        w.SetFullscreen(true);
        PumpUntil(app, () => w.IsFullscreen, 8000);
        Assert.True(w.IsFullscreen, $"the window never reported entering fullscreen (focused {w.IsFocused}, visible {Msg.Flag(w.WindowObject, ObjC.Sel("isVisible"))}, app active {Msg.Flag(CocoaBackend.Current!.NSApp, ObjC.Sel("isActive"))}, style {Msg.UL(w.WindowObject, ObjC.Sel("styleMask")):x})");
        Assert.True(w.Width >= 640);
        w.SetFullscreen(false);
        PumpUntil(app, () => !w.IsFullscreen, 8000);
        Assert.False(w.IsFullscreen);
    });

    [Fact]
    public void RestoreFromFullscreenAfterAZoomReturnsToNormal() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        PumpUntil(app, () => Msg.Flag(CocoaBackend.Current!.NSApp, ObjC.Sel("isActive")) != 0, 1500);
        Assert.SkipUnless(Msg.Flag(CocoaBackend.Current!.NSApp, ObjC.Sel("isActive")) != 0, "the app could not become active (locked screen, or not started through LaunchServices)");

        w.Maximize();
        PumpUntil(app, () => w.IsMaximized, 8000);
        Assert.True(w.IsMaximized);
        w.SetFullscreen(true);
        PumpUntil(app, () => w.IsFullscreen, 8000);
        Assert.True(w.IsFullscreen);

        // Restore asks for the normal rectangle: AppKit alone would go back to the zoomed state the window had before.
        w.Restore();
        PumpUntil(app, () => !w.IsFullscreen, 8000);
        PumpUntil(app, () => false, 1200);
        Assert.False(w.IsFullscreen);
        Assert.False(w.IsMaximized);
        Assert.Equal(WindowState.Normal, w.Placement.State);
    });

    [Fact]
    public void TheApplicationMenuHasOneFullScreenItem() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        List<string> Read()
        {
            var found = new List<string>();
            var bar = ObjC.Send(CocoaBackend.Current!.NSApp, "mainMenu");
            var count = (int)Msg.UL(bar, ObjC.Sel("numberOfItems"));
            for (var i = 0; i < count; i++)
            {
                var sub = ObjC.Send(Msg.Obj(bar, ObjC.Sel("itemAtIndex:"), (nint)i), "submenu");
                var items = sub == 0 ? 0 : (int)Msg.UL(sub, ObjC.Sel("numberOfItems"));
                for (var j = 0; j < items; j++)
                {
                    found.Add(ObjC.ToManaged(ObjC.Send(Msg.Obj(sub, ObjC.Sel("itemAtIndex:"), (nint)j), "title")));
                }
            }

            return found;
        }

        var w = Show(app);
        Drain(app);
        PumpUntil(app, () => false, 800);

        // AppKit adds its own Enter Full Screen item to a menu bar that has none of its own kind; the platform's must not make a second.
        var titles = Read();

        Assert.Single(titles, t => t.Contains("Full Screen", StringComparison.Ordinal));
        w.Close();
        Drain(app);
    });

    [Fact]
    public void KeysArePhysicalAndTextFollowsTheLayout() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);

        MacEvents.Key(w, down: true, code: 0x0D, characters: "w");
        MacEvents.Key(w, down: false, code: 0x0D, characters: "w");
        MacEvents.Key(w, down: true, code: 0x00, characters: "A", flags: 1UL << 17);
        MacEvents.Key(w, down: true, code: 0x24, characters: "\r");
        MacEvents.Key(w, down: true, code: 0x7E, characters: "\uF700");
        var e = Drain(app);

        var kinds = e.Select(x => (x.Kind, x.Key, x.Text)).ToArray();
        Assert.Equal(
            [
                (PlatformEventKind.KeyDown, Key.W, (string?)null),
                (PlatformEventKind.TextInput, Key.Unknown, "w"),
                (PlatformEventKind.KeyUp, Key.W, null),
                (PlatformEventKind.KeyDown, Key.A, null),
                (PlatformEventKind.TextInput, Key.Unknown, "A"),
                (PlatformEventKind.KeyDown, Key.Enter, null),
                (PlatformEventKind.KeyDown, Key.ArrowUp, null),
            ],
            kinds);
        Assert.Equal(KeyModifiers.Shift, e[3].Modifiers);
    });

    [Fact]
    public void ACommandChordIsATapWithNoText() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        MacEvents.Key(w, down: true, code: 0x09, characters: "v", flags: 1UL << 20);
        var kinds = Drain(app).Select(x => (x.Kind, x.Key)).ToArray();

        // AppKit sends no key-up while Command is held, so the backend closes the chord itself.
        Assert.Equal([(PlatformEventKind.KeyDown, Key.V), (PlatformEventKind.KeyUp, Key.V)], kinds);
        Assert.False(app.Input.IsKeyDown(Key.V));
    });

    [Fact]
    public void TypingWithAnActiveTextFieldGoesThroughTheTextSystem() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        w.SetTextInput(true, 10, 20, 2, 18);
        MacEvents.Key(w, down: true, code: 0x04, characters: "h");
        MacEvents.Key(w, down: true, code: 0x33, characters: "\u007f");
        var e = Drain(app);
        Assert.Contains(e, x => x.Kind == PlatformEventKind.TextInput && x.Text == "h");
        Assert.Contains(e, x => x.Kind == PlatformEventKind.KeyDown && x.Key == Key.Backspace);
        Assert.DoesNotContain(e, x => x.Kind == PlatformEventKind.TextInput && x.Text != "h");
    });

    [Fact]
    public void AnInputMethodComposesAndCommitsThroughTheTextInputClient() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        w.SetTextInput(true, 100, 50, 2, 20);
        var view = w.ViewObject;

        // Marked text is the pre-edit string: "か" is being composed with the cursor after it.
        MacEvents.SetMarkedText(view, "か", 1, 0);
        Assert.True(Msg.Flag(view, ObjC.Sel("hasMarkedText")) != 0);
        var marked = Msg.Ret<NSRange>(view, ObjC.Sel("markedRange"));
        Assert.Equal((0UL, 1UL), ((ulong)marked.Location, (ulong)marked.Length));
        MacEvents.SetMarkedText(view, "かな", 2, 0);
        MacEvents.InsertText(view, "仮名");
        Assert.False(Msg.Flag(view, ObjC.Sel("hasMarkedText")) != 0);

        var e = Drain(app);
        var comps = e.Where(x => x.Kind == PlatformEventKind.TextComposition).ToArray();
        Assert.Equal(["か", "かな", ""], comps.Select(c => c.Text).ToArray());
        Assert.Equal((1, 1), (comps[0].CursorStart, comps[0].CursorEnd));
        Assert.Equal((2, 2), (comps[1].CursorStart, comps[1].CursorEnd));
        var typed = Assert.Single(e, x => x.Kind == PlatformEventKind.TextInput);
        Assert.Equal("仮名", typed.Text);

        // The composition ends before the finished text arrives.
        Assert.True(e.IndexOf(comps[2]) < e.IndexOf(typed));

        // The candidate window is placed from the caret rectangle the game gave, in screen coordinates.
        var rect = Msg.Ret<CGRect, nuint, nuint, nint>(view, ObjC.Sel("firstRectForCharacterRange:actualRange:"), 0, 0, 0);
        Assert.True(rect.Size.Width > 0 && rect.Size.Height > 0);
        var windowFrame = Msg.Ret<CGRect>(w.WindowObject, ObjC.Sel("frame"));
        Assert.True(rect.Origin.X >= windowFrame.Origin.X && rect.Origin.X <= windowFrame.Origin.X + windowFrame.Size.Width);

        // Turning text input off while composing cancels the pre-edit.
        MacEvents.SetMarkedText(view, "x", 1, 0);
        Drain(app);
        w.SetTextInput(false);
        Assert.Contains(Drain(app), x => x.Kind == PlatformEventKind.TextComposition && x.Text == "");
        Assert.False(Msg.Flag(view, ObjC.Sel("hasMarkedText")) != 0);
    });

    [Fact]
    public void MouseButtonsMoveAndWheelUseTopLeftPixels() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        var s = w.Scale;

        // AppKit measures window points from the bottom left; the platform layer reports pixels from the top left.
        var heightPoints = w.Height / s;
        MacEvents.Mouse(w, 5 /* mouseMoved */, 100 / s, heightPoints - (40 / s), deliverToView: true);
        MacEvents.Mouse(w, 1 /* leftMouseDown */, 100 / s, heightPoints - (40 / s), flags: 1UL << 17);
        MacEvents.Mouse(w, 2 /* leftMouseUp */, 100 / s, heightPoints - (40 / s));
        MacEvents.Mouse(w, 3 /* rightMouseDown */, 10 / s, heightPoints - (10 / s));
        var e = Drain(app);

        var move = e.First(x => x.Kind == PlatformEventKind.PointerMoved);
        Assert.Equal((100f, 40f), (move.X, move.Y), new PointComparer());
        var down = e.First(x => x.Kind == PlatformEventKind.PointerButtonDown);
        Assert.Equal(MouseButton.Left, down.Button);
        Assert.Equal((100f, 40f), (down.X, down.Y), new PointComparer());
        Assert.Equal(KeyModifiers.Shift, down.Modifiers);
        Assert.Contains(e, x => x.Kind == PlatformEventKind.PointerButtonUp && x.Button == MouseButton.Left);
        var right = e.First(x => x.Kind == PlatformEventKind.PointerButtonDown && x.Button == MouseButton.Right);
        Assert.Equal((10f, 10f), (right.X, right.Y), new PointComparer());

        // A mouse wheel reports lines; positive Y is away from the user.
        MacEvents.Scroll(w, dx: 0, dy: 3, precise: false);
        MacEvents.Scroll(w, dx: 0, dy: -40, precise: true);
        var wheel = Drain(app).Where(x => x.Kind == PlatformEventKind.PointerWheel).ToArray();
        Assert.Equal(2, wheel.Length);
        Assert.Equal(3f, wheel[0].DeltaY);
        Assert.Equal(-2f, wheel[1].DeltaY);
    });

    [Fact]
    public void ALockedCursorReportsRelativeMotion() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = Show(app);
        Drain(app);
        w.SetCursorHidden(true);
        Assert.True(w.CursorHidden);
        w.SetCursorLocked(true);
        try
        {
            Assert.True(w.CursorLocked);
            MacEvents.RelativeMove(w, 4, -2);
            var motion = Assert.Single(Drain(app), x => x.Kind == PlatformEventKind.PointerRelativeMotion);
            Assert.Equal((4f * w.Scale, -2f * w.Scale), (motion.DeltaX, motion.DeltaY));
        }
        finally
        {
            w.SetCursorLocked(false);
            w.SetCursorHidden(false);
        }

        Assert.False(w.CursorLocked);
    });

    [Fact]
    public void PowerReadsTheSourceHoldsTheMacAwakeAndHearsTheWorkspace() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var power = app.Power;
        Assert.True(power.Capabilities.HasFlag(PowerCapabilities.SuspendResume | PowerCapabilities.PreventSleep | PowerCapabilities.IdleTimeQuery));
        Assert.NotEqual(PowerSource.Unknown, power.Status.Source);
        Assert.True(power.IdleTime >= TimeSpan.Zero);

        // The hold is a power assertion; pmset lists it under the reason it was given.
        var reason = "oneplatform test hold " + Guid.NewGuid().ToString("N");
        var hold = power.PreventSleep(PowerInhibit.Sleep | PowerInhibit.Idle, reason);
        var listed = Pmset();
        Assert.Contains(reason, listed, StringComparison.Ordinal);
        hold.Dispose();
        Assert.DoesNotContain(reason, Pmset(), StringComparison.Ordinal);

        // The workspace's own notification centre (this process only) carries the sleep and wake notices; posting them here makes no Mac sleep.
        var center = Msg.Obj(Msg.Obj(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("notificationCenter"));
        Msg.Void(center, ObjC.Sel("postNotificationName:object:"), ObjC.NSString("NSWorkspaceWillSleepNotification"), (nint)0);
        Msg.Void(center, ObjC.Sel("postNotificationName:object:"), ObjC.NSString("NSWorkspaceDidWakeNotification"), (nint)0);
        var events = Drain(app).Where(e => e.Kind == PlatformEventKind.Power).Select(e => e.PowerKind).ToArray();
        Assert.Equal([PowerEventKind.Suspending, PowerEventKind.Resumed], events);

        power.SetIdleThreshold(TimeSpan.FromSeconds(1));
        power.SetIdleThreshold(null);
    });

    [Fact]
    public void TheClipboardRoundTripsThroughThePasteboard() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        Assert.True(app.Clipboard.IsAvailable);
        Assert.False(app.Clipboard.Supports(ClipboardSelection.Primary));
        var text = "oneplatform clipboard: héllo 世界 😀\nsecond line";
        Assert.True(app.Clipboard.SetText(text));
        Assert.Equal(text, app.Clipboard.GetText());

        // Another program sees the same text.
        var read = Run("/usr/bin/pbpaste", null);
        Assert.Equal(text, read);

        Run("/usr/bin/pbcopy", "from another program");
        Assert.Equal("from another program", app.Clipboard.GetText());
        Assert.False(app.Clipboard.SetText(new string('x', PlatformClipboard.MaxTextBytes + 1)));
    });

    [Fact]
    public void PollingControllersWithNoneConnectedIsQuiet() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa });
        Show(app);
        var events = Drain(app, 20);

        // A Mac with a controller attached would add GamepadConnected here; the framework itself must load and answer either way.
        Assert.All(events.Where(e => e.Kind is PlatformEventKind.GamepadConnected or PlatformEventKind.GamepadDisconnected), e => Assert.True(e.GamepadId >= 1000));
        Assert.True(ObjC.LoadGameController());
        using var pool = new Pool();
        var list = ObjC.Send(ObjC.Class("GCController"), "controllers");
        Assert.NotEqual(0, list);
    });

    private static void PumpUntil(PlatformApp app, Func<bool> done, int timeoutMs)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!done() && Environment.TickCount64 < end)
        {
            app.PumpEvents(20);
            while (app.TryGetEvent(out _))
            {
            }
        }
    }

    private static string Pmset()
    {
        var info = new ProcessStartInfo("/usr/bin/pmset", "-g assertions") { RedirectStandardOutput = true, UseShellExecute = false };
        using var p = Process.Start(info)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text;
    }

    private static string Run(string exe, string? stdin)
    {
        using var p = Process.Start(new ProcessStartInfo(exe) { RedirectStandardInput = stdin is not null, RedirectStandardOutput = true, UseShellExecute = false })!;
        if (stdin is not null)
        {
            p.StandardInput.Write(stdin);
            p.StandardInput.Close();
        }

        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private sealed class PointComparer : IEqualityComparer<(float X, float Y)>
    {
        public bool Equals((float X, float Y) a, (float X, float Y) b) => Math.Abs(a.X - b.X) < 0.51f && Math.Abs(a.Y - b.Y) < 0.51f;

        public int GetHashCode((float X, float Y) p) => 0;
    }
}

/// <summary>Builds the <c>NSEvent</c>s and text-input calls the system would send, and delivers them the way it does.</summary>
internal static class MacEvents
{
    public static void Key(CocoaWindow w, bool down, int code, string characters, ulong flags = 0)
    {
        using var pool = new Pool();
        var ev = Msg.Obj(
            ObjC.Class("NSEvent"),
            ObjC.Sel("keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:"),
            (nuint)(down ? 10 : 11),
            default(CGPoint),
            (nuint)flags,
            0.0,
            Msg.Obj(w.WindowObject, ObjC.Sel("windowNumber")),
            (nint)0,
            ObjC.NSString(characters),
            ObjC.NSString(characters.ToLowerInvariant()),
            (byte)0,
            (ushort)code);
        Msg.Void(w.WindowObject, ObjC.Sel("sendEvent:"), ev);
    }

    /// <summary>A mouse event at a point in window coordinates (points, origin bottom left). Types: 1 left down, 2 left up, 3 right down, 4 right up, 5 moved.</summary>
    public static void Mouse(CocoaWindow w, int type, double x, double y, ulong flags = 0, bool deliverToView = false)
    {
        using var pool = new Pool();
        var ev = Msg.Obj(
            ObjC.Class("NSEvent"),
            ObjC.Sel("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
            (nuint)type,
            new CGPoint { X = x, Y = y },
            (nuint)flags,
            0.0,
            Msg.Obj(w.WindowObject, ObjC.Sel("windowNumber")),
            (nint)0,
            (nint)1,
            (nint)1,
            1f);
        if (deliverToView)
        {
            // Mouse-moved events reach the view through the window's tracking machinery, which needs a real pointer over the window.
            Msg.Void(w.ViewObject, ObjC.Sel("mouseMoved:"), ev);
            return;
        }

        Msg.Void(w.WindowObject, ObjC.Sel("sendEvent:"), ev);
    }

    /// <summary>A mouse-moved event that carries relative motion, which the NSEvent factory cannot set; it comes from a Quartz event.</summary>
    public static void RelativeMove(CocoaWindow w, int deltaX, int deltaY)
    {
        using var pool = new Pool();
        var cg = CgEvents.MouseMoved(deltaX, deltaY);
        var ev = Msg.Obj(ObjC.Class("NSEvent"), ObjC.Sel("eventWithCGEvent:"), cg);
        Msg.Void(w.ViewObject, ObjC.Sel("mouseMoved:"), ev);
        CgEvents.Release(cg);
    }

    public static void Scroll(CocoaWindow w, double dx, double dy, bool precise)
    {
        using var pool = new Pool();
        var cg = CgEvents.Scroll((int)dy, (int)dx, precise);
        var ev = Msg.Obj(ObjC.Class("NSEvent"), ObjC.Sel("eventWithCGEvent:"), cg);
        Msg.Void(w.ViewObject, ObjC.Sel("scrollWheel:"), ev);
        CgEvents.Release(cg);
    }

    public static void SetMarkedText(nint view, string text, int selectionStart, int selectionLength)
    {
        using var pool = new Pool();
        Msg.Void(view, ObjC.Sel("setMarkedText:selectedRange:replacementRange:"), ObjC.NSString(text), (nuint)selectionStart, (nuint)selectionLength, OnePlatform.Cocoa.NSRange.NotFound, (nuint)0);
    }

    public static void InsertText(nint view, string text)
    {
        using var pool = new Pool();
        Msg.Void(view, ObjC.Sel("insertText:replacementRange:"), ObjC.NSString(text), OnePlatform.Cocoa.NSRange.NotFound, (nuint)0);
    }
}

/// <summary>Quartz events, the lower layer of NSEvent, used where the NSEvent factory cannot set a field.</summary>
internal static unsafe partial class CgEvents
{
    private const string Lib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [LibraryImport(Lib)]
    private static partial nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);

    [LibraryImport(Lib)]
    private static partial void CGEventSetIntegerValueField(nint ev, uint field, long value);

    [LibraryImport(Lib)]
    private static partial void CFRelease(nint obj);

    public static nint Scroll(int dy, int dx, bool precise)
    {
        // kCGScrollEventUnitPixel is 0 and kCGScrollEventUnitLine is 1; field 88 is kCGScrollWheelEventIsContinuous.
        var ev = CGEventCreateScrollWheelEvent2(0, precise ? 0u : 1u, 2, dy, dx, 0);
        CGEventSetIntegerValueField(ev, 88, precise ? 1 : 0);
        return ev;
    }

    public static nint MouseMoved(int dx, int dy)
    {
        // kCGEventMouseMoved is 5; the delta fields are kCGMouseEventDeltaX (4) and kCGMouseEventDeltaY (5).
        var create = (delegate* unmanaged<nint, uint, CGPoint, uint, nint>)NativeLibrary.GetExport(NativeLibrary.Load(Lib), "CGEventCreateMouseEvent");
        var ev = create(0, 5, default, 0);
        CGEventSetIntegerValueField(ev, 4, dx);
        CGEventSetIntegerValueField(ev, 5, dy);
        return ev;
    }

    public static void Release(nint ev) => CFRelease(ev);
}
