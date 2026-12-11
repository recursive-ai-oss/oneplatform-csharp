using System.Linq;

namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes H.264 through VA-API (libva's VAPictureParameterBufferH264, VAIQMatrixBufferH264 and VASliceParameterBufferH264): 8- and 10-bit
/// 4:2:0 frame pictures. Like the Vulkan path, <see cref="H264Dpb"/> does picture order and reference marking; libva wants the initial
/// reference lists built too (clause 8.2.4), so <see cref="H264RefLists"/> builds them per slice, with the list modifications applied.
/// </summary>
internal sealed unsafe class VaH264Decoder : VaDecoderBase
{
    private readonly int _lengthSize;
    private readonly Dictionary<int, H264Sps> _sps = [];
    private readonly Dictionary<int, H264Pps> _pps = [];
    private readonly H264Dpb _dpb = new();

    public VaH264Decoder(string codecName, ReadOnlyMemory<byte> avcC)
        : base(codecName, VaApi.Require(codecName, "H.264", [VaProfile.H264High, VaProfile.H264Main, VaProfile.H264ConstrainedBaseline, VaProfile.H264High10], out _))
    {
        _lengthSize = 4;
        var cfg = avcC.Span;
        if (cfg.Length >= 7 && cfg[0] == 1)
        {
            _lengthSize = (cfg[4] & 3) + 1;
            var p = 5;
            var nSps = cfg[p++] & 31;
            for (var i = 0; i < nSps && p + 2 <= cfg.Length; i++)
            {
                var len = (cfg[p] << 8) | cfg[p + 1];
                p += 2;
                if (p + len > cfg.Length)
                {
                    break;
                }

                AddParameterSet(cfg.Slice(p, len));
                p += len;
            }

            var nPps = p < cfg.Length ? cfg[p++] : 0;
            for (var i = 0; i < nPps && p + 2 <= cfg.Length; i++)
            {
                var len = (cfg[p] << 8) | cfg[p + 1];
                p += 2;
                if (p + len > cfg.Length)
                {
                    break;
                }

                AddParameterSet(cfg.Slice(p, len));
                p += len;
            }
        }
        else if (cfg.Length == 0)
        {
            _lengthSize = 0;   // Annex B: parameter sets travel in the stream
        }
    }

    /// <summary>Whether a VA-API driver decodes H.264 here.</summary>
    public static bool Supported => VaApi.Supports([VaProfile.H264High, VaProfile.H264Main, VaProfile.H264ConstrainedBaseline, VaProfile.H264High10]);

    public override void Reset()
    {
        base.Reset();
        _dpb.Reset();
    }

    private void AddParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 2)
        {
            return;
        }

        try
        {
            switch (nal[0] & 31)
            {
                case 7:
                {
                    var s = H264Sps.Parse(nal);
                    _sps[s.Id] = s;
                    break;
                }

                case 8:
                {
                    var p = H264Pps.Parse(nal, id => _sps.GetValueOrDefault(id));
                    _pps[p.Id] = p;
                    break;
                }
            }
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The H.264 parameter sets are damaged: " + ex.Message, ex);
        }
    }

    /// <summary>The VAProfiles that can decode the stream, best match first.</summary>
    internal static int[] ProfilesFor(H264Sps sps) => sps.BitDepthLuma > 8
        ? [VaProfile.H264High10]
        : sps.ProfileIdc switch
        {
            66 => [VaProfile.H264ConstrainedBaseline, VaProfile.H264Main, VaProfile.H264High],
            77 or 88 => [VaProfile.H264Main, VaProfile.H264High],
            _ => [VaProfile.H264High],
        };

    private void CheckSupported(H264Sps sps)
    {
        if (sps.ChromaFormatIdc != 1 || sps.BitDepthLuma != sps.BitDepthChroma || sps.BitDepthLuma is not (8 or 10) || sps.SeparateColourPlane)
        {
            throw new MediaUnsupportedException(_codec, $"The H.264 stream is {sps.BitDepthLuma}-bit with chroma format {sps.ChromaFormatIdc}; only 8-bit and 10-bit 4:2:0 are decoded.");
        }
    }

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        var slices = new List<(int Start, int Length)>();
        foreach (var (start, length) in H264Nal.Split(sample, _lengthSize))
        {
            switch (sample[start] & 31)
            {
                case 7:
                case 8:
                    AddParameterSet(sample.Slice(start, length));
                    break;
                case 1:
                case 5:
                    slices.Add((start, length));
                    break;
            }
        }

        if (slices.Count == 0)
        {
            return;
        }

        var headers = new List<H264SliceHeader>(slices.Count);
        foreach (var (start, length) in slices)
        {
            try
            {
                headers.Add(H264SliceHeader.Parse(sample.Slice(start, length), id => _pps.GetValueOrDefault(id), id => _sps.GetValueOrDefault(id)));
            }
            catch (H264FormatException ex)
            {
                throw new MediaException("An H.264 slice header is damaged: " + ex.Message, ex);
            }
        }

        var h = headers[0];
        if (h.FieldPic)
        {
            throw new MediaUnsupportedException(_codec, "The H.264 stream has field pictures (interlaced); only frame pictures are decoded.");
        }

        if (h.RedundantPicCnt > 0)
        {
            return;
        }

        var pps = _pps[h.PpsId];
        var sps = _sps[pps.SpsId];
        CheckSupported(sps);
        var profile = 0;
        foreach (var p in ProfilesFor(sps))
        {
            if (_device.Supports(p))
            {
                profile = p;
                break;
            }
        }

        if (profile == 0)
        {
            throw new MediaUnsupportedException(_codec, $"The VA-API driver ({_device.Name}) does not decode H.264 profile {sps.ProfileIdc} at {sps.BitDepthLuma} bits.");
        }

        if (EnsureSession(profile, sps.BitDepthLuma, sps.CodedWidth, sps.CodedHeight, Math.Max(sps.MaxNumRefFrames, 1) + 1))
        {
            _dpb.Reset();
        }

        _reorderDepth = sps.ReorderDepth;
        if (h.IsIdr)
        {
            _dpb.Reset();
            Array.Clear(_slotBusy);
        }

        var (top, bottom) = _dpb.ComputePoc(h, sps, out var frameNumOffset);
        var slot = AcquireSlot();
        DecodePicture(sample, slices, headers, sps, pps, slot, top, bottom);
        var frame = ReadFrame(slot, sps.CropX, sps.CropY, sps.Width, sps.Height, pts, duration, YuvColor.FromMatrixCoefficients(sps.MatrixCoefficients, sps.FullRange, sps.Height));
        foreach (var freed in _dpb.Mark(h, sps, slot, top, bottom, frameNumOffset))
        {
            _slotBusy[freed] = false;
        }

        _slotBusy[slot] = h.NalRefIdc != 0 && _dpb.Refs.Exists(r => r.Slot == slot);
        _reorder.Enqueue(frame, pts.Ticks);
    }

    private int AcquireSlot()
    {
        for (var i = 0; i < _slots; i++)
        {
            if (!_slotBusy[i])
            {
                return i;
            }
        }

        // The stream holds more references than it declared: forget the oldest rather than fail.
        if (_dpb.Refs.Count > 0)
        {
            var drop = _dpb.Refs[0];
            _dpb.Refs.Remove(drop);
            _slotBusy[drop.Slot] = false;
            return drop.Slot;
        }

        throw new MediaException("The decoded picture buffer is full.");
    }

    private void DecodePicture(ReadOnlySpan<byte> sample, List<(int Start, int Length)> slices, List<H264SliceHeader> headers, H264Sps sps, H264Pps pps, int slot, int pocTop, int pocBottom)
    {
        var s = _session!;
        var h = headers[0];
        var refs = _dpb.Refs;
        var pic = new VaPictureParameterBufferH264();
        FillPicture(ref pic, sps, pps, h, pocTop, pocBottom, s.SurfaceId(slot), refs, r => s.SurfaceId(r.Slot));
        var iq = new VaIqMatrixBufferH264();
        FillIqMatrix(&iq, sps, pps);

        var data = new byte[slices.Sum(x => x.Length)];
        var sp = new VaSliceParameterBufferH264[slices.Count];
        var at = 0;
        for (var i = 0; i < slices.Count; i++)
        {
            sample.Slice(slices[i].Start, slices[i].Length).CopyTo(data.AsSpan(at));
            var lists = H264RefLists.Build(headers[i], sps, refs, h.FrameNum, pocTop, pocBottom);
            FillSlice(ref sp[i], headers[i], sps, pps, lists, at, slices[i].Length, r => s.SurfaceId(r.Slot));
            at += slices[i].Length;
        }

        Trace($"h264 picture: frame_num {h.FrameNum} type {h.SliceType} idr {h.IsIdr} ref_idc {h.NalRefIdc} poc {pocTop}/{pocBottom} slot {slot} refs {refs.Count} slices {slices.Count}");
        s.Decode(slot, Bytes(ref pic), new ReadOnlySpan<byte>(&iq, sizeof(VaIqMatrixBufferH264)), System.Runtime.InteropServices.MemoryMarshal.AsBytes(sp.AsSpan()), sp.Length, data);
    }

    private static VaPictureH264 Describe(H264RefFrame r, uint surface) => new()
    {
        PictureId = surface,
        FrameIdx = (uint)(r.IsLong ? r.LongTermIdx : r.FrameNum),
        Flags = r.IsLong ? VaPictureH264.LongTerm : VaPictureH264.ShortTerm,
        TopFieldOrderCnt = r.PocTop,
        BottomFieldOrderCnt = r.PocBottom,
    };

    /// <summary>Fills the picture parameters (libva's VAPictureParameterBufferH264, from the SPS, PPS and first slice header).</summary>
    internal static void FillPicture(ref VaPictureParameterBufferH264 pp, H264Sps sps, H264Pps pps, H264SliceHeader h, int pocTop, int pocBottom, uint surface, List<H264RefFrame> refs, Func<H264RefFrame, uint> surfaceOf)
    {
        pp = default;
        pp.CurrPic = new VaPictureH264 { PictureId = surface, FrameIdx = (uint)h.FrameNum, Flags = 0, TopFieldOrderCnt = pocTop, BottomFieldOrderCnt = pocBottom };
        for (var i = 0; i < 16; i++)
        {
            pp.ReferenceFrames[i] = i < refs.Count ? Describe(refs[i], surfaceOf(refs[i])) : VaPictureH264.None;
        }

        pp.PictureWidthInMbsMinus1 = (ushort)(sps.WidthMbs - 1);
        pp.PictureHeightInMbsMinus1 = (ushort)(sps.HeightMapUnits * (sps.FrameMbsOnly ? 1 : 2) - 1);
        pp.BitDepthLumaMinus8 = (byte)(sps.BitDepthLuma - 8);
        pp.BitDepthChromaMinus8 = (byte)(sps.BitDepthChroma - 8);
        pp.NumRefFrames = (byte)sps.MaxNumRefFrames;
        var sf = new VaBits();
        sf.Put(2, sps.ChromaFormatIdc);
        sf.Put(sps.SeparateColourPlane);
        sf.Put(sps.GapsAllowed);
        sf.Put(sps.FrameMbsOnly);
        sf.Put(sps.Mbaff);
        sf.Put(sps.Direct8x8);
        sf.Put(sps.LevelIdc >= 31);   // MinLumaBiPredSize8x8, Table A-1
        sf.Put(4, sps.Log2MaxFrameNum - 4);
        sf.Put(2, sps.PocType);
        sf.Put(4, Math.Max(sps.Log2MaxPocLsb - 4, 0));
        sf.Put(sps.DeltaPicOrderAlwaysZero);
        pp.SeqFields = sf.Value;
        pp.PicInitQpMinus26 = (sbyte)pps.PicInitQpMinus26;
        pp.PicInitQsMinus26 = (sbyte)pps.PicInitQsMinus26;
        pp.ChromaQpIndexOffset = (sbyte)pps.ChromaQpIndexOffset;
        pp.SecondChromaQpIndexOffset = (sbyte)pps.SecondChromaQpIndexOffset;
        var pf = new VaBits();
        pf.Put(pps.EntropyCoding);
        pf.Put(pps.WeightedPred);
        pf.Put(2, pps.WeightedBipredIdc);
        pf.Put(pps.Transform8x8);
        pf.Put(h.FieldPic);
        pf.Put(pps.ConstrainedIntraPred);
        pf.Put(pps.BottomFieldPicOrderInFramePresent);
        pf.Put(pps.DeblockingFilterControlPresent);
        pf.Put(pps.RedundantPicCntPresent);
        pf.Put(h.NalRefIdc != 0);
        pp.PicFields = pf.Value;
        pp.FrameNum = (ushort)h.FrameNum;
    }

    /// <summary>Fills one slice's parameters (VASliceParameterBufferH264). The slice data offset and size name the NAL unit in the slice data buffer.</summary>
    internal static void FillSlice(ref VaSliceParameterBufferH264 sp, H264SliceHeader h, H264Sps sps, H264Pps pps, List<H264RefFrame?>[] lists, int dataOffset, int dataSize, Func<H264RefFrame, uint> surfaceOf)
    {
        sp = default;
        sp.SliceDataSize = (uint)dataSize;
        sp.SliceDataOffset = (uint)dataOffset;
        sp.SliceDataFlag = 0;
        sp.SliceDataBitOffset = (ushort)h.HeaderBits;
        sp.FirstMbInSlice = (ushort)h.FirstMb;
        sp.SliceType = (byte)h.SliceType;
        sp.DirectSpatialMvPredFlag = (byte)(h.DirectSpatialMvPred ? 1 : 0);
        sp.NumRefIdxL0ActiveMinus1 = (byte)Math.Max(h.NumRefIdxL0Active - 1, 0);
        sp.NumRefIdxL1ActiveMinus1 = (byte)Math.Max(h.NumRefIdxL1Active - 1, 0);
        sp.CabacInitIdc = (byte)h.CabacInitIdc;
        sp.SliceQpDelta = (sbyte)h.SliceQpDelta;
        sp.DisableDeblockingFilterIdc = (byte)h.DisableDeblockingFilterIdc;
        sp.SliceAlphaC0OffsetDiv2 = (sbyte)h.AlphaC0OffsetDiv2;
        sp.SliceBetaOffsetDiv2 = (sbyte)h.BetaOffsetDiv2;
        for (var i = 0; i < 32; i++)
        {
            sp.RefPicList0[i] = i < lists[0].Count && lists[0][i] is { } a ? Describe(a, surfaceOf(a)) : VaPictureH264.None;
            sp.RefPicList1[i] = i < lists[1].Count && lists[1][i] is { } b ? Describe(b, surfaceOf(b)) : VaPictureH264.None;
        }

        sp.LumaLog2WeightDenom = (byte)h.LumaLog2WeightDenom;
        sp.ChromaLog2WeightDenom = (byte)h.ChromaLog2WeightDenom;
        if (h.Weights[0] is { } w0)
        {
            fixed (short* lw = sp.LumaWeightL0)
            fixed (short* lo = sp.LumaOffsetL0)
            fixed (short* cw = sp.ChromaWeightL0)
            fixed (short* co = sp.ChromaOffsetL0)
            {
                FillWeights(w0, h, out var lf, out var cf, lw, lo, cw, co);
                sp.LumaWeightL0Flag = lf;
                sp.ChromaWeightL0Flag = cf;
            }
        }

        if (h.Weights[1] is { } w1)
        {
            fixed (short* lw = sp.LumaWeightL1)
            fixed (short* lo = sp.LumaOffsetL1)
            fixed (short* cw = sp.ChromaWeightL1)
            fixed (short* co = sp.ChromaOffsetL1)
            {
                FillWeights(w1, h, out var lf, out var cf, lw, lo, cw, co);
                sp.LumaWeightL1Flag = lf;
                sp.ChromaWeightL1Flag = cf;
            }
        }
    }

    private static void FillWeights(H264PredWeight[] w, H264SliceHeader h, out byte lumaFlag, out byte chromaFlag, short* lw, short* lo, short* cw, short* co)
    {
        lumaFlag = 0;
        chromaFlag = 0;
        for (var i = 0; i < w.Length && i < 32; i++)
        {
            // An entry without its flag carries the default: weight 2^denominator, offset 0 (clause 7.4.3.2).
            lw[i] = (short)(w[i].LumaFlag ? w[i].LumaWeight : 1 << h.LumaLog2WeightDenom);
            lo[i] = (short)(w[i].LumaFlag ? w[i].LumaOffset : 0);
            cw[i * 2] = (short)(w[i].ChromaFlag ? w[i].CbWeight : 1 << h.ChromaLog2WeightDenom);
            co[i * 2] = (short)(w[i].ChromaFlag ? w[i].CbOffset : 0);
            cw[i * 2 + 1] = (short)(w[i].ChromaFlag ? w[i].CrWeight : 1 << h.ChromaLog2WeightDenom);
            co[i * 2 + 1] = (short)(w[i].ChromaFlag ? w[i].CrOffset : 0);
            if (w[i].LumaFlag)
            {
                lumaFlag = 1;
            }

            if (w[i].ChromaFlag)
            {
                chromaFlag = 1;
            }
        }
    }

    private static readonly byte[] DefaultIntra4x4 = [6, 13, 13, 20, 20, 20, 28, 28, 28, 28, 32, 32, 32, 37, 37, 42];
    private static readonly byte[] DefaultInter4x4 = [10, 14, 14, 20, 20, 20, 24, 24, 24, 24, 27, 27, 27, 30, 30, 34];

    private static readonly byte[] DefaultIntra8x8 =
    [
        6, 10, 10, 13, 11, 13, 16, 16, 16, 16, 18, 18, 18, 18, 18, 23, 23, 23, 23, 23, 23, 25, 25, 25, 25, 25, 25, 25, 27, 27, 27, 27,
        27, 27, 27, 27, 29, 29, 29, 29, 29, 29, 29, 31, 31, 31, 31, 31, 31, 33, 33, 33, 33, 33, 36, 36, 36, 36, 38, 38, 38, 40, 40, 42,
    ];

    private static readonly byte[] DefaultInter8x8 =
    [
        9, 13, 13, 15, 13, 15, 17, 17, 17, 17, 19, 19, 19, 19, 19, 21, 21, 21, 21, 21, 21, 22, 22, 22, 22, 22, 22, 22, 24, 24, 24, 24,
        24, 24, 24, 24, 25, 25, 25, 25, 25, 25, 25, 27, 27, 27, 27, 27, 27, 28, 28, 28, 28, 28, 30, 30, 30, 30, 32, 32, 32, 33, 33, 35,
    ];

    /// <summary>Zig-zag scan (clause 8.5.6) of an n by n block: the raster index (row * n + column) of each scan position.</summary>
    internal static int[] ZigZag(int n)
    {
        var o = new int[n * n];
        var k = 0;
        for (var s = 0; s <= 2 * (n - 1); s++)
        {
            for (var i = 0; i <= s; i++)
            {
                // Even diagonals run from the left column up to the top row (x rising), odd ones the other way.
                var x = (s & 1) == 0 ? i : s - i;
                var y = s - x;
                if (x < n && y < n)
                {
                    o[k++] = y * n + x;
                }
            }
        }

        return o;
    }

    private static readonly int[] Zz4 = ZigZag(4);
    private static readonly int[] Zz8 = ZigZag(8);

    /// <summary>
    /// The scaling lists the picture uses, resolved (fall-back rules A and B, Table 7-2, flat 16 when no matrix is sent) and put in raster order
    /// as libva's VAIQMatrixBufferH264 takes them.
    /// </summary>
    internal static void FillIqMatrix(VaIqMatrixBufferH264* iq, H264Sps sps, H264Pps pps)
    {
        var l4 = new byte[6][];
        var l8 = new byte[2][];
        for (var i = 0; i < 6; i++)
        {
            l4[i] = new byte[16];
            Array.Fill(l4[i], (byte)16);
        }

        for (var i = 0; i < 2; i++)
        {
            l8[i] = new byte[64];
            Array.Fill(l8[i], (byte)16);
        }

        if (sps.ScalingMatrixPresent)
        {
            Resolve(l4, l8, sps.ScalingPresentMask, sps.ScalingUseDefaultMask, sps.ScalingList4x4, sps.ScalingList8x8, null, null);
        }

        if (pps.ScalingMatrixPresent)
        {
            var seq4 = sps.ScalingMatrixPresent ? l4.Select(x => (byte[])x.Clone()).ToArray() : null;
            var seq8 = sps.ScalingMatrixPresent ? l8.Select(x => (byte[])x.Clone()).ToArray() : null;
            Resolve(l4, l8, pps.ScalingPresentMask, pps.ScalingUseDefaultMask, pps.ScalingList4x4, pps.ScalingList8x8, seq4, seq8);
        }

        for (var i = 0; i < 6; i++)
        {
            for (var k = 0; k < 16; k++)
            {
                iq->ScalingList4x4[i * 16 + Zz4[k]] = l4[i][k];
            }
        }

        for (var i = 0; i < 2; i++)
        {
            for (var k = 0; k < 64; k++)
            {
                iq->ScalingList8x8[i * 64 + Zz8[k]] = l8[i][k];
            }
        }
    }

    // Lists stay in scan order here; rule A falls back on the defaults, rule B (a PPS over an SPS that sent a matrix) on the SPS's lists.
    private static void Resolve(byte[][] l4, byte[][] l8, ushort present, ushort useDefault, byte[] src4, byte[] src8, byte[][]? seq4, byte[][]? seq8)
    {
        for (var i = 0; i < 8; i++)
        {
            var is4 = i < 6;
            var dst = is4 ? l4[i] : l8[i - 6];
            var size = is4 ? 16 : 64;
            if ((present & (1 << i)) != 0)
            {
                if ((useDefault & (1 << i)) != 0)
                {
                    DefaultFor(i).CopyTo(dst, 0);
                }
                else
                {
                    Array.Copy(is4 ? src4 : src8, (is4 ? i : i - 6) * size, dst, 0, size);
                }

                continue;
            }

            switch (i)
            {
                case 0 or 3 or 6 or 7:
                    if (seq4 is not null && seq8 is not null)
                    {
                        (is4 ? seq4[i] : seq8[i - 6]).CopyTo(dst, 0);
                    }
                    else
                    {
                        DefaultFor(i).CopyTo(dst, 0);
                    }

                    break;
                default:
                    l4[i - 1].CopyTo(dst, 0);
                    break;
            }
        }
    }

    private static byte[] DefaultFor(int i) => i switch
    {
        < 3 => DefaultIntra4x4,
        < 6 => DefaultInter4x4,
        6 => DefaultIntra8x8,
        _ => DefaultInter8x8,
    };
}

