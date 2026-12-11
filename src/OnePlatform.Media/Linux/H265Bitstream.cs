namespace OnePlatform.Media.Linux;

// H.265 parameter sets, the first slice segment header, picture order count and the reference picture set (ITU-T H.265,
// clauses 7.3, 8.3.1 and 8.3.2), for 8-bit 4:2:0 streams. A graphics driver decodes the pictures, but its decode API leaves
// these decisions to the application.

internal sealed class H265ProfileTierLevel
{
    public bool Tier, Progressive, Interlaced, NonPacked, FrameOnly;
    public int ProfileIdc, LevelIdc;
}

/// <summary>A short-term reference picture set (clause 7.3.7), as coded and as derived.</summary>
internal sealed class H265ShortTermRps
{
    public bool Inter, DeltaRpsSign;
    public int DeltaIdxMinus1, AbsDeltaRpsMinus1;
    public ushort UseDeltaMask, UsedByCurrMask, UsedS0Mask, UsedS1Mask;
    public int NumNegative, NumPositive;
    public ushort[] DeltaPocS0Minus1 = new ushort[16];
    public ushort[] DeltaPocS1Minus1 = new ushort[16];

    // Derived (equations 7-61 and 7-62): POC distances from the current picture and whether each is used by it.
    public int[] DeltaPocS0 = new int[16];
    public int[] DeltaPocS1 = new int[16];
    public bool[] UsedS0 = new bool[16];
    public bool[] UsedS1 = new bool[16];

    public int NumDeltaPocs => NumNegative + NumPositive;

    /// <summary>Reads st_ref_pic_set(stRpsIdx). <paramref name="sets"/> are the sets before it, <paramref name="numInSps"/> is num_short_term_ref_pic_sets.</summary>
    public static H265ShortTermRps Parse(ref H264BitReader r, int stRpsIdx, int numInSps, List<H265ShortTermRps> sets)
    {
        var s = new H265ShortTermRps();
        s.Inter = stRpsIdx != 0 && r.Flag();
        if (s.Inter)
        {
            if (stRpsIdx == numInSps)
            {
                s.DeltaIdxMinus1 = r.Ue();
            }

            s.DeltaRpsSign = r.Flag();
            s.AbsDeltaRpsMinus1 = r.Ue();
            var refIdx = stRpsIdx - (s.DeltaIdxMinus1 + 1);
            if (refIdx < 0 || refIdx >= sets.Count)
            {
                throw new H264FormatException("An H.265 short-term reference picture set refers to a set that does not exist.");
            }

            var rf = sets[refIdx];
            var deltaRps = (1 - 2 * (s.DeltaRpsSign ? 1 : 0)) * (s.AbsDeltaRpsMinus1 + 1);
            var n = rf.NumDeltaPocs;
            var used = new bool[n + 1];
            var useDelta = new bool[n + 1];
            for (var j = 0; j <= n; j++)
            {
                used[j] = r.Flag();
                useDelta[j] = true;
                if (!used[j])
                {
                    useDelta[j] = r.Flag();
                }

                if (used[j])
                {
                    s.UsedByCurrMask |= (ushort)(1 << j);
                }

                if (useDelta[j])
                {
                    s.UseDeltaMask |= (ushort)(1 << j);
                }
            }

            var i = 0;
            for (var j = rf.NumPositive - 1; j >= 0; j--)
            {
                var d = rf.DeltaPocS1[j] + deltaRps;
                if (d < 0 && useDelta[rf.NumNegative + j] && i < 16)
                {
                    s.DeltaPocS0[i] = d;
                    s.UsedS0[i++] = used[rf.NumNegative + j];
                }
            }

            if (deltaRps < 0 && useDelta[n] && i < 16)
            {
                s.DeltaPocS0[i] = deltaRps;
                s.UsedS0[i++] = used[n];
            }

            for (var j = 0; j < rf.NumNegative; j++)
            {
                var d = rf.DeltaPocS0[j] + deltaRps;
                if (d < 0 && useDelta[j] && i < 16)
                {
                    s.DeltaPocS0[i] = d;
                    s.UsedS0[i++] = used[j];
                }
            }

            s.NumNegative = i;
            i = 0;
            for (var j = rf.NumNegative - 1; j >= 0; j--)
            {
                var d = rf.DeltaPocS0[j] + deltaRps;
                if (d > 0 && useDelta[j] && i < 16)
                {
                    s.DeltaPocS1[i] = d;
                    s.UsedS1[i++] = used[j];
                }
            }

            if (deltaRps > 0 && useDelta[n] && i < 16)
            {
                s.DeltaPocS1[i] = deltaRps;
                s.UsedS1[i++] = used[n];
            }

            for (var j = 0; j < rf.NumPositive; j++)
            {
                var d = rf.DeltaPocS1[j] + deltaRps;
                if (d > 0 && useDelta[rf.NumNegative + j] && i < 16)
                {
                    s.DeltaPocS1[i] = d;
                    s.UsedS1[i++] = used[rf.NumNegative + j];
                }
            }

            s.NumPositive = i;
        }
        else
        {
            var neg = r.Ue();
            var pos = r.Ue();
            if (neg > 16 || pos > 16 || neg + pos > 16)
            {
                throw new H264FormatException("An H.265 short-term reference picture set has too many pictures.");
            }

            s.NumNegative = neg;
            s.NumPositive = pos;
            var prev = 0;
            for (var i = 0; i < neg; i++)
            {
                var d = r.Ue();
                s.DeltaPocS0Minus1[i] = (ushort)d;
                prev -= d + 1;
                s.DeltaPocS0[i] = prev;
                s.UsedS0[i] = r.Flag();
                if (s.UsedS0[i])
                {
                    s.UsedS0Mask |= (ushort)(1 << i);
                }
            }

            prev = 0;
            for (var i = 0; i < pos; i++)
            {
                var d = r.Ue();
                s.DeltaPocS1Minus1[i] = (ushort)d;
                prev += d + 1;
                s.DeltaPocS1[i] = prev;
                s.UsedS1[i] = r.Flag();
                if (s.UsedS1[i])
                {
                    s.UsedS1Mask |= (ushort)(1 << i);
                }
            }
        }

        return s;
    }
}

