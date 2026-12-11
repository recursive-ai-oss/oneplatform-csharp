namespace OnePlatform.Media.Linux;

// H.264 parameter sets, slice headers, picture order count and reference picture marking (ITU-T H.264, clauses 7.3, 8.2.1, 8.2.5),
// for frame pictures. A graphics driver decodes the pictures, but its decode API leaves these decisions to the application.

internal sealed class H264FormatException(string message) : Exception(message);

/// <summary>Reads bits from an RBSP (the NAL payload with emulation prevention bytes removed), MSB first.</summary>
internal ref struct H264BitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public H264BitReader(ReadOnlySpan<byte> rbsp)
    {
        _data = rbsp;
        _pos = 0;
    }

    public readonly int BitsLeft => _data.Length * 8 - _pos;

    public int U(int n)
    {
        var v = 0;
        for (var i = 0; i < n; i++)
        {
            v = (v << 1) | Bit();
        }

        return v;
    }

    public int Bit()
    {
        if (_pos >= _data.Length * 8)
        {
            throw new H264FormatException("The H.264 header ends early.");
        }

        var b = (_data[_pos >> 3] >> (7 - (_pos & 7))) & 1;
        _pos++;
        return b;
    }

    public bool Flag() => Bit() != 0;

    /// <summary>ue(v), Exp-Golomb (clause 9.1). Codes longer than 31 bits are rejected.</summary>
    public int Ue()
    {
        var zeros = 0;
        while (Bit() == 0)
        {
            if (++zeros > 31)
            {
                throw new H264FormatException("An H.264 Exp-Golomb code is too long.");
            }
        }

        return zeros == 0 ? 0 : (int)(((1u << zeros) - 1) + (uint)U(zeros));
    }

    /// <summary>se(v).</summary>
    public int Se()
    {
        var k = Ue();
        return (k & 1) != 0 ? (k + 1) >> 1 : -(k >> 1);
    }

    /// <summary>more_rbsp_data(): true when anything but the stop bit and its zero padding is left.</summary>
    public readonly bool MoreRbspData()
    {
        var last = _data.Length - 1;
        while (last >= 0 && _data[last] == 0)
        {
            last--;
        }

        if (last < 0)
        {
            return false;
        }

        var stopBit = last * 8 + 7 - System.Numerics.BitOperations.TrailingZeroCount((uint)_data[last]);
        return _pos < stopBit;
    }
}

internal static class H264Nal
{
    /// <summary>Copies a NAL unit's payload (after the one-byte header) without emulation prevention bytes.</summary>
    public static byte[] Rbsp(ReadOnlySpan<byte> nal) => Rbsp(nal, 1);

