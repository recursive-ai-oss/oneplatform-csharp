using OnePlatform.Cocoa;
using OnePlatform.Shell;
using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

/// <summary>
/// macOS: the typed permission errors and accessory mode. Real injection and capture need the logged-in session's Accessibility and Screen
/// Recording grants, which a background job never has, so these assert the outcome the system's answer allows: the call either works or
/// fails with the named permission, never silently.
/// </summary>
[Collection("cocoa")]
public class SystemDesktopMacTests
{
    [Fact]
    public void WithoutAccessibilityInputOpensWithANamedPermissionError()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");
        try
        {
            using var input = SystemInput.Open();
            Assert.Equal(SystemInputBackend.Quartz, input.Backend);
            TestContext.Current.SendDiagnosticMessage("Accessibility is granted: input opened.");
        }
        catch (OsPermissionException e)
        {
            TestContext.Current.SendDiagnosticMessage("Accessibility is not granted: " + e.Message);
            Assert.Equal("Accessibility", e.Permission);
            Assert.Contains("System Settings", e.Message);
            Assert.Contains("System-wide input", e.Service);
        }
    }

    [Fact]
    public void WithoutScreenRecordingACaptureFailsWithANamedPermissionError()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");
        IReadOnlyList<DisplayInfo> displays;
        try
        {
            displays = ScreenCapture.GetDisplays();
        }
        catch (ShellUnavailableException e)
        {
            TestContext.Current.SendDiagnosticMessage("No displays: " + e.Message);
            return; // a session with no window server lists no displays
        }

        Assert.NotEmpty(displays);
        Assert.True(displays[0].IsPrimary);
        Assert.True(displays[0].Scale >= 1f);
        try
        {
            var shot = ScreenCapture.CaptureDisplay(displays[0].Id);
            Assert.Equal((int)Math.Round(displays[0].Bounds.Width * displays[0].Scale), shot.Width);
            TestContext.Current.SendDiagnosticMessage($"Screen Recording is granted: captured {shot.Width}x{shot.Height}.");
        }
        catch (OsPermissionException e)
        {
            TestContext.Current.SendDiagnosticMessage("Screen Recording is not granted: " + e.Message);
            Assert.Equal("Screen Recording", e.Permission);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ScreenCapture.CaptureDisplay(-5));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void AccessoryModeHasNoDockIconOrMenuBar(bool accessory, int policy) => MainThread.Run(() =>
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false, AccessoryApp = accessory });
        // NSApplication.activationPolicy: Regular 0, Accessory 1.
        Assert.Equal(policy, (int)Msg.Obj(CocoaBackend.Current!.NSApp, ObjC.Sel("activationPolicy")));
        var w = app.CreateWindow(new WindowOptions { Width = 300, Height = 200 });
        Assert.Equal(WindowRole.Toplevel, w.Role);
    });

    [Fact]
    public void ClickThroughOverlaysIgnoreMouseEvents() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
        var through = (CocoaWindow)app.CreateWindow(new WindowOptions { Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None, ClickThrough = true } });
        var solid = (CocoaWindow)app.CreateWindow(new WindowOptions { Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None } });
        Assert.True(through.ClickThrough);
        Assert.False(solid.ClickThrough);
        Assert.NotEqual(0, Msg.Flag(through.WindowObject, ObjC.Sel("ignoresMouseEvents")));
        Assert.Equal(0, Msg.Flag(solid.WindowObject, ObjC.Sel("ignoresMouseEvents")));
    });
}