/// <summary>The scaling lists of an SPS or PPS (clause 7.3.4), in the coded (diagonal scan) order Vulkan expects.</summary>
internal sealed class H265ScalingLists
{
    public byte[] L4 = new byte[6 * 16];
    public byte[] L8 = new byte[6 * 64];
    public byte[] L16 = new byte[6 * 64];
    public byte[] L32 = new byte[2 * 64];
    public byte[] Dc16 = new byte[6];
    public byte[] Dc32 = new byte[2];

    // Table 7-6, as 8x8 matrices in raster order; the coded order walks them on the up-right diagonal scan.
    private static readonly byte[] s_intra =
    [
        16, 16, 16, 16, 17, 18, 21, 24, 16, 16, 16, 16, 17, 19, 22, 25, 16, 16, 17, 18, 20, 22, 25, 29, 16, 16, 18, 21, 24, 27, 31, 36,
        17, 17, 20, 24, 30, 35, 41, 47, 18, 19, 22, 27, 35, 44, 54, 65, 21, 22, 25, 31, 41, 54, 70, 88, 24, 25, 29, 36, 47, 65, 88, 115,
    ];

    private static readonly byte[] s_inter =
    [
        16, 16, 16, 16, 17, 18, 20, 24, 16, 16, 16, 17, 18, 20, 24, 25, 16, 16, 17, 18, 20, 24, 25, 28, 16, 17, 18, 20, 24, 25, 28, 33,
        17, 18, 20, 24, 25, 28, 33, 41, 18, 20, 24, 25, 28, 33, 41, 54, 20, 24, 25, 28, 33, 41, 54, 71, 24, 25, 28, 33, 41, 54, 71, 91,
    ];

    /// <summary>The up-right diagonal scan of an 8x8 block (clause 6.5.3): raster index of each coded position.</summary>
    private static readonly int[] s_scan = BuildScan();

    private static int[] BuildScan()
    {
        var scan = new int[64];
        var i = 0;
        int x = 0, y = 0;
        var stop = false;
        while (!stop)
        {
            while (y >= 0)
            {
                if (x < 8 && y < 8)
                {
                    scan[i++] = y * 8 + x;
                }

                y--;
                x++;
            }

            y = x;
            x = 0;
            if (i >= 64)
            {
                stop = true;
            }
        }

        return scan;
    }

    private static void Default(int sizeId, int matrixId, Span<byte> list)
    {
        if (sizeId == 0)
        {
            list.Fill(16);
            return;
        }

        var src = matrixId < 3 ? s_intra : s_inter;
        for (var i = 0; i < 64; i++)
        {
            list[i] = src[s_scan[i]];
        }
    }

    /// <summary>The lists every picture starts from when scaling is enabled and none are sent (the defaults).</summary>
    public static H265ScalingLists Defaults()
    {
        var l = new H265ScalingLists();
        for (var m = 0; m < 6; m++)
        {
            Default(0, m, l.L4.AsSpan(m * 16, 16));
            Default(1, m, l.L8.AsSpan(m * 64, 64));
            Default(2, m, l.L16.AsSpan(m * 64, 64));
            l.Dc16[m] = 16;
        }

        for (var m = 0; m < 2; m++)
        {
            Default(3, m * 3, l.L32.AsSpan(m * 64, 64));
            l.Dc32[m] = 16;
        }

        return l;
    }

