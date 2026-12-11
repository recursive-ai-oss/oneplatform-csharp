using System.Runtime.CompilerServices;
using OnePlatform.Media.Linux;

namespace OnePlatform.Media.Tests;

// Sizes and field offsets of libva's decode structures, measured by compiling their public headers (va.h, va_dec_hevc.h, va_dec_vp9.h,
// va_dec_av1.h) with a C compiler on x86-64 Linux. The buffers are handed to the driver as raw memory, so a drifted field would decode garbage.
public unsafe class VaLayoutTests
{
    [Fact]
    public void SizesMatchLibvaHeaders()
    {
        Assert.Equal(36, Unsafe.SizeOf<VaPictureH264>());
        Assert.Equal(672, Unsafe.SizeOf<VaPictureParameterBufferH264>());
        Assert.Equal(240, Unsafe.SizeOf<VaIqMatrixBufferH264>());
        Assert.Equal(3128, Unsafe.SizeOf<VaSliceParameterBufferH264>());
        Assert.Equal(28, Unsafe.SizeOf<VaPictureHevc>());
        Assert.Equal(604, Unsafe.SizeOf<VaPictureParameterBufferHevc>());
        Assert.Equal(1016, Unsafe.SizeOf<VaIqMatrixBufferHevc>());
        Assert.Equal(264, Unsafe.SizeOf<VaSliceParameterBufferHevc>());
        Assert.Equal(92, Unsafe.SizeOf<VaDecPictureParameterBufferVp9>());
        Assert.Equal(36, Unsafe.SizeOf<VaSegmentParameterVp9>());
        Assert.Equal(316, Unsafe.SizeOf<VaSliceParameterBufferVp9>());
        Assert.Equal(156, Unsafe.SizeOf<VaSegmentationStructAv1>());
        Assert.Equal(176, Unsafe.SizeOf<VaFilmGrainStructAv1>());
        Assert.Equal(56, Unsafe.SizeOf<VaWarpedMotionParamsAv1>());
        Assert.Equal(1160, Unsafe.SizeOf<VaDecPictureParameterBufferAv1>());
        Assert.Equal(40, Unsafe.SizeOf<VaSliceParameterBufferAv1>());
        Assert.Equal(120, Unsafe.SizeOf<VaImage>());
        Assert.Equal(48, Unsafe.SizeOf<VaImageFormat>());
        Assert.Equal(24, Unsafe.SizeOf<VaSurfaceAttrib>());
        Assert.Equal(8, Unsafe.SizeOf<VaConfigAttrib>());
    }

    [Fact]
    public void PictureParameterBufferH264OffsetsMatchLibvaHeaders()
    {
        VaPictureParameterBufferH264 a = default;
        var b = (byte*)&a;
        Assert.Equal(612, (byte*)&a.PictureWidthInMbsMinus1 - b);
        Assert.Equal(620, (byte*)&a.SeqFields - b);
        Assert.Equal(628, (byte*)&a.PicInitQpMinus26 - b);
        Assert.Equal(632, (byte*)&a.PicFields - b);
        Assert.Equal(636, (byte*)&a.FrameNum - b);
    }

    [Fact]
    public void SliceParameterBufferH264OffsetsMatchLibvaHeaders()
    {
        VaSliceParameterBufferH264 a = default;
        var b = (byte*)&a;
        Assert.Equal(12, (byte*)&a.SliceDataBitOffset - b);
        Assert.Equal(28, (byte*)&a.RefPicList0 - b);
        Assert.Equal(2332, (byte*)&a.LumaLog2WeightDenom - b);
        Assert.Equal(2336, (byte*)a.LumaWeightL0 - b);
        Assert.Equal(2464, (byte*)&a.ChromaWeightL0Flag - b);
        Assert.Equal(2722, (byte*)&a.LumaWeightL1Flag - b);
        Assert.Equal(2982, (byte*)a.ChromaOffsetL1 - b);
    }

    [Fact]
    public void PictureParameterBufferHevcOffsetsMatchLibvaHeaders()
    {
        VaPictureParameterBufferHevc a = default;
        var b = (byte*)&a;
        Assert.Equal(448, (byte*)&a.PicWidthInLumaSamples - b);
        Assert.Equal(452, (byte*)&a.PicFields - b);
        Assert.Equal(456, (byte*)&a.SpsMaxDecPicBufferingMinus1 - b);
        Assert.Equal(476, (byte*)a.ColumnWidthMinus1 - b);
        Assert.Equal(514, (byte*)a.RowHeightMinus1 - b);
        Assert.Equal(556, (byte*)&a.SliceParsingFields - b);
        Assert.Equal(560, (byte*)&a.Log2MaxPicOrderCntLsbMinus4 - b);
        Assert.Equal(568, (byte*)&a.StRpsBits - b);
    }

    [Fact]
    public void SliceParameterBufferHevcOffsetsMatchLibvaHeaders()
    {
        VaSliceParameterBufferHevc a = default;
        var b = (byte*)&a;
        Assert.Equal(20, (byte*)a.RefPicList - b);
        Assert.Equal(52, (byte*)&a.LongSliceFlags - b);
        Assert.Equal(56, (byte*)&a.CollocatedRefIdx - b);
        Assert.Equal(64, (byte*)&a.LumaLog2WeightDenom - b);
        Assert.Equal(66, (byte*)a.DeltaLumaWeightL0 - b);
        Assert.Equal(216, (byte*)a.ChromaOffsetL1 - b);
        Assert.Equal(246, (byte*)&a.FiveMinusMaxNumMergeCand - b);
        Assert.Equal(252, (byte*)&a.SliceDataNumEmuPrevnBytes - b);
    }

