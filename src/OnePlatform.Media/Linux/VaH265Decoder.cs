using System.Linq;

namespace OnePlatform.Media.Linux;

/// <summary>
/// A slice segment header read to its end (ITU-T H.265, clause 7.3.6.1), which libva needs: the Vulkan path hands the driver the raw slice and
/// lets it read the header, VA-API takes the header's values as parameters.
/// </summary>
internal sealed class H265SliceSegment
{
    public H265SliceHeader Head = null!;
    public bool Dependent;
    public int Address;
    public bool SaoLuma, SaoChroma, TemporalMvp, MvdL1Zero, CabacInit, CollocatedFromL0 = true, DeblockingDisabled, LoopFilterAcrossSlices;
    public int CollocatedRefIdx, NumRefL0, NumRefL1, FiveMinusMaxNumMergeCand, SliceQpDelta, CbQpOffset, CrQpOffset, BetaOffsetDiv2, TcOffsetDiv2;
    public int[]? ListEntryL0, ListEntryL1;
    public int LumaLog2WeightDenom, DeltaChromaLog2WeightDenom;

    /// <summary>pred_weight_table() per list (null when the slice has none): luma flags, chroma flags, the weights and offsets as coded.</summary>
    public H265Weights?[] Weights = [null, null];

    public int NumEntryPoints;

    /// <summary>Bytes of the header from the first byte of the NAL unit through byte_alignment(), emulation prevention bytes removed (libva's slice_data_byte_offset).</summary>
    public int HeaderBytes;

    /// <summary>Emulation prevention bytes inside that header in the bytes as stored.</summary>
    public int EmulationBytes;

    public int SliceType => Head.SliceType;   // 0 B, 1 P, 2 I

    public bool IsB => SliceType == 0;

    public bool IsP => SliceType == 1;

    public static H265SliceSegment Parse(ReadOnlySpan<byte> nal, Func<int, H265Pps?> findPps, Func<int, H265Sps?> findSps, H265SliceSegment? previousIndependent)
    {
        var rbsp = H264Nal.Rbsp(nal, 2);
        var r = new H264BitReader(rbsp);
        var h = H265SliceHeader.ParseCore(ref r, nal, findPps, findSps, allSegments: true);
        var pps = findPps(h.PpsId)!;
        var sps = findSps(pps.SpsId)!;
        var s = new H265SliceSegment { Head = h, Dependent = h.DependentSliceSegment, Address = h.SliceSegmentAddress };
        if (h.DependentSliceSegment)
        {
            var p = previousIndependent ?? throw new H264FormatException("A dependent H.265 slice segment has no slice segment before it.");
            s.Head = p.Head;
            s.CopyFrom(p);
        }
        else
        {
            s.ReadIndependent(ref r, h, pps, sps);
        }

        if (pps.TilesEnabled || pps.EntropyCodingSync)
        {
            s.NumEntryPoints = r.Ue();
            if (s.NumEntryPoints > 0)
            {
                var len = r.Ue() + 1;
                if (len > 32 || s.NumEntryPoints > 4096)
                {
                    throw new H264FormatException("An H.265 slice segment lists too many or too wide entry points.");
                }

                for (var i = 0; i < s.NumEntryPoints; i++)
                {
                    r.U(len);
                }
            }
        }

        if (pps.SliceHeaderExtensionPresent)
        {
            var n = r.Ue();
            for (var i = 0; i < n; i++)
            {
                r.U(8);
            }
        }

        // byte_alignment(): a one bit, then zeros up to the byte boundary.
        r.Bit();
        var bits = rbsp.Length * 8 - r.BitsLeft;
        var rbspBytes = (bits + 7) / 8;
        s.HeaderBytes = 2 + rbspBytes;
        s.EmulationBytes = CountEmulationBytes(nal, rbspBytes);
        return s;
    }