    public static H265ScalingLists Parse(ref H264BitReader r)
    {
        var l = new H265ScalingLists();
        for (var sizeId = 0; sizeId < 4; sizeId++)
        {
            for (var matrixId = 0; matrixId < 6; matrixId += sizeId == 3 ? 3 : 1)
            {
                var coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                var list = l.Slice(sizeId, matrixId, coefNum);
                if (!r.Flag())
                {
                    var delta = r.Ue();
                    if (delta == 0)
                    {
                        Default(sizeId, matrixId, list);
                        l.SetDc(sizeId, matrixId, 16);
                    }
                    else
                    {
                        var step = sizeId == 3 ? 3 : 1;
                        var refId = matrixId - delta * step;
                        if (refId < 0)
                        {
                            throw new H264FormatException("An H.265 scaling list predicts from a list that does not exist.");
                        }

                        l.Slice(sizeId, refId, coefNum).CopyTo(list);
                        l.SetDc(sizeId, matrixId, l.GetDc(sizeId, refId));
                    }
                }
                else
                {
                    var next = 8;
                    if (sizeId > 1)
                    {
                        next = r.Se() + 8;
                        l.SetDc(sizeId, matrixId, next);
                    }

                    for (var i = 0; i < coefNum; i++)
                    {
                        next = (next + r.Se() + 256) % 256;
                        list[i] = (byte)next;
                    }
                }
            }
        }

        // Chroma 32x32 lists exist only for 4:4:4, which is not decoded; the arrays hold the luma/inter pair.
        return l;
    }

    private Span<byte> Slice(int sizeId, int matrixId, int n) => sizeId switch
    {
        0 => L4.AsSpan(matrixId * 16, 16),
        1 => L8.AsSpan(matrixId * 64, 64),
        2 => L16.AsSpan(matrixId * 64, 64),
        _ => L32.AsSpan(matrixId / 3 * 64, 64),
    };

    private int GetDc(int sizeId, int matrixId) => sizeId switch { 2 => Dc16[matrixId], 3 => Dc32[matrixId / 3], _ => 16 };

    private void SetDc(int sizeId, int matrixId, int v)
    {
        if (sizeId == 2)
        {
            Dc16[matrixId] = (byte)v;
        }
        else if (sizeId == 3)
        {
            Dc32[matrixId / 3] = (byte)v;
        }
    }
}

internal sealed class H265Vps
{
    public byte[] Raw = [];
    public int Id, MaxSubLayersMinus1;
    public bool TemporalIdNesting, SubLayerOrderingInfoPresent;
    public H265ProfileTierLevel Ptl = new();
    public int[] MaxDecPicBufferingMinus1 = new int[8], MaxNumReorder = new int[8];
    public long[] MaxLatencyIncreasePlus1 = new long[8];

    public static H265Vps Parse(ReadOnlySpan<byte> nal)
    {
        var v = new H265Vps { Raw = nal.ToArray() };
        var r = new H264BitReader(H264Nal.Rbsp(nal, 2));
        v.Id = r.U(4);
        r.U(2);   // base layer flags
        r.U(6);   // vps_max_layers_minus1
        v.MaxSubLayersMinus1 = r.U(3);
        v.TemporalIdNesting = r.Flag();
        r.U(16);
        v.Ptl = H265Sps.ParsePtl(ref r, v.MaxSubLayersMinus1);
        v.SubLayerOrderingInfoPresent = r.Flag();
        for (var i = v.SubLayerOrderingInfoPresent ? 0 : v.MaxSubLayersMinus1; i <= v.MaxSubLayersMinus1; i++)
        {
            v.MaxDecPicBufferingMinus1[i] = r.Ue();
            v.MaxNumReorder[i] = r.Ue();
            v.MaxLatencyIncreasePlus1[i] = r.Ue();
        }

        return v;
    }
}

internal sealed class H265Sps
{
    public byte[] Raw = [];
    public int Id, VpsId, MaxSubLayersMinus1, ChromaFormatIdc, Width, Height;
    public bool TemporalIdNesting, SeparateColourPlane, ConformanceWindow, SubLayerOrderingInfoPresent;
    public int ConfLeft, ConfRight, ConfTop, ConfBottom;
    public int BitDepthLuma = 8, BitDepthChroma = 8, Log2MaxPocLsb;