    /// <summary>Copies a NAL unit's payload after <paramref name="headerBytes"/> bytes of header (two for H.265) without emulation prevention bytes.</summary>
    public static byte[] Rbsp(ReadOnlySpan<byte> nal, int headerBytes)
    {
        var o = new byte[nal.Length];
        var n = 0;
        var zeros = 0;
        for (var i = headerBytes; i < nal.Length; i++)
        {
            var b = nal[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            o[n++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return o.AsSpan(0, n).ToArray();
    }

    /// <summary>Splits an access unit into NAL units: length-prefixed when <paramref name="lengthSize"/> is 1, 2 or 4, else Annex B with start codes.</summary>
    public static List<(int Start, int Length)> Split(ReadOnlySpan<byte> data, int lengthSize)
    {
        var list = new List<(int, int)>();
        if (lengthSize > 0)
        {
            var p = 0;
            while (p + lengthSize <= data.Length)
            {
                long len = 0;
                for (var i = 0; i < lengthSize; i++)
                {
                    len = (len << 8) | data[p + i];
                }

                p += lengthSize;
                if (len <= 0 || len > data.Length - p)
                {
                    break;
                }

                list.Add((p, (int)len));
                p += (int)len;
            }

            return list;
        }

        var i0 = -1;
        for (var i = 0; i + 3 <= data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (i0 >= 0)
                {
                    var end = i;
                    while (end > i0 && data[end - 1] == 0)
                    {
                        end--;
                    }

                    list.Add((i0, end - i0));
                }

                i0 = i + 3;
                i += 2;
            }
        }

        if (i0 >= 0 && i0 < data.Length)
        {
            list.Add((i0, data.Length - i0));
        }

        return list;
    }
}

internal sealed class H264Sps
{
    public byte[] Raw = [];
    public int Id, ProfileIdc, ConstraintFlags, LevelIdc, ChromaFormatIdc = 1;
    public bool SeparateColourPlane, QpprimeBypass, ScalingMatrixPresent;
    public int BitDepthLuma = 8, BitDepthChroma = 8;

    /// <summary>The VUI's matrix_coefficients (2, unspecified, when the stream has none) and video_full_range_flag.</summary>
    public int MatrixCoefficients = 2;
    public bool FullRange;
    public ushort ScalingPresentMask, ScalingUseDefaultMask;
    public byte[] ScalingList4x4 = new byte[6 * 16];
    public byte[] ScalingList8x8 = new byte[6 * 64];
    public int Log2MaxFrameNum, PocType, Log2MaxPocLsb;
    public bool DeltaPicOrderAlwaysZero;
    public int OffsetForNonRefPic, OffsetForTopToBottom;
    public int[] OffsetForRefFrame = [];
    public int MaxNumRefFrames;
    public bool GapsAllowed, FrameMbsOnly, Mbaff, Direct8x8, Cropping;
    public int WidthMbs, HeightMapUnits, CropLeft, CropRight, CropTop, CropBottom;
    public int NumReorderFrames = -1, MaxDecFrameBuffering = -1;

    public int ChromaArrayType => SeparateColourPlane ? 0 : ChromaFormatIdc;

    public int CodedWidth => WidthMbs * 16;

    public int CodedHeight => HeightMapUnits * 16 * (FrameMbsOnly ? 1 : 2);

    public int MaxFrameNum => 1 << Log2MaxFrameNum;

    private int CropUnitX => ChromaArrayType == 0 ? 1 : (ChromaFormatIdc == 3 ? 1 : 2);

    private int CropUnitY => (ChromaArrayType == 0 ? 1 : (ChromaFormatIdc == 1 ? 2 : 1)) * (FrameMbsOnly ? 1 : 2);

    /// <summary>The visible width after cropping.</summary>
    public int Width => CodedWidth - CropUnitX * (CropLeft + CropRight);

    /// <summary>The visible height after cropping.</summary>
    public int Height => CodedHeight - CropUnitY * (CropTop + CropBottom);

    public int CropX => CropUnitX * CropLeft;

    public int CropY => CropUnitY * CropTop;

    /// <summary>How many frames the stream can need held for reordering: the VUI's value, else the level's decoded picture buffer size.</summary>
    public int ReorderDepth
    {
        get
        {
            if (NumReorderFrames >= 0)
            {
                return NumReorderFrames;
            }

            var mbs = WidthMbs * HeightMapUnits * (FrameMbsOnly ? 1 : 2);
            var maxDpbMbs = LevelIdc switch
            {
                <= 10 => 396,
                11 => 900,
                12 or 13 or 20 => 2376,
                21 => 4752,
                22 or 30 => 8100,
                31 => 18000,
                32 => 20480,
                40 or 41 => 32768,
                42 => 34816,
                50 => 110400,
                51 or 52 => 184320,
                _ => 696320,
            };
            return Math.Clamp(maxDpbMbs / Math.Max(mbs, 1), 1, 16);
        }
    }

    public static H264Sps Parse(ReadOnlySpan<byte> nal)
    {
        var s = new H264Sps { Raw = nal.ToArray() };
        var r = new H264BitReader(H264Nal.Rbsp(nal));
        s.ProfileIdc = r.U(8);
        s.ConstraintFlags = r.U(8);
        s.LevelIdc = r.U(8);
        s.Id = r.Ue();
        if (s.Id > 31)
        {
            throw new H264FormatException("seq_parameter_set_id out of range.");
        }

        if (s.ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            s.ChromaFormatIdc = r.Ue();
            if (s.ChromaFormatIdc > 3)
            {
                throw new H264FormatException("chroma_format_idc out of range.");
            }

            if (s.ChromaFormatIdc == 3)
            {
                s.SeparateColourPlane = r.Flag();
            }

            s.BitDepthLuma = 8 + r.Ue();
            s.BitDepthChroma = 8 + r.Ue();
            s.QpprimeBypass = r.Flag();
            s.ScalingMatrixPresent = r.Flag();
            if (s.ScalingMatrixPresent)
            {
                ReadScalingLists(ref r, s.ChromaFormatIdc != 3 ? 8 : 12, s.ScalingList4x4, s.ScalingList8x8, out s.ScalingPresentMask, out s.ScalingUseDefaultMask);
            }
        }

        s.Log2MaxFrameNum = r.Ue() + 4;
        s.PocType = r.Ue();
        if (s.Log2MaxFrameNum > 16 || s.PocType > 2)
        {
            throw new H264FormatException("An H.264 sequence parameter set field is out of range.");
        }

        if (s.PocType == 0)
        {
            s.Log2MaxPocLsb = r.Ue() + 4;
            if (s.Log2MaxPocLsb > 16)
            {
                throw new H264FormatException("log2_max_pic_order_cnt_lsb is out of range.");
            }
        }
        else if (s.PocType == 1)
        {
            s.DeltaPicOrderAlwaysZero = r.Flag();
            s.OffsetForNonRefPic = r.Se();
            s.OffsetForTopToBottom = r.Se();
            var n = r.Ue();
            if (n > 255)
            {
                throw new H264FormatException("num_ref_frames_in_pic_order_cnt_cycle is out of range.");
            }

            s.OffsetForRefFrame = new int[n];
            for (var i = 0; i < n; i++)
            {
                s.OffsetForRefFrame[i] = r.Se();
            }
        }

        s.MaxNumRefFrames = r.Ue();
        s.GapsAllowed = r.Flag();
        s.WidthMbs = r.Ue() + 1;
        s.HeightMapUnits = r.Ue() + 1;
        s.FrameMbsOnly = r.Flag();
        if (!s.FrameMbsOnly)
        {
            s.Mbaff = r.Flag();
        }

        s.Direct8x8 = r.Flag();
        s.Cropping = r.Flag();
        if (s.Cropping)
        {
            s.CropLeft = r.Ue();
            s.CropRight = r.Ue();
            s.CropTop = r.Ue();
            s.CropBottom = r.Ue();
        }

        if (s.WidthMbs > 1024 || s.HeightMapUnits > 1024 || s.MaxNumRefFrames > 16 || s.Width <= 0 || s.Height <= 0)
        {
            throw new H264FormatException("The H.264 picture size is out of range.");
        }

        if (r.Flag())
        {
            ReadVui(ref r, s);
        }

        return s;
    }

    private static void ReadVui(ref H264BitReader r, H264Sps s)
    {
        try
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

            if (r.Flag())
            {
                r.Ue();
                r.Ue();
            }

            if (r.Flag())
            {
                r.U(32);
                r.U(32);
                r.Bit();
            }

            var nal = r.Flag();
            if (nal)
            {
                SkipHrd(ref r);
            }

            var vcl = r.Flag();
            if (vcl)
            {
                SkipHrd(ref r);
            }

            if (nal || vcl)
            {
                r.Bit();
            }

            r.Bit();
            if (r.Flag())
            {
                r.Bit();
                r.Ue();
                r.Ue();
                r.Ue();
                r.Ue();
                s.NumReorderFrames = r.Ue();
                s.MaxDecFrameBuffering = r.Ue();
            }
        }
        catch (H264FormatException)
        {
            // A damaged VUI only costs the reorder hint; the level's buffer size stands in.
            s.NumReorderFrames = -1;
        }
    }

    private static void SkipHrd(ref H264BitReader r)
    {
        var n = r.Ue() + 1;
        r.U(8);
        for (var i = 0; i < Math.Min(n, 32); i++)
        {
            r.Ue();
            r.Ue();
            r.Bit();
        }

        r.U(20);
    }

    /// <summary>scaling_list() for count lists (6 of 4x4 then the 8x8 ones), clause 7.3.2.1.1.1. Values are in zig-zag scan order, as the decode API takes them.</summary>
    public static void ReadScalingLists(ref H264BitReader r, int count, byte[] l4, byte[] l8, out ushort present, out ushort useDefault)
    {
        present = 0;
        useDefault = 0;
        for (var i = 0; i < count; i++)
        {
            if (!r.Flag())
            {
                continue;
            }

            present |= (ushort)(1 << i);
            var size = i < 6 ? 16 : 64;
            var last = 8;
            var next = 8;
            for (var j = 0; j < size; j++)
            {
                if (next != 0)
                {
                    next = (last + r.Se() + 256) % 256;
                    if (j == 0 && next == 0)
                    {
                        useDefault |= (ushort)(1 << i);
                    }
                }

                var v = next == 0 ? last : next;
                last = v;
                if (i < 6)
                {
                    l4[i * 16 + j] = (byte)v;
                }
                else
                {
                    l8[(i - 6) * 64 + j] = (byte)v;
                }
            }
        }
    }
}

internal sealed class H264Pps
{
    public byte[] Raw = [];
    public int Id, SpsId, NumRefIdxL0Default, NumRefIdxL1Default, WeightedBipredIdc, PicInitQpMinus26, PicInitQsMinus26, ChromaQpIndexOffset, SecondChromaQpIndexOffset;
    public bool EntropyCoding, BottomFieldPicOrderInFramePresent, WeightedPred, DeblockingFilterControlPresent, ConstrainedIntraPred, RedundantPicCntPresent, Transform8x8, ScalingMatrixPresent;
    public ushort ScalingPresentMask, ScalingUseDefaultMask;
    public byte[] ScalingList4x4 = new byte[6 * 16];
    public byte[] ScalingList8x8 = new byte[6 * 64];