/// <summary>Reference picture list construction for frame slices (ITU-T H.264, clauses 8.2.4.2 and 8.2.4.3).</summary>
internal static class H264RefLists
{
    /// <summary>The two reference lists of a slice, each as long as the slice's active reference count; null where a modification or the stream names a picture that is not held.</summary>
    public static List<H264RefFrame?>[] Build(H264SliceHeader slice, H264Sps sps, List<H264RefFrame> refs, int curFrameNum, int curPocTop, int curPocBottom)
    {
        var result = new List<H264RefFrame?>[] { [], [] };
        if (slice.SliceType is 2 or 4)
        {
            return result;
        }

        var max = sps.MaxFrameNum;
        int PicNum(H264RefFrame r) => r.FrameNum > curFrameNum ? r.FrameNum - max : r.FrameNum;
        var shorts = refs.Where(r => !r.IsLong).ToList();
        var longs = refs.Where(r => r.IsLong).OrderBy(r => r.LongTermIdx).ToList();
        List<H264RefFrame?> l0, l1 = [];
        if (slice.SliceType is 0 or 3)
        {
            l0 = shorts.OrderByDescending(PicNum).Concat(longs).Cast<H264RefFrame?>().ToList();
        }
        else
        {
            var cur = Math.Min(curPocTop, curPocBottom);
            int Poc(H264RefFrame r) => Math.Min(r.PocTop, r.PocBottom);
            var before = shorts.Where(r => Poc(r) < cur).OrderByDescending(Poc).ToList();
            var after = shorts.Where(r => Poc(r) > cur).OrderBy(Poc).ToList();
            l0 = before.Concat(after).Concat(longs).Cast<H264RefFrame?>().ToList();
            l1 = after.Concat(before).Concat(longs).Cast<H264RefFrame?>().ToList();
            if (l1.Count > 1 && l1.SequenceEqual(l0))
            {
                (l1[0], l1[1]) = (l1[1], l1[0]);
            }
        }

        result[0] = Finish(l0, slice.NumRefIdxL0Active, slice.Modifications[0], slice, refs, max, PicNum);
        if (slice.SliceType == 1)
        {
            result[1] = Finish(l1, slice.NumRefIdxL1Active, slice.Modifications[1], slice, refs, max, PicNum);
        }

        return result;
    }