    /// <summary>The VUI's matrix_coefficients (2, unspecified, when the stream has none) and video_full_range_flag.</summary>
    public int MatrixCoefficients = 2;
    public bool FullRange;
    public H265ProfileTierLevel Ptl = new();
    public int[] MaxDecPicBufferingMinus1 = new int[8], MaxNumReorder = new int[8];
    public long[] MaxLatencyIncreasePlus1 = new long[8];
    public int Log2MinCb, Log2DiffCb, Log2MinTb, Log2DiffTb, MaxTransformHierarchyDepthInter, MaxTransformHierarchyDepthIntra;
    public bool ScalingListEnabled, ScalingListDataPresent, Amp, Sao, Pcm, PcmLoopFilterDisabled;
    public H265ScalingLists? ScalingLists;
    public int PcmBitDepthLuma, PcmBitDepthChroma, Log2MinPcm, Log2DiffPcm;
    public List<H265ShortTermRps> StRps = [];
    public bool LongTermRefPicsPresent, TemporalMvp, StrongIntraSmoothing;
    public int[] LtRefPicPocLsbSps = [];
    public bool[] UsedByCurrPicLtSps = [];

    /// <summary>The picture size in coded luma samples.</summary>
    public int CodedWidth => Width;

    public int CodedHeight => Height;

    /// <summary>Visible width after the conformance window (4:2:0 crops in units of two samples).</summary>
    public int CropWidth => Width - 2 * (ConfLeft + ConfRight);

    public int CropHeight => Height - 2 * (ConfTop + ConfBottom);

    public int CropX => 2 * ConfLeft;

    public int CropY => 2 * ConfTop;

    /// <summary>The number of pictures output before one is displayed, for the highest sub-layer.</summary>
    public int ReorderDepth => MaxNumReorder[MaxSubLayersMinus1];

    /// <summary>The decoded picture buffer size for the highest sub-layer (including the current picture).</summary>
    public int DpbSize => MaxDecPicBufferingMinus1[MaxSubLayersMinus1] + 1;

    public int MaxPocLsb => 1 << Log2MaxPocLsb;

    public static H265ProfileTierLevel ParsePtl(ref H264BitReader r, int maxSubLayersMinus1)
    {
        var p = new H265ProfileTierLevel();
        r.U(2);   // general_profile_space
        p.Tier = r.Flag();
        p.ProfileIdc = r.U(5);
        r.U(16);
        r.U(16);   // compatibility flags
        p.Progressive = r.Flag();
        p.Interlaced = r.Flag();
        p.NonPacked = r.Flag();
        p.FrameOnly = r.Flag();
        r.U(16);
        r.U(16);
        r.U(11);   // 43 bits of constraint flags
        r.U(1);
        p.LevelIdc = r.U(8);
        var prof = new bool[8];
        var lvl = new bool[8];
        for (var i = 0; i < maxSubLayersMinus1; i++)
        {
            prof[i] = r.Flag();
            lvl[i] = r.Flag();
        }

        if (maxSubLayersMinus1 > 0)
        {
            for (var i = maxSubLayersMinus1; i < 8; i++)
            {
                r.U(2);
            }
        }

        for (var i = 0; i < maxSubLayersMinus1; i++)
        {
            if (prof[i])
            {
                for (var k = 0; k < 5; k++)
                {
                    r.U(16);
                }

                r.U(8);
            }

            if (lvl[i])
            {
                r.U(8);
            }
        }

        return p;
    }