    private void CopyFrom(H265SliceSegment p)
    {
        SaoLuma = p.SaoLuma;
        SaoChroma = p.SaoChroma;
        TemporalMvp = p.TemporalMvp;
        MvdL1Zero = p.MvdL1Zero;
        CabacInit = p.CabacInit;
        CollocatedFromL0 = p.CollocatedFromL0;
        DeblockingDisabled = p.DeblockingDisabled;
        LoopFilterAcrossSlices = p.LoopFilterAcrossSlices;
        CollocatedRefIdx = p.CollocatedRefIdx;
        NumRefL0 = p.NumRefL0;
        NumRefL1 = p.NumRefL1;
        FiveMinusMaxNumMergeCand = p.FiveMinusMaxNumMergeCand;
        SliceQpDelta = p.SliceQpDelta;
        CbQpOffset = p.CbQpOffset;
        CrQpOffset = p.CrQpOffset;
        BetaOffsetDiv2 = p.BetaOffsetDiv2;
        TcOffsetDiv2 = p.TcOffsetDiv2;
        ListEntryL0 = p.ListEntryL0;
        ListEntryL1 = p.ListEntryL1;
        LumaLog2WeightDenom = p.LumaLog2WeightDenom;
        DeltaChromaLog2WeightDenom = p.DeltaChromaLog2WeightDenom;
        Weights = p.Weights;
    }

    private void ReadIndependent(ref H264BitReader r, H265SliceHeader h, H265Pps pps, H265Sps sps)
    {
        if (!h.IsIdr && sps.TemporalMvp)
        {
            TemporalMvp = r.Flag();
        }

        if (sps.Sao)
        {
            SaoLuma = r.Flag();
            if (sps.ChromaFormatIdc != 0 && !sps.SeparateColourPlane)
            {
                SaoChroma = r.Flag();
            }
        }

        DeblockingDisabled = pps.DeblockingDisabled;
        BetaOffsetDiv2 = pps.BetaOffsetDiv2;
        TcOffsetDiv2 = pps.TcOffsetDiv2;
        LoopFilterAcrossSlices = pps.LoopFilterAcrossSlices;
        if (!IsB && !IsP)
        {
            ReadTail(ref r, pps);
            return;
        }

        NumRefL0 = pps.NumRefIdxL0DefaultMinus1 + 1;
        NumRefL1 = IsB ? pps.NumRefIdxL1DefaultMinus1 + 1 : 0;
        if (r.Flag())
        {
            NumRefL0 = r.Ue() + 1;
            if (IsB)
            {
                NumRefL1 = r.Ue() + 1;
            }
        }

        if (NumRefL0 > 15 || NumRefL1 > 15)
        {
            throw new H264FormatException("num_ref_idx_active is out of range.");
        }

        var total = NumPicTotalCurr(h);
        if (pps.ListsModificationPresent && total > 1)
        {
            var bits = H265SliceHeader.CeilLog2(total);
            if (r.Flag())
            {
                ListEntryL0 = new int[NumRefL0];
                for (var i = 0; i < NumRefL0; i++)
                {
                    ListEntryL0[i] = r.U(bits);
                }
            }

            if (IsB && r.Flag())
            {
                ListEntryL1 = new int[NumRefL1];
                for (var i = 0; i < NumRefL1; i++)
                {
                    ListEntryL1[i] = r.U(bits);
                }
            }
        }

        if (IsB)
        {
            MvdL1Zero = r.Flag();
        }

        if (pps.CabacInitPresent)
        {
            CabacInit = r.Flag();
        }

        if (TemporalMvp)
        {
            if (IsB)
            {
                CollocatedFromL0 = r.Flag();
            }

            if ((CollocatedFromL0 && NumRefL0 > 1) || (!CollocatedFromL0 && NumRefL1 > 1))
            {
                CollocatedRefIdx = r.Ue();
            }
        }

        if ((pps.WeightedPred && IsP) || (pps.WeightedBipred && IsB))
        {
            LumaLog2WeightDenom = r.Ue();
            var chroma = sps.ChromaFormatIdc != 0 && !sps.SeparateColourPlane;
            if (chroma)
            {
                DeltaChromaLog2WeightDenom = r.Se();
            }

            Weights[0] = ReadWeights(ref r, NumRefL0, chroma);
            if (IsB)
            {
                Weights[1] = ReadWeights(ref r, NumRefL1, chroma);
            }
        }

        FiveMinusMaxNumMergeCand = r.Ue();
        ReadTail(ref r, pps);
    }

    private void ReadTail(ref H264BitReader r, H265Pps pps)
    {
        SliceQpDelta = r.Se();
        if (pps.SliceChromaQpOffsetsPresent)
        {
            CbQpOffset = r.Se();
            CrQpOffset = r.Se();
        }

        if (pps.DeblockingOverrideEnabled && r.Flag())
        {
            DeblockingDisabled = r.Flag();
            if (!DeblockingDisabled)
            {
                BetaOffsetDiv2 = r.Se();
                TcOffsetDiv2 = r.Se();
            }
        }

        if (pps.LoopFilterAcrossSlices && (SaoLuma || SaoChroma || !DeblockingDisabled))
        {
            LoopFilterAcrossSlices = r.Flag();
        }
    }

