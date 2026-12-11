using OnePlatform.Media.Linux;

namespace OnePlatform.Media.Tests;

/// <summary>The pure parts of the VA-API decoders: reference list construction, scaling matrices, weights and flag packing.</summary>
public unsafe class VaParameterTests
{
    private static H264Sps Sps() => new() { Log2MaxFrameNum = 4 };   // MaxFrameNum 16

    private static H264RefFrame Ref(int slot, int frameNum, int poc, int longIdx = -1) => new() { Slot = slot, FrameNum = frameNum, PocTop = poc, PocBottom = poc, LongTermIdx = longIdx };

    private static int[] Slots(List<H264RefFrame?> l) => l.Select(r => r?.Slot ?? -1).ToArray();

    [Fact]
    public void ZigZagScansFollowTheSpecification()
    {
        Assert.Equal([0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15], VaH264Decoder.ZigZag(4));
        Assert.Equal([0, 1, 8, 16, 9, 2, 3, 10, 17, 24], VaH264Decoder.ZigZag(8).Take(10));
        Assert.Equal(63, VaH264Decoder.ZigZag(8)[63]);
    }

    [Fact]
    public void ShortTermReferencesComeFirstByDescendingPicNumThenLongTerm()
    {
        var refs = new List<H264RefFrame> { Ref(0, 3, 6), Ref(1, 5, 10), Ref(2, 6, 12), Ref(3, 2, 0, longIdx: 0) };
        var h = new H264SliceHeader { SliceType = 0, FrameNum = 7, NumRefIdxL0Active = 4 };
        var lists = H264RefLists.Build(h, Sps(), refs, 7, 14, 14);
        Assert.Equal([2, 1, 0, 3], Slots(lists[0]));
        Assert.Empty(lists[1]);
        h.NumRefIdxL0Active = 2;
        Assert.Equal([2, 1], Slots(H264RefLists.Build(h, Sps(), refs, 7, 14, 14)[0]));
    }

    [Fact]
    public void FrameNumbersBeforeTheWrapCountAsNegative()
    {
        // The current picture is frame 1 after a wrap at 16: frame 15 is one before it.
        var refs = new List<H264RefFrame> { Ref(0, 14, 0), Ref(1, 15, 2), Ref(2, 0, 4) };
        var h = new H264SliceHeader { SliceType = 0, FrameNum = 1, NumRefIdxL0Active = 3 };
        Assert.Equal([2, 1, 0], Slots(H264RefLists.Build(h, Sps(), refs, 1, 6, 6)[0]));
    }

    [Fact]
    public void BSlicesOrderByPictureOrderCountAroundTheCurrentPicture()
    {
        var refs = new List<H264RefFrame> { Ref(0, 1, 4), Ref(1, 2, 6), Ref(2, 3, 10), Ref(3, 4, 12) };
        var h = new H264SliceHeader { SliceType = 1, FrameNum = 5, NumRefIdxL0Active = 4, NumRefIdxL1Active = 4 };
        var lists = H264RefLists.Build(h, Sps(), refs, 5, 8, 8);
        Assert.Equal([1, 0, 2, 3], Slots(lists[0]));   // POC 6, 4, then 10, 12
        Assert.Equal([2, 3, 1, 0], Slots(lists[1]));   // POC 10, 12, then 6, 4
    }

    [Fact]
    public void AListOneThatEqualsListZeroHasItsFirstTwoEntriesSwapped()
    {
        var refs = new List<H264RefFrame> { Ref(0, 1, 2), Ref(1, 2, 4) };
        var h = new H264SliceHeader { SliceType = 1, FrameNum = 3, NumRefIdxL0Active = 2, NumRefIdxL1Active = 2 };
        var lists = H264RefLists.Build(h, Sps(), refs, 3, 8, 8);
        Assert.Equal([1, 0], Slots(lists[0]));
        Assert.Equal([0, 1], Slots(lists[1]));
    }

    [Fact]
    public void ListModificationMovesThePictureItNamesToTheFrontAndDropsItsDuplicate()
    {
        var refs = new List<H264RefFrame> { Ref(0, 3, 6), Ref(1, 5, 10), Ref(2, 6, 12) };
        var h = new H264SliceHeader { SliceType = 0, FrameNum = 7, NumRefIdxL0Active = 3 };
        h.Modifications[0].Add((0, 1));   // subtract 2 from 7: picture number 5
        Assert.Equal([1, 2, 0], Slots(H264RefLists.Build(h, Sps(), refs, 7, 14, 14)[0]));
        h.Modifications[0].Add((0, 0));   // then subtract 1 more: picture number 4, which is not held
        Assert.Equal([1, -1, 2], Slots(H264RefLists.Build(h, Sps(), refs, 7, 14, 14)[0]));
        h.Modifications[0].Clear();
        h.Modifications[0].Add((2, 0));   // long-term picture number 0, not held either
        Assert.Equal([-1, 2, 1], Slots(H264RefLists.Build(h, Sps(), refs, 7, 14, 14)[0]));
    }

