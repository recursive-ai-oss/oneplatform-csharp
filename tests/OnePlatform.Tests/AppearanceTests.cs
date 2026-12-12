using OnePlatform.DBus;
using OnePlatform.Tests.DBus;

namespace OnePlatform.Tests;

/// <summary>Reading the user's appearance settings: the mapping from each system's values, the portal path against a stand-in service, and the change path through the app.</summary>
public sealed class AppearanceTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public AppearanceTests(PrivateBus bus)
    {
        _bus = bus;
    }

    private static DBusValue ReadAllReply(params (string Space, (string Key, DBusValue Value)[] Values)[] spaces) =>
        DBusValue.FromDictionary("s", "a{sv}", spaces.Select(s => new KeyValuePair<DBusValue, DBusValue>(
            DBusValue.FromString(s.Space),
            DBusValue.FromOptions(s.Values.Select(v => new KeyValuePair<string, DBusValue>(v.Key, v.Value))))));

    private static DBusValue Dark(uint scheme) => DBusValue.FromUInt32(scheme);

    [Fact]
    public void DefaultsAreWhatASystemWithNoPreferencesReports()
    {
        var a = SystemAppearance.Default;
        Assert.Equal(ColorScheme.Light, a.ColorScheme);
        Assert.False(a.ReducedMotion);
        Assert.Equal(1.0, a.TextScale);
        Assert.Equal(PointerPrecision.Fine, a.PrimaryPointer);
        Assert.True(a.Hover);
        Assert.Null(a.AccentColor);
    }

    [Theory]
    [InlineData(double.NaN, 1.0)]
    [InlineData(double.PositiveInfinity, 1.0)]
    [InlineData(0.0, 0.5)]
    [InlineData(100.0, 4.0)]
    [InlineData(1.3, 1.3)]
    public void TextScaleIsAlwaysUsable(double given, double expected) =>
        Assert.Equal(expected, (SystemAppearance.Default with { TextScale = given }).TextScale);

    [Fact]
    public void AColorParsesFromHexAndPrintsBack()
    {
        Assert.True(SystemColor.TryParse("#3584E4", out var c));
        Assert.Equal(new SystemColor(0x35, 0x84, 0xE4), c);
        Assert.Equal("#3584e4", c.ToHex());
        Assert.False(SystemColor.TryParse("#12345", out _));
        Assert.False(SystemColor.TryParse("zzzzzz", out _));
        Assert.False(SystemColor.TryParse(null, out _));
    }

    [Fact]
    public void ThePortalsAppearanceNamespaceMapsToTheSnapshot()
    {
        var reply = ReadAllReply((PortalAppearanceSource.AppearanceNamespace, new[]
        {
            ("color-scheme", Dark(1)),
            ("contrast", Dark(1)),
            ("reduced-motion", Dark(1)),
            ("accent-color", DBusValue.FromStruct(DBusValue.FromDouble(1), DBusValue.FromDouble(0), DBusValue.FromDouble(0.5))),
            ("unknown-key", Dark(7)),
        }));
        var a = PortalAppearanceSource.Apply(SystemAppearance.Default, reply);
        Assert.Equal(ColorScheme.Dark, a.ColorScheme);
        Assert.Equal(ContrastPreference.More, a.Contrast);
        Assert.True(a.ReducedMotion);
        Assert.Equal(new SystemColor(255, 0, 128), a.AccentColor);
    }

    [Fact]
    public void NoPreferenceAndAnOutOfRangeAccentMeanDefaults()
    {
        var reply = ReadAllReply((PortalAppearanceSource.AppearanceNamespace, new[]
        {
            ("color-scheme", Dark(0)),
            ("accent-color", DBusValue.FromStruct(DBusValue.FromDouble(-1), DBusValue.FromDouble(-1), DBusValue.FromDouble(-1))),
        }));
        var a = PortalAppearanceSource.Apply(SystemAppearance.Default with { AccentColor = new SystemColor(1, 2, 3) }, reply);
        Assert.Equal(ColorScheme.Light, a.ColorScheme);
        Assert.Null(a.AccentColor);
    }

    [Fact]
    public void ASettingOfTheWrongTypeIsIgnoredNotFatal()
    {
        var reply = ReadAllReply((PortalAppearanceSource.AppearanceNamespace, new[] { ("color-scheme", DBusValue.FromString("dark")) }));
        Assert.Equal(SystemAppearance.Default, PortalAppearanceSource.Apply(SystemAppearance.Default, reply));
    }

    [Fact]
    public void GnomeAndKdeSettingsGiveTextSizeAndAnimations()
    {
        var gnome = PortalAppearanceSource.ApplyOne(SystemAppearance.Default, PortalAppearanceSource.GnomeNamespace, "text-scaling-factor", DBusValue.FromDouble(1.25));
        Assert.Equal(1.25, gnome.TextScale);
        gnome = PortalAppearanceSource.ApplyOne(gnome, PortalAppearanceSource.GnomeNamespace, "enable-animations", DBusValue.FromBoolean(false));
        Assert.True(gnome.ReducedMotion);
        var kde = PortalAppearanceSource.ApplyOne(SystemAppearance.Default, PortalAppearanceSource.KdeGeneralNamespace, "forceFontDPI", DBusValue.FromInt32(120));
        Assert.Equal(1.25, kde.TextScale);
        kde = PortalAppearanceSource.ApplyOne(kde, PortalAppearanceSource.KdeNamespace, "AnimationDurationFactor", DBusValue.FromDouble(0));
        Assert.True(kde.ReducedMotion);
        Assert.Equal(1.0, PortalAppearanceSource.ApplyOne(SystemAppearance.Default, PortalAppearanceSource.KdeGeneralNamespace, "forceFontDPI", DBusValue.FromInt32(0)).TextScale);
    }

    private const string Mouse = """
        I: Bus=0003 Vendor=046d Product=c077 Version=0111
        N: Name="Logitech USB Optical Mouse"
        H: Handlers=mouse0 event5
        B: PROP=0
        B: EV=17
        B: REL=903

        """;

    private const string Keyboard = """
        I: Bus=0003 Vendor=046d Product=c31c Version=0110
        N: Name="Logitech USB Keyboard"
        H: Handlers=sysrq kbd event3 leds
        B: PROP=0
        B: EV=120013

        """;

    private const string Touchscreen = """
        I: Bus=0018 Vendor=04f3 Product=2a4b Version=0100
        N: Name="ELAN Touchscreen"
        H: Handlers=mouse1 event7
        B: PROP=2
        B: EV=b
        B: ABS=260800000000000

        """;

    [Fact]
    public void AMouseIsAFineHoveringPointer()
    {
        var a = PortalAppearanceSource.FromDevices(SystemAppearance.Default with { PrimaryPointer = PointerPrecision.None, Hover = false }, Keyboard + "\n" + Mouse);
        Assert.Equal((PointerPrecision.Fine, PointerPrecision.Fine, true, true), (a.PrimaryPointer, a.AnyPointer, a.Hover, a.AnyHover));
    }

    [Fact]
    public void ATouchScreenAloneIsCoarseAndCannotHover()
    {
        var a = PortalAppearanceSource.FromDevices(SystemAppearance.Default, Keyboard + "\n" + Touchscreen);
        Assert.Equal((PointerPrecision.Coarse, PointerPrecision.Coarse, false, false), (a.PrimaryPointer, a.AnyPointer, a.Hover, a.AnyHover));
    }

    [Fact]
    public void ATouchScreenBesideAMouseKeepsTheMouseAsPrimary()
    {
        var a = PortalAppearanceSource.FromDevices(SystemAppearance.Default, Touchscreen + "\n" + Mouse);
        Assert.Equal(PointerPrecision.Fine, a.PrimaryPointer);
        Assert.Equal(PointerPrecision.Fine | PointerPrecision.Coarse, a.AnyPointer);
        Assert.True(a.Hover);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage\nwithout\nblocks")]
    public void NoDeviceInformationKeepsTheDesktopDefault(string? text) =>
        Assert.Equal(SystemAppearance.Default, PortalAppearanceSource.FromDevices(SystemAppearance.Default, text));

    [Fact]
    public void WindowsValuesMapToTheSnapshot()
    {
        var palette = new ForcedColorPalette(new(0, 0, 0), new(255, 255, 255), new(0, 255, 255), new(0, 255, 0), new(26, 235, 255), new(0, 0, 0), new(0, 0, 0), new(255, 255, 255));
        var a = WindowsAppearanceSource.Map(new WindowsAppearanceSource.Values(
            AppsUseLightTheme: 0, EnableTransparency: 0, TextScalePercent: 150, ClientAreaAnimation: false, HighContrast: true,
            AccentArgb: 0xFF0078D4, Palette: palette, MousePresent: true, TouchReady: false));
        Assert.Equal(ColorScheme.Dark, a.ColorScheme);
        Assert.True(a.ReducedTransparency);
        Assert.True(a.ReducedMotion);
        Assert.True(a.ForcedColors);
        Assert.Equal(ContrastPreference.Custom, a.Contrast);
        Assert.Equal(palette, a.ForcedPalette);
        Assert.Equal(1.5, a.TextScale);
        Assert.Equal(new SystemColor(0x00, 0x78, 0xD4), a.AccentColor);
        Assert.Equal(PointerPrecision.Fine, a.PrimaryPointer);
    }

    [Fact]
    public void WindowsWithNothingSetIsLightAndAnimated()
    {
        var a = WindowsAppearanceSource.Map(new WindowsAppearanceSource.Values(null, null, null, true, false, null, null, true, false));
        Assert.Equal(SystemAppearance.Default, a);
    }

    [Fact]
    public void WindowsTouchWithoutAMouseIsCoarse()
    {
        var a = WindowsAppearanceSource.Map(new WindowsAppearanceSource.Values(null, null, null, true, false, null, null, false, true));
        Assert.Equal((PointerPrecision.Coarse, PointerPrecision.Coarse, false), (a.PrimaryPointer, a.AnyPointer, a.Hover));
    }

    [Fact]
    public void AHelpersTextIsParsedLeniently()
    {
        var a = AppearanceText.Parse("scheme=dark;scale=1.3;motion=reduce;contrast=more;accent=3584e4;pointer=coarse;anypointer=coarse,fine;hover=0;anyhover=1;future=thing;broken;=x");
        Assert.Equal(ColorScheme.Dark, a.ColorScheme);
        Assert.Equal(1.3, a.TextScale);
        Assert.True(a.ReducedMotion);
        Assert.Equal(ContrastPreference.More, a.Contrast);
        Assert.Equal(new SystemColor(0x35, 0x84, 0xE4), a.AccentColor);
        Assert.Equal(PointerPrecision.Coarse, a.PrimaryPointer);
        Assert.Equal(PointerPrecision.Coarse | PointerPrecision.Fine, a.AnyPointer);
        Assert.False(a.Hover);
        Assert.True(a.AnyHover);
        Assert.Equal(SystemAppearance.Default, AppearanceText.Parse(null));
        Assert.Equal(SystemAppearance.Default, AppearanceText.Parse(new string('x', AppearanceText.MaxLength + 1)));
        Assert.Equal(1.0, AppearanceText.Parse("scale=NaN").TextScale);
    }

    [Theory]
    [InlineData("UICTContentSizeCategoryL", 1.0)]
    [InlineData("UICTContentSizeCategoryXS", 14 / 17.0)]
    [InlineData("UICTContentSizeCategoryXXXL", 23 / 17.0)]
    [InlineData("UICTContentSizeCategoryAccessibilityXXXL", 53 / 17.0)]
    [InlineData("UICTContentSizeCategoryUnspecified", 1.0)]
    [InlineData(null, 1.0)]
    public void IosContentSizeCategoriesGiveTheirTextScale(string? category, double expected) =>
        Assert.Equal(expected, IosAppearanceSource.TextScaleOf(category), 6);

    [Fact]
    public void AnIPhoneIsCoarseWithoutHoverAndAPadWithAMouseCanHover()
    {
        var phone = IosAppearanceSource.Map(true, "UICTContentSizeCategoryL", false, true, false, indirectPointer: false);
        Assert.Equal((ColorScheme.Dark, ContrastPreference.More, PointerPrecision.Coarse, false), (phone.ColorScheme, phone.Contrast, phone.AnyPointer, phone.AnyHover));
        var pad = IosAppearanceSource.Map(false, null, true, false, true, indirectPointer: true);
        Assert.Equal((PointerPrecision.Coarse, PointerPrecision.Coarse | PointerPrecision.Fine, false, true), (pad.PrimaryPointer, pad.AnyPointer, pad.Hover, pad.AnyHover));
        Assert.True(pad.ReducedMotion && pad.ReducedTransparency);
    }

    [Fact]
    public void WithoutASessionBusThePortalSourceSaysSoAndKeepsDefaults()
    {
        using var source = new PortalAppearanceSource("unix:path=/nonexistent/oneplatform-bus", () => null);
        Assert.False(source.Availability.IsLive);
        Assert.Contains("xdg-desktop-portal", source.Availability.Reason);
        Assert.Equal(SystemAppearance.Default, source.Read());
    }

    private sealed class Settings : IDisposable
    {
        private readonly DBusConnection _c;
        public Dictionary<string, DBusValue> Appearance { get; } = new() { ["color-scheme"] = DBusValue.FromUInt32(2) };

        public Settings(DBusConnection c)
        {
            _c = c;
            c.RequestName("org.freedesktop.portal.Desktop");
            c.Export("/org/freedesktop/portal/desktop", new FakeInterface(PortalAppearanceSource.Interface, m => m.Member == "ReadAll"
                ? new[] { ReadAllReply((PortalAppearanceSource.AppearanceNamespace, Appearance.Select(kv => (kv.Key, kv.Value)).ToArray())) }
                : null));
        }

        public void Set(string key, DBusValue value)
        {
            Appearance[key] = value;
            _c.EmitSignal("/org/freedesktop/portal/desktop", PortalAppearanceSource.Interface, "SettingChanged",
                DBusValue.FromString(PortalAppearanceSource.AppearanceNamespace), DBusValue.FromString(key), DBusValue.FromVariant(value));
        }

        public void Dispose() => _c.ReleaseName("org.freedesktop.portal.Desktop");
    }

    [Fact]
    public void FlippingTheColorSchemeOnThePortalIsSeenAsAnEvent()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var settings = new Settings(desk);
        using var source = new PortalAppearanceSource(_bus.Address, () => null);
        var woke = new ManualResetEventSlim();
        using var tracker = new AppearanceTracker(source, woke.Set);

        // The first answer arrives from a worker thread; it matches the defaults, so it is no change.
        Assert.True(woke.Wait(5000, TestContext.Current.CancellationToken), "the portal's first answer did not arrive");
        Assert.False(tracker.Drain());
        woke.Reset();
        Assert.True(source.Availability.IsLive);
        Assert.Equal(ColorScheme.Light, tracker.Current.ColorScheme);

        settings.Set("color-scheme", DBusValue.FromUInt32(1));
        Assert.True(woke.Wait(5000, TestContext.Current.CancellationToken), "the SettingChanged signal did not reach the tracker");
        // The signal starts a read on a worker thread; the new snapshot is taken from the loop when it has arrived.
        Assert.True(DrainUntilChanged(tracker), "the re-read after the signal never changed the snapshot");
        Assert.Equal(ColorScheme.Dark, tracker.Current.ColorScheme);
        Assert.False(tracker.Drain());

        // A change that leaves the snapshot as it was wakes the loop but queues nothing.
        woke.Reset();
        settings.Set("color-scheme", DBusValue.FromUInt32(1));
        Assert.True(woke.Wait(5000, TestContext.Current.CancellationToken));
        Assert.False(DrainUntilChanged(tracker, 500));
    }

    private static bool DrainUntilChanged(AppearanceTracker tracker, int milliseconds = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (tracker.Drain())
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return false;
    }

    [Fact]
    public void AColorSchemeFlipOnThePortalReachesTheAppsLoopAsAnEvent()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var settings = new Settings(desk);
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        app.UseAppearanceSource(new PortalAppearanceSource(_bus.Address, () => null));
        Assert.Equal(ColorScheme.Light, app.Appearance.ColorScheme);
        Assert.True(app.AppearanceSource.IsLive);

        settings.Set("color-scheme", DBusValue.FromUInt32(1));
        // The signal arrives on the bus thread and wakes the wait; the event is queued on this thread.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        PlatformEvent e = default;
        while (DateTime.UtcNow < deadline && !app.TryGetEvent(out e))
        {
            app.PumpEvents(200);
        }

        Assert.Equal(PlatformEventKind.AppearanceChanged, e.Kind);
        Assert.Equal(ColorScheme.Dark, app.Appearance.ColorScheme);
    }

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void ADeadSettingsPortalNeverHoldsTheFirstFrameAndIsGivenUpOnQuickly()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var release = new ManualResetEventSlim();
        // The backend accepted the call and never answers, as a portal whose backend hangs at start does.
        desk.RequestName("org.freedesktop.portal.Desktop");
        desk.Export("/org/freedesktop/portal/desktop", new FakeInterface(PortalAppearanceSource.Interface, m =>
        {
            release.Wait(30000);
            return null;
        }));
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        app.UseAppearanceSource(new PortalAppearanceSource(_bus.Address, () => null, TimeSpan.FromMilliseconds(800)));
        var first = app.Appearance;
        Assert.True(clock.ElapsedMilliseconds < 400, "the first read waited " + clock.ElapsedMilliseconds + " ms on the portal");
        Assert.Equal(SystemAppearance.Default, first);

        // The bounded wait ends, the source says why, and the app keeps running on what it has.
        WaitFor(() => !app.AppearanceSource.IsLive);
        Assert.False(app.AppearanceSource.IsLive);
        Assert.Contains("did not answer", app.AppearanceSource.Reason);
        release.Set();
    }

    [Fact]
    public void ASlowPortalsAnswerArrivesAsAnAppearanceChange()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var release = new ManualResetEventSlim();
        desk.RequestName("org.freedesktop.portal.Desktop");
        desk.Export("/org/freedesktop/portal/desktop", new FakeInterface(PortalAppearanceSource.Interface, m =>
        {
            release.Wait(30000);
            return [ReadAllReply((PortalAppearanceSource.AppearanceNamespace, new[] { ("color-scheme", Dark(1)) }))];
        }));
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        app.UseAppearanceSource(new PortalAppearanceSource(_bus.Address, () => null));
        Assert.Equal(ColorScheme.Light, app.Appearance.ColorScheme);

        release.Set();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        PlatformEvent e = default;
        while (DateTime.UtcNow < deadline && !app.TryGetEvent(out e))
        {
            app.PumpEvents(100);
        }

        Assert.Equal(PlatformEventKind.AppearanceChanged, e.Kind);
        Assert.Equal(ColorScheme.Dark, app.Appearance.ColorScheme);
    }

    [Fact]
    public void ThePortalServiceDisappearingKeepsTheLastValuesAndSaysWhy()
    {
        _bus.RequireBus();
        var desk = _bus.Connect();
        var settings = new Settings(desk);
        settings.Set("color-scheme", DBusValue.FromUInt32(1));
        using var source = new PortalAppearanceSource(_bus.Address, () => null);
        using var tracker = new AppearanceTracker(source, () => { });
        WaitFor(() => tracker.Drain() || tracker.Current.ColorScheme == ColorScheme.Dark);
        Assert.Equal(ColorScheme.Dark, tracker.Current.ColorScheme);

        settings.Dispose();
        desk.Dispose();
        tracker.Refresh();
        WaitFor(() => !source.Availability.IsLive);
        Assert.False(source.Availability.IsLive);
        Assert.Contains("portal", source.Availability.Reason);
    }

    [Fact]
    public void TheHeadlessAppStartsWithDefaultsAndOverridingQueuesAnEvent()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.Equal(SystemAppearance.Default, app.Appearance);
        Assert.False(app.AppearanceSource.IsLive);

        var dark = SystemAppearance.Default with { ColorScheme = ColorScheme.Dark, ReducedMotion = true, TextScale = 1.3 };
        app.OverrideAppearance(dark);
        Assert.Equal(dark, app.Appearance);
        Assert.True(app.TryGetEvent(out var e));
        Assert.Equal(PlatformEventKind.AppearanceChanged, e.Kind);

        app.OverrideAppearance(dark);
        Assert.False(app.TryGetEvent(out _), "the same values again are not a change");

        app.OverrideAppearance(null);
        Assert.Equal(SystemAppearance.Default, app.Appearance);
        Assert.True(app.TryGetEvent(out e));
        Assert.Equal(PlatformEventKind.AppearanceChanged, e.Kind);
    }

    [Fact]
    public void AHintFromNativeCodeReachesTheLoopThroughPumpEvents()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        _ = app.Appearance; // starts tracking
        AppearanceHints.Raise();
        app.PumpEvents(0);
        Assert.False(app.TryGetEvent(out _), "the values did not change, so no event");
    }
}