    [Fact]
    public void DecPictureParameterBufferVp9OffsetsMatchLibvaHeaders()
    {
        VaDecPictureParameterBufferVp9 a = default;
        var b = (byte*)&a;
        Assert.Equal(4, (byte*)a.ReferenceFrames - b);
        Assert.Equal(36, (byte*)&a.PicFields - b);
        Assert.Equal(40, (byte*)&a.FilterLevel - b);
        Assert.Equal(46, (byte*)&a.FirstPartitionSize - b);
        Assert.Equal(48, (byte*)a.MbSegmentTreeProbs - b);
        Assert.Equal(58, (byte*)&a.Profile - b);
    }

    [Fact]
    public void SegmentParameterVp9OffsetsMatchLibvaHeaders()
    {
        VaSegmentParameterVp9 a = default;
        var b = (byte*)&a;
        Assert.Equal(2, (byte*)a.FilterLevel - b);
        Assert.Equal(10, (byte*)&a.LumaAcQuantScale - b);
    }

    [Fact]
    public void SliceParameterBufferVp9OffsetsMatchLibvaHeaders()
    {
        VaSliceParameterBufferVp9 a = default;
        var b = (byte*)&a;
        Assert.Equal(12, (byte*)&a.SegParam - b);
    }

    [Fact]
    public void DecPictureParameterBufferAv1OffsetsMatchLibvaHeaders()
    {
        VaDecPictureParameterBufferAv1 a = default;
        var b = (byte*)&a;
        Assert.Equal(4, (byte*)&a.SeqInfoFields - b);
        Assert.Equal(8, (byte*)&a.CurrentFrame - b);
        Assert.Equal(24, (byte*)&a.AnchorFramesList - b);
        Assert.Equal(32, (byte*)&a.FrameWidthMinus1 - b);
        Assert.Equal(40, (byte*)a.RefFrameMap - b);
        Assert.Equal(72, (byte*)a.RefFrameIdx - b);
        Assert.Equal(84, (byte*)&a.SegInfo - b);
        Assert.Equal(240, (byte*)&a.FilmGrainInfo - b);
        Assert.Equal(416, (byte*)&a.TileCols - b);
        Assert.Equal(418, (byte*)a.WidthInSbsMinus1 - b);
        Assert.Equal(670, (byte*)&a.TileCountMinus1 - b);
        Assert.Equal(676, (byte*)&a.PicInfoFields - b);
        Assert.Equal(680, (byte*)&a.SuperresScaleDenominator - b);
        Assert.Equal(682, (byte*)a.FilterLevel - b);
        Assert.Equal(686, (byte*)&a.LoopFilterInfoFields - b);
        Assert.Equal(687, (byte*)a.RefDeltas - b);
        Assert.Equal(697, (byte*)&a.BaseQindex - b);
        Assert.Equal(704, (byte*)&a.QmatrixFields - b);
        Assert.Equal(708, (byte*)&a.ModeControlFields - b);
        Assert.Equal(712, (byte*)&a.CdefDampingMinus3 - b);
        Assert.Equal(730, (byte*)&a.LoopRestorationFields - b);
        Assert.Equal(732, (byte*)&a.Wm - b);
    }

    [Fact]
    public void SliceParameterBufferAv1OffsetsMatchLibvaHeaders()
    {
        VaSliceParameterBufferAv1 a = default;
        var b = (byte*)&a;
        Assert.Equal(12, (byte*)&a.TileRow - b);
        Assert.Equal(20, (byte*)&a.AnchorFrameIdx - b);
        Assert.Equal(22, (byte*)&a.TileIdxInTileList - b);
    }

    [Fact]
    public void FilmGrainStructAv1OffsetsMatchLibvaHeaders()
    {
        VaFilmGrainStructAv1 a = default;
        var b = (byte*)&a;
        Assert.Equal(151, (byte*)&a.CbMult - b);
    }

    [Fact]
    public void ImageOffsetsMatchLibvaHeaders()
    {
        VaImage a = default;
        var b = (byte*)&a;
        Assert.Equal(4, (byte*)&a.Format - b);
        Assert.Equal(56, (byte*)&a.Width - b);
        Assert.Equal(60, (byte*)&a.DataSize - b);
        Assert.Equal(64, (byte*)&a.NumPlanes - b);
        Assert.Equal(68, (byte*)a.Pitches - b);
        Assert.Equal(80, (byte*)a.Offsets - b);
    }

    [Fact]
    public void SurfaceAttribOffsetsMatchLibvaHeaders()
    {
        VaSurfaceAttrib a = default;
        var b = (byte*)&a;
    }

    [Fact]
    public void SurfaceAttribValueSitsAfterItsTypeWord()
    {
        // VAGenericValue is a type word then an 8-byte aligned union, 24 bytes with the attribute's own type and flags.
        VaSurfaceAttrib a = default;
        var b = (byte*)&a;
        Assert.Equal(8, (byte*)&a.ValueType - b);
        Assert.Equal(16, (byte*)&a.Value - b);
    }
}