    public static H264Pps Parse(ReadOnlySpan<byte> nal, Func<int, H264Sps?> findSps)
    {
        var p = new H264Pps { Raw = nal.ToArray() };
        var r = new H264BitReader(H264Nal.Rbsp(nal));
        p.Id = r.Ue();
        p.SpsId = r.Ue();
        if (p.Id > 255 || p.SpsId > 31)
        {
            throw new H264FormatException("An H.264 picture parameter set id is out of range.");
        }

        p.EntropyCoding = r.Flag();
        p.BottomFieldPicOrderInFramePresent = r.Flag();
        if (r.Ue() > 0)
        {
            throw new MediaUnsupportedException("avc1", "The H.264 stream uses slice groups (flexible macroblock ordering), which hardware decoders do not support.");
        }

        p.NumRefIdxL0Default = r.Ue() + 1;
        p.NumRefIdxL1Default = r.Ue() + 1;
        p.WeightedPred = r.Flag();
        p.WeightedBipredIdc = r.U(2);
        p.PicInitQpMinus26 = r.Se();
        p.PicInitQsMinus26 = r.Se();
        p.ChromaQpIndexOffset = r.Se();
        p.DeblockingFilterControlPresent = r.Flag();
        p.ConstrainedIntraPred = r.Flag();
        p.RedundantPicCntPresent = r.Flag();
        p.SecondChromaQpIndexOffset = p.ChromaQpIndexOffset;
        if (r.MoreRbspData())
        {
            p.Transform8x8 = r.Flag();
            p.ScalingMatrixPresent = r.Flag();
            if (p.ScalingMatrixPresent)
            {
                var chroma = findSps(p.SpsId)?.ChromaFormatIdc ?? 1;
                H264Sps.ReadScalingLists(ref r, 6 + (chroma != 3 ? 2 : 6) * (p.Transform8x8 ? 1 : 0), p.ScalingList4x4, p.ScalingList8x8, out p.ScalingPresentMask, out p.ScalingUseDefaultMask);
            }

            p.SecondChromaQpIndexOffset = r.Se();
        }

        return p;
    }
}

internal sealed class H264SliceHeader
{
    public int NalRefIdc, NalType, FirstMb, SliceType, PpsId, FrameNum, IdrPicId, PocLsb, DeltaPocBottom, RedundantPicCnt;
    public bool FieldPic, BottomField, NoOutputOfPriorPics, LongTermReference, AdaptiveMarking;
    public int[] DeltaPoc = new int[2];
    public List<(int Op, int A, int B)> Mmco = [];