    [Fact]
    public void ScalingMatricesFlatWithoutASequenceMatrixAndDefaultsWithOne()
    {
        var iq = new VaIqMatrixBufferH264();
        VaH264Decoder.FillIqMatrix(&iq, new H264Sps(), new H264Pps());
        for (var i = 0; i < 6 * 16; i++)
        {
            Assert.Equal(16, iq.ScalingList4x4[i]);
        }

        // A sequence matrix that sends no list falls back to the default lists (rule A), put in raster order.
        VaH264Decoder.FillIqMatrix(&iq, new H264Sps { ScalingMatrixPresent = true }, new H264Pps());
        Assert.Equal(6, iq.ScalingList4x4[0]);
        Assert.Equal(13, iq.ScalingList4x4[1]);
        Assert.Equal(13, iq.ScalingList4x4[4]);
        Assert.Equal(20, iq.ScalingList4x4[8]);
        Assert.Equal(42, iq.ScalingList4x4[15]);
        Assert.Equal(6, iq.ScalingList4x4[16]);        // list 1 repeats list 0
        Assert.Equal(10, iq.ScalingList4x4[3 * 16]);   // list 3 starts the inter defaults
        Assert.Equal(6, iq.ScalingList8x8[0]);
        Assert.Equal(9, iq.ScalingList8x8[64]);
    }

    [Fact]
    public void APictureMatrixWithoutAListTakesTheSequenceMatrixsListsAndOneThatIsSentWins()
    {
        var sps = new H264Sps { ScalingMatrixPresent = true, ScalingPresentMask = 1 };
        Array.Fill(sps.ScalingList4x4, (byte)21, 0, 16);   // list 0 of the sequence: all 21
        var pps = new H264Pps { ScalingMatrixPresent = true, ScalingPresentMask = 1 << 3 };
        Array.Fill(pps.ScalingList4x4, (byte)33, 3 * 16, 16);
        var iq = new VaIqMatrixBufferH264();
        VaH264Decoder.FillIqMatrix(&iq, sps, pps);
        Assert.Equal(21, iq.ScalingList4x4[0]);         // rule B: the sequence's list 0
        Assert.Equal(21, iq.ScalingList4x4[16]);        // list 1 follows list 0
        Assert.Equal(33, iq.ScalingList4x4[3 * 16]);    // list 3 was sent
        Assert.Equal(33, iq.ScalingList4x4[4 * 16 + 5]);
    }

    [Fact]
    public void WeightsUseDefaultsForEntriesWithoutFlags()
    {
        var h = new H264SliceHeader { SliceType = 0, LumaLog2WeightDenom = 5, ChromaLog2WeightDenom = 4, NumRefIdxL0Active = 2 };
        h.Weights[0] = [new H264PredWeight { LumaFlag = true, LumaWeight = 40, LumaOffset = -3 }, default];
        var sp = new VaSliceParameterBufferH264();
        VaH264Decoder.FillSlice(ref sp, h, Sps(), new H264Pps(), [[], []], 0, 10, r => 0);
        Assert.Equal(1, sp.LumaWeightL0Flag);
        Assert.Equal(0, sp.ChromaWeightL0Flag);
        Assert.Equal(40, sp.LumaWeightL0[0]);
        Assert.Equal(-3, sp.LumaOffsetL0[0]);
        Assert.Equal(32, sp.LumaWeightL0[1]);
        Assert.Equal(0, sp.LumaOffsetL0[1]);
        Assert.Equal(16, sp.ChromaWeightL0[0]);
        Assert.Equal(16, sp.ChromaWeightL0[3]);
    }

    [Fact]
    public void FlagsArePackedFromTheLeastSignificantBit()
    {
        var b = new VaBits();
        b.Put(true);
        b.Put(false);
        b.Put(2, 3);
        b.Put(4, 0xFF);   // truncated to four bits
        Assert.Equal(0b1111_11_0_1u, b.Value);
    }

    [Fact]
    public void HevcChromaOffsetsAreDerivedFromTheCodedDeltas()
    {
        var w = new H265Weights(1);
        w.ChromaFlag[0] = true;
        w.DeltaChromaWeight[0] = 10;
        w.DeltaChromaOffset[0] = -3;
        var seg = new H265SliceSegment { Head = new H265SliceHeader { SliceType = 1 }, NumRefL0 = 1, LumaLog2WeightDenom = 7, DeltaChromaLog2WeightDenom = 0 };
        seg.Weights[0] = w;
        var sp = new VaSliceParameterBufferHevc();
        VaH265Decoder.FillSlice(ref sp, seg, [[], []], [], 0, 20, true);
        Assert.Equal(10, sp.DeltaChromaWeightL0[0]);
        // Equation 7-56: 128 + delta_offset - ((128 * ChromaWeight) >> denominator) with ChromaWeight = 128 + 10.
        Assert.Equal(128 - 3 - 138, sp.ChromaOffsetL0[0]);
        Assert.Equal(1u, sp.LongSliceFlags & 1);
        Assert.Equal(0xFF, sp.RefPicList[0]);
    }

