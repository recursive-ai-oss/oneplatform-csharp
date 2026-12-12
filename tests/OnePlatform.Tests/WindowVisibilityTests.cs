namespace OnePlatform.Tests;

public class WindowVisibilityTests
{
    private static PlatformApp NewApp() =>
        PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

    [Fact]
    public void HideAndShowToggleIsVisibleAndRepeatingThemChangesNothing()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.True(window.CanHide);
        Assert.True(window.IsVisible);
        window.Hide();
        window.Hide();
        Assert.False(window.IsVisible);
        window.Show();
        window.Show();
        Assert.True(window.IsVisible);
    }

    [Fact]
    public void HideOnAClosedWindowThrows()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        window.Close();
        Assert.Throws<ObjectDisposedException>(window.Hide);
    }

    private static WaylandBackend.OutputState Output(Action<WaylandBackend.OutputState> set)
    {
        var s = new WaylandBackend.OutputState { HadDone = true };
        set(s);
        return s;
    }

    [Fact]
    public void AnOutputWithXdgOutputReportsItsLogicalRectangleAndTheFractionalScale()
    {
        // 3840x2160 shown as 2560x1440 logical: 1.5, placed right of a 1920 wide screen.
        var d = WaylandBackend.Describe(Output(s => { s.ModeWidth = 3840; s.ModeHeight = 2160; s.Scale = 2; s.LogicalX = 1920; s.LogicalY = 0; s.LogicalWidth = 2560; s.LogicalHeight = 1440; s.Name = "DP-2"; }), 1)!;
        Assert.Equal(new ScreenRect(1920, 0, 2560, 1440), d.Bounds);
        Assert.Equal(1.5f, d.Scale);
        Assert.Equal("DP-2", d.Name);
        Assert.Null(d.WorkArea);
        Assert.False(d.IsPrimary);
    }

    [Fact]
    public void AnOutputWithoutXdgOutputUsesTheModeOverTheIntegerScale()
    {
        var d = WaylandBackend.Describe(Output(s => { s.ModeWidth = 2880; s.ModeHeight = 1800; s.Scale = 2; s.GeoX = 0; s.GeoY = 0; s.Description = "Built-in"; }), 0)!;
        Assert.Equal(new ScreenRect(0, 0, 1440, 900), d.Bounds);
        Assert.Equal(2f, d.Scale);
        Assert.Equal("Built-in", d.Name);
        Assert.True(d.IsPrimary);
    }

    [Fact]
    public void ARotatedOutputKeepsTheScaleBecauseTheLargerSidesAreCompared()
    {
        var d = WaylandBackend.Describe(Output(s => { s.ModeWidth = 1920; s.ModeHeight = 1080; s.Scale = 1; s.LogicalWidth = 1080; s.LogicalHeight = 1920; s.LogicalX = 0; s.LogicalY = 0; }), 0)!;
        Assert.Equal(1f, d.Scale);
        Assert.Equal(new ScreenRect(0, 0, 1080, 1920), d.Bounds);
    }

    [Fact]
    public void AnOutputThatSentNoModeYetIsNotListed() =>
        Assert.Null(WaylandBackend.Describe(Output(_ => { }), 0));

    [Fact]
    public void TheHeadlessBackendHasNoDisplayList()
    {
        using var app = NewApp();
        Assert.Empty(app.GetDisplays());
    }
}

/// <summary>Hide and show, and the display list, against a real nested KWin. Skipped unless ONEPLATFORM_TEST_KWIN names its socket.</summary>
[Collection("nested compositor")]
public sealed class WindowVisibilityKwinTests : IClassFixture<NestedKwinFixture>
{
    private readonly NestedKwinFixture _kwin;