    // What a decode API that builds nothing itself needs on top of the above (clause 7.3.3): active list sizes, list modifications,
    // prediction weights, and where the slice data starts.
    public bool DirectSpatialMvPred;
    public int NumRefIdxL0Active, NumRefIdxL1Active, CabacInitIdc, SliceQpDelta, DisableDeblockingFilterIdc, AlphaC0OffsetDiv2, BetaOffsetDiv2;

    /// <summary>ref_pic_list_modification() commands per list: modification_of_pic_nums_idc and its value (abs_diff_pic_num_minus1 or long_term_pic_num).</summary>
    public List<(int Idc, int Value)>[] Modifications = [[], []];

    public int LumaLog2WeightDenom, ChromaLog2WeightDenom;

    /// <summary>pred_weight_table() entries per list, or null when the slice has none.</summary>
    public H264PredWeight[]?[] Weights = [null, null];

    /// <summary>Bits of the slice header, counting the one-byte NAL header and not counting emulation prevention bytes (the offset libva takes for slice data).</summary>
    public int HeaderBits;

    public bool IsIdr => NalType == 5;

    public bool IsIntra => SliceType is 2 or 4;

    public static H264SliceHeader Parse(ReadOnlySpan<byte> nal, Func<int, H264Pps?> findPps, Func<int, H264Sps?> findSps)
    {
        var h = new H264SliceHeader { NalRefIdc = (nal[0] >> 5) & 3, NalType = nal[0] & 31 };
        var rbsp = H264Nal.Rbsp(nal);
        var rbspBits = rbsp.Length * 8;
        var r = new H264BitReader(rbsp);
        h.FirstMb = r.Ue();
        h.SliceType = r.Ue() % 5;      // 0 P, 1 B, 2 I, 3 SP, 4 SI
        h.PpsId = r.Ue();
        var pps = findPps(h.PpsId) ?? throw new H264FormatException("A slice names a picture parameter set that was not sent.");
        var sps = findSps(pps.SpsId) ?? throw new H264FormatException("A slice names a sequence parameter set that was not sent.");
        if (sps.SeparateColourPlane)
        {
            r.U(2);
        }

        h.FrameNum = r.U(sps.Log2MaxFrameNum);
        if (!sps.FrameMbsOnly)
        {
            h.FieldPic = r.Flag();
            if (h.FieldPic)
            {
                h.BottomField = r.Flag();
            }
        }

        if (h.IsIdr)
        {
            h.IdrPicId = r.Ue();
        }

        if (sps.PocType == 0)
        {
            h.PocLsb = r.U(sps.Log2MaxPocLsb);
            if (pps.BottomFieldPicOrderInFramePresent && !h.FieldPic)
            {
                h.DeltaPocBottom = r.Se();
            }
        }

        if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            h.DeltaPoc[0] = r.Se();
            if (pps.BottomFieldPicOrderInFramePresent && !h.FieldPic)
            {
                h.DeltaPoc[1] = r.Se();
            }
        }

