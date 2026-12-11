namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes AV1 through VA-API (libva's VADecPictureParameterBufferAV1 and VASliceParameterBufferAV1): profile 0, 8- and 10-bit 4:2:0 frames at
/// the sequence's size. <see cref="Av1State"/> parses the frame headers and keeps the reference slots; the driver decodes the tiles.
/// Film grain is not applied, as in the Vulkan path.
/// </summary>
internal sealed unsafe class VaAv1Decoder : VaDecoderBase
{
    private const int RefSlots = 8;

    private readonly Av1State _st = new();
    private TimeSpan _pts, _duration;

    public VaAv1Decoder(string codecName, ReadOnlyMemory<byte> av1C)
        : base(codecName, VaApi.Require(codecName, "AV1", [VaProfile.Av1Profile0], out _))
    {
        // av1C: four bytes of profile and level, then the sequence header OBU (and other configuration OBUs).
        var cfg = av1C.Span;
        if (cfg.Length > 4)
        {
            var obus = cfg[4..];
            foreach (var o in VulkanAv1Decoder.Obus(obus))
            {
                if (o.Type == 1)
                {
                    AddSequence(obus.Slice(o.PayloadStart, o.PayloadLength));
                }
            }
        }
    }

    public static bool Supported => VaApi.Supports([VaProfile.Av1Profile0]);

    public override void Reset()
    {
        base.Reset();
        _st.Reset();
    }

    private void AddSequence(ReadOnlySpan<byte> payload)
    {
        try
        {
            var s = Av1Sequence.Parse(payload);
            if (_st.Seq is null || !_st.Seq.Raw.AsSpan().SequenceEqual(s.Raw))
            {
                _st.Seq = s;
            }
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The AV1 sequence header is damaged: " + ex.Message, ex);
        }
    }

    private void CheckSupported(Av1Sequence s)
    {
        if (s.Profile != 0 || s.BitDepth is not (8 or 10) || s.MonoChrome || s.SubsamplingX != 1 || s.SubsamplingY != 1)
        {
            throw new MediaUnsupportedException(_codec, $"The AV1 stream is profile {s.Profile}, {s.BitDepth}-bit{(s.MonoChrome ? ", monochrome" : "")}; only 8-bit and 10-bit 4:2:0 main profile are decoded.");
        }
    }

    private YuvColor Color(int height) => YuvColor.FromMatrixCoefficients(_st.Seq!.MatrixCoefficients, _st.Seq.ColorRange, height);

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        _pts = pts;
        _duration = duration;
        VulkanAv1Decoder.Pending? cur = null;
        foreach (var o in VulkanAv1Decoder.Obus(sample))
        {
            if (_st.Seq is { } sq && o.HasExtension && sq.OperatingPointIdc[0] != 0)
            {
                var idc = sq.OperatingPointIdc[0];
                if (((idc >> o.TemporalId) & 1) == 0 || ((idc >> (o.SpatialId + 8)) & 1) == 0)
                {
                    continue;
                }
            }

            var payload = sample.Slice(o.PayloadStart, o.PayloadLength);
            switch (o.Type)
            {
                case 1:
                    AddSequence(payload);
                    break;
                case 3 or 6:
                {
                    if (cur is not null)
                    {
                        break;   // a repeated frame header
                    }

                    Av1FrameHeader h;
                    try
                    {
                        h = _st.Parse(payload, o.TemporalId, o.SpatialId);
                    }
                    catch (H264FormatException ex)
                    {
                        throw new MediaException("The AV1 frame header is damaged: " + ex.Message, ex);
                    }

                    if (h.ShowExistingFrame)
                    {
                        ShowExisting(h);
                        break;
                    }

                    cur = new VulkanAv1Decoder.Pending { Header = h };
                    cur.Obus.Add(o);
                    if (o.Type == 6)
                    {
                        VulkanAv1Decoder.TileGroup(cur, payload, h.HeaderBytes, 0);
                    }

                    break;
                }

                case 4:
                    if (cur is not null)
                    {
                        cur.Obus.Add(o);
                        VulkanAv1Decoder.TileGroup(cur, payload, 0, cur.Obus.Count - 1);
                    }

                    break;
            }

            if (cur is not null && cur.TilesSeen >= cur.Header.NumTiles)
            {
                DecodeFrame(sample, cur);
                cur = null;
            }
        }
    }

    private void ShowExisting(Av1FrameHeader h)
    {
        var rf = _st.Refs[h.FrameToShow] ?? throw new MediaException("An AV1 frame shows a reference slot that holds no picture.");
        _reorder.Enqueue(ReadFrame(rf.DpbSlot, 0, 0, rf.UpscaledWidth, rf.FrameHeight, _pts, _duration, Color(rf.FrameHeight)), _pts.Ticks);
        if (h.FrameType == 0)
        {
            for (var i = 0; i < RefSlots; i++)
            {
                _st.Refs[i] = rf;
                _st.RefOrderHint[i] = rf.OrderHint;
                _st.RefValid[i] = true;
            }

            RefreshBusy();
        }
    }

    private void RefreshBusy()
    {
        Array.Clear(_slotBusy);
        foreach (var r in _st.Refs)
        {
            if (r is not null)
            {
                _slotBusy[r.DpbSlot] = true;
            }
        }
    }

    private void DecodeFrame(ReadOnlySpan<byte> sample, VulkanAv1Decoder.Pending p)
    {
        var h = p.Header;
        var seq = _st.Seq!;
        CheckSupported(seq);
        if (h.UseSuperres)
        {
            throw new MediaUnsupportedException(_codec, "The AV1 stream uses super-resolution, which is not decoded.");
        }

        var sw = seq.MaxFrameWidthMinus1 + 1;
        var sh = seq.MaxFrameHeightMinus1 + 1;
        if (h.UpscaledWidth != sw || h.FrameHeight != sh)
        {
            throw new MediaUnsupportedException(_codec, $"The AV1 stream changes the frame size ({h.UpscaledWidth}x{h.FrameHeight} in a {sw}x{sh} sequence); only the sequence size is decoded.");
        }

        if (!_device.Supports(VaProfile.Av1Profile0))
        {
            throw new MediaUnsupportedException(_codec, $"The VA-API driver ({_device.Name}) does not decode AV1.");
        }

        if (EnsureSession(VaProfile.Av1Profile0, seq.BitDepth, sw, sh, RefSlots + 1))
        {
            Array.Clear(_st.Refs);
        }

        RefreshBusy();
        var slot = FreeSlot();
        var s = _session!;

        // Slice data: the frame header (or frame) OBU and each tile group OBU as they came; every tile names its bytes inside.
        long need = 0;
        foreach (var o in p.Obus)
        {
            need += o.End - o.Start;
        }

        var data = new byte[need];
        var obuBase = new int[p.Obus.Count];
        var at = 0;
        for (var i = 0; i < p.Obus.Count; i++)
        {
            var o = p.Obus[i];
            obuBase[i] = at;
            sample[o.Start..o.End].CopyTo(data.AsSpan(at));
            at += o.End - o.Start;
        }

        var pic = new VaDecPictureParameterBufferAv1();
        FillPicture(ref pic, seq, h, s.SurfaceId(slot), _st.Refs, r => s.SurfaceId(r.DpbSlot));
        var sp = new VaSliceParameterBufferAv1[p.Tiles.Count];
        for (var i = 0; i < sp.Length; i++)
        {
            var (oi, off, size) = p.Tiles[i];
            FillSlice(ref sp[i], i, h.TileCols, obuBase[oi] + (p.Obus[oi].PayloadStart - p.Obus[oi].Start) + off, size);
        }

        Trace($"av1 frame: type {h.FrameType} show {h.ShowFrame} refresh {h.RefreshFrameFlags:x2} hint {h.OrderHint} primary {h.PrimaryRefFrame} tiles {sp.Length} slot {slot} q {h.BaseQIdx}");
        s.Decode(slot, Bytes(ref pic), default, System.Runtime.InteropServices.MemoryMarshal.AsBytes(sp.AsSpan()), sp.Length, data);

        var nr = new Av1Ref
        {
            DpbSlot = slot, FrameId = h.CurrentFrameId, UpscaledWidth = h.UpscaledWidth, FrameWidth = h.FrameWidth, FrameHeight = h.FrameHeight,
            RenderWidth = h.RenderWidth, RenderHeight = h.RenderHeight, MiCols = h.MiCols, MiRows = h.MiRows, FrameType = h.FrameType,
            OrderHint = h.OrderHint, Showable = h.ShowableFrame, DisableFrameEndUpdateCdf = h.DisableFrameEndUpdateCdf,
            SegmentationEnabled = h.SegmentationEnabled, CodedW = _surfW, CodedH = _surfH,
        };
        Array.Copy(h.OrderHints, nr.SavedOrderHints, 8);
        Array.Copy(h.GmParams, nr.SavedGmParams, 48);
        Array.Copy(h.LoopFilterRefDeltas, nr.LoopFilterRefDeltas, 8);
        Array.Copy(h.LoopFilterModeDeltas, nr.LoopFilterModeDeltas, 2);
        Array.Copy(h.FeatureEnabled, nr.FeatureEnabled, 8);
        Array.Copy(h.FeatureData, nr.FeatureData, 64);
        if (h.ShowFrame)
        {
            _reorder.Enqueue(ReadFrame(slot, 0, 0, h.UpscaledWidth, h.FrameHeight, _pts, _duration, Color(h.FrameHeight)), _pts.Ticks);
        }

        for (var i = 0; i < RefSlots; i++)
        {
            if (((h.RefreshFrameFlags >> i) & 1) != 0)
            {
                _st.Refs[i] = nr;
                _st.RefOrderHint[i] = h.OrderHint;
                _st.RefValid[i] = true;
            }
        }

        RefreshBusy();
    }

    /// <summary>Fills the picture parameters (VADecPictureParameterBufferAV1) from the sequence and frame headers.</summary>
    internal static void FillPicture(ref VaDecPictureParameterBufferAv1 pp, Av1Sequence seq, Av1FrameHeader h, uint surface, Av1Ref?[] refs, Func<Av1Ref, uint> surfaceOf)
    {
        pp = default;
        pp.Profile = (byte)seq.Profile;
        pp.OrderHintBitsMinus1 = (byte)Math.Max(seq.OrderHintBits - 1, 0);
        pp.BitDepthIdx = (byte)((seq.BitDepth - 8) / 2);
        pp.MatrixCoefficients = (byte)seq.MatrixCoefficients;
        var sf = new VaBits();
        sf.Put(seq.StillPicture);
        sf.Put(seq.Use128);
        sf.Put(seq.EnableFilterIntra);
        sf.Put(seq.EnableIntraEdgeFilter);
        sf.Put(seq.EnableInterintraCompound);
        sf.Put(seq.EnableMaskedCompound);
        sf.Put(seq.EnableDualFilter);
        sf.Put(seq.EnableOrderHint);
        sf.Put(seq.EnableJntComp);
        sf.Put(seq.EnableCdef);
        sf.Put(seq.MonoChrome);
        sf.Put(seq.ColorRange);
        sf.Put(seq.SubsamplingX != 0);
        sf.Put(seq.SubsamplingY != 0);
        sf.Put(1, seq.ChromaSamplePosition & 1);
        sf.Put(seq.FilmGrainParamsPresent);
        pp.SeqInfoFields = sf.Value;
        pp.CurrentFrame = surface;
        pp.CurrentDisplayPicture = surface;
        pp.FrameWidthMinus1 = (ushort)(h.FrameWidth - 1);
        pp.FrameHeightMinus1 = (ushort)(h.FrameHeight - 1);
        for (var i = 0; i < 8; i++)
        {
            pp.RefFrameMap[i] = refs[i] is { } r ? surfaceOf(r) : 0xFFFFFFFF;
        }

        for (var i = 0; i < 7; i++)
        {
            pp.RefFrameIdx[i] = (byte)h.RefFrameIdx[i];
        }

        pp.PrimaryRefFrame = (byte)h.PrimaryRefFrame;
        pp.OrderHint = (byte)h.OrderHint;

        var seg = new VaBits();
        seg.Put(h.SegmentationEnabled);
        seg.Put(h.SegmentationUpdateMap);
        seg.Put(h.SegmentationTemporalUpdate);
        seg.Put(h.SegmentationUpdateData);
        pp.SegInfo.SegmentInfoFields = seg.Value;
        for (var i = 0; i < 8; i++)
        {
            pp.SegInfo.FeatureMask[i] = h.FeatureEnabled[i];
            for (var j = 0; j < 8; j++)
            {
                pp.SegInfo.FeatureData[i * 8 + j] = h.FeatureData[i * 8 + j];
            }
        }

        // pp.FilmGrainInfo stays zero: apply_grain is 0.
        pp.TileCols = (byte)h.TileCols;
        pp.TileRows = (byte)h.TileRows;
        for (var i = 0; i < 63; i++)
        {
            pp.WidthInSbsMinus1[i] = i < h.TileCols ? h.WidthInSbsMinus1[i] : (ushort)0;
            pp.HeightInSbsMinus1[i] = i < h.TileRows ? h.HeightInSbsMinus1[i] : (ushort)0;
        }

        pp.TileCountMinus1 = 0;   // large-scale tile lists only
        pp.ContextUpdateTileId = (ushort)h.ContextUpdateTileId;
        var pf = new VaBits();
        pf.Put(2, h.FrameType);
        pf.Put(h.ShowFrame);
        pf.Put(h.ShowableFrame);
        pf.Put(h.ErrorResilientMode);
        pf.Put(h.DisableCdfUpdate);
        pf.Put(h.AllowScreenContentTools);
        pf.Put(h.ForceIntegerMv);
        pf.Put(h.AllowIntrabc);
        pf.Put(h.UseSuperres);
        pf.Put(h.AllowHighPrecisionMv);
        pf.Put(h.IsMotionModeSwitchable);
        pf.Put(h.UseRefFrameMvs);
        pf.Put(h.DisableFrameEndUpdateCdf);
        pf.Put(h.UniformTileSpacing);
        pf.Put(h.AllowWarpedMotion);
        pf.Put(false);   // large_scale_tile
        pp.PicInfoFields = pf.Value;
        pp.SuperresScaleDenominator = (byte)h.SuperresDenom;
        pp.InterpFilter = (byte)h.InterpolationFilter;
        pp.FilterLevel[0] = h.LoopFilterLevel[0];
        pp.FilterLevel[1] = h.LoopFilterLevel[1];
        pp.FilterLevelU = h.LoopFilterLevel[2];
        pp.FilterLevelV = h.LoopFilterLevel[3];
        var lf = new VaBits();
        lf.Put(3, h.LoopFilterSharpness);
        lf.Put(h.LoopFilterDeltaEnabled);
        lf.Put(h.LoopFilterDeltaUpdate);
        pp.LoopFilterInfoFields = (byte)lf.Value;
        for (var i = 0; i < 8; i++)
        {
            pp.RefDeltas[i] = h.LoopFilterRefDeltas[i];
        }

        pp.ModeDeltas[0] = h.LoopFilterModeDeltas[0];
        pp.ModeDeltas[1] = h.LoopFilterModeDeltas[1];
        pp.BaseQindex = (byte)h.BaseQIdx;
        pp.YDcDeltaQ = (sbyte)h.DeltaQYDc;
        pp.UDcDeltaQ = (sbyte)h.DeltaQUDc;
        pp.UAcDeltaQ = (sbyte)h.DeltaQUAc;
        pp.VDcDeltaQ = (sbyte)h.DeltaQVDc;
        pp.VAcDeltaQ = (sbyte)h.DeltaQVAc;
        var qm = new VaBits();
        qm.Put(h.UsingQmatrix);
        qm.Put(4, h.QmY);
        qm.Put(4, h.QmU);
        qm.Put(4, h.QmV);
        pp.QmatrixFields = (ushort)qm.Value;
        var mc = new VaBits();
        mc.Put(h.DeltaQPresent);
        mc.Put(2, h.DeltaQRes);
        mc.Put(h.DeltaLfPresent);
        mc.Put(2, h.DeltaLfRes);
        mc.Put(h.DeltaLfMulti);
        mc.Put(2, h.TxMode);
        mc.Put(h.ReferenceSelect);
        mc.Put(h.ReducedTxSet);
        mc.Put(h.SkipModePresent);
        pp.ModeControlFields = mc.Value;
        pp.CdefDampingMinus3 = (byte)h.CdefDampingMinus3;
        pp.CdefBits = (byte)h.CdefBits;
        for (var i = 0; i < 8; i++)
        {
            // libva packs the primary strength over the coded two-bit secondary one; the header holds the secondary after its 3 -> 4 step.
            pp.CdefYStrengths[i] = (byte)((h.CdefYPri[i] << 2) | CodedSecondary(h.CdefYSec[i]));
            pp.CdefUvStrengths[i] = (byte)((h.CdefUvPri[i] << 2) | CodedSecondary(h.CdefUvSec[i]));
        }

        var lr = new VaBits();
        lr.Put(2, h.FrameRestorationType[0]);
        lr.Put(2, h.FrameRestorationType[1]);
        lr.Put(2, h.FrameRestorationType[2]);
        var size0 = h.LoopRestorationSize[0];
        var size1 = h.LoopRestorationSize[1];
        lr.Put(2, size0 == 0 ? 0 : System.Numerics.BitOperations.Log2(size0) - 6);
        lr.Put(1, size0 == 0 || size1 == 0 ? 0 : System.Numerics.BitOperations.Log2(size0) - System.Numerics.BitOperations.Log2(size1));
        pp.LoopRestorationFields = (ushort)lr.Value;
        for (var i = 0; i < 7; i++)
        {
            // Global motion of LAST_FRAME + i (clause 7.10.2): type and the six parameters; wmmat[6] and [7] stay zero.
            ref var wm = ref pp.Wm[i];
            wm.WmType = h.GmType[i + 1];
            for (var k = 0; k < 6; k++)
            {
                wm.WmMat[k] = h.GmParams[(i + 1) * 6 + k];
            }
        }
    }

    private static int CodedSecondary(int sec) => sec == 4 ? 3 : sec;

    /// <summary>Fills the parameters of one tile (VASliceParameterBufferAV1): where its bytes are in the slice data buffer and which tile it is.</summary>
    internal static void FillSlice(ref VaSliceParameterBufferAv1 sp, int tileIndex, int tileCols, int dataOffset, int dataSize)
    {
        sp = default;
        sp.SliceDataSize = (uint)dataSize;
        sp.SliceDataOffset = (uint)dataOffset;
        sp.SliceDataFlag = 0;
        sp.TileRow = (ushort)(tileIndex / Math.Max(tileCols, 1));
        sp.TileColumn = (ushort)(tileIndex % Math.Max(tileCols, 1));
        sp.TgStart = (ushort)tileIndex;
        sp.TgEnd = (ushort)tileIndex;
    }
}
