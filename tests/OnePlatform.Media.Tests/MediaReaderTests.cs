using System.Globalization;

namespace OnePlatform.Media.Tests;

public class MediaReaderTests
{
    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", name);

    private static string? DumpDir => Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_DUMP");

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.wma")]
    public void SoundReadThroughMediaFoundationNeverStopsForGood(string name)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Media Foundation");

        // Moving Media Foundation's MP3 or Windows Media source after a read left the next read waiting for ever now and then, on some Windows systems: opening does that once (it
        // reads where each stream starts and goes back), and so does any seek. Paths go to the managed decoder, so the system reader is made directly.
#pragma warning disable CA1416 // skipped above off Windows
        // Enough rounds that the fault is likely to show where the system has it, few enough to stay quick; MediaFoundationStressTests runs as many as asked.
        for (var i = 0; i < 100; i++)
        {
            var reader = new WindowsMediaBackend(Data(name));
            Exception? failed = null;
            var thread = new Thread(() =>
            {
                // An exception that leaves a thread ends the test run, so it is handed back.
                try
                {
                    Assert.True(reader.TryReadAudio(out var first));
                    first!.Dispose();
                    reader.Seek(TimeSpan.Zero);
                    Assert.True(reader.TryReadAudio(out var again));
                    again!.Dispose();
                }
                catch (Exception e)
                {
                    failed = e;
                }
            })
            { IsBackground = true };
            thread.Start();

            // A reader that is stuck cannot be disposed, so it is left behind.
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "the read never returned, reader " + i);
            reader.Dispose();
            Assert.Null(failed);
        }