        if (pps.RedundantPicCntPresent)
        {
            h.RedundantPicCnt = r.Ue();
        }

        var isB = h.SliceType == 1;
        var isP = h.SliceType is 0 or 3;
        if (isB)
        {
            h.DirectSpatialMvPred = r.Flag();
        }

        var l0 = pps.NumRefIdxL0Default;
        var l1 = pps.NumRefIdxL1Default;
        if (isP || isB)
        {
            if (r.Flag())
            {
                l0 = r.Ue() + 1;
                if (isB)
                {
                    l1 = r.Ue() + 1;
                }
            }
        }

        h.NumRefIdxL0Active = isP || isB ? l0 : 0;
        h.NumRefIdxL1Active = isB ? l1 : 0;
        if (l0 > 32 || l1 > 32)
        {
            throw new H264FormatException("num_ref_idx_active is out of range.");
        }

        if (h.NalType == 20 || h.NalType == 21)
        {
            throw new H264FormatException("Multiview slices are not decoded.");
        }

        if (h.SliceType is not 2 and not 4)
        {
            ReadModification(ref r, h.Modifications[0]);
            if (isB)
            {
                ReadModification(ref r, h.Modifications[1]);
            }
        }

        if ((pps.WeightedPred && isP) || (pps.WeightedBipredIdc == 1 && isB))
        {
            h.LumaLog2WeightDenom = r.Ue();
            if (sps.ChromaArrayType != 0)
            {
                h.ChromaLog2WeightDenom = r.Ue();
            }

            h.Weights[0] = ReadWeights(ref r, l0, sps.ChromaArrayType != 0);
            if (isB)
            {
                h.Weights[1] = ReadWeights(ref r, l1, sps.ChromaArrayType != 0);
            }
        }

