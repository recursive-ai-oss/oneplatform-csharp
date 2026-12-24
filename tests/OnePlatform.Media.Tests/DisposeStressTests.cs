namespace OnePlatform.Media.Tests;

/// <summary>
/// Opens, reads a little from and disposes readers on many threads at once, the way an app does when it opens a video and
/// closes it soon after. A race in decoder setup or teardown shows as a crash of the whole test process, not a failed assertion.
/// </summary>
public class DisposeStressTests
{
    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", name);

    // Opening a Vulkan decoder takes a while, so the parallel test defaults to a short round (8 threads x 10 per clip);
    // ONEPLATFORM_MEDIA_STRESS raises it for a soak.
    private static int Iterations(int fallback) => int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_STRESS"), out var n) ? n : fallback;

    [Theory]
    [InlineData("h264-baseline.mp4")]
    [InlineData("h264-aac.mp4")]
    [InlineData("h265.mp4")]
    [InlineData("av1.mp4")]
    [InlineData("vp9.mp4")]
    public void OpeningAndDisposingOnParallelThreadsIsSafe(string clip)
    {
        AppleAv1.SkipIfThisMacCannotDecode(Data(clip));
        try
        {
            MediaReader.Open(Data(clip)).Dispose();
        }
        catch (MediaUnsupportedException ex)
        {
            Assert.Skip("no decoder here: " + ex.Message);
        }

        var failures = new List<Exception>();
        var threads = new Thread[8];
        for (var t = 0; t < threads.Length; t++)
        {
            var id = t;
            threads[t] = new Thread(() =>
            {
                var rnd = new Random(id);
                for (var i = 0; i < Iterations(10); i++)
                {
                    try
                    {
                        var reader = MediaReader.Open(Data(clip));
                        var frames = (i + id) % 6;
                        for (var f = 0; f < frames && reader.TryReadVideoFrame(out var frame); f++)
                        {
                            frame!.Dispose();
                        }

                        if (i % 3 == 0)
                        {
                            reader.Seek(TimeSpan.FromMilliseconds(rnd.Next(0, 500)));
                        }

                        reader.Dispose();
                        reader.Dispose();   // idempotent
                    }
                    catch (Exception ex)
                    {
                        lock (failures)
                        {
                            failures.Add(ex);
                        }
                    }
                }
            });
            threads[t].Start();
        }

        foreach (var th in threads)
        {
            th.Join();
        }

        Assert.True(failures.Count == 0, failures.Count + " failures, first: " + failures.FirstOrDefault());
    }

    [Fact]
    public void DisposeWhileAnotherThreadIsDecodingIsSafe()
    {
        MediaReader first;
        try
        {
            first = MediaReader.Open(Data("h264-baseline.mp4"));
        }
        catch (MediaUnsupportedException ex)
        {
            Assert.Skip("no decoder here: " + ex.Message);
            return;
        }

        first.Dispose();
        for (var i = 0; i < Iterations(50); i++)
        {
            var reader = MediaReader.Open(Data("h264-baseline.mp4"));
            using var started = new ManualResetEventSlim();
            var worker = new Thread(() =>
            {
                started.Set();
                try
                {
                    while (reader.TryReadVideoFrame(out var frame))
                    {
                        frame!.Dispose();
                    }
                }
                catch (ObjectDisposedException)
                {
                }
                catch (MediaException)
                {
                }
            });
            worker.Start();
            started.Wait(TestContext.Current.CancellationToken);
            Thread.Sleep(i % 4);
            reader.Dispose();
            worker.Join();
        }
    }
}