#pragma warning restore CA1416
    }

    /// <summary>Opens a clip, or skips the test with the typed reason when this system has no decoder for it.</summary>
    private static MediaReader OpenOrSkip(string name)
    {
        try
        {
            return MediaReader.Open(Data(name));
        }
        catch (MediaUnsupportedException ex)
        {
            Assert.Skip("no decoder here: " + ex.Message);
            throw;
        }
    }

    // The managed decoding Windows uses for these two formats; it runs on every system.
    [Theory]
    [InlineData("tone.mp3", "mp3")]
    [InlineData("tone.flac", "flac")]
    public void ManagedMp3AndFlacGiveTheStatedLengthAndSeekToTheFrame(string file, string codec)
    {
        using var backend = PcmFileBackend.TryOpenCompressed(Data(file))!;
        var info = backend.Info;
        Assert.Equal(codec, info.Audio!.Codec);
        var rate = info.Audio.SampleRate;
        var total = Frames(backend, out var start);
        Assert.Equal(TimeSpan.Zero, start);
        Assert.Equal(info.Duration!.Value.TotalSeconds, (double)total / rate, 3);

        backend.Seek(TimeSpan.FromMilliseconds(500));
        var rest = Frames(backend, out var at);
        Assert.Equal(500, at.TotalMilliseconds, 1);
        Assert.Equal(total - (rate / 2), rest);

        static long Frames(MediaBackend backend, out TimeSpan first)
        {
            long frames = 0;
            TimeSpan? time = null;
            while (backend.TryReadAudio(out var block))
            {
                using (block)
                {
                    time ??= block!.Time;
                    frames += block!.Frames;
                }
            }

            first = time ?? default;
            return frames;
        }
    }

    [Fact]
    public void AudioOfAnAacClipDecodesToTheStatedLength()
    {
        using var r = OpenOrSkip("aac.m4a");
        Assert.NotNull(r.Info.Audio);
        var a = r.Info.Audio!;
        Assert.True(a.SampleRate is 44100 or 48000, "rate " + a.SampleRate);
        long frames = 0;
        var peak = 0f;
        var last = TimeSpan.Zero;
        while (r.TryReadAudio(out var b))
        {
            using (b)
            {
                Assert.Equal(a.Channels, b!.Channels);
                Assert.True(b.Time >= last - TimeSpan.FromMilliseconds(1), "audio time went backwards");
                last = b.Time;
                frames += b.Frames;
                foreach (var s in b.Samples.Span)
                {
                    peak = Math.Max(peak, Math.Abs(s));
                }
            }
        }

        var seconds = (double)frames / a.SampleRate;
        Assert.InRange(seconds, 2.8, 3.2);
        Assert.InRange(peak, 0.05f, 1.0f);   // a sine, not silence
    }

    [Theory]
    [InlineData("tone-opus.ogg", 2.0)]
    [InlineData("tone.mp3", 2.0)]
    [InlineData("tone.wav", 1.0)]
    [InlineData("tone-f32.wav", 1.0)]
    [InlineData("tone.aiff", 1.0)]
    [InlineData("tone.caf", 1.0)]
    public void SoundFilesDecode(string name, double expectedSeconds)
    {
        using var r = OpenOrSkip(name);
        Assert.Null(r.Info.Video);
        var a = r.Info.Audio!;
        long frames = 0;
        var peak = 0f;
        while (r.TryReadAudio(out var b))
        {
            using (b)
            {
                frames += b!.Frames;
                foreach (var s in b.Samples.Span)
                {
                    peak = Math.Max(peak, Math.Abs(s));
                }
            }
        }

        Assert.InRange((double)frames / a.SampleRate, expectedSeconds - 0.15, expectedSeconds + 0.15);
        Assert.InRange(peak, 0.05f, 1.0f);
        Assert.False(r.TryReadVideoFrame(out _));
    }

    [Theory]
    [InlineData("tone.wav")]
    [InlineData("tone.aiff")]
    [InlineData("tone.caf")]
    public void SeekingUncompressedSoundStartsAtTheTarget(string name)
    {
        using var r = OpenOrSkip(name);
        Assert.Equal("pcm", r.Info.Audio!.Codec);
        r.Seek(TimeSpan.FromSeconds(0.5));
        Assert.True(r.TryReadAudio(out var b));
        using (b)
        {
            Assert.InRange(b!.Time.TotalSeconds, 0.49, 0.51);
        }

        long frames = b!.Frames;
        while (r.TryReadAudio(out var c))
        {
            frames += c!.Frames;
            c.Dispose();
        }

        Assert.InRange(frames / (double)r.Info.Audio.SampleRate, 0.45, 0.55);
    }

    [Theory]
    [InlineData("audio/wav")]
    [InlineData("audio/aiff")]
    [InlineData("audio/x-caf")]
    public void UncompressedSoundCanBePlayed(string mime) => Assert.Equal(MediaSupport.Probably, MediaCapabilities.CanPlayType(mime + "; codecs=\"1\""));

    [Fact]
    public void SeekingMp3StartsAtTheTarget()
    {
        using var r = OpenOrSkip("tone.mp3");
        r.Seek(TimeSpan.FromSeconds(1.0));
        Assert.True(r.TryReadAudio(out var b));
        long frames = 0;
        using (b)
        {
            Assert.InRange(b!.Time.TotalSeconds, 0.99, 1.02);
            frames += b.Frames;   // a system decoder may return the whole remainder as one block
        }

        while (r.TryReadAudio(out var c))
        {
            frames += c!.Frames;
            c.Dispose();
        }

        Assert.InRange(frames / (double)r.Info.Audio!.SampleRate, 0.8, 1.1);
    }

    [Fact]
    public void SeekingSoundStartsAtTheTarget()
    {
        using var r = OpenOrSkip("tone-opus.ogg");
        r.Seek(TimeSpan.FromSeconds(1.5));
        Assert.True(r.TryReadAudio(out var b));
        using (b)
        {
            Assert.InRange(b!.Time.TotalSeconds, 1.49, 1.52);
        }

        long frames = 0;
        while (r.TryReadAudio(out var c))
        {
            frames += c!.Frames;
            c.Dispose();
        }

        Assert.InRange(frames / (double)r.Info.Audio!.SampleRate, 0.3, 0.55);
    }

    [Theory]
    [InlineData("h264-baseline.mp4", 30, 2.9)]
    [InlineData("h264-aac.mp4", 30, 2.9)]
    [InlineData("h265.mp4", 20, 1.9)]
    [InlineData("av1.mp4", 20, 1.9)]
    [InlineData("vp9.mp4", 20, 1.9)]
    public void VideoFramesComeInOrderWithTheRightCount(string name, int expected, double lastSeconds)
    {
        AppleAv1.SkipIfThisMacCannotDecode(Data(name));
        using var r = OpenOrSkip(name);
        var v = r.Info.Video!;
        Assert.Equal(320, v.Width);
        Assert.Equal(180, v.Height);
        var times = new List<TimeSpan>();
        var dump = DumpDir;
        var middle = expected / 2;
        while (r.TryReadVideoFrame(out var f))
        {
            using (f)
            {
                Assert.Equal(320, f!.Width);
                Assert.Equal(180, f.Height);
                Assert.Equal(320 * 180 * 4, f.Pixels.Length);
                if (dump is not null && (times.Count == 0 || times.Count == middle || times.Count == expected - 1 || Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_DUMP_ALL") is not null))
                {
                    Directory.CreateDirectory(dump);
                    Png.Write(Path.Combine(dump, $"{Path.GetFileNameWithoutExtension(name)}-{times.Count}.png"), f);
                }

                // The test pattern is never black or flat: a blank frame means nothing was decoded.
                var px = f.Pixels.Span;
                var distinct = new HashSet<int>();
                for (var i = 0; i < px.Length; i += 4 * 97)
                {
                    distinct.Add(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16));
                }

                Assert.True(distinct.Count > 8, "frame looks blank");
                Assert.Equal(255, px[3]);
                times.Add(f.Time);
            }
        }

        Assert.Equal(expected, times.Count);
        Assert.True(times[0] == TimeSpan.Zero, "first frame at " + times[0] + ", last at " + times[^1]);
        for (var i = 1; i < times.Count; i++)
        {
            Assert.True(times[i] > times[i - 1], $"frame {i} is not after frame {i - 1}");
        }

        Assert.InRange((times[1] - times[0]).TotalSeconds, 0.09, 0.11);
        Assert.InRange(times[^1].TotalSeconds, lastSeconds - 0.05, lastSeconds + 0.05);
    }

    [Fact]
    public void SeekingVideoReturnsTheFrameShownAtTheTime()
    {
        using var r = OpenOrSkip("h264-aac.mp4");
        r.Seek(TimeSpan.FromSeconds(1.55));
        Assert.True(r.TryReadVideoFrame(out var f));
        using (f)
        {
            Assert.InRange(f!.Time.TotalSeconds, 1.45, 1.56);
        }

        var n = 1;
        while (r.TryReadVideoFrame(out var g))
        {
            g!.Dispose();
            n++;
        }

        Assert.InRange(n, 14, 16);
        r.Seek(TimeSpan.Zero);
        Assert.True(r.TryReadVideoFrame(out var first));
        using (first)
        {
            Assert.Equal(TimeSpan.Zero, first!.Time);
        }
    }

    // Ten samples of a tenth of a second each, with composition offsets (B-pictures) and an edit list.
    [Fact]
    public void TheFrameRateOfAClipWithBPicturesComesFromItsSampleDurations()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the other systems report their own media framework's figure");
        using var reader = OpenOrSkip("h264-bframes.mp4");
        Assert.Equal(10, reader.Info.Video!.FrameRate, 3);
    }

    [Theory]
    [InlineData("AVFoundationErrorDomain", -11833, "hvc1", true, true)]
    [InlineData("AVFoundationErrorDomain", -11821, "av01", false, true)]
    [InlineData("AVFoundationErrorDomain", -11821, "av01", true, false)]
    [InlineData("AVFoundationErrorDomain", -11821, "avc1", false, false)]
    [InlineData("NSOSStatusErrorDomain", -11833, "av01", false, false)]
    public void OnlyAnAppleErrorThatMeansNoDecoderIsReportedAsUnsupported(string domain, long code, string codec, bool decodedPicture, bool noDecoder) =>
        Assert.Equal(noDecoder, AppleMediaErrors.MeansNoDecoder(domain, code, codec, decodedPicture));

    [Fact]
    public void ACodecWithNoDecoderIsATypedErrorNamingWhatWasExpected()
    {
        // AV1 has no decoder on a system without the codec; where there is one, the file simply opens.
        try
        {
            using var r = MediaReader.Open(Data("av1.mp4"));
            Assert.NotNull(r.Info.Video);
        }
        catch (MediaUnsupportedException ex)
        {
            Assert.Contains("av01", ex.Codec, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
    }

    [Fact]
    public void MissingFilesAndGarbageAreReportedNotIgnored()
    {
        Assert.Throws<FileNotFoundException>(() => MediaReader.Open(Data("nope.mp4")));
        var junk = Path.Combine(Path.GetTempPath(), "junk-" + Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(junk, new byte[2000]);
        try
        {
            Assert.ThrowsAny<MediaException>(() => MediaReader.Open(junk));
        }
        finally
        {
            File.Delete(junk);
        }
    }

    [Fact]
    public void AStreamSourceIsSpooledAndCleanedUp()
    {
        using var s = File.OpenRead(Data("tone.mp3"));
        MediaReader r;
        try
        {
            r = MediaReader.Open(s, ".mp3");
        }
        catch (MediaUnsupportedException ex)
        {
            Assert.Skip(ex.Message);
            return;
        }

        using (r)
        {
            Assert.True(r.TryReadAudio(out var b));
            b!.Dispose();
        }
    }

    [Theory]
    [InlineData("video/mp4", MediaSupport.Maybe)]
    [InlineData("video/mp4; codecs=\"nope.1\"", MediaSupport.No)]
    [InlineData("application/x-nothing", MediaSupport.No)]
    [InlineData("audio/mpeg", MediaSupport.Maybe)]
    [InlineData("", MediaSupport.No)]
    [InlineData("audio/ogg; codecs=\"vorbis\"", MediaSupport.Probably)]
    public void CanPlayTypeFollowsTheWebRules(string type, MediaSupport expected)
    {
        var got = MediaCapabilities.CanPlayType(type);
        if (type.Contains("vorbis", StringComparison.Ordinal) && !OperatingSystem.IsLinux())
        {
            return;   // vorbis is not a system codec everywhere
        }

        Assert.Equal(expected, got);
    }

    [Fact]
    public void CanPlayTypeProbablyForAudioTheSystemDecodes()
    {
        Assert.Equal(MediaSupport.Probably, MediaCapabilities.CanPlayType("audio/mp4; codecs=\"mp4a.40.2\""));
        Assert.Equal(MediaSupport.Probably, MediaCapabilities.CanPlayType("audio/mpeg; codecs=\"mp3\""));
        Assert.Equal(MediaSupport.No, MediaCapabilities.CanPlayType("video/mp4; codecs=\"avc1.64001f, bogus\""));
        _ = CultureInfo.InvariantCulture;
    }

    // A FLAC file that stops early keeps the sound before the cut. Cut between two frames it simply ends; cut inside one the
    // damage is reported as this library's own exception, not the decoder's.
    [Theory]
    [InlineData(10044, false)]
    [InlineData(10300, true)]
    public void ACutOffFlacGivesTheSoundBeforeTheCut(int length, bool insideAFrame)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "FLAC is decoded by the managed decoder on Linux only");
        var path = Path.Combine(Path.GetTempPath(), "oneplatform-cut-" + Guid.NewGuid().ToString("N") + ".flac");
        File.WriteAllBytes(path, File.ReadAllBytes(Data("tone.flac"))[..length]);
        try
        {
            using var r = MediaReader.Open(path);
            long frames = 0;
            var error = Record.Exception(() =>
            {
                while (r.TryReadAudio(out var b))
                {
                    using (b)
                    {
                        frames += b!.Frames;
                    }
                }
            });
            // The decoder throws from the read that meets a damaged frame, which drops what that read had already decoded.
            Assert.InRange(frames, insideAFrame ? 4096 : 4 * 1152, 4 * 1152);
            Assert.Equal(insideAFrame ? typeof(MediaException) : null, error?.GetType());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