    [Fact]
    public void HevcListsFollowTheTemporaryListsAndTheirModification()
    {
        var a = new H265RefPic { Slot = 0, Poc = 4 };
        var b = new H265RefPic { Slot = 1, Poc = 6 };
        var c = new H265RefPic { Slot = 2, Poc = 12 };
        var rps = new H265Rps { StCurrBefore = [b, a], StCurrAfter = [c] };
        var s = new H265SliceSegment { Head = new H265SliceHeader { SliceType = 0 }, NumRefL0 = 4, NumRefL1 = 2 };
        var lists = H265RefLists.Build(s, rps);
        Assert.Equal([b, a, c, b], lists[0]);   // before, after, then the cycle starts again
        Assert.Equal([c, b], lists[1]);
        s.ListEntryL1 = [1, 2];
        Assert.Equal([b, a], H265RefLists.Build(s, rps)[1]);
    }

    [Fact]
    public void Vp9SegmentsResolveQuantizerAndLoopFilterFeatures()
    {
        var h = new Vp9FrameHeader { BitDepth = 8, BaseQIdx = 100, LoopFilterLevel = 40, SegmentationEnabled = true, LoopFilterDeltaEnabled = true };
        h.FeatureEnabled[1] = 1 | 2;     // segment 1: alternate quantizer and loop filter level
        h.FeatureData[1 * 4] = -20;      // delta: base 100 - 20 = 80
        h.FeatureData[1 * 4 + 1] = 10;   // delta: 40 + 10 = 50
        h.FeatureEnabled[2] = 4 | 8;
        h.FeatureData[2 * 4 + 2] = 2;    // segment 2 predicts from reference 2 and skips
        var sp = new VaSliceParameterBufferVp9();
        VaVp9Decoder.FillSlice(ref sp, h, 500);
        Assert.Equal(500u, sp.SliceDataSize);
        Assert.Equal((short)Vp9QuantTables.AcQ(8, 100), sp.SegParam[0].LumaAcQuantScale);
        Assert.Equal((short)Vp9QuantTables.AcQ(8, 80), sp.SegParam[1].LumaAcQuantScale);
        Assert.Equal((short)Vp9QuantTables.DcQ(8, 80), sp.SegParam[1].ChromaDcQuantScale);
        // nShift is 1 (level 40 >> 5), the default reference deltas are 1, 0, -1, -1: intra 40 + 2, last 40, golden 40 - 2.
        Assert.Equal(42, sp.SegParam[0].FilterLevel[0]);
        Assert.Equal(40, sp.SegParam[0].FilterLevel[2]);
        Assert.Equal(38, sp.SegParam[0].FilterLevel[4]);
        Assert.Equal(52, sp.SegParam[1].FilterLevel[0]);
        Assert.Equal(0b1_10_1, sp.SegParam[2].SegmentFlags);
        Assert.Equal(0, sp.SegParam[0].SegmentFlags);
    }

    [Fact]
    public void Av1CdefStrengthsPackThePrimaryOverTheCodedSecondary()
    {
        var seq = new Av1Sequence { BitDepth = 10, OrderHintBits = 7 };
        var h = new Av1FrameHeader { FrameWidth = 64, FrameHeight = 32, TileCols = 1, TileRows = 1 };
        h.CdefYPri[0] = 5;
        h.CdefYSec[0] = 4;   // the header holds 4 where the stream coded 3
        h.CdefUvPri[1] = 15;
        h.CdefUvSec[1] = 2;
        h.LoopRestorationSize = [128, 64, 64];
        h.FrameRestorationType = [1, 2, 3];
        h.GmType[1] = 2;
        h.GmParams[6] = 1 << 16;
        var pp = new VaDecPictureParameterBufferAv1();
        VaAv1Decoder.FillPicture(ref pp, seq, h, 0x101, new Av1Ref?[8], r => 0x200);
        Assert.Equal((5 << 2) | 3, pp.CdefYStrengths[0]);
        Assert.Equal((15 << 2) | 2, pp.CdefUvStrengths[1]);
        Assert.Equal(1, pp.BitDepthIdx);
        Assert.Equal(6, pp.OrderHintBitsMinus1);
        Assert.Equal(63, pp.FrameWidthMinus1);
        Assert.Equal(0xFFFFFFFFu, pp.RefFrameMap[3]);
        // y wiener, cb sgrproj, cr switchable; units of 128 are shift 1; chroma halved from luma is 1.
        Assert.Equal(1 | (2 << 2) | (3 << 4) | (1 << 6) | (1 << 8), pp.LoopRestorationFields);
        Assert.Equal(2, pp.Wm[0].WmType);
        Assert.Equal(1 << 16, pp.Wm[0].WmMat[0]);
    }
}