    public static H265Sps Parse(ReadOnlySpan<byte> nal)
    {
        var s = new H265Sps { Raw = nal.ToArray() };
        var r = new H264BitReader(H264Nal.Rbsp(nal, 2));
        s.VpsId = r.U(4);
        s.MaxSubLayersMinus1 = r.U(3);
        s.TemporalIdNesting = r.Flag();
        s.Ptl = ParsePtl(ref r, s.MaxSubLayersMinus1);
        s.Id = r.Ue();
        s.ChromaFormatIdc = r.Ue();
        if (s.ChromaFormatIdc == 3)
        {
            s.SeparateColourPlane = r.Flag();
        }

        s.Width = r.Ue();
        s.Height = r.Ue();
        s.ConformanceWindow = r.Flag();
        if (s.ConformanceWindow)
        {
            s.ConfLeft = r.Ue();
            s.ConfRight = r.Ue();
            s.ConfTop = r.Ue();
            s.ConfBottom = r.Ue();
        }

        s.BitDepthLuma = r.Ue() + 8;
        s.BitDepthChroma = r.Ue() + 8;
        s.Log2MaxPocLsb = r.Ue() + 4;
        if (s.Log2MaxPocLsb > 16)
        {
            throw new H264FormatException("The H.265 POC length is out of range.");
        }

        s.SubLayerOrderingInfoPresent = r.Flag();
        for (var i = s.SubLayerOrderingInfoPresent ? 0 : s.MaxSubLayersMinus1; i <= s.MaxSubLayersMinus1; i++)
        {
            s.MaxDecPicBufferingMinus1[i] = r.Ue();
            s.MaxNumReorder[i] = r.Ue();
            s.MaxLatencyIncreasePlus1[i] = r.Ue();
        }

        if (!s.SubLayerOrderingInfoPresent)
        {
            for (var i = 0; i < s.MaxSubLayersMinus1; i++)
            {
                s.MaxDecPicBufferingMinus1[i] = s.MaxDecPicBufferingMinus1[s.MaxSubLayersMinus1];
                s.MaxNumReorder[i] = s.MaxNumReorder[s.MaxSubLayersMinus1];
                s.MaxLatencyIncreasePlus1[i] = s.MaxLatencyIncreasePlus1[s.MaxSubLayersMinus1];
            }
        }

        s.Log2MinCb = r.Ue() + 3;
        s.Log2DiffCb = r.Ue();
        s.Log2MinTb = r.Ue() + 2;
        s.Log2DiffTb = r.Ue();
        s.MaxTransformHierarchyDepthInter = r.Ue();
        s.MaxTransformHierarchyDepthIntra = r.Ue();
        s.ScalingListEnabled = r.Flag();
        if (s.ScalingListEnabled)
        {
            s.ScalingListDataPresent = r.Flag();
            s.ScalingLists = s.ScalingListDataPresent ? H265ScalingLists.Parse(ref r) : H265ScalingLists.Defaults();
        }

        s.Amp = r.Flag();
        s.Sao = r.Flag();
        s.Pcm = r.Flag();
        if (s.Pcm)
        {
            s.PcmBitDepthLuma = r.U(4) + 1;
            s.PcmBitDepthChroma = r.U(4) + 1;
            s.Log2MinPcm = r.Ue() + 3;
            s.Log2DiffPcm = r.Ue();
            s.PcmLoopFilterDisabled = r.Flag();
        }

        var numSets = r.Ue();
        if (numSets > 64)
        {
            throw new H264FormatException("The H.265 SPS lists too many short-term reference picture sets.");
        }

        for (var i = 0; i < numSets; i++)
        {
            s.StRps.Add(H265ShortTermRps.Parse(ref r, i, numSets, s.StRps));
        }

        s.LongTermRefPicsPresent = r.Flag();
        if (s.LongTermRefPicsPresent)
        {
            var n = r.Ue();
            if (n > 32)
            {
                throw new H264FormatException("The H.265 SPS lists too many long-term reference pictures.");
            }

            s.LtRefPicPocLsbSps = new int[n];
            s.UsedByCurrPicLtSps = new bool[n];
            for (var i = 0; i < n; i++)
            {
                s.LtRefPicPocLsbSps[i] = r.U(s.Log2MaxPocLsb);
                s.UsedByCurrPicLtSps[i] = r.Flag();
            }
        }

        s.TemporalMvp = r.Flag();
        s.StrongIntraSmoothing = r.Flag();
        // The VUI follows: only the colour description is read, since the driver does not need the rest.
        try
        {
            if (r.Flag())
            {
                if (r.Flag() && r.U(8) == 255)
                {
                    r.U(32);
                }

                if (r.Flag())
                {
                    r.Bit();
                }

                if (r.Flag())
                {
                    r.U(3);
                    s.FullRange = r.Flag();
                    if (r.Flag())
                    {
                        r.U(16);
                        s.MatrixCoefficients = r.U(8);
                    }
                }
            }
        }
        catch (H264FormatException)
        {
            // A damaged VUI only costs the colour description; the picture size stands in for the matrix.
            s.MatrixCoefficients = 2;
            s.FullRange = false;
        }

        return s;
    }
}

internal sealed class H265Pps
{
    public byte[] Raw = [];
    public int Id, SpsId;
    public bool DependentSliceSegmentsEnabled, OutputFlagPresent, SignDataHiding, CabacInitPresent, ConstrainedIntraPred, TransformSkip, CuQpDeltaEnabled;
    public bool SliceChromaQpOffsetsPresent, WeightedPred, WeightedBipred, TransquantBypass, TilesEnabled, EntropyCodingSync, UniformSpacing, LoopFilterAcrossTiles;
    public bool LoopFilterAcrossSlices, DeblockingControlPresent, DeblockingOverrideEnabled, DeblockingDisabled, ScalingListDataPresent, ListsModificationPresent, SliceHeaderExtensionPresent;
    public int NumExtraSliceHeaderBits, NumRefIdxL0DefaultMinus1, NumRefIdxL1DefaultMinus1, InitQpMinus26, DiffCuQpDeltaDepth, CbQpOffset, CrQpOffset;
    public int BetaOffsetDiv2, TcOffsetDiv2, Log2ParallelMergeLevelMinus2, NumTileColumnsMinus1, NumTileRowsMinus1;
    public int[] ColumnWidthMinus1 = new int[19], RowHeightMinus1 = new int[21];
    public H265ScalingLists? ScalingLists;

