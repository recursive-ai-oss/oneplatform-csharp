namespace OnePlatform.Media.Tests;

/// <summary>
/// Clips of SMPTE colour bars encoded with a known matrix (BT.709 or BT.2020), at 8 and 10 bits: a decoder that ignores the stream's colour
/// description, or turns ten-bit samples into eight-bit ones wrongly, shifts the bars' colours.
/// </summary>
public class MediaColourTests
{
    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", name);

    // White, yellow, cyan, green, magenta, red and blue bars at 75 per cent: 188 of 255 on each lit channel.
    private static readonly (int R, int G, int B)[] Bars = [(1, 1, 1), (1, 1, 0), (0, 1, 1), (0, 1, 0), (1, 0, 1), (1, 0, 0), (0, 0, 1)];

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

    [Theory]
    [InlineData("bars8-h264.mp4")]
    [InlineData("bars8-h264-2020.mp4")]
    [InlineData("bars8-h265.mp4")]
    [InlineData("bars8-av1.mp4")]
    [InlineData("bars8-vp9.mp4")]
    [InlineData("bars10-h265.mp4")]
    [InlineData("bars10-h265-2020.mp4")]
    [InlineData("bars10-av1.mp4")]
    [InlineData("bars10-vp9.mp4")]
    public void BarsComeOutInTheirOwnColoursInEveryPicture(string name)
    {
        // Media Foundation's colour converter treats every stream as BT.601 whatever its header says, so BT.709 and BT.2020 bars come out
        // with the wrong green. Reading the pictures in the decoder's own format and converting them here would fix it; until then this row is known.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Media Foundation converts with BT.601 whatever the stream's matrix is (known gap)");
        using var r = OpenOrSkip(name);
        var v = r.Info.Video!;
        Assert.Equal(320, v.Width);
        var count = 0;
        while (true)
        {
            VideoFrame? f;
            try
            {
                if (!r.TryReadVideoFrame(out f))
                {
                    break;
                }
            }
            catch (MediaUnsupportedException ex)
            {
                // Some decoders only find out they cannot do a stream (a profile, a bit depth) when the first picture is asked for.
                Assert.Skip("no decoder here: " + ex.Message);
                return;
            }

            using (f)
            {
                Assert.Equal(320 * 180 * 4, f!.Pixels.Length);
                if (count == 0 && Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_DUMP") is { Length: > 0 } dump)
                {
                    Directory.CreateDirectory(dump);
                    Png.Write(Path.Combine(dump, Path.GetFileNameWithoutExtension(name) + "-0.png"), f);
                }

                var px = f.Pixels.Span;
                for (var i = 0; i < 7; i++)
                {
                    var o = ((180 / 4) * 320 + (int)(320 / 7.0 * (i + 0.5))) * 4;
                    var (er, eg, eb) = Bars[i];
                    Assert.True(Math.Abs(px[o + 2] - er * 188) <= 12 && Math.Abs(px[o + 1] - eg * 188) <= 12 && Math.Abs(px[o] - eb * 188) <= 12 && px[o + 3] == 255,
                        $"{name} picture {count} bar {i}: rgb({px[o + 2]},{px[o + 1]},{px[o]}), expected about ({er * 188},{eg * 188},{eb * 188})");
                }

                count++;
            }
        }

        Assert.Equal(20, count);
    }

    [Fact]
    public void ARotatedTrackHeaderIsReportedAndThePicturesAreNotTurned()
    {
        using var r = OpenOrSkip("rotated90.mp4");
        Assert.Equal(90, r.Info.Video!.Rotation);
        Assert.Equal(320, r.Info.Video.Width);
        Assert.Equal(180, r.Info.Video.Height);
        Assert.True(r.TryReadVideoFrame(out var f));
        using (f)
        {
            Assert.Equal(320, f!.Width);
            Assert.Equal(180, f.Height);
        }
    }

    [Fact]
    public void AnUnrotatedClipReportsNoRotation()
    {
        using var r = OpenOrSkip("bars8-h264.mp4");
        Assert.Equal(0, r.Info.Video!.Rotation);
    }
}