        if (h.NalRefIdc != 0)
        {
            if (h.IsIdr)
            {
                h.NoOutputOfPriorPics = r.Flag();
                h.LongTermReference = r.Flag();
            }
            else
            {
                h.AdaptiveMarking = r.Flag();
                if (h.AdaptiveMarking)
                {
                    for (var guard = 0; guard < 66; guard++)
                    {
                        var op = r.Ue();
                        if (op == 0)
                        {
                            break;
                        }

                        int a = 0, b = 0;
                        switch (op)
                        {
                            case 1:
                            case 2:
                            case 4:
                            case 6:
                                a = r.Ue();
                                break;
                            case 3:
                                a = r.Ue();
                                b = r.Ue();
                                break;
                            case 5:
                                break;
                            default:
                                throw new H264FormatException("An unknown memory management control operation.");
                        }

                        h.Mmco.Add((op, a, b));
                    }
                }
            }
        }

        if (pps.EntropyCoding && h.SliceType is not 2 and not 4)
        {
            h.CabacInitIdc = r.Ue();
        }

        h.SliceQpDelta = r.Se();
        if (h.SliceType is 3 or 4)
        {
            if (h.SliceType == 3)
            {
                r.Bit();   // sp_for_switch_flag
            }

            r.Se();   // slice_qs_delta
        }

        if (pps.DeblockingFilterControlPresent)
        {
            h.DisableDeblockingFilterIdc = r.Ue();
            if (h.DisableDeblockingFilterIdc != 1)
            {
                h.AlphaC0OffsetDiv2 = r.Se();
                h.BetaOffsetDiv2 = r.Se();
            }
        }

        // slice_group_change_cycle follows only with slice groups (FMO), which the Baseline profile allows and this decoder does not.
        h.HeaderBits = 8 + (rbspBits - r.BitsLeft);
        return h;
    }

    private static void ReadModification(ref H264BitReader r, List<(int Idc, int Value)> into)
    {
        if (!r.Flag())
        {
            return;
        }

        for (var guard = 0; guard < 66; guard++)
        {
            var idc = r.Ue();
            if (idc == 3)
            {
                return;
            }

            if (idc > 5)
            {
                throw new H264FormatException("An unknown reference list modification.");
            }

            into.Add((idc, r.Ue()));
        }
    }

