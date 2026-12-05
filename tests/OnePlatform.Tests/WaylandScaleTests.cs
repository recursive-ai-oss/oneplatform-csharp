namespace OnePlatform.Tests;

/// <summary>
/// Window scale against a compositor whose output has a whole-number scale of 2. Skipped unless ONEPLATFORM_TEST_WAYLAND_SCALE2 names the
/// socket of such a compositor (a nested one the test run owns).
/// </summary>
public sealed class WaylandScaleTests
{
    // wl_output.scale: the factor between surface units and buffer pixels, which Window.Scale reports (and DensityDpi is 96 times it).
    [Fact]
    public void AWindowOnAnOutputWithScaleTwoHasScaleTwo()
    {
        var socket = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_WAYLAND_SCALE2");
        Assert.SkipUnless(!string.IsNullOrEmpty(socket) && File.Exists(socket), "no compositor with a scale-2 output (set ONEPLATFORM_TEST_WAYLAND_SCALE2)");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = socket, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "scale", Width = 400, Height = 300, SoftwareSurface = true });
        window.FillSolid(0xFF2D5BA8);
        Pump.Until(app, _ => window.Scale > 1f, 3000);
        Assert.Equal(2f, window.Scale);
        Assert.Equal(192, window.DensityDpi);
    }

    // WindowOptions.Width and Height are physical pixels on every system: on a scale-2 output a 400 x 300 window reports 400 x 300 and is
    // 200 x 150 logical units, as it is on Windows and macOS.
    [Fact]
    public void ASizeGivenInPixelsStaysInPixelsOnAScaleTwoOutput()
    {
        var socket = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_WAYLAND_SCALE2");
        Assert.SkipUnless(!string.IsNullOrEmpty(socket) && File.Exists(socket), "no compositor with a scale-2 output (set ONEPLATFORM_TEST_WAYLAND_SCALE2)");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = socket, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "scale pixels", Width = 400, Height = 300, SoftwareSurface = true });
        window.FillSolid(0xFF2D5BA8);
        Pump.Until(app, _ => window.Scale > 1f, 3000);
        Pump.For(app, 300);
        Assert.Equal(2f, window.Scale);
        Assert.Equal((400, 300), (window.Width, window.Height));
    }

    // WindowOptions.SizeInLogicalUnits: the size is kept in logical units when the compositor announces its scale after the window is shown.
    [Fact]
    public void ALogicalSizeIsMultipliedByTheScaleThatArrivesLate()
    {
        var socket = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_WAYLAND_SCALE2");
        Assert.SkipUnless(!string.IsNullOrEmpty(socket) && File.Exists(socket), "no compositor with a scale-2 output (set ONEPLATFORM_TEST_WAYLAND_SCALE2)");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = socket, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "scale logical", Width = 400, Height = 300, SizeInLogicalUnits = true, SoftwareSurface = true, MinWidth = 300 });
        window.FillSolid(0xFF2D5BA8);
        Pump.Until(app, _ => window.Scale > 1f, 3000);
        Pump.For(app, 300);
        Assert.Equal(2f, window.Scale);
        Assert.Equal((800, 600), (window.Width, window.Height));
        Assert.Equal(400, window.Placement.Width / 2);
    }
}
