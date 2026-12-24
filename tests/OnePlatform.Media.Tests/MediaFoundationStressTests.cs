namespace OnePlatform.Media.Tests;

/// <summary>
/// Opens, reads and seeks an MP3 through Windows Media Foundation many times, to find a call that never returns. Skipped unless
/// ONEPLATFORM_MEDIA_STRESS_ROUNDS says how many rounds to run. The file uses only what release 1.6.1 already has, so it can be run against it.
/// </summary>
public class MediaFoundationStressTests
{
    private const string Variable = "ONEPLATFORM_MEDIA_STRESS_ROUNDS";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public void OpeningReadingAndSeekingAnMp3AlwaysReturns()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Media Foundation");
        Assert.SkipUnless(int.TryParse(Environment.GetEnvironmentVariable(Variable), out var rounds) && rounds > 0, "set " + Variable + " to the number of rounds");
        var path = Path.Combine(AppContext.BaseDirectory, "testdata", "tone.mp3");

        for (var round = 1; round <= rounds; round++)
        {
            var call = "open";
            Exception? failure = null;

            // A call that hangs cannot be interrupted. It is left on a background thread, which does not keep the process alive, together with its
            // reader: disposing a reader that is still inside a call is not safe.
            var thread = new Thread(() =>
            {
                try
                {
#pragma warning disable CA1416 // skipped above off Windows
                    // The system reader is made directly: MediaReader may decode a file path without Media Foundation.
                    using var reader = new WindowsMediaBackend(path);
                    Read(reader, "first read", ref call);
                    call = "seek to the start";
                    reader.Seek(TimeSpan.Zero);
                    Read(reader, "read after the seek to the start", ref call);
                    call = "seek forward";
                    reader.Seek(TimeSpan.FromMilliseconds(200));
                    Read(reader, "read after the seek forward", ref call);
                    call = "dispose";
#pragma warning restore CA1416
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            })
            { IsBackground = true };
            thread.Start();

            Assert.True(thread.Join(Limit), $"round {round} of {rounds}: '{call}' did not return within {Limit.TotalSeconds:F0} s");
            Assert.True(failure is null, $"round {round} of {rounds}: '{call}' failed: {failure}");
        }
    }

    private static void Read(MediaBackend reader, string name, ref string call)
    {
        call = name;
        Assert.True(reader.TryReadAudio(out var block));
        block!.Dispose();
    }
}