    private static H265Weights ReadWeights(ref H264BitReader r, int count, bool chroma)
    {
        var w = new H265Weights(count);
        for (var i = 0; i < count; i++)
        {
            w.LumaFlag[i] = r.Flag();
        }

        if (chroma)
        {
            for (var i = 0; i < count; i++)
            {
                w.ChromaFlag[i] = r.Flag();
            }
        }

        for (var i = 0; i < count; i++)
        {
            if (w.LumaFlag[i])
            {
                w.DeltaLumaWeight[i] = r.Se();
                w.LumaOffset[i] = r.Se();
            }

            if (w.ChromaFlag[i])
            {
                for (var j = 0; j < 2; j++)
                {
                    w.DeltaChromaWeight[i * 2 + j] = r.Se();
                    w.DeltaChromaOffset[i * 2 + j] = r.Se();
                }
            }
        }

        return w;
    }

    /// <summary>NumPicTotalCurr (equation 7-55): the reference pictures the current picture may predict from.</summary>
    public static int NumPicTotalCurr(H265SliceHeader h)
    {
        var n = 0;
        if (h.StRps is { } st)
        {
            for (var i = 0; i < st.NumNegative; i++)
            {
                n += st.UsedS0[i] ? 1 : 0;
            }

            for (var i = 0; i < st.NumPositive; i++)
            {
                n += st.UsedS1[i] ? 1 : 0;
            }
        }

        foreach (var lt in h.LongTerm)
        {
            n += lt.UsedByCurr ? 1 : 0;
        }

        return n;
    }

    private static int CountEmulationBytes(ReadOnlySpan<byte> nal, int rbspBytes)
    {
        var emu = 0;
        var produced = 0;
        var zeros = 0;
        for (var i = 2; i < nal.Length; i++)
        {
            var b = nal[i];
            if (zeros >= 2 && b == 3)
            {
                // An emulation prevention byte stands before the byte after it, so one at the boundary belongs to the header's span.
                emu++;
                zeros = 0;
                continue;
            }

            if (produced == rbspBytes)
            {
                break;
            }

            produced++;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return emu;
    }
}

/// <summary>pred_weight_table() entries of one reference list (clause 7.3.6.3), as coded.</summary>
internal sealed class H265Weights
{
    public readonly bool[] LumaFlag, ChromaFlag;
    public readonly int[] DeltaLumaWeight, LumaOffset, DeltaChromaWeight, DeltaChromaOffset;

    public H265Weights(int count)
    {
        LumaFlag = new bool[count];
        ChromaFlag = new bool[count];
        DeltaLumaWeight = new int[count];
        LumaOffset = new int[count];
        DeltaChromaWeight = new int[count * 2];
        DeltaChromaOffset = new int[count * 2];
    }
}

/// <summary>Reference picture lists of a slice (clause 8.3.4): the temporary lists built from the picture's reference picture set, and the slice's list modification.</summary>
internal static class H265RefLists
{
    /// <summary>The two lists as pictures (null where the stream names one that is not held), each as long as the slice's active count.</summary>
    public static H265RefPic?[][] Build(H265SliceSegment s, H265Rps rps)
    {
        var result = new H265RefPic?[][] { [], [] };
        if (s.IsP || s.IsB)
        {
            result[0] = One(s.NumRefL0, rps.StCurrBefore, rps.StCurrAfter, rps.LtCurr, s.ListEntryL0);
        }

        if (s.IsB)
        {
            result[1] = One(s.NumRefL1, rps.StCurrAfter, rps.StCurrBefore, rps.LtCurr, s.ListEntryL1);
        }

        return result;
    }

    private static H265RefPic?[] One(int active, List<H265RefPic?> first, List<H265RefPic?> second, List<H265RefPic?> lt, int[]? entries)
    {
        var total = first.Count + second.Count + lt.Count;
        var list = new H265RefPic?[active];
        if (total == 0)
        {
            return list;
        }

        var temp = new List<H265RefPic?>();
        var n = Math.Max(active, total);
        while (temp.Count < n)
        {
            foreach (var group in new[] { first, second, lt })
            {
                foreach (var p in group)
                {
                    if (temp.Count < n)
                    {
                        temp.Add(p);
                    }
                }
            }
        }

        for (var i = 0; i < active; i++)
        {
            var at = entries is null ? i : entries[i];
            list[i] = at < temp.Count ? temp[at] : null;
        }

        return list;
    }
}

/// <summary>
/// Decodes H.265 through VA-API (libva's VAPictureParameterBufferHEVC, VAIQMatrixBufferHEVC and VASliceParameterBufferHEVC): Main and Main 10,
/// 4:2:0 frame pictures. <see cref="H265Dpb"/> does the picture order and reference picture sets as in the Vulkan path.
/// </summary>
internal sealed unsafe class VaH265Decoder : VaDecoderBase
{
    private readonly int _lengthSize;
    private readonly Dictionary<int, H265Sps> _sps = [];
    private readonly Dictionary<int, H265Pps> _pps = [];
    private readonly H265Dpb _dpb = new();

