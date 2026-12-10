using OnePlatform.Media.Linux;

namespace OnePlatform.Media.Tests;

public class Vp9BitstreamTests
{
    [Fact]
    public void ASampleWithoutAnIndexIsOneFrame()
    {
        var frames = VulkanVp9Decoder.SplitSuperframe([0x82, 0x49, 0x83, 0x42, 0x00]);
        Assert.Equal([(0, 5)], frames);
    }

    [Fact]
    public void ASuperframeIndexSplitsTheSample()
    {
        // Two frames of 3 and 2 bytes, one size byte each: marker 110 00 001 = 0xC1, sizes 3 and 2, marker again.
        byte[] sample = [1, 2, 3, 4, 5, 0xC1, 3, 2, 0xC1];
        Assert.Equal([(0, 3), (3, 2)], VulkanVp9Decoder.SplitSuperframe(sample));
    }

    [Fact]
    public void ASuperframeIndexNamingTooMuchDataIsRejected()
    {
        byte[] sample = [1, 2, 0xC1, 9, 2, 0xC1];
        Assert.Throws<MediaException>(() => VulkanVp9Decoder.SplitSuperframe(sample));
    }

    [Fact]
    public void AKeyFrameHeaderIsParsed()
    {
        // frame_marker 10, profile 0, show_existing 0, key frame, show 1, error resilient 0, sync code, color space 1 (BT.601), range 0,
        // 320x180, no render size, refresh context 1, parallel 0, context 0, loop filter 10/0/no deltas, q 60, no deltas, no segmentation,
        // tile rows 0, compressed header size 20.
        var w = new BitWriter();
        w.Put(2, 2); w.Put(0, 1); w.Put(0, 1); w.Put(0, 1); w.Put(0, 1); w.Put(1, 1); w.Put(0, 1);
        w.Put(0x49, 8); w.Put(0x83, 8); w.Put(0x42, 8);
        w.Put(1, 3); w.Put(0, 1);
        w.Put(319, 16); w.Put(179, 16); w.Put(0, 1);
        w.Put(1, 1); w.Put(0, 1); w.Put(0, 2);
        w.Put(10, 6); w.Put(0, 3); w.Put(0, 1);
        w.Put(60, 8); w.Put(0, 1); w.Put(0, 1); w.Put(0, 1);
        w.Put(0, 1);
        w.Put(0, 1);   // 320 px is 5 superblocks: no tile column bits, then one tile_rows bit
        w.Put(20, 16);
        var h = new Vp9State().Parse(w.ToArray());
        Assert.Equal(0, h.FrameType);
        Assert.True(h.ShowFrame);
        Assert.Equal(320, h.Width);
        Assert.Equal(180, h.Height);
        Assert.Equal(0xFF, h.RefreshFrameFlags);
        Assert.Equal(10, h.LoopFilterLevel);
        Assert.Equal(60, h.BaseQIdx);
        Assert.Equal(20, h.HeaderSizeInBytes);
        Assert.False(h.SegmentationEnabled);
    }

    [Fact]
    public void AFrameWithoutTheFrameMarkerIsRejected()
    {
        Assert.Throws<H264FormatException>(() => new Vp9State().Parse([0x00, 0x00]));
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _bits;

        public void Put(int value, int n)
        {
            for (var i = n - 1; i >= 0; i--)
            {
                if ((_bits & 7) == 0)
                {
                    _bytes.Add(0);
                }

                if (((value >> i) & 1) != 0)
                {
                    _bytes[^1] |= (byte)(0x80 >> (_bits & 7));
                }

                _bits++;
            }
        }

        public byte[] ToArray() => [.. _bytes];
    }
}
