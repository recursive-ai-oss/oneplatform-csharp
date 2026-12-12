using System.Runtime.InteropServices;
using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

/// <summary>The real systems' settings: read them, and on Windows change one and see the app told. Each skips off its own OS.</summary>
[Collection("windows desktop")]
public sealed partial class AppearanceLiveTests
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);

    private static void BroadcastSettingChange() =>
        SendMessageTimeout(0xFFFF, 0x001A, 0, "ImmersiveColorSet", 0x2 /* SMTO_ABORTIFHUNG */, 2000, out _);

    [Fact]
    public void WindowsSettingsAreReadAndAThemeFlipIsSeenAsAnEvent()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
#pragma warning disable CA1416 // guarded by the skip above
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "appearance test", Width = 200, Height = 120 });
        Pump.For(app, 100);
        var before = app.Appearance;
        Console.WriteLine($"  source {app.AppearanceSource}; appearance {before}");
        Assert.True(app.AppearanceSource.IsLive);
        Assert.InRange(before.TextScale, 1.0, 2.25);
        Assert.NotNull(before.AccentColor);

        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PersonalizeKey, writable: true);
        var original = key.GetValue("AppsUseLightTheme");
        var flipped = before.ColorScheme == ColorScheme.Light ? 0 : 1;
        try
        {
            key.SetValue("AppsUseLightTheme", flipped, Microsoft.Win32.RegistryValueKind.DWord);
            BroadcastSettingChange();
            var events = Pump.Until(app, es => es.Any(e => e.Kind == PlatformEventKind.AppearanceChanged), 5000);
            Assert.Contains(events, e => e.Kind == PlatformEventKind.AppearanceChanged);
            Assert.Equal(flipped == 0 ? ColorScheme.Dark : ColorScheme.Light, app.Appearance.ColorScheme);
            Console.WriteLine($"  after the flip: {app.Appearance.ColorScheme}");
        }
        finally
        {
            if (original is null)
            {
                key.DeleteValue("AppsUseLightTheme", throwOnMissingValue: false);
            }
            else
            {
                key.SetValue("AppsUseLightTheme", original, Microsoft.Win32.RegistryValueKind.DWord);
            }

            BroadcastSettingChange();
        }

        var restored = Pump.Until(app, es => es.Any(e => e.Kind == PlatformEventKind.AppearanceChanged), 5000);
        Assert.Contains(restored, e => e.Kind == PlatformEventKind.AppearanceChanged);
        Assert.Equal(before.ColorScheme, app.Appearance.ColorScheme);
        window.Close();
#pragma warning restore CA1416
    }

    [Fact]
    public void MacSettingsAreRead()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && ObjC.IsSupported, "needs macOS on Apple silicon");
        ObjC.LoadFrameworks();
        using var source = new MacAppearanceSource();
        var a = source.Read();
        Console.WriteLine($"  appearance {a}");
        Assert.True(source.Availability.IsLive);
        Assert.Equal(1.0, a.TextScale);
        Assert.Equal(PointerPrecision.Fine, a.PrimaryPointer);
        Assert.NotNull(a.AccentColor);
        var again = source.Read();
        Assert.Equal(a, again);
    }

    // The system's own notifications are posted by hand: changing the user's real light or dark setting would flash their screen. The
    // observers cannot tell a posted notification from the system's, so this proves the chain from notification to the loop being woken.
    // A posted notification runs every observer in the process on the posting thread, AppKit's own included, and AppKit raises an
    // Objective-C exception (which ends the process) when its menu-bar observer runs off the main thread. A test runner keeps the main
    // thread for itself, so the test runs only where it is on the main thread: the native-image smoke program does, and proves it.
    [Fact]
    public void MacObserversWakeTheLoopWhenTheSystemPostsItsAppearanceNotifications()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && ObjC.IsSupported, "needs macOS on Apple silicon");
        ObjC.LoadFrameworks();
        Assert.SkipUnless(Msg.Flag(ObjC.Class("NSThread"), ObjC.Sel("isMainThread")) != 0,
            "needs the main thread: posting a system notification runs AppKit's observers on the posting thread, and they raise an Objective-C exception off the main thread");
        using var source = new MacAppearanceSource();
        var woke = 0;
        using var tracker = new AppearanceTracker(source, () => Interlocked.Increment(ref woke));
        static void RunLoopFor(double seconds)
        {
            var until = Msg.Obj(ObjC.Class("NSDate"), ObjC.Sel("dateWithTimeIntervalSinceNow:"), seconds);
            Msg.Void(ObjC.Send(ObjC.Class("NSRunLoop"), "currentRunLoop"), ObjC.Sel("runUntilDate:"), until);
        }

        RunLoopFor(0.3);
        Assert.Equal(0, woke);
        var post = ObjC.Sel("postNotificationName:object:");
        var distributed = ObjC.Send(ObjC.Class("NSDistributedNotificationCenter"), "defaultCenter");
        Msg.Void(distributed, post, ObjC.NSString("AppleInterfaceThemeChangedNotification"), (nint)0);
        RunLoopFor(1.0);
        Assert.True(woke >= 1, "the theme notification did not reach the observer");
        Assert.False(tracker.Drain(), "nothing really changed");

        var before = woke;
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        var center = ObjC.Send(workspace, "notificationCenter");
        Msg.Void(center, post, ObjC.NSString("NSWorkspaceAccessibilityDisplayOptionsDidChangeNotification"), workspace);
        RunLoopFor(0.5);
        Assert.True(woke > before, "the accessibility-options notification did not reach the observer");
        Console.WriteLine($"  observer wakes: {woke}");
    }
}