    public VaH265Decoder(string codecName, ReadOnlyMemory<byte> hvcC)
        : base(codecName, VaApi.Require(codecName, "H.265", [VaProfile.HevcMain, VaProfile.HevcMain10], out _))
    {
        _lengthSize = 4;
        var cfg = hvcC.Span;
        if (cfg.Length >= 23 && cfg[0] == 1)
        {
            _lengthSize = (cfg[21] & 3) + 1;
            var p = 23;
            var arrays = cfg[22];
            for (var a = 0; a < arrays && p + 3 <= cfg.Length; a++)
            {
                var count = (cfg[p + 1] << 8) | cfg[p + 2];
                p += 3;
                for (var i = 0; i < count && p + 2 <= cfg.Length; i++)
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
        }
        else if (cfg.Length == 0)
        {
            _lengthSize = 0;
        }
    }

    public static bool Supported => VaApi.Supports([VaProfile.HevcMain, VaProfile.HevcMain10]);

    public override void Reset()
    {
        base.Reset();
        _dpb.Reset();
    }

    private void AddParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 3)
        {
            return;
        }

        try
        {
            switch ((nal[0] >> 1) & 63)
            {
                case 33:
                {
                    var s = H265Sps.Parse(nal);
                    _sps[s.Id] = s;
                    break;
                }

                case 34:
                {
                    var p = H265Pps.Parse(nal);
                    _pps[p.Id] = p;
                    break;
                }
            }
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The H.265 parameter sets are damaged: " + ex.Message, ex);
        }
    }

    private void CheckSupported(H265Sps sps)
    {
        if (sps.ChromaFormatIdc != 1 || sps.BitDepthLuma != sps.BitDepthChroma || sps.BitDepthLuma is not (8 or 10) || sps.SeparateColourPlane)
        {
            throw new MediaUnsupportedException(_codec, $"The H.265 stream is {sps.BitDepthLuma}-bit luma and {sps.BitDepthChroma}-bit chroma with chroma format {sps.ChromaFormatIdc}; only 8-bit and 10-bit 4:2:0 are decoded.");
        }
    }

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        var slices = new List<(int Start, int Length)>();
        foreach (var (start, length) in H264Nal.Split(sample, _lengthSize))
        {
            if (length < 3)
            {
                continue;
            }

            switch ((sample[start] >> 1) & 63)
            {
                case 33 or 34:
                    AddParameterSet(sample.Slice(start, length));
                    break;
                case 36 or 37:
                    _dpb.EndOfSequence();
                    break;
                case <= 9:
                case >= 16 and <= 21:
                    slices.Add((start, length));
                    break;
            }
        }

        if (slices.Count == 0)
        {
            return;
        }

        var segments = new List<H265SliceSegment>(slices.Count);
        H265SliceSegment? independent = null;
        try
        {
            foreach (var (start, length) in slices)
            {
                var seg = H265SliceSegment.Parse(sample.Slice(start, length), id => _pps.GetValueOrDefault(id), id => _sps.GetValueOrDefault(id), independent);
                if (!seg.Dependent)
                {
                    independent = seg;
                }

                segments.Add(seg);
            }
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The H.265 slice header is damaged: " + ex.Message, ex);
        }

        var h = segments[0].Head;
        if (!h.FirstSliceSegment)
        {
            return;
        }

        var pps = _pps[h.PpsId];
        var sps = _sps[pps.SpsId];
        CheckSupported(sps);
        var profile = 0;
        foreach (var p in sps.BitDepthLuma > 8 ? new[] { VaProfile.HevcMain10 } : [VaProfile.HevcMain, VaProfile.HevcMain10])
        {
            if (_device.Supports(p))
            {
                profile = p;
                break;
            }
        }

