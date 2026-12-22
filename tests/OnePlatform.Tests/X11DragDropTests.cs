using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

/// <summary>
/// XDND between two connections to a private Xvfb with real pointer input (XTest): one connection's window starts a drag with a file, text and
/// a link, the other's accepts it. Both the drop target and the drag source run against the same protocol messages a desktop's file manager sends.
/// </summary>
public sealed class X11DragDropTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11DragDropTests(XvfbFixture xvfb) => _xvfb = xvfb;

    private PlatformApp Connect()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        return PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
    }

    private static Window Open(PlatformApp app, int x) => app.CreateWindow(new WindowOptions { Title = "drag", Width = 300, Height = 200, Placement = new WindowPlacement(x, 100, 300, 200) });

    [Fact]
    public async Task AFileTextAndLinkDraggedBetweenTwoWindowsArriveWithTheRightActions()
    {
        using var target = Connect();
        using var source = Connect();
        var ct = TestContext.Current.CancellationToken;
        var targetWindow = Open(target, 50);
        var sourceWindow = Open(source, 500);
        targetWindow.AcceptDrops = true;
        Pump.For(target, 100);
        Pump.For(source, 100);

        var file = Path.Combine(Path.GetTempPath(), "drag file é.txt");
        File.WriteAllText(file, "x");
        using var input = SystemInput.Open(new SystemInputOptions { Backend = SystemInputBackend.XTest, DisplayName = _xvfb.Display });

        var kinds = new List<PlatformEventKind>();
        DragOffer? offer = null;
        Task<IReadOnlyList<string>>? files = null;
        Task<string?>? text = null;
        Task<IReadOnlyList<string>>? urls = null;
        Task<byte[]>? custom = null;
        Task<DragActions>? drag = null;
        var pressed = false;

        void PumpBoth()
        {
            target.PumpEvents(10);
            source.PumpEvents(10);
            while (target.TryGetEvent(out var e))
            {
                switch (e.Kind)
                {
                    case PlatformEventKind.DragEnter:
                        offer = e.Drag;
                        e.Drag!.Accept(DragActions.Copy);
                        kinds.Add(e.Kind);
                        break;
                    case PlatformEventKind.DragOver or PlatformEventKind.DragLeave:
                        kinds.Add(e.Kind);
                        break;
                    case PlatformEventKind.Drop:
                        kinds.Add(e.Kind);
                        files = e.Drag!.ReadFilesAsync(ct);
                        text = e.Drag.ReadTextAsync(ct);
                        urls = e.Drag.ReadUrlsAsync(ct);
                        custom = e.Drag.ReadAsync("application/x-oneplatform-test", ct);
                        break;
                }
            }

            while (source.TryGetEvent(out var e))
            {
                if (e.Kind == PlatformEventKind.PointerButtonDown)
                {
                    pressed = true;
                }
                else if (e.Kind == PlatformEventKind.PointerMoved && pressed && drag is null)
                {
                    var data = new DragData { Text = "plain words" };
                    data.Files.Add(file);
                    data.Urls.Add("https://example.com/a?b=1");
                    data.Set("application/x-oneplatform-test", [1, 255]);
                    drag = sourceWindow.StartDragAsync(data, DragActions.Copy | DragActions.Move, ct);
                }
            }
        }

        void For(int ms)
        {
            var end = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < end)
            {
                PumpBoth();
            }
        }

        input.MoveTo(600, 200);
        For(200);
        input.Button(MouseButton.Left, true);
        For(200);
        for (var i = 1; i <= 12; i++)
        {
            input.MoveTo(600 - (i * 35), 200);
            For(100);
        }

        For(300);
        input.Button(MouseButton.Left, false);
        var end = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < end && (files is null || !files.IsCompleted || !text!.IsCompleted || !urls!.IsCompleted || !custom!.IsCompleted))
        {
            PumpBoth();
        }

        // The source waits for the target to say it is done with the drop.
        offer!.Finish(DragActions.Copy);
        end = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < end && (drag is null || !drag.IsCompleted))
        {
            PumpBoth();
        }

        Assert.Contains(PlatformEventKind.DragEnter, kinds);
        Assert.Contains(PlatformEventKind.DragOver, kinds);
        Assert.Contains(PlatformEventKind.Drop, kinds);
        Assert.NotNull(offer);
        Assert.Equal([file], await files!);
        Assert.Equal("plain words", await text!);
        Assert.Equal(["https://example.com/a?b=1"], await urls!);
        Assert.Equal([1, 255], await custom!);
        Assert.Equal(DragActions.Copy, await drag!);
        File.Delete(file);
    }
}