    public static H265Pps Parse(ReadOnlySpan<byte> nal)
    {
        var p = new H265Pps { Raw = nal.ToArray() };
        var r = new H264BitReader(H264Nal.Rbsp(nal, 2));
        p.Id = r.Ue();
        p.SpsId = r.Ue();
        p.DependentSliceSegmentsEnabled = r.Flag();
        p.OutputFlagPresent = r.Flag();
        p.NumExtraSliceHeaderBits = r.U(3);
        p.SignDataHiding = r.Flag();
        p.CabacInitPresent = r.Flag();
        p.NumRefIdxL0DefaultMinus1 = r.Ue();
        p.NumRefIdxL1DefaultMinus1 = r.Ue();
        p.InitQpMinus26 = r.Se();
        p.ConstrainedIntraPred = r.Flag();
        p.TransformSkip = r.Flag();
        p.CuQpDeltaEnabled = r.Flag();
        if (p.CuQpDeltaEnabled)
        {
            p.DiffCuQpDeltaDepth = r.Ue();
        }

        p.CbQpOffset = r.Se();
        p.CrQpOffset = r.Se();
        p.SliceChromaQpOffsetsPresent = r.Flag();
        p.WeightedPred = r.Flag();
        p.WeightedBipred = r.Flag();
        p.TransquantBypass = r.Flag();
        p.TilesEnabled = r.Flag();
        p.EntropyCodingSync = r.Flag();
        if (p.TilesEnabled)
        {
            p.NumTileColumnsMinus1 = r.Ue();
            p.NumTileRowsMinus1 = r.Ue();
            if (p.NumTileColumnsMinus1 > 19 || p.NumTileRowsMinus1 > 21)
            {
                throw new H264FormatException("The H.265 PPS has too many tiles.");
            }

            p.UniformSpacing = r.Flag();
            if (!p.UniformSpacing)
            {
                for (var i = 0; i < p.NumTileColumnsMinus1; i++)
                {
                    p.ColumnWidthMinus1[i] = r.Ue();
                }

                for (var i = 0; i < p.NumTileRowsMinus1; i++)
                {
                    p.RowHeightMinus1[i] = r.Ue();
                }
            }

            p.LoopFilterAcrossTiles = r.Flag();
        }

        p.LoopFilterAcrossSlices = r.Flag();
        p.DeblockingControlPresent = r.Flag();
        if (p.DeblockingControlPresent)
        {
            p.DeblockingOverrideEnabled = r.Flag();
            p.DeblockingDisabled = r.Flag();
            if (!p.DeblockingDisabled)
            {
                p.BetaOffsetDiv2 = r.Se();
                p.TcOffsetDiv2 = r.Se();
            }
        }

        p.ScalingListDataPresent = r.Flag();
        if (p.ScalingListDataPresent)
        {
            p.ScalingLists = H265ScalingLists.Parse(ref r);
        }

        p.ListsModificationPresent = r.Flag();
        p.Log2ParallelMergeLevelMinus2 = r.Ue();
        p.SliceHeaderExtensionPresent = r.Flag();
        return p;
    }
}

/// <summary>The part of the first slice segment header of a picture that decides which pictures it refers to.</summary>
internal sealed class H265SliceHeader
{
    public int NalType, TemporalId;
    public bool FirstSliceSegment, NoOutputOfPriorPics, PicOutput = true;
    public int PpsId, SliceType, PocLsb;

    /// <summary>Set only when parsed with <c>allSegments</c>: dependent_slice_segment_flag and slice_segment_address of a later segment.</summary>
    public bool DependentSliceSegment;
    public int SliceSegmentAddress;
    public bool ShortTermRpsFromSps;
    public H265ShortTermRps? StRps;
    public int StRpsIdx, NumBitsForStRps;

    /// <summary>Long-term entries: POC lsb (or the full distance base), used-by-current flag, whether the msb cycle is present, and the accumulated msb cycle.</summary>
    public List<(int PocLsb, bool UsedByCurr, bool MsbPresent, int DeltaMsbCycle)> LongTerm = [];

    public bool IsIrap => NalType is >= 16 and <= 23;

    public bool IsIdr => NalType is 19 or 20;

    public bool IsBla => NalType is >= 16 and <= 18;

    public bool IsCra => NalType == 21;

    public bool IsRasl => NalType is 8 or 9;

    /// <summary>A picture that can be used for reference by later pictures of its own sub-layer (clause 7.4.2.2: not a *_N type).</summary>
    public bool IsSubLayerReference => NalType >= 16 || (NalType & 1) != 0;

