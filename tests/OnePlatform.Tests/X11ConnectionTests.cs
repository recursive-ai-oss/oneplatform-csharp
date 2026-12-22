namespace OnePlatform.Tests;

/// <summary>Connections to the X server are opened and closed from any thread: a second app, a screen capture, the idle watcher.</summary>
[Collection("nested compositor")]
public sealed class X11ConnectionTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11ConnectionTests(XvfbFixture xvfb) => _xvfb = xvfb;

    // Without one lock around setting up and closing a connection, libXi's per-connection records are added and removed at once from two
    // threads, and the process dies inside XIQueryVersion.
    [Fact]
    public void AppsOpenAndCloseOnTwoThreadsAtOnce()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        using var start = new Barrier(2);
        var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                for (var i = 0; i < 300; i++)
                {
                    using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Empty(failures);
    }
}