    private static List<H264RefFrame?> Finish(List<H264RefFrame?> initial, int active, List<(int Idc, int Value)> mods, H264SliceHeader h, List<H264RefFrame> refs, int maxPicNum, Func<H264RefFrame, int> picNum)
    {
        // Clause 8.2.4.3 works on a list one entry longer than the active count.
        var arr = new H264RefFrame?[active + 1];
        for (var i = 0; i < active && i < initial.Count; i++)
        {
            arr[i] = initial[i];
        }

        var pred = h.FrameNum;
        var idx = 0;
        foreach (var (idc, value) in mods)
        {
            H264RefFrame? target;
            if (idc < 2)
            {
                var abs = value + 1;
                int noWrap;
                if (idc == 0)
                {
                    noWrap = pred - abs < 0 ? pred - abs + maxPicNum : pred - abs;
                }
                else
                {
                    noWrap = pred + abs >= maxPicNum ? pred + abs - maxPicNum : pred + abs;
                }

                pred = noWrap;
                var want = noWrap > h.FrameNum ? noWrap - maxPicNum : noWrap;
                target = refs.Find(r => !r.IsLong && picNum(r) == want);
            }
            else if (idc == 2)
            {
                target = refs.Find(r => r.IsLong && r.LongTermIdx == value);
            }
            else
            {
                continue;
            }

            if (idx >= active)
            {
                break;
            }

            for (var c = active; c > idx; c--)
            {
                arr[c] = arr[c - 1];
            }

            arr[idx++] = target;
            var n = idx;
            for (var c = idx; c <= active; c++)
            {
                if (!ReferenceEquals(arr[c], target) || target is null)
                {
                    arr[n++] = arr[c];
                }
            }
        }

        return arr.Take(active).ToList();
    }
}