    public static H265SliceHeader Parse(ReadOnlySpan<byte> nal, Func<int, H265Pps?> pps, Func<int, H265Sps?> sps)
    {
        var r = new H264BitReader(H264Nal.Rbsp(nal, 2));
        return ParseCore(ref r, nal, pps, sps);
    }

    /// <summary>
    /// Reads the start of the header from <paramref name="r"/> (positioned after the NAL header) and leaves the reader where the syntax goes on: after
    /// slice_pic_parameter_set_id for a later slice segment of a picture, after the reference picture set for a first one (after slice_segment
    /// type and output flag for an IDR picture, which has none).
    /// </summary>
    internal static H265SliceHeader ParseCore(ref H264BitReader r, ReadOnlySpan<byte> nal, Func<int, H265Pps?> pps, Func<int, H265Sps?> sps, bool allSegments = false)
    {
        var h = new H265SliceHeader { NalType = (nal[0] >> 1) & 63, TemporalId = (nal[1] & 7) - 1 };
        h.FirstSliceSegment = r.Flag();
        if (h.IsIrap)
        {
            h.NoOutputOfPriorPics = r.Flag();
        }

        h.PpsId = r.Ue();
        if (!h.FirstSliceSegment && !allSegments)
        {
            return h;
        }

        var p = pps(h.PpsId) ?? throw new H264FormatException("An H.265 slice refers to a missing PPS.");
        var s = sps(p.SpsId) ?? throw new H264FormatException("An H.265 slice refers to a missing SPS.");
        if (!h.FirstSliceSegment)
        {
            // slice_segment_address takes Ceil(Log2(PicSizeInCtbsY)) bits (clause 7.3.6.1).
            h.DependentSliceSegment = p.DependentSliceSegmentsEnabled && r.Flag();
            var ctb = 1 << (s.Log2MinCb + s.Log2DiffCb);
            h.SliceSegmentAddress = r.U(CeilLog2(((s.Width + ctb - 1) / ctb) * ((s.Height + ctb - 1) / ctb)));
            if (h.DependentSliceSegment)
            {
                return h;
            }
        }

        for (var i = 0; i < p.NumExtraSliceHeaderBits; i++)
        {
            r.Flag();
        }

        h.SliceType = r.Ue();
        if (p.OutputFlagPresent)
        {
            h.PicOutput = r.Flag();
        }

        if (s.SeparateColourPlane)
        {
            r.U(2);
        }

        if (h.IsIdr)
        {
            return h;
        }

        h.PocLsb = r.U(s.Log2MaxPocLsb);
        h.ShortTermRpsFromSps = r.Flag();
        if (!h.ShortTermRpsFromSps)
        {
            var before = r.BitsLeft;
            h.StRps = H265ShortTermRps.Parse(ref r, s.StRps.Count, s.StRps.Count, s.StRps);
            h.NumBitsForStRps = before - r.BitsLeft;
        }
        else
        {
            if (s.StRps.Count > 1)
            {
                h.StRpsIdx = r.U(CeilLog2(s.StRps.Count));
            }

            if (h.StRpsIdx >= s.StRps.Count)
            {
                throw new H264FormatException("An H.265 slice picks a short-term reference picture set that does not exist.");
            }

            h.StRps = s.StRps[h.StRpsIdx];
        }

        if (s.LongTermRefPicsPresent)
        {
            var numSps = 0;
            if (s.LtRefPicPocLsbSps.Length > 0)
            {
                numSps = r.Ue();
            }

            var numPics = r.Ue();
            if (numSps > s.LtRefPicPocLsbSps.Length || numPics > 32 || numSps + numPics > 32)
            {
                throw new H264FormatException("An H.265 slice lists too many long-term reference pictures.");
            }

            var cycle = 0;
            for (var i = 0; i < numSps + numPics; i++)
            {
                int lsb;
                bool used;
                if (i < numSps)
                {
                    var idx = s.LtRefPicPocLsbSps.Length > 1 ? r.U(CeilLog2(s.LtRefPicPocLsbSps.Length)) : 0;
                    if (idx >= s.LtRefPicPocLsbSps.Length)
                    {
                        throw new H264FormatException("An H.265 slice picks a long-term picture that the SPS does not list.");
                    }

                    lsb = s.LtRefPicPocLsbSps[idx];
                    used = s.UsedByCurrPicLtSps[idx];
                }
                else
                {
                    lsb = r.U(s.Log2MaxPocLsb);
                    used = r.Flag();
                }

                var msbPresent = r.Flag();
                var delta = msbPresent ? r.Ue() : 0;
                // Equation 7-52: the cycles accumulate within the SPS entries and within the slice entries.
                cycle = i == 0 || i == numSps ? delta : delta + cycle;
                h.LongTerm.Add((lsb, used, msbPresent, cycle));
            }
        }

        return h;
    }