    private static H264PredWeight[] ReadWeights(ref H264BitReader r, int count, bool chroma)
    {
        var w = new H264PredWeight[count];
        for (var i = 0; i < count; i++)
        {
            if (r.Flag())
            {
                w[i].LumaFlag = true;
                w[i].LumaWeight = r.Se();
                w[i].LumaOffset = r.Se();
            }

            if (chroma && r.Flag())
            {
                w[i].ChromaFlag = true;
                w[i].CbWeight = r.Se();
                w[i].CbOffset = r.Se();
                w[i].CrWeight = r.Se();
                w[i].CrOffset = r.Se();
            }
        }

        return w;
    }
}

/// <summary>One entry of pred_weight_table() (clause 7.3.3.2); a flag of false means the default weight and no offset.</summary>
internal struct H264PredWeight
{
    public bool LumaFlag, ChromaFlag;
    public int LumaWeight, LumaOffset, CbWeight, CbOffset, CrWeight, CrOffset;
}

/// <summary>One decoded frame that stays a reference picture.</summary>
internal sealed class H264RefFrame
{
    public int Slot, FrameNum, LongTermIdx = -1, PocTop, PocBottom;

    public bool IsLong => LongTermIdx >= 0;
}

/// <summary>Picture order count and reference marking across pictures of one stream (clauses 8.2.1 and 8.2.5), frames only.</summary>
internal sealed class H264Dpb
{
    private int _prevPocMsb, _prevPocLsb, _prevFrameNumOffset, _prevFrameNum;
    private int _maxLongTermIdx = -1;

    public List<H264RefFrame> Refs { get; } = [];

    public void Reset()
    {
        Refs.Clear();
        _prevPocMsb = _prevPocLsb = _prevFrameNumOffset = _prevFrameNum = 0;
        _maxLongTermIdx = -1;
    }

    /// <summary>Picture order counts of the picture the header starts.</summary>
    public (int Top, int Bottom) ComputePoc(H264SliceHeader h, H264Sps sps, out int frameNumOffset)
    {
        frameNumOffset = 0;
        if (sps.PocType == 0)
        {
            var max = 1 << sps.Log2MaxPocLsb;
            if (h.IsIdr)
            {
                _prevPocMsb = 0;
                _prevPocLsb = 0;
            }

            int msb;
            if (h.PocLsb < _prevPocLsb && _prevPocLsb - h.PocLsb >= max / 2)
            {
                msb = _prevPocMsb + max;
            }
            else if (h.PocLsb > _prevPocLsb && h.PocLsb - _prevPocLsb > max / 2)
            {
                msb = _prevPocMsb - max;
            }
            else
            {
                msb = _prevPocMsb;
            }

            var top = msb + h.PocLsb;
            return (top, top + h.DeltaPocBottom);
        }

        frameNumOffset = h.IsIdr ? 0 : (_prevFrameNum > h.FrameNum ? _prevFrameNumOffset + sps.MaxFrameNum : _prevFrameNumOffset);
        if (sps.PocType == 1)
        {
            var n = sps.OffsetForRefFrame.Length;
            var abs = n != 0 ? frameNumOffset + h.FrameNum : 0;
            if (h.NalRefIdc == 0 && abs > 0)
            {
                abs--;
            }

            var expected = 0;
            if (abs > 0)
            {
                var cycle = (abs - 1) / n;
                var inCycle = (abs - 1) % n;
                var perCycle = 0;
                foreach (var o in sps.OffsetForRefFrame)
                {
                    perCycle += o;
                }

                expected = cycle * perCycle;
                for (var i = 0; i <= inCycle; i++)
                {
                    expected += sps.OffsetForRefFrame[i];
                }
            }

            if (h.NalRefIdc == 0)
            {
                expected += sps.OffsetForNonRefPic;
            }

            var top = expected + h.DeltaPoc[0];
            return (top, top + sps.OffsetForTopToBottom + h.DeltaPoc[1]);
        }

        var t = h.IsIdr ? 0 : (h.NalRefIdc == 0 ? 2 * (frameNumOffset + h.FrameNum) - 1 : 2 * (frameNumOffset + h.FrameNum));
        return (t, t);
    }

