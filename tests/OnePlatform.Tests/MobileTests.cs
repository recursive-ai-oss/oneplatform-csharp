namespace OnePlatform.Tests;

public class MobileTests
{
    private static PlatformApp NewApp(bool emulate = true) =>
        PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false, TouchEmulatesPointer = emulate });

    private static List<PlatformEvent> Drain(PlatformApp app)
    {
        var events = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            events.Add(e);
        }

        return events;
    }

    // ---- touch tracking ----

    [Fact]
    public void TheFirstFingerIsPrimaryUntilItLiftsAndThenTheNextOneIs()
    {
        using var app = NewApp(emulate: false);
        var w = app.CreateWindow().Id;
        app.Injector.TouchDown(w, 4, 10, 10);
        app.Injector.TouchDown(w, 7, 50, 50);
        app.Injector.TouchMove(w, 7, 51, 50);
        app.Injector.TouchUp(w, 4, 10, 10);
        app.Injector.TouchMove(w, 7, 52, 50);
        app.Injector.TouchDown(w, 4, 90, 90);

        var touches = Drain(app);
        Assert.Equal([true, false, false, true, false, true], touches.Select(e => e.IsPrimary));
        Assert.All(touches, e => Assert.Equal(PointerKind.Touch, e.PointerType));
    }

    [Fact]
    public void AFingerThatIsCancelledReleasesThePrimaryRole()
    {
        using var app = NewApp(emulate: false);
        var w = app.CreateWindow().Id;
        app.Injector.TouchDown(w, 1, 5, 5);
        app.Injector.TouchCancel(w, 1);
        app.Injector.TouchDown(w, 2, 6, 6);

        var touches = Drain(app);
        Assert.Equal([true, true, true], touches.Select(e => e.IsPrimary));
        Assert.Equal(PlatformEventKind.TouchCancel, touches[1].Kind);
    }

    [Fact]
    public void APenKeepsItsKindAndItsPressureAndDrivesThePointerAsAPen()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        app.Injector.TouchDown(w, 0, 30, 40, 0.6f, PointerKind.Pen);
        app.Injector.TouchMove(w, 0, 31, 41, 0.8f, PointerKind.Pen);
        app.Injector.TouchUp(w, 0, 31, 41);

        var events = Drain(app);
        var down = events[0];
        Assert.Equal((PointerKind.Pen, 0.6f, true), (down.PointerType, down.Pressure, down.IsPrimary));
        Assert.Equal(0.8f, events.Single(e => e.Kind == PlatformEventKind.TouchMove).Pressure);
        // The mouse edges made from the pen say a pen made them, as Pointer Events does.
        Assert.All(events.Where(e => e.Kind is PlatformEventKind.PointerMoved or PlatformEventKind.PointerButtonDown).Take(2), e => Assert.Equal(PointerKind.Pen, e.PointerType));
    }

    [Fact]
    public void AMouseIsAlwaysPrimaryAndIsAMouse()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        app.Injector.PointerMove(w, 5, 5);
        app.Injector.PointerButton(w, MouseButton.Left, true);

        Assert.All(Drain(app), e =>
        {
            Assert.Equal(PointerKind.Mouse, e.PointerType);
            Assert.True(e.IsPrimary);
        });
    }

    [Fact]
    public void ASwipeIsADownEqualMovesAndAnUp()
    {
        using var app = NewApp(emulate: false);
        var w = app.CreateWindow().Id;
        app.Injector.Swipe(w, 100, 400, 100, 0, steps: 4);

        var events = Drain(app);
        Assert.Equal(
            [PlatformEventKind.TouchDown, PlatformEventKind.TouchMove, PlatformEventKind.TouchMove, PlatformEventKind.TouchMove, PlatformEventKind.TouchMove, PlatformEventKind.TouchUp],
            events.Select(e => e.Kind));
        Assert.Equal([400f, 300f, 200f, 100f, 0f, 0f], events.Select(e => e.Y));
        Assert.Equal(0, app.Input.TouchCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => app.Injector.Swipe(w, 0, 0, 1, 1, steps: 0));
    }

    [Fact]
    public void APinchMovesTwoFingersApartSymmetrically()
    {
        using var app = NewApp(emulate: false);
        var w = app.CreateWindow().Id;
        app.Injector.Pinch(w, 200, 300, 100, 300, steps: 2);

        var events = Drain(app);
        var finger0 = events.Where(e => e.TouchId == 0).Select(e => e.X).ToArray();
        var finger1 = events.Where(e => e.TouchId == 1).Select(e => e.X).ToArray();
        Assert.Equal([150f, 100f, 50f, 50f], finger0);
        Assert.Equal([250f, 300f, 350f, 350f], finger1);
        Assert.Equal([true, false], events.Where(e => e.Kind == PlatformEventKind.TouchDown).Select(e => e.IsPrimary));
    }

    // ---- keyboard, insets, orientation ----

    [Fact]
    public void TheKeyboardHeightIsStoredReportedOnceAndCombinedWithTheSafeArea()
    {
        using var app = NewApp();
        var window = app.CreateWindow(new WindowOptions { Width = 1080, Height = 2400 });
        app.Injector.SafeAreaChanged(window.Id, new EdgeInsets(0, 120, 0, 60));
        app.Injector.KeyboardChanged(window.Id, 900);
        app.Injector.KeyboardChanged(window.Id, 900);

        var events = Drain(app);
        Assert.Equal([PlatformEventKind.SafeAreaChanged, PlatformEventKind.KeyboardChanged], events.Select(e => e.Kind));
        Assert.Equal(900, events[1].Height);
        Assert.True(window.KeyboardVisible);
        Assert.Equal(new EdgeInsets(0, 120, 0, 900), window.ContentInsets);
        Assert.Equal(new ScreenRect(0, 120, 1080, 1380), window.VisibleArea);

        app.Injector.KeyboardChanged(window.Id, 0);
        Assert.False(window.KeyboardVisible);
        Assert.Equal(new EdgeInsets(0, 120, 0, 60), window.ContentInsets);
    }

    [Fact]
    public void AnOrientationChangeIsReportedOnceAndANegativeKeyboardHeightIsZero()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        app.Injector.OrientationChanged(window.Id, ScreenOrientation.LandscapeLeft);
        app.Injector.OrientationChanged(window.Id, ScreenOrientation.LandscapeLeft);
        app.Injector.KeyboardChanged(window.Id, -5);

        var events = Drain(app);
        Assert.Equal([PlatformEventKind.OrientationChanged], events.Select(e => e.Kind));
        Assert.Equal(ScreenOrientation.LandscapeLeft, window.Orientation);
        Assert.Equal(0, window.KeyboardHeight);
    }

    [Fact]
    public void InjectingForAWindowThatDoesNotExistIsAnError() =>
        Assert.Throws<ArgumentException>(() =>
        {
            using var app = NewApp();
            app.Injector.KeyboardChanged(99, 10);
        });

    [Fact]
    public void InsetMathNeverGoesNegativeAndRevealsAFieldBehindTheKeyboard()
    {
        Assert.Equal(new EdgeInsets(1, 2, 3, 40), WindowInsets.Combine(new EdgeInsets(1, 2, 3, 40), 0));
        Assert.Equal(new EdgeInsets(1, 2, 3, 500), WindowInsets.Combine(new EdgeInsets(1, 2, 3, 40), 500));
        Assert.Equal(new ScreenRect(10, 20, 0, 0), WindowInsets.Remaining(100, 100, new EdgeInsets(10, 20, 500, 500)));
        Assert.Equal(new ScreenRect(0, 0, 100, 60), WindowInsets.Remaining(100, 100, new EdgeInsets(0, 0, 0, 40)));
        Assert.Equal(new ScreenRect(0, 0, 0, 0), WindowInsets.Remaining(-4, -4, default));

        // A 2400 px window with a 900 px keyboard shows down to y = 1500: a field ending at 1700 must move up by 200 + margin.
        Assert.Equal(200, WindowInsets.ScrollToReveal(1700, 2400, 900));
        Assert.Equal(232, WindowInsets.ScrollToReveal(1700, 2400, 900, 32));
        Assert.Equal(0, WindowInsets.ScrollToReveal(1000, 2400, 900, 32));
        Assert.Equal(0, WindowInsets.ScrollToReveal(1000, 2400, -1));
    }

    // ---- text input ----

    [Fact]
    public void TextInputOptionsAreKeptWhileAFieldIsActiveAndResetWhenItIsNot()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        var options = new TextInputOptions { Keyboard = KeyboardType.Email, ReturnKey = ReturnKey.Next };
        window.SetTextInput(true, options, 10, 20, 2, 30);
        Assert.True(window.TextInputActive);
        Assert.Same(options, window.TextInputOptions);
        Assert.Equal((10, 20, 2, 30), window.TextInputArea);

        window.SetTextInput(false);
        Assert.False(window.TextInputActive);
        Assert.Equal(new TextInputOptions(), window.TextInputOptions);
        Assert.Throws<ArgumentNullException>(() => window.SetTextInput(true, null!));
    }

    [Fact]
    public void ACompositionIsPreeditThenCommitAndTheInputStateFollowsIt()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        app.Injector.Composition(w, "に");
        app.Injector.Composition(w, "にほ", 1, 2);
        app.Injector.Composition(w, "");
        app.Injector.Text(w, "日本");

        var events = Drain(app);
        Assert.Equal(
            [PlatformEventKind.TextComposition, PlatformEventKind.TextComposition, PlatformEventKind.TextComposition, PlatformEventKind.TextInput],
            events.Select(e => e.Kind));
        Assert.Equal(["に", "にほ", "", "日本"], events.Select(e => e.Text));
        Assert.Equal((1, 2), (events[1].CursorStart, events[1].CursorEnd));
        Assert.Equal(("に".Length, "に".Length), (events[0].CursorStart, events[0].CursorEnd));
    }

    [Fact]
    public void OpeningAnAddressChecksTheAddressAndSaysWhenTheBackendHasNoBrowser()
    {
        using var app = NewApp();
        Assert.Throws<ArgumentException>(() => app.OpenUrl("not a url"));
        Assert.Throws<ArgumentException>(() => app.OpenUrl("file:///etc/passwd"));
        var missing = Assert.Throws<MobileCapabilityException>(() => app.OpenUrl("https://example.com"));
        Assert.Contains("Opening a web address", missing.Message);
        Assert.Contains("expected", missing.Message);
        Assert.Throws<ArgumentException>(() => app.Share(new ShareRequest("")));
        Assert.Throws<MobileCapabilityException>(() => app.Share(new ShareRequest("hello", "title")));
    }

    // ---- Android and iOS tables ----

    [Theory]
    [InlineData(KeyboardType.Text, ReturnKey.Default, false, 0x1 | 0x80000, 0)]
    [InlineData(KeyboardType.Text, ReturnKey.Default, true, 0x1 | 0x8000, 0)]
    [InlineData(KeyboardType.Email, ReturnKey.Next, false, 0x1 | 0x20 | 0x80000, 5)]
    [InlineData(KeyboardType.Url, ReturnKey.Go, false, 0x1 | 0x10 | 0x80000, 2)]
    [InlineData(KeyboardType.Password, ReturnKey.Done, false, 0x1 | 0x80 | 0x80000, 6)]
    [InlineData(KeyboardType.Number, ReturnKey.Search, false, 0x2 | 0x2000, 3)]
    [InlineData(KeyboardType.Phone, ReturnKey.Send, false, 0x3, 4)]
    [InlineData(KeyboardType.Text, ReturnKey.NewLine, false, 0x1 | 0x80000 | 0x20000, 1)]
    public void AndroidInputTypesAndActionsAreThePublishedConstants(KeyboardType keyboard, ReturnKey key, bool autocorrect, int inputType, int ime)
    {
        var map = AndroidInputMap.Map(new TextInputOptions { Keyboard = keyboard, ReturnKey = key, Autocorrect = autocorrect });
        Assert.Equal((inputType, ime), map);
    }

    [Fact]
    public void OnlyNonDefaultOptionsNeedTheInputConnection()
    {
        Assert.False(AndroidInputMap.NeedsInputConnection(new TextInputOptions()));
        Assert.True(AndroidInputMap.NeedsInputConnection(new TextInputOptions { Keyboard = KeyboardType.Email }));
        Assert.True(AndroidInputMap.NeedsInputConnection(new TextInputOptions { ReturnKey = ReturnKey.Done }));
    }

    [Theory]
    [InlineData(0, 1080, 2400, ScreenOrientation.Portrait)]
    [InlineData(1, 2400, 1080, ScreenOrientation.LandscapeLeft)]
    [InlineData(2, 1080, 2400, ScreenOrientation.PortraitUpsideDown)]
    [InlineData(3, 2400, 1080, ScreenOrientation.LandscapeRight)]
    [InlineData(0, 2560, 1600, ScreenOrientation.LandscapeRight)]
    [InlineData(1, 1600, 2560, ScreenOrientation.Portrait)]
    [InlineData(7, 10, 10, ScreenOrientation.Unknown)]
    public void AndroidOrientationFollowsTheDisplayRotationAndTheNaturalShape(int rotation, int width, int height, ScreenOrientation expected) =>
        Assert.Equal(expected, AndroidInputMap.Orientation(rotation, width, height));

    [Fact]
    public void AndroidToolTypesBecomePointerKinds()
    {
        Assert.Equal(PointerKind.Touch, AndroidInputMap.Pointer(AndroidNative.ToolTypeFinger));
        Assert.Equal(PointerKind.Pen, AndroidInputMap.Pointer(AndroidNative.ToolTypeStylus));
        Assert.Equal(PointerKind.Pen, AndroidInputMap.Pointer(AndroidNative.ToolTypeEraser));
        Assert.Equal(PointerKind.Mouse, AndroidInputMap.Pointer(AndroidNative.ToolTypeMouse));
        Assert.Equal(PointerKind.Touch, AndroidInputMap.Pointer(0));
    }

    [Fact]
    public unsafe void PixelsAreSwappedToRgbaClippedToTheBufferAndMadeOpaque()
    {
        // A 3x2 picture into a 2x2 buffer whose rows are 4 pixels apart: the third column is cut, the padding is left alone.
        byte[] bgra =
        [
            1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0,
            11, 12, 13, 0, 14, 15, 16, 0, 17, 18, 19, 0,
        ];
        var buffer = new byte[4 * 2 * 4];
        Array.Fill(buffer, (byte)0xee);
        fixed (byte* p = buffer)
        {
            Assert.Equal(2, AndroidInputMap.CopyBgraToRgba(bgra, 3, 2, p, 2, 2, 4));
        }

        Assert.Equal([3, 2, 1, 255, 6, 5, 4, 255], buffer[..8]);
        Assert.Equal([0xee, 0xee, 0xee, 0xee], buffer[8..12]);
        Assert.Equal([13, 12, 11, 255, 16, 15, 14, 255], buffer[16..24]);
    }

    [Fact]
    public void IosKeyboardAndReturnKeyTypesAreUiKitsConstants()
    {
        Assert.Equal(7, IosInputMap.KeyboardTypeFor(KeyboardType.Email));
        Assert.Equal(3, IosInputMap.KeyboardTypeFor(KeyboardType.Url));
        Assert.Equal(8, IosInputMap.KeyboardTypeFor(KeyboardType.Number));
        Assert.Equal(5, IosInputMap.KeyboardTypeFor(KeyboardType.Phone));
        Assert.Equal(0, IosInputMap.KeyboardTypeFor(KeyboardType.Password));
        Assert.Equal(9, IosInputMap.ReturnKeyTypeFor(ReturnKey.Done));
        Assert.Equal(1, IosInputMap.ReturnKeyTypeFor(ReturnKey.Go));
        Assert.Equal(4, IosInputMap.ReturnKeyTypeFor(ReturnKey.Next));
        Assert.Equal(6, IosInputMap.ReturnKeyTypeFor(ReturnKey.Search));
        Assert.Equal(7, IosInputMap.ReturnKeyTypeFor(ReturnKey.Send));
        Assert.Equal(0, IosInputMap.ReturnKeyTypeFor(ReturnKey.NewLine));
    }

    [Fact]
    public void IosLandscapeNamesAreFlippedBecauseUiKitNamesTheHomeSide()
    {
        Assert.Equal(ScreenOrientation.Portrait, IosOrientation.FromInterface(1));
        Assert.Equal(ScreenOrientation.PortraitUpsideDown, IosOrientation.FromInterface(2));
        Assert.Equal(ScreenOrientation.LandscapeLeft, IosOrientation.FromInterface(3));
        Assert.Equal(ScreenOrientation.LandscapeRight, IosOrientation.FromInterface(4));
        Assert.Equal(ScreenOrientation.Unknown, IosOrientation.FromInterface(0));
    }

    [Fact]
    public void SystemBarsAreVisibleByDefaultAndADesktopWindowIgnoresHiding()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.Equal(SystemBars.Visible, window.SystemBars);
        Assert.Equal(SystemBars.Hidden, new WindowOptions { SystemBars = SystemBars.Hidden }.SystemBars);
        window.SetSystemBars(SystemBars.Hidden);
        Assert.Equal(SystemBars.Hidden, window.SystemBars);
        Assert.False(window.IsFullscreen);
    }

    [Fact]
    public void StatusBarStyleIsAutoByDefaultAndADesktopWindowTakesAnyStyleWithoutError()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.Equal(SystemBarStyle.Auto, window.SystemBarStyle);
        window.SetSystemBarStyle(SystemBarStyle.DarkContent);
        Assert.Equal(SystemBarStyle.DarkContent, window.SystemBarStyle);
        window.SetSystemBarStyle(SystemBarStyle.Auto);
        Assert.Equal(SystemBarStyle.LightContent, new WindowOptions { SystemBarStyle = SystemBarStyle.LightContent }.SystemBarStyle);
    }

    [Fact]
    public void WakeEndsATimedPumpEarlyAndAWakeBeforeThePumpIsNotLost()
    {
        using var app = NewApp();
        app.CreateWindow();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var waker = new Thread(() =>
        {
            Thread.Sleep(100);
            app.Wake();
        });
        waker.Start();
        app.PumpEvents(5000);
        waker.Join();
        Assert.True(watch.ElapsedMilliseconds < 3000);
        app.Wake();
        watch.Restart();
        app.PumpEvents(5000);
        Assert.True(watch.ElapsedMilliseconds < 3000);
    }

    [Fact]
    public void HostingInformationNamesTheManifestAndPlistNeeds()
    {
        Assert.Equal("adjustNothing", MobileHosting.AndroidWindowSoftInputMode);
        Assert.Contains("orientation", MobileHosting.AndroidConfigChanges);
        Assert.Contains("screenSize", MobileHosting.AndroidConfigChanges);
        Assert.Contains("keyboardHidden", MobileHosting.AndroidConfigChanges);
        var keys = MobileHosting.IosInfoPlistKeys().Select(k => k.Key).ToArray();
        Assert.Contains("UIApplicationSceneManifest", keys);
        Assert.Contains("UIRequiresFullScreen", keys);
        Assert.Contains("UIApplicationSupportsIndirectInputEvents", keys);
        Assert.DoesNotContain("UIStatusBarHidden", keys);
        Assert.Contains(MobileHosting.IosInfoPlistKeys(), k => k.Key == "UIApplicationSceneManifest" && k.XmlValue.Contains("OnePlatformSceneDelegate", StringComparison.Ordinal));
    }
}