    public static int CeilLog2(int n) => n <= 1 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(n - 1));
}

internal sealed class H265RefPic
{
    public int Slot, Poc;
    public bool IsLong;
}

/// <summary>The pictures a picture refers to, resolved to decoded picture buffer entries (null where the stream names a picture that is not there).</summary>
internal sealed class H265Rps
{
    public List<H265RefPic?> StCurrBefore = [], StCurrAfter = [], LtCurr = [];
}

/// <summary>Picture order count (clause 8.3.1) and reference picture sets (clause 8.3.2).</summary>
internal sealed class H265Dpb
{
    public readonly List<H265RefPic> Refs = [];
    private int _prevTid0Poc;
    private bool _afterReset = true;
    private bool _noRaslOutput;

    public void Reset()
    {
        Refs.Clear();
        _afterReset = true;
    }

    /// <summary>The next picture starts a new coded video sequence (an end-of-sequence NAL unit was seen).</summary>
    public void EndOfSequence() => _afterReset = true;

    /// <summary>Works out NoRaslOutputFlag for an IRAP picture and whether a RASL picture must be dropped, then returns the POC.</summary>
    public bool Begin(H265SliceHeader h, H265Sps sps, out int poc)
    {
        poc = 0;
        if (h.IsIrap)
        {
            _noRaslOutput = h.IsIdr || h.IsBla || _afterReset;
        }

        if (h.IsRasl && _noRaslOutput)
        {
            return false;
        }

        var max = sps.MaxPocLsb;
        int msb;
        if (h.IsIrap && _noRaslOutput)
        {
            msb = 0;
        }
        else
        {
            var prevLsb = _prevTid0Poc & (max - 1);
            var prevMsb = _prevTid0Poc - prevLsb;
            if (h.PocLsb < prevLsb && prevLsb - h.PocLsb >= max / 2)
            {
                msb = prevMsb + max;
            }
            else if (h.PocLsb > prevLsb && h.PocLsb - prevLsb > max / 2)
            {
                msb = prevMsb - max;
            }
            else
            {
                msb = prevMsb;
            }
        }

        poc = msb + h.PocLsb;
        if (h.TemporalId == 0 && !(h.NalType is >= 6 and <= 9) && h.IsSubLayerReference)
        {
            _prevTid0Poc = poc;
        }

        _afterReset = false;
        return true;
    }

    /// <summary>Derives the reference picture set of the picture, marks pictures it does not keep as unused and returns their slots in <paramref name="freed"/>.</summary>
    public H265Rps Derive(H265SliceHeader h, H265Sps sps, int poc, List<int> freed)
    {
        var rps = new H265Rps();
        var keep = new HashSet<H265RefPic>();
        if (h.IsIrap && _noRaslOutput)
        {
            foreach (var r in Refs)
            {
                freed.Add(r.Slot);
            }

            Refs.Clear();
            return rps;
        }

        var max = sps.MaxPocLsb;
        if (!h.IsIdr)
        {
            // Long-term pictures first: a picture named here is not also a short-term one.
            var ltFoll = new List<H265RefPic>();
            foreach (var (lsb, used, msbPresent, cycle) in h.LongTerm)
            {
                var wanted = msbPresent ? poc - cycle * max - (poc & (max - 1)) + lsb : lsb;
                var pic = Refs.Find(p => !keep.Contains(p) && (msbPresent ? p.Poc == wanted : (p.Poc & (max - 1)) == wanted));
                if (pic is not null)
                {
                    keep.Add(pic);
                    pic.IsLong = true;
                }

                if (used)
                {
                    rps.LtCurr.Add(pic);
                }
            }

            var st = h.StRps!;
            for (var i = 0; i < st.NumNegative; i++)
            {
                var pic = Refs.Find(p => !p.IsLong && !keep.Contains(p) && p.Poc == poc + st.DeltaPocS0[i]);
                if (pic is not null)
                {
                    keep.Add(pic);
                }

                if (st.UsedS0[i])
                {
                    rps.StCurrBefore.Add(pic);
                }
            }

            for (var i = 0; i < st.NumPositive; i++)
            {
                var pic = Refs.Find(p => !p.IsLong && !keep.Contains(p) && p.Poc == poc + st.DeltaPocS1[i]);
                if (pic is not null)
                {
                    keep.Add(pic);
                }

                if (st.UsedS1[i])
                {
                    rps.StCurrAfter.Add(pic);
                }
            }
        }

        for (var i = Refs.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(Refs[i]))
            {
                freed.Add(Refs[i].Slot);
                Refs.RemoveAt(i);
            }
        }

        return rps;
    }
}