    /// <summary>Marks the picture just decoded as the clause 8.2.5 process says, and returns the slots that stopped being references.</summary>
    public List<int> Mark(H264SliceHeader h, H264Sps sps, int slot, int pocTop, int pocBottom, int frameNumOffset)
    {
        var freed = new List<int>();
        var cur = new H264RefFrame { Slot = slot, FrameNum = h.FrameNum, PocTop = pocTop, PocBottom = pocBottom };
        var mmco5 = false;
        if (h.NalRefIdc != 0)
        {
            if (h.IsIdr)
            {
                foreach (var r in Refs)
                {
                    freed.Add(r.Slot);
                }

                Refs.Clear();
                if (h.LongTermReference)
                {
                    cur.LongTermIdx = 0;
                    _maxLongTermIdx = 0;
                }
                else
                {
                    _maxLongTermIdx = -1;
                }
            }
            else if (h.AdaptiveMarking)
            {
                foreach (var (op, a, b) in h.Mmco)
                {
                    switch (op)
                    {
                        case 1:
                        {
                            var picNum = h.FrameNum - (a + 1);
                            Remove(Refs.Find(r => !r.IsLong && Wrap(r, h, sps) == picNum), freed);
                            break;
                        }

                        case 2:
                            Remove(Refs.Find(r => r.IsLong && r.LongTermIdx == a), freed);
                            break;
                        case 3:
                        {
                            var picNum = h.FrameNum - (a + 1);
                            Remove(Refs.Find(r => r.IsLong && r.LongTermIdx == b), freed);
                            var target = Refs.Find(r => !r.IsLong && Wrap(r, h, sps) == picNum);
                            if (target is not null)
                            {
                                target.LongTermIdx = b;
                            }

                            break;
                        }

                        case 4:
                            _maxLongTermIdx = a - 1;
                            foreach (var r in Refs.FindAll(r => r.IsLong && r.LongTermIdx > _maxLongTermIdx))
                            {
                                Remove(r, freed);
                            }

                            break;
                        case 5:
                            foreach (var r in Refs.ToArray())
                            {
                                Remove(r, freed);
                            }

                            _maxLongTermIdx = -1;
                            mmco5 = true;
                            break;
                        case 6:
                            Remove(Refs.Find(r => r.IsLong && r.LongTermIdx == a), freed);
                            cur.LongTermIdx = a;
                            break;
                    }
                }
            }
            else
            {
                var total = Refs.Count;
                if (total >= Math.Max(sps.MaxNumRefFrames, 1))
                {
                    H264RefFrame? oldest = null;
                    foreach (var r in Refs)
                    {
                        if (!r.IsLong && (oldest is null || Wrap(r, h, sps) < Wrap(oldest, h, sps)))
                        {
                            oldest = r;
                        }
                    }

                    Remove(oldest, freed);
                }
            }

            if (mmco5)
            {
                var temp = Math.Min(pocTop, pocBottom);
                cur.PocTop -= temp;
                cur.PocBottom -= temp;
                cur.FrameNum = 0;
            }

            Refs.Add(cur);
        }

        // State for the next picture's order count (clause 8.2.1).
        if (mmco5)
        {
            _prevFrameNumOffset = 0;
            _prevFrameNum = 0;
            _prevPocMsb = 0;
            _prevPocLsb = cur.PocTop;
        }
        else
        {
            _prevFrameNumOffset = frameNumOffset;
            _prevFrameNum = h.FrameNum;
            if (h.NalRefIdc != 0 && sps.PocType == 0)
            {
                _prevPocMsb = pocTop - h.PocLsb;
                _prevPocLsb = h.PocLsb;
            }
        }

        return freed;
    }

    private static int Wrap(H264RefFrame r, H264SliceHeader h, H264Sps sps) => r.FrameNum > h.FrameNum ? r.FrameNum - sps.MaxFrameNum : r.FrameNum;

    private void Remove(H264RefFrame? r, List<int> freed)
    {
        if (r is null)
        {
            return;
        }

        Refs.Remove(r);
        freed.Add(r.Slot);
    }
}
