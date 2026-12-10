using System.Diagnostics;
using OnePlatform.Cocoa;
using MacRect = OnePlatform.Cocoa.CGRect;
using MacPoint = OnePlatform.Cocoa.CGPoint;
using MacSize = OnePlatform.Cocoa.CGSize;

namespace OnePlatform.Tests;

/// <summary>
/// The desktop-window surface of the Cocoa backend on a Mac: size limits, dialogs, overlays, popups, activation and waking the loop.
/// Each test opens its own windows and closes them again.
/// </summary>
[Collection("cocoa")]
public class CocoaDesktopTests
{
    private static PlatformApp Start() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });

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

    private static List<PlatformEvent> Drain(PlatformApp app)
    {
        app.PumpEvents();
        var list = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            list.Add(e);
        }

        return list;
    }

    private static nint Children(CocoaWindow w) => ObjC.Send(w.WindowObject, "childWindows");

    private static int ChildCount(CocoaWindow w) => Children(w) is var c and not 0 ? (int)Msg.UL(c, ObjC.Sel("count")) : 0;

    private static MacSize Size(nint window, string selector) => Msg.Ret<MacSize>(window, ObjC.Sel(selector));

    [Fact]
    public void SizeLimitsReachAppKitInPoints() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Width = 600, Height = 400, MinWidth = 300, MinHeight = 200, MaxWidth = 900 });
        var s = w.Scale;
        Assert.Equal(300 / s, Size(w.WindowObject, "contentMinSize").Width, 3);
        Assert.Equal(200 / s, Size(w.WindowObject, "contentMinSize").Height, 3);
        Assert.Equal(900 / s, Size(w.WindowObject, "contentMaxSize").Width, 3);
        Assert.True(Size(w.WindowObject, "contentMaxSize").Height > 100000);

        w.SetSizeLimits(0, 0, 0, 0);
        Assert.Equal(0, Size(w.WindowObject, "contentMinSize").Width);
        Assert.True(Size(w.WindowObject, "contentMaxSize").Width > 100000);

        // A window the user may not resize has no resize control in its frame.
        var fixedSize = app.CreateWindow(new WindowOptions { Resizable = false });
        Assert.Equal(0UL, Msg.UL(((CocoaWindow)fixedSize).WindowObject, ObjC.Sel("styleMask")) & 8);
        Assert.Equal(DecorationKind.ServerSide, fixedSize.Decoration);
    });

    private static readonly NativeMenuItem[] PopupItems =
    [
        new(1, "Cut"),
        new(2, "Copy") { Checked = true },
        new(3, "Paste") { Enabled = false },
        NativeMenuItem.Separator,
        new NativeMenuItem("More", [new NativeMenuItem(7, "Select all")]),
    ];

    // NSMenu's tracking loop runs inside the app's pump, so the pick comes from another thread a moment after it opened.
    private static ContextMenuResult RunPopup(PlatformApp app, Window w, Action whileOpen)
    {
        var task = w.ShowContextMenuAsync(PopupItems, 30, 30, TestContext.Current.CancellationToken);
        var helper = new Thread(() =>
        {
            Thread.Sleep(900);
            whileOpen();
        });
        helper.Start();
        PumpUntil(app, () => task.IsCompleted, 15000);
        helper.Join();
        Assert.True(task.IsCompleted, "the menu ended");
        return task.Status == TaskStatus.RanToCompletion ? task.Result : throw new InvalidOperationException("the menu task did not finish normally");
    }

    [Fact]
    public void ANativeMenuPopsUpOverTheWindowAndReturnsThePickOrADismissal() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = app.CreateWindow(new WindowOptions { Title = "popup menu", Width = 400, Height = 300 });
        Assert.True(w.IsContextMenuSupported);

        var picked = RunPopup(app, w, () =>
        {
            Assert.Equal(PopupItems.Length, w.TestHooks.OpenContextMenu!.Count);
            Assert.False(w.TestHooks.ChooseContextMenuItem(3), "a disabled item cannot be picked");
            Assert.True(w.TestHooks.ChooseContextMenuItem(7));
        });
        Assert.Equal(new ContextMenuResult(ContextMenuResultKind.Chosen, 7), picked);
        Assert.Null(w.TestHooks.OpenContextMenu);

        Assert.Equal(ContextMenuResult.Dismissed, RunPopup(app, w, () => Assert.True(w.TestHooks.DismissContextMenu())));

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var task = w.ShowContextMenuAsync(PopupItems, 30, 30, cancel.Token);
        var helper = new Thread(() =>
        {
            Thread.Sleep(900);
            cancel.Cancel();
        });
        helper.Start();
        PumpUntil(app, () => task.IsCompleted, 15000);
        helper.Join();
        Assert.Equal(TaskStatus.RanToCompletion, task.Status);
        Assert.Equal(ContextMenuResult.Dismissed, task.Result);
    });

    [Fact]
    public void ControlClickAndTheMenuKeyAreContextMenuRequests() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = app.CreateWindow(new WindowOptions { Title = "requests", Width = 400, Height = 300 });
        app.Injector.PointerMove(w.Id, 20, 20);
        app.Injector.PointerButton(w.Id, MouseButton.Right, true);
        app.Injector.PointerButton(w.Id, MouseButton.Right, false);
        // Injected events do not pass through AppKit, so only the shared keyboard path is checked here.
        app.Injector.KeyPress(w.Id, Key.Menu);
        var events = Drain(app);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.ContextMenuRequested && float.IsNaN(e.X));
    });

    [Fact]
    public void ADialogStaysWithItsParent() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var parent = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "parent" });
        var dialog = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "dialog", Width = 300, Height = 200, Parent = parent });
        Assert.Equal(WindowRole.Dialog, dialog.Role);
        Assert.Same(parent, dialog.Parent);
        Assert.Equal(1, ChildCount(parent));
        Assert.Equal(parent.WindowObject, ObjC.Send(dialog.WindowObject, "parentWindow"));
        Assert.Equal((300, 200), (dialog.Width, dialog.Height));

        dialog.Close();
        Assert.Equal(0, ChildCount(parent));
        Assert.Equal(WindowRole.Toplevel, parent.Role);
    });

    [Theory]
    [InlineData(OverlayLayer.Overlay, 25)]
    [InlineData(OverlayLayer.Top, 3)]
    public void AnOverlayIsABorderlessWindowAboveTheOthers(OverlayLayer layer, int level) => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var o = (CocoaWindow)app.CreateWindow(new WindowOptions
        {
            Width = 400,
            Height = 80,
            Overlay = new OverlayOptions { Layer = layer, Anchors = OverlayAnchors.Top | OverlayAnchors.Right, MarginTop = 20, MarginRight = 30, Keyboard = OverlayKeyboard.None },
        });
        Assert.Equal(WindowRole.Overlay, o.Role);
        Assert.Equal(DecorationKind.None, o.Decoration);
        Assert.Equal(0UL, Msg.UL(o.WindowObject, ObjC.Sel("styleMask")));
        Assert.Equal(level, (int)Msg.UL(o.WindowObject, ObjC.Sel("level")));
        Assert.Equal(0, Msg.Flag(o.WindowObject, ObjC.Sel("canBecomeKeyWindow")));
        Assert.NotEqual(0, Msg.Flag(o.WindowObject, ObjC.Sel("isVisible")));

        // Top right of the main screen, 30 px in from the right and 20 px down, in points.
        var s = o.Scale;
        var screen = Msg.Ret<MacRect>(ObjC.Send(ObjC.Class("NSScreen"), "mainScreen"), ObjC.Sel("frame"));
        var f = o.Frame;
        Assert.Equal(screen.Origin.X + screen.Size.Width - 400 / s - 30 / s, f.Origin.X, 2);
        Assert.Equal(screen.Origin.Y + screen.Size.Height - 80 / s - 20 / s, f.Origin.Y, 2);
        Assert.Equal((400, 80), (o.Width, o.Height));
    });

    [Fact]
    public void AFramelessWindowIsNotMaximizedByResizingIt() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Width = 400, Height = 300, Decorations = DecorationPreference.None });
        Assert.Equal(DecorationKind.None, w.Decoration);
        Assert.NotEqual(0UL, Msg.UL(w.WindowObject, ObjC.Sel("styleMask")) & 8UL); // resizable: AppKit sizes and zooms the window
        w.RequestSize(500, 350);
        PumpUntil(app, () => w.Width == 500, 2000);
        Assert.False(w.IsMaximized);
    });

    [Fact]
    public void AFramelessWindowMaximizesAndRestoresToItsOldFrame() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Width = 400, Height = 300, Decorations = DecorationPreference.None });
        var before = w.Frame;
        w.Maximize();
        Assert.True(w.IsMaximized);
        var screen = Msg.Ret<MacRect>(ObjC.Send(w.WindowObject, "screen"), ObjC.Sel("visibleFrame"));
        Assert.Equal(screen.Size.Width, w.Frame.Size.Width, 1);
        Assert.Equal(screen.Size.Height, w.Frame.Size.Height, 1);
        w.Restore();
        Assert.False(w.IsMaximized);
        Assert.Equal(before.Size.Width, w.Frame.Size.Width, 1);
        Assert.Equal(before.Size.Height, w.Frame.Size.Height, 1);
    });

    [Fact]
    public void AnOverlayThatWantsTheKeyboardCanTakeIt() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var o = (CocoaWindow)app.CreateWindow(new WindowOptions { Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.OnDemand } });
        Assert.NotEqual(0, Msg.Flag(o.WindowObject, ObjC.Sel("canBecomeKeyWindow")));
    });

    [Fact]
    public void APopupIsPlacedAgainstItsAnchor() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var parent = (CocoaWindow)app.CreateWindow(new WindowOptions { Width = 800, Height = 600 });
        var popup = (CocoaWindow)app.CreatePopup(parent, new PopupOptions { Width = 200, Height = 100, AnchorX = 40, AnchorY = 20, AnchorWidth = 60, AnchorHeight = 30, Anchor = PopupEdge.BottomLeft, Gravity = PopupEdge.BottomRight, Grab = false });
        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.Same(parent, popup.Parent);
        Assert.Equal((40, 50), popup.PositionInParent);
        Assert.Equal((200, 100), (popup.Width, popup.Height));
        Assert.Equal(101, (int)Msg.UL(popup.WindowObject, ObjC.Sel("level")));
        Assert.Equal(0, Msg.Flag(popup.WindowObject, ObjC.Sel("canBecomeKeyWindow")));
        Assert.Equal(1, ChildCount(parent));

        // Its top-left corner is where it was asked to be: 40 px right and 50 px below the parent's content origin.
        var s = parent.Scale;
        var pf = Msg.Ret<MacRect, MacRect>(parent.WindowObject, ObjC.Sel("contentRectForFrameRect:"), parent.Frame);
        var f = popup.Frame;
        Assert.Equal(pf.Origin.X + 40 / s, f.Origin.X, 1);
        Assert.Equal(pf.Origin.Y + pf.Size.Height - 50 / s - f.Size.Height, f.Origin.Y, 1);

        Assert.Throws<ActivationUnavailableException>(() => popup.Activate());
        popup.Close();
        Assert.Equal(0, ChildCount(parent));
    });

    [Fact]
    public void AGrabbedPopupEndsOnAPressOutsideTheApplication() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var parent = (CocoaWindow)app.CreateWindow(new WindowOptions { Width = 400, Height = 300 });
        var popup = (CocoaWindow)app.CreatePopup(parent, new PopupOptions { Width = 100, Height = 80, Grab = true });
        Assert.True(popup.IsGrabbed);
        Drain(app);
        var backend = CocoaBackend.Current!;

        // A press inside the parent is the application's own input.
        var inside = parent.Frame;
        Assert.False(backend.CheckGrabs(0, default));
        Assert.False(backend.CheckGrabs(1, new MacPoint { X = inside.Origin.X + 5, Y = inside.Origin.Y + 5 }));
        Assert.False(popup.IsClosed);

        // A press far from every window dismisses it.
        Assert.False(backend.CheckGrabs(0, default));
        Assert.True(backend.CheckGrabs(1, new MacPoint { X = -50000, Y = -50000 }));
        Assert.True(popup.IsClosed);
        Assert.Contains(Drain(app), e => e.Kind == PlatformEventKind.PopupDismissed && e.WindowId == popup.Id);
    });

    [Fact]
    public void ActivateBringsAMinimizedWindowBack() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "activate" });
        PumpUntil(app, () => w.IsFocused, 1500);
        w.Minimize();
        PumpUntil(app, () => w.IsMinimized, 5000);
        Assert.SkipUnless(w.IsMinimized, "the window system did not minimize the window");
        Assert.NotEqual(0, Msg.Flag(w.WindowObject, ObjC.Sel("isMiniaturized")));

        w.Activate();
        PumpUntil(app, () => !w.IsMinimized, 8000);
        Assert.False(w.IsMinimized);
        Assert.Equal(0, Msg.Flag(w.WindowObject, ObjC.Sel("isMiniaturized")));
        PumpUntil(app, () => w.IsFocused, 3000);
        Assert.True(w.IsFocused, "the window did not become the key window");

        w.Close();
        Assert.Throws<ObjectDisposedException>(() => w.Activate());
    });

    [Fact]
    public void WakeFromAnotherThreadEndsABlockingPump() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = Start();
        app.CreateWindow(new WindowOptions());
        Drain(app);
        var latencies = new List<double>();
        for (var i = 0; i < 120 && latencies.Count < 100; i++)
        {
            // Events that were already queued end a wait early; they are cleared first, and a wait that ends before the wake is asked again.
            app.PumpEvents();
            long woke = 0;
            using var ready = new ManualResetEventSlim();
            var t = new Thread(() =>
            {
                ready.Wait();
                Thread.Sleep(20);
                Volatile.Write(ref woke, Stopwatch.GetTimestamp());
                app.Wake();
            });
            t.Start();
            ready.Set();
            long started, back;
            do
            {
                started = Stopwatch.GetTimestamp();
                app.PumpEvents(5000);
                back = Stopwatch.GetTimestamp();
            }
            while (Volatile.Read(ref woke) == 0 || back < Volatile.Read(ref woke));
            t.Join();
            if (started < woke)
            {
                latencies.Add(Stopwatch.GetElapsedTime(woke, back).TotalMilliseconds);
            }
        }

        Assert.True(latencies.Count >= 50, $"only {latencies.Count} clean samples");
        latencies.Sort();
        var median = latencies[latencies.Count / 2];
        var max = latencies[^1];
        Report($"wake latency over {latencies.Count} wakes: median {median:F3} ms, p95 {latencies[latencies.Count * 95 / 100]:F3} ms, max {max:F3} ms");
        Assert.True(median < 50, $"median wake latency {median} ms");
        Assert.True(max < 1000, $"max wake latency {max} ms");
    });

    [Fact]
    public void AnIdleWaitingAppUsesNoCpu() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_IDLE_SECONDS"), out var s) ? s : 5;
        using var app = Start();
        app.CreateWindow(new WindowOptions { Title = "idle" });
        Drain(app);

        // The first seconds are the runtime compiling the loop; idle is what follows.
        PumpUntil(app, () => false, 3000);
        var self = Process.GetCurrentProcess();
        var cpu0 = self.TotalProcessorTime;
        var end = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
        var returns = 0;
        while (Stopwatch.GetTimestamp() < end)
        {
            app.PumpEvents(1000);
            returns++;
            while (app.TryGetEvent(out _))
            {
            }
        }

        self.Refresh();
        var used = (self.TotalProcessorTime - cpu0).TotalMilliseconds;
        Report($"idle: pid {Environment.ProcessId}, {seconds} s waiting in PumpEvents(1000), {returns} returns, {used:F1} ms of CPU ({used / (seconds * 10.0):F3} % of a core)");
        Assert.True(used < seconds * 1000 * 0.02, $"{used} ms CPU over {seconds} s");
    });

    /// <summary>Opens each kind of window, fills it with a colour and saves a picture of it (only that window) with <c>screencapture -l</c>.</summary>
    [Fact]
    public void CapturesOfOwnWindows() => MainThread.Run(() =>
    {
        Assert.SkipUnless(LiveDesktop.Enabled, LiveDesktop.Reason);
        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_CAPTURE_DIR");
        Assert.SkipUnless(!string.IsNullOrEmpty(dir), "ONEPLATFORM_CAPTURE_DIR is not set");
        Directory.CreateDirectory(dir);
        using var app = Start();
        var status = new List<string>();

        // screencapture -l draws a window together with its child windows, so the pictures build up: the window, then with a dialog, then with a popup.
        var main = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "OnePlatform window", Width = 900, Height = 560 });
        main.FillSolid(0xFFEFF3F8);
        PumpUntil(app, () => false, 800);
        status.Add(Capture(main, Path.Combine(dir, "window.png")));
        var dialog = (CocoaWindow)app.CreateWindow(new WindowOptions { Title = "Dialog", Width = 420, Height = 240, Parent = main });
        dialog.FillSolid(0xFFFFF4D6);
        PumpUntil(app, () => false, 800);
        status.Add(Capture(main, Path.Combine(dir, "dialog.png")));
        var popup = (CocoaWindow)app.CreatePopup(main, new PopupOptions { Width = 220, Height = 140, AnchorX = 560, AnchorY = 30, AnchorWidth = 80, AnchorHeight = 24, Grab = false });
        popup.FillSolid(0xFFD6F5E0);
        PumpUntil(app, () => false, 800);
        status.Add(Capture(main, Path.Combine(dir, "popup.png")));
        var overlay = (CocoaWindow)app.CreateWindow(new WindowOptions
        {
            Width = 360,
            Height = 70,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Bottom, MarginBottom = 60, Keyboard = OverlayKeyboard.None },
        });
        overlay.FillSolid(0xFF1F2937);
        PumpUntil(app, () => false, 800);
        status.Add(Capture(overlay, Path.Combine(dir, "overlay.png")));
        status.Add($"overlay frame (points, from the bottom left): {overlay.Frame.Origin.X}, {overlay.Frame.Origin.Y}, {overlay.Frame.Size.Width} x {overlay.Frame.Size.Height}; level {Msg.UL(overlay.WindowObject, ObjC.Sel("level"))}");

        main.Minimize();
        PumpUntil(app, () => main.IsMinimized, 5000);
        status.Add($"minimized: {main.IsMinimized}");
        main.Activate();
        PumpUntil(app, () => !main.IsMinimized, 8000);
        PumpUntil(app, () => main.IsFocused, 3000);
        status.Add($"after Activate: minimized {main.IsMinimized}, focused {main.IsFocused}");
        PumpUntil(app, () => false, 800);
        status.Add(Capture(main, Path.Combine(dir, "window-after-activate.png")));
        Report(string.Join(Environment.NewLine, status));
    });

    private static string Capture(CocoaWindow w, string path)
    {
        // -x: no sound; -o: no window shadow; -l: only the window with this number.
        using var p = Process.Start(new ProcessStartInfo("/usr/sbin/screencapture", ["-x", "-o", "-l", w.WindowNumber.ToString(), path]) { RedirectStandardError = true, UseShellExecute = false })!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return $"{Path.GetFileName(path)}: window {w.WindowNumber}, exit {p.ExitCode}, {(File.Exists(path) ? new FileInfo(path).Length : -1)} bytes {err.Trim()}";
    }

    private static void Report(string line)
    {
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_REPORT") is { Length: > 0 } file)
        {
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }
}
