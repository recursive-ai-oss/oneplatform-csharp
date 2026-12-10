using System.Diagnostics;

namespace OnePlatform.Tests;

public sealed class X11DisplayTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11DisplayTests(XvfbFixture xvfb) => _xvfb = xvfb;

    private PlatformApp Start()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        return PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
    }

    [Fact]
    public void TheDisplayListHoldsTheScreenAndOnePrimary()
    {
        using var app = Start();
        var displays = app.GetDisplays();
        Assert.NotEmpty(displays);
        Assert.True(displays[0].IsPrimary);
        Assert.Single(displays, d => d.IsPrimary);
        Assert.All(displays, d =>
        {
            Assert.True(d.Bounds.Width > 0 && d.Bounds.Height > 0);
            Assert.InRange(d.Scale, 0.25f, 16f);
            Assert.False(string.IsNullOrEmpty(d.Name));
        });
    }

    [Fact]
    public void ResizingTheScreenPostsDisplaysChangedAndTheListFollows()
    {
        Assert.SkipUnless(File.Exists("/usr/bin/xrandr"), "xrandr is not installed");
        using var app = Start();
        var before = app.GetDisplays()[0].Bounds;
        Pump.For(app, 50);

        var (w, h) = (before.Width == 800 ? 640 : 800, before.Height == 600 ? 480 : 600);
        var start = new ProcessStartInfo("/usr/bin/xrandr") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-d");
        start.ArgumentList.Add(_xvfb.Display!);
        start.ArgumentList.Add("--fb");
        start.ArgumentList.Add($"{w}x{h}");
        using (var p = Process.Start(start)!)
        {
            Assert.True(p.WaitForExit(5000));
            Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        }

        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.DisplaysChanged));
        Assert.Contains(events, e => e.Kind == PlatformEventKind.DisplaysChanged);
        var after = app.GetDisplays()[0].Bounds;
        Assert.Equal((w, h), (after.Width, after.Height));
    }
}

public sealed class Win32DisplayTests
{
    [Fact]
    public void TheMonitorsAreListedPrimaryFirstWithTheirWorkAreas()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        app.CreateWindow(new WindowOptions { Title = "displays", Width = 200, Height = 100 });
        var displays = app.GetDisplays();
        Assert.NotEmpty(displays);
        Assert.True(displays[0].IsPrimary);
        Assert.Single(displays, d => d.IsPrimary);
        foreach (var d in displays)
        {
            Assert.True(d.Bounds.Width > 0 && d.Bounds.Height > 0);
            var work = Assert.NotNull(d.WorkArea);
            Assert.True(work.Value.X >= d.Bounds.X && work.Value.Y >= d.Bounds.Y);
            Assert.True(work.Value.X + work.Value.Width <= d.Bounds.X + d.Bounds.Width);
            Assert.True(work.Value.Y + work.Value.Height <= d.Bounds.Y + d.Bounds.Height);
            Assert.InRange(d.Scale, 0.25f, 16f);
        }

        // The work-area list is the same screens, primary first.
        Assert.Equal(displays.Select(d => d.WorkArea!.Value), app.GetWorkAreas());
    }
}

public class CocoaDisplayTests
{
    [Fact]
    public void ScreensAreReadFromAppKitWithoutAnApplication()
    {
        Assert.SkipUnless(OnePlatform.Cocoa.ObjC.IsSupported, "needs macOS on Apple silicon");
        OnePlatform.Cocoa.ObjC.LoadFrameworks();
        using var pool = new OnePlatform.Cocoa.Pool();
        var displays = OnePlatform.Cocoa.CocoaDisplays.Read();
        Assert.SkipWhen(displays.Count == 0, "no window server reachable from this session");
        Assert.True(displays[0].IsPrimary);
        Assert.Equal(0, displays[0].Bounds.X);
        Assert.Equal(0, displays[0].Bounds.Y);
        Assert.All(displays, d => Assert.True(d.Bounds.Width > 0 && d.WorkArea is not null && d.Scale >= 1f));
    }
}