        if (profile == 0)
        {
            throw new MediaUnsupportedException(_codec, $"The VA-API driver ({_device.Name}) does not decode H.265 at {sps.BitDepthLuma} bits.");
        }

        if (EnsureSession(profile, sps.BitDepthLuma, sps.CodedWidth, sps.CodedHeight, Math.Max(sps.DpbSize, 2) + 1))
        {
            _dpb.Reset();
        }

        _reorderDepth = sps.ReorderDepth;
        if (!_dpb.Begin(h, sps, out var poc))
        {
            return;   // a RASL picture whose references the stream never had
        }

        var freed = new List<int>();
        var rps = _dpb.Derive(h, sps, poc, freed);
        foreach (var f in freed)
        {
            _slotBusy[f] = false;
        }

        if (_dpb.Refs.Count == 0 && !h.IsIrap)
        {
            return;   // nothing to predict from
        }

        var slot = AcquireSlot();
        DecodePicture(sample, slices, segments, sps, pps, slot, poc, rps);
        var frame = ReadFrame(slot, sps.CropX, sps.CropY, sps.CropWidth, sps.CropHeight, pts, duration, YuvColor.FromMatrixCoefficients(sps.MatrixCoefficients, sps.FullRange, sps.CropHeight));
        _dpb.Refs.Add(new H265RefPic { Slot = slot, Poc = poc });
        _slotBusy[slot] = true;
        if (h.PicOutput)
        {
            _reorder.Enqueue(frame, pts.Ticks);
        }
        else
        {
            frame.Dispose();
        }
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
            _dpb.Refs.RemoveAt(0);
            _slotBusy[drop.Slot] = false;
            return drop.Slot;
        }

        throw new MediaException("The decoded picture buffer is full.");
    }

    private void DecodePicture(ReadOnlySpan<byte> sample, List<(int Start, int Length)> slices, List<H265SliceSegment> segments, H265Sps sps, H265Pps pps, int slot, int poc, H265Rps rps)
    {
        var s = _session!;
        var refs = _dpb.Refs;
        if (refs.Count > 15)
        {
            throw new MediaUnsupportedException(_codec, "The H.265 stream keeps more than 15 reference pictures, which VA-API cannot name.");
        }

        var pic = new VaPictureParameterBufferHevc();
        FillPicture(ref pic, sps, pps, segments, poc, s.SurfaceId(slot), refs, rps, r => s.SurfaceId(r.Slot));
        var iq = new VaIqMatrixBufferHevc();
        var haveIq = sps.ScalingListEnabled;
        if (haveIq)
        {
            FillIqMatrix(&iq, pps.ScalingListDataPresent && pps.ScalingLists is not null ? pps.ScalingLists : sps.ScalingLists ?? H265ScalingLists.Defaults());
        }

        var data = new byte[slices.Sum(x => x.Length)];
        var sp = new VaSliceParameterBufferHevc[slices.Count];
        var at = 0;
        H265RefPic?[][]? lists = null;
        for (var i = 0; i < slices.Count; i++)
        {
            sample.Slice(slices[i].Start, slices[i].Length).CopyTo(data.AsSpan(at));
            if (!segments[i].Dependent)
            {
                lists = H265RefLists.Build(segments[i], rps);
            }

            FillSlice(ref sp[i], segments[i], lists!, refs, at, slices[i].Length, i == slices.Count - 1);
            at += slices[i].Length;
        }

        Trace($"h265 picture: nal {segments[0].Head.NalType} poc {poc} slot {slot} refs {string.Join(",", refs.Select(r => r.Poc + "@" + r.Slot))} slices {slices.Count}");
        s.Decode(slot, Bytes(ref pic), haveIq ? new ReadOnlySpan<byte>(&iq, sizeof(VaIqMatrixBufferHevc)) : default,
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(sp.AsSpan()), sp.Length, data);
    }

    /// <summary>Fills the picture parameters (VAPictureParameterBufferHEVC).</summary>
    internal static void FillPicture(ref VaPictureParameterBufferHevc pp, H265Sps sps, H265Pps pps, List<H265SliceSegment> segments, int poc, uint surface, List<H265RefPic> refs, H265Rps rps, Func<H265RefPic, uint> surfaceOf)
    {
        pp = default;
        var h = segments[0].Head;
        pp.CurrPic = new VaPictureHevc { PictureId = surface, PicOrderCnt = poc, Flags = 0 };
        for (var i = 0; i < 15; i++)
        {
            if (i >= refs.Count)
            {
                pp.ReferenceFrames[i] = VaPictureHevc.None;
                continue;
            }

            var r = refs[i];
            var flags = r.IsLong ? VaPictureHevc.LongTermReference : 0u;
            if (rps.StCurrBefore.Contains(r))
            {
                flags |= VaPictureHevc.StCurrBefore;
            }

            if (rps.StCurrAfter.Contains(r))
            {
                flags |= VaPictureHevc.StCurrAfter;
            }

            if (rps.LtCurr.Contains(r))
            {
                flags |= VaPictureHevc.LtCurr;
            }

            pp.ReferenceFrames[i] = new VaPictureHevc { PictureId = surfaceOf(r), PicOrderCnt = r.Poc, Flags = flags };
        }

        pp.PicWidthInLumaSamples = (ushort)sps.Width;
        pp.PicHeightInLumaSamples = (ushort)sps.Height;
        var pf = new VaBits();
        pf.Put(2, sps.ChromaFormatIdc);
        pf.Put(sps.SeparateColourPlane);
        pf.Put(sps.Pcm);
        pf.Put(sps.ScalingListEnabled);
        pf.Put(pps.TransformSkip);
        pf.Put(sps.Amp);
        pf.Put(sps.StrongIntraSmoothing);
        pf.Put(pps.SignDataHiding);
        pf.Put(pps.ConstrainedIntraPred);
        pf.Put(pps.CuQpDeltaEnabled);
        pf.Put(pps.WeightedPred);
        pf.Put(pps.WeightedBipred);
        pf.Put(pps.TransquantBypass);
        pf.Put(pps.TilesEnabled);
        pf.Put(pps.EntropyCodingSync);
        pf.Put(pps.LoopFilterAcrossSlices);
        pf.Put(pps.LoopFilterAcrossTiles);
        pf.Put(sps.PcmLoopFilterDisabled);
        pf.Put(sps.MaxNumReorder[sps.MaxSubLayersMinus1] == 0);   // NoPicReorderingFlag
        pf.Put(!segments.Exists(x => x.IsB));                     // NoBiPredFlag
        pp.PicFields = pf.Value;
        pp.SpsMaxDecPicBufferingMinus1 = (byte)sps.MaxDecPicBufferingMinus1[sps.MaxSubLayersMinus1];
        pp.BitDepthLumaMinus8 = (byte)(sps.BitDepthLuma - 8);
        pp.BitDepthChromaMinus8 = (byte)(sps.BitDepthChroma - 8);
        pp.PcmSampleBitDepthLumaMinus1 = (byte)Math.Max(sps.PcmBitDepthLuma - 1, 0);
        pp.PcmSampleBitDepthChromaMinus1 = (byte)Math.Max(sps.PcmBitDepthChroma - 1, 0);
        pp.Log2MinLumaCodingBlockSizeMinus3 = (byte)(sps.Log2MinCb - 3);
        pp.Log2DiffMaxMinLumaCodingBlockSize = (byte)sps.Log2DiffCb;
        pp.Log2MinTransformBlockSizeMinus2 = (byte)(sps.Log2MinTb - 2);
        pp.Log2DiffMaxMinTransformBlockSize = (byte)sps.Log2DiffTb;
        pp.Log2MinPcmLumaCodingBlockSizeMinus3 = (byte)Math.Max(sps.Log2MinPcm - 3, 0);
        pp.Log2DiffMaxMinPcmLumaCodingBlockSize = (byte)sps.Log2DiffPcm;
        pp.MaxTransformHierarchyDepthIntra = (byte)sps.MaxTransformHierarchyDepthIntra;
        pp.MaxTransformHierarchyDepthInter = (byte)sps.MaxTransformHierarchyDepthInter;
        pp.InitQpMinus26 = (sbyte)pps.InitQpMinus26;
        pp.DiffCuQpDeltaDepth = (byte)pps.DiffCuQpDeltaDepth;
        pp.PpsCbQpOffset = (sbyte)pps.CbQpOffset;
        pp.PpsCrQpOffset = (sbyte)pps.CrQpOffset;
        pp.Log2ParallelMergeLevelMinus2 = (byte)pps.Log2ParallelMergeLevelMinus2;
        if (pps.TilesEnabled)
        {
            pp.NumTileColumnsMinus1 = (byte)pps.NumTileColumnsMinus1;
            pp.NumTileRowsMinus1 = (byte)pps.NumTileRowsMinus1;
            var ctb = 1 << (sps.Log2MinCb + sps.Log2DiffCb);
            var wCtbs = (sps.Width + ctb - 1) / ctb;
            var hCtbs = (sps.Height + ctb - 1) / ctb;
            var cols = pps.NumTileColumnsMinus1 + 1;
            var rows = pps.NumTileRowsMinus1 + 1;
            for (var i = 0; i < cols - 1; i++)
            {
                // Equation 6-3 for uniform spacing, else as coded.
                pp.ColumnWidthMinus1[i] = (ushort)(pps.UniformSpacing ? ((i + 1) * wCtbs) / cols - (i * wCtbs) / cols - 1 : pps.ColumnWidthMinus1[i]);
            }

            for (var i = 0; i < rows - 1; i++)
            {
                pp.RowHeightMinus1[i] = (ushort)(pps.UniformSpacing ? ((i + 1) * hCtbs) / rows - (i * hCtbs) / rows - 1 : pps.RowHeightMinus1[i]);
            }
        }

        var sf = new VaBits();
        sf.Put(pps.ListsModificationPresent);
        sf.Put(sps.LongTermRefPicsPresent);
        sf.Put(sps.TemporalMvp);
        sf.Put(pps.CabacInitPresent);
        sf.Put(pps.OutputFlagPresent);
        sf.Put(pps.DependentSliceSegmentsEnabled);
        sf.Put(pps.SliceChromaQpOffsetsPresent);
        sf.Put(sps.Sao);
        sf.Put(pps.DeblockingOverrideEnabled);
        sf.Put(pps.DeblockingDisabled);
        sf.Put(pps.SliceHeaderExtensionPresent);
        sf.Put(h.IsIrap);
        sf.Put(h.IsIdr);
        sf.Put(segments.TrueForAll(x => !x.IsB && !x.IsP));   // IntraPicFlag
        pp.SliceParsingFields = sf.Value;
        pp.Log2MaxPicOrderCntLsbMinus4 = (byte)(sps.Log2MaxPocLsb - 4);
        pp.NumShortTermRefPicSets = (byte)sps.StRps.Count;
        pp.NumLongTermRefPicSps = (byte)sps.LtRefPicPocLsbSps.Length;
        pp.NumRefIdxL0DefaultActiveMinus1 = (byte)pps.NumRefIdxL0DefaultMinus1;
        pp.NumRefIdxL1DefaultActiveMinus1 = (byte)pps.NumRefIdxL1DefaultMinus1;
        pp.PpsBetaOffsetDiv2 = (sbyte)pps.BetaOffsetDiv2;
        pp.PpsTcOffsetDiv2 = (sbyte)pps.TcOffsetDiv2;
        pp.NumExtraSliceHeaderBits = (byte)pps.NumExtraSliceHeaderBits;
        pp.StRpsBits = h.ShortTermRpsFromSps ? 0u : (uint)h.NumBitsForStRps;
    }

    /// <summary>The scaling lists in the order the specification codes them (ScalingList[sizeId][matrixId][i], the diagonal scan), as libva's VAIQMatrixBufferHEVC takes them.</summary>
    internal static void FillIqMatrix(VaIqMatrixBufferHevc* iq, H265ScalingLists l)
    {
        for (var i = 0; i < 6 * 16; i++)
        {
            iq->ScalingList4x4[i] = l.L4[i];
        }

        for (var i = 0; i < 6 * 64; i++)
        {
            iq->ScalingList8x8[i] = l.L8[i];
            iq->ScalingList16x16[i] = l.L16[i];
        }

        for (var i = 0; i < 2 * 64; i++)
        {
            iq->ScalingList32x32[i] = l.L32[i];
        }

        for (var i = 0; i < 6; i++)
        {
            iq->ScalingListDC16x16[i] = l.Dc16[i];
        }

        for (var i = 0; i < 2; i++)
        {
            iq->ScalingListDC32x32[i] = l.Dc32[i];
        }
    }

    /// <summary>Fills one slice segment's parameters (VASliceParameterBufferHEVC).</summary>
    internal static void FillSlice(ref VaSliceParameterBufferHevc sp, H265SliceSegment s, H265RefPic?[][] lists, List<H265RefPic> refs, int dataOffset, int dataSize, bool last)
    {
        sp = default;
        sp.SliceDataSize = (uint)dataSize;
        sp.SliceDataOffset = (uint)dataOffset;
        sp.SliceDataFlag = 0;
        sp.SliceDataByteOffset = (uint)s.HeaderBytes;
        sp.SliceSegmentAddress = (uint)s.Address;
        for (var l = 0; l < 2; l++)
        {
            for (var i = 0; i < 15; i++)
            {
                var pic = i < lists[l].Length ? lists[l][i] : null;
                var at = pic is null ? -1 : refs.IndexOf(pic);
                sp.RefPicList[l * 15 + i] = at < 0 ? (byte)0xFF : (byte)at;
            }
        }

        var f = new VaBits();
        f.Put(last);
        f.Put(s.Dependent);
        f.Put(2, s.SliceType);
        f.Put(2, 0);   // colour_plane_id: separate colour planes are not decoded
        f.Put(s.SaoLuma);
        f.Put(s.SaoChroma);
        f.Put(s.MvdL1Zero);
        f.Put(s.CabacInit);
        f.Put(s.TemporalMvp);
        f.Put(s.DeblockingDisabled);
        f.Put(s.CollocatedFromL0);
        f.Put(s.LoopFilterAcrossSlices);
        sp.LongSliceFlags = f.Value;
        sp.CollocatedRefIdx = (byte)s.CollocatedRefIdx;
        sp.NumRefIdxL0ActiveMinus1 = (byte)Math.Max(s.NumRefL0 - 1, 0);
        sp.NumRefIdxL1ActiveMinus1 = (byte)Math.Max(s.NumRefL1 - 1, 0);
        sp.SliceQpDelta = (sbyte)s.SliceQpDelta;
        sp.SliceCbQpOffset = (sbyte)s.CbQpOffset;
        sp.SliceCrQpOffset = (sbyte)s.CrQpOffset;
        sp.SliceBetaOffsetDiv2 = (sbyte)s.BetaOffsetDiv2;
        sp.SliceTcOffsetDiv2 = (sbyte)s.TcOffsetDiv2;
        sp.LumaLog2WeightDenom = (byte)s.LumaLog2WeightDenom;
        sp.DeltaChromaLog2WeightDenom = (sbyte)s.DeltaChromaLog2WeightDenom;
        if (s.Weights[0] is { } w0)
        {
            fixed (sbyte* a = sp.DeltaLumaWeightL0)
            fixed (sbyte* b = sp.LumaOffsetL0)
            fixed (sbyte* c = sp.DeltaChromaWeightL0)
            fixed (sbyte* d = sp.ChromaOffsetL0)
            {
                FillWeights(w0, s, a, b, c, d);
            }
        }

        if (s.Weights[1] is { } w1)
        {
            fixed (sbyte* a = sp.DeltaLumaWeightL1)
            fixed (sbyte* b = sp.LumaOffsetL1)
            fixed (sbyte* c = sp.DeltaChromaWeightL1)
            fixed (sbyte* d = sp.ChromaOffsetL1)
            {
                FillWeights(w1, s, a, b, c, d);
            }
        }

        sp.FiveMinusMaxNumMergeCand = (byte)s.FiveMinusMaxNumMergeCand;
        sp.NumEntryPointOffsets = (ushort)Math.Min(s.NumEntryPoints, ushort.MaxValue);
        sp.EntryOffsetToSubsetArray = 0;
        sp.SliceDataNumEmuPrevnBytes = (ushort)s.EmulationBytes;
    }

    private static void FillWeights(H265Weights w, H265SliceSegment s, sbyte* dLuma, sbyte* lumaOffset, sbyte* dChroma, sbyte* chromaOffset)
    {
        for (var i = 0; i < w.LumaFlag.Length && i < 15; i++)
        {
            dLuma[i] = (sbyte)w.DeltaLumaWeight[i];
            lumaOffset[i] = (sbyte)w.LumaOffset[i];
            for (var j = 0; j < 2; j++)
            {
                // Equation 7-56: the chroma offset the decoding process uses, derived from the coded delta (no high-precision offsets: the half range is 128).
                var dw = w.DeltaChromaWeight[i * 2 + j];
                var weight = (1 << (s.LumaLog2WeightDenom + s.DeltaChromaLog2WeightDenom)) + dw;
                var offset = Math.Clamp(128 + w.DeltaChromaOffset[i * 2 + j] - ((128 * weight) >> (s.LumaLog2WeightDenom + s.DeltaChromaLog2WeightDenom)), -128, 127);
                dChroma[i * 2 + j] = (sbyte)dw;
                chromaOffset[i * 2 + j] = (sbyte)(w.ChromaFlag[i] ? offset : 0);
            }
        }
    }
}