    public WindowVisibilityKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    [Fact]
    public void HideUnmapsTheWindowAndShowMapsItAgainWithItsTitleAndSize()
    {
        Assert.SkipUnless(_kwin.Socket is not null && _kwin.Input is not null, "no nested compositor with fake input (set ONEPLATFORM_TEST_KWIN)");
        var input = _kwin.Input!;
        using var app = _kwin.Connect();
        var w = app.CreateWindow(new WindowOptions { Title = "hide test", Width = 400, Height = 300, SoftwareSurface = true });
        w.FillSolid(0xFFCC2288);
        Pump.For(app, 600);
        Assert.True(w.CanHide);

        // Where the window is: sweep the pointer until the window says it was entered.
        (int X, int Y)? origin = null;
        for (var y = 40; y < 800 && origin is null; y += 60)
        {
            for (var x = 40; x < 1280 && origin is null; x += 60)
            {
                input.MoveTo(x, y);
                var events = Pump.For(app, 25);
                var moved = events.LastOrDefault(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id);
                if (moved.Kind == PlatformEventKind.PointerMoved)
                {
                    origin = (x - (int)Math.Round(moved.X / w.Scale), y - (int)Math.Round(moved.Y / w.Scale));
                }
            }
        }

        Assert.NotNull(origin);
        var (ox, oy) = origin!.Value;
        var inside = (X: ox + (w.Width / 2), Y: oy + (w.Height / 2));
        bool Hover()
        {
            // Move away, then back in; a mapped window gets a pointer event for the second move.
            input.MoveTo(1279, 799);
            Pump.For(app, 80);
            input.MoveTo(inside.X, inside.Y);
            var seen = Pump.For(app, 200);
            input.MoveTo(inside.X + 3, inside.Y + 3);
            seen = seen.Concat(Pump.For(app, 200)).ToList();
            return seen.Any(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id);
        }

        Assert.True(Hover(), "the window should be on screen before it is hidden");
        NestedKwinFixture.Capture("hide-1-shown");

        w.Hide();
        Pump.For(app, 400);
        Assert.False(w.IsVisible);
        Assert.False(Hover(), "a hidden window must not get pointer events");
        NestedKwinFixture.Capture("hide-2-hidden");

        w.Show();
        Pump.For(app, 600);
        Assert.True(w.IsVisible);
        w.FillSolid(0xFFCC2288);
        Pump.For(app, 400);
        Assert.True(Hover(), "the window should be on screen again after Show");
        Assert.Equal("hide test", w.Title);
        NestedKwinFixture.Capture("hide-3-shown-again");
    }

    [Fact]
    public void TheDisplayListHasTheOutputWithItsLogicalSizeAndScale()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        using var app = _kwin.Connect();
        Pump.For(app, 400);
        var displays = app.GetDisplays();
        Assert.NotEmpty(displays);
        var d = displays[0];
        Console.WriteLine($"display {d.Name}: {d.Bounds} scale {d.Scale} primary {d.IsPrimary} workArea {d.WorkArea}");
        Assert.True(d.IsPrimary);
        Assert.True(d.Bounds.Width > 0 && d.Bounds.Height > 0);
        Assert.True(d.Scale >= 1f);
        Assert.Null(d.WorkArea);
        Assert.False(string.IsNullOrEmpty(d.Name));
    }
}

/// <summary>Hide and show on X11 against Xvfb: the server's own map state, read with xwininfo, is what changes.</summary>
public sealed class X11VisibilityTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11VisibilityTests(XvfbFixture xvfb) => _xvfb = xvfb;

    private string MapState(nint window)
    {
        var info = new System.Diagnostics.ProcessStartInfo("xwininfo", $"-id {window}") { RedirectStandardOutput = true, UseShellExecute = false };
        info.Environment["DISPLAY"] = _xvfb.Display;
        using var p = System.Diagnostics.Process.Start(info)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text.Split('\n').First(l => l.Contains("Map State:")).Split(':')[1].Trim();
    }

    [Fact]
    public void HideUnmapsTheWindowAndShowMapsItAgain()
    {
        Assert.SkipUnless(_xvfb.Available && System.IO.File.Exists("/usr/bin/xwininfo"), "Xvfb or xwininfo is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var w = app.CreateWindow(new WindowOptions { Title = "x11 hide", Width = 300, Height = 200 });
        Pump.For(app, 300);
        var id = w.NativeHandle.Window;
        Assert.Equal("IsViewable", MapState(id));
        w.Hide();
        Pump.For(app, 200);
        Assert.False(w.IsVisible);
        Assert.Equal("IsUnMapped", MapState(id));
        w.Show();
        Pump.For(app, 200);
        Assert.True(w.IsVisible);
        Assert.Equal("IsViewable", MapState(id));
    }
}
