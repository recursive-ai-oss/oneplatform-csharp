using OnePlatform.Media.Linux;
using RecursiveAI.OneMedia;

namespace OnePlatform.Media.Tests;

public class H264BitstreamTests
{
    [Fact]
    public void ExpGolombCodesDecode()
    {
        // 1 | 010 | 011 | 00100 : ue 0, 1, 2, 3
        var r = new H264BitReader([0xA6, 0x40]);
        Assert.Equal(0, r.Ue());
        Assert.Equal(1, r.Ue());
        Assert.Equal(2, r.Ue());
        Assert.Equal(3, r.Ue());
        var s = new H264BitReader([0xA6, 0x40]);
        Assert.Equal(0, s.Se());
        Assert.Equal(1, s.Se());    // ue 1 -> +1
        Assert.Equal(-1, s.Se());   // ue 2 -> -1
    }

    [Fact]
    public void ARunOfZerosWithoutAOneIsRejected()
    {
        var bad = new byte[8];
        Assert.Throws<H264FormatException>(() => new H264BitReader(bad).Ue());
    }

    [Fact]
    public void SequenceParameterSetOfARealClipGivesItsSizeAndReferenceCount()
    {
        using var media = RecursiveAI.OneMedia.Media.Open(Path.Combine(AppContext.BaseDirectory, "testdata", "h264-aac.mp4"), TestContext.Current.CancellationToken);
        var cfg = media.Video!.Configuration.Data.Span;
        Assert.Equal(1, cfg[0]);                       // avcC version
        var len = (cfg[6] << 8) | cfg[7];
        var sps = H264Sps.Parse(cfg.Slice(8, len));
        Assert.Equal(320, sps.Width);
        Assert.Equal(180, sps.Height);                 // 192 coded lines, 12 cropped
        Assert.Equal(192, sps.CodedHeight);
        Assert.Equal(100, sps.ProfileIdc);
        Assert.True(sps.FrameMbsOnly);
        Assert.True(sps.MaxNumRefFrames >= 2);
        Assert.InRange(sps.ReorderDepth, 1, 16);
    }

    private static H264SliceHeader Slice(int frameNum, bool idr = false, int refIdc = 2) =>
        new() { NalType = idr ? 5 : 1, NalRefIdc = refIdc, FrameNum = frameNum, SliceType = idr ? 2 : 0 };

    [Fact]
    public void SlidingWindowDropsTheOldestShortTermFrame()
    {
        var sps = new H264Sps { PocType = 2, Log2MaxFrameNum = 4, MaxNumRefFrames = 2, FrameMbsOnly = true };
        var dpb = new H264Dpb();
        var h0 = Slice(0, idr: true);
        var (t0, b0) = dpb.ComputePoc(h0, sps, out var o0);
        Assert.Empty(dpb.Mark(h0, sps, 0, t0, b0, o0));
        var h1 = Slice(1);
        var (t1, b1) = dpb.ComputePoc(h1, sps, out var o1);
        Assert.Empty(dpb.Mark(h1, sps, 1, t1, b1, o1));
        var h2 = Slice(2);
        var (t2, b2) = dpb.ComputePoc(h2, sps, out var o2);
        var freed = dpb.Mark(h2, sps, 2, t2, b2, o2);
        Assert.Equal([0], freed);                      // two references fit; the third pushes out the first
        Assert.Equal([1, 2], dpb.Refs.Select(r => r.Slot).ToArray());
        Assert.Equal([0, 2, 4], new[] { t0, t1, t2 }); // order count type 2 doubles the frame number
    }

    [Fact]
    public void AdaptiveMarkingRemovesTheNamedPicture()
    {
        var sps = new H264Sps { PocType = 2, Log2MaxFrameNum = 4, MaxNumRefFrames = 3, FrameMbsOnly = true };
        var dpb = new H264Dpb();
        foreach (var (n, idr) in new[] { (0, true), (1, false), (2, false) })
        {
            var h = Slice(n, idr);
            var (t, b) = dpb.ComputePoc(h, sps, out var o);
            dpb.Mark(h, sps, n, t, b, o);
        }

        var cur = Slice(3);
        cur.AdaptiveMarking = true;
        cur.Mmco.Add((1, 1, 0));                       // difference_of_pic_nums_minus1 = 1: picture number 3 - 2 = 1
        var (tt, bb) = dpb.ComputePoc(cur, sps, out var oo);
        var freed = dpb.Mark(cur, sps, 3, tt, bb, oo);
        Assert.Equal([1], freed);
        Assert.Equal([0, 2, 3], dpb.Refs.Select(r => r.Slot).ToArray());
    }
}
