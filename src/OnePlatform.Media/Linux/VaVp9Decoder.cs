namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes VP9 through VA-API (libva's VADecPictureParameterBufferVP9 and VASliceParameterBufferVP9): profile 0 (8-bit) and profile 2 (10-bit)
/// 4:2:0 frames. <see cref="Vp9State"/> parses the uncompressed headers; libva wants the per-segment quantizer scales and loop filter levels
/// resolved (clauses 8.6.1 and 8.8.1), so those are computed here. The driver parses the compressed header and decodes the tiles.
/// </summary>
internal sealed unsafe class VaVp9Decoder : VaDecoderBase
{
    private const int RefSlots = 8;

    private readonly Vp9State _st = new();
    private TimeSpan _pts, _duration;
    private int _colorSpace;
    private bool _fullRange;

    public VaVp9Decoder(string codecName)
        : base(codecName, VaApi.Require(codecName, "VP9", [VaProfile.Vp9Profile0, VaProfile.Vp9Profile2], out _))
    {
    }

    public static bool Supported => VaApi.Supports([VaProfile.Vp9Profile0, VaProfile.Vp9Profile2]);

    public override void Reset()
    {
        base.Reset();
        _st.Reset();
    }

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        _pts = pts;
        _duration = duration;
        foreach (var (start, length) in VulkanVp9Decoder.SplitSuperframe(sample))
        {
            DecodeFrame(sample.Slice(start, length));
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

    private void DecodeFrame(ReadOnlySpan<byte> frame)
    {
        Vp9FrameHeader h;
        try
        {
            h = _st.Parse(frame);
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The VP9 frame header is damaged: " + ex.Message, ex);
        }

        if (h.ShowExistingFrame)
        {
            ShowExisting(h);
            return;
        }

        if (h.Profile is not (0 or 2) || h.BitDepth is not (8 or 10) || h.SubsamplingX != 1 || h.SubsamplingY != 1)
        {
            throw new MediaUnsupportedException(_codec, $"The VP9 stream is profile {h.Profile}, {h.BitDepth}-bit; only 8-bit 4:2:0 profile 0 and 10-bit 4:2:0 profile 2 are decoded.");
        }

        _colorSpace = h.ColorSpace;
        _fullRange = h.ColorRange;
        if (((h.Width | h.Height) & 1) != 0)
        {
            throw new MediaUnsupportedException(_codec, $"The VP9 stream has an odd picture size ({h.Width}x{h.Height}), which is not decoded.");
        }

        var profile = h.BitDepth > 8 ? VaProfile.Vp9Profile2 : VaProfile.Vp9Profile0;
        if (!_device.Supports(profile))
        {
            throw new MediaUnsupportedException(_codec, $"The VA-API driver ({_device.Name}) does not decode VP9 at {h.BitDepth} bits.");
        }

        if (_session is not null && !h.FrameIsIntra && (Align(h.Width) != _surfW || Align(h.Height) != _surfH))
        {
            throw new MediaUnsupportedException(_codec, $"The VP9 stream changes the frame size on an inter frame ({h.Width}x{h.Height}), which needs reference scaling.");
        }

        if (h.UncompressedSize + h.HeaderSizeInBytes >= frame.Length)
        {
            throw new MediaException("A VP9 frame has no tile data after its headers.");
        }

        if (EnsureSession(profile, h.BitDepth, h.Width, h.Height, RefSlots + 1))
        {
            // A new size or depth starts over: the pictures held before lived in the old context.
            Array.Clear(_st.Refs);
        }

        RefreshBusy();
        var slot = FreeSlot();
        var s = _session!;
        var pic = new VaDecPictureParameterBufferVp9();
        FillPicture(ref pic, h, s.SurfaceId(slot), _st.Refs, r => s.SurfaceId(r.DpbSlot));
        var seg = new VaSliceParameterBufferVp9();
        FillSlice(ref seg, h, frame.Length);
        Trace($"vp9 frame: type {h.FrameType} show {h.ShowFrame} intra_only {h.IntraOnly} refresh {h.RefreshFrameFlags:x2} refidx {string.Join(",", h.RefFrameIdx)} slot {slot} q {h.BaseQIdx} hdr {h.UncompressedSize}+{h.HeaderSizeInBytes} of {frame.Length}");
        s.Decode(slot, Bytes(ref pic), default, Bytes(ref seg), 1, frame);

        var nr = new Vp9Ref { DpbSlot = slot, Width = h.Width, Height = h.Height };
        if (h.ShowFrame)
        {
            _reorder.Enqueue(ReadFrame(slot, 0, 0, h.Width, h.Height, _pts, _duration, YuvColor.FromVp9(_colorSpace, _fullRange, h.Height)), _pts.Ticks);
        }

        for (var i = 0; i < RefSlots; i++)
        {
            if (((h.RefreshFrameFlags >> i) & 1) != 0)
            {
                _st.Refs[i] = nr;
            }
        }

        RefreshBusy();
        _st.FrameDone(h);
    }

    private void ShowExisting(Vp9FrameHeader h)
    {
        var rf = _st.Refs[h.FrameToShow] ?? throw new MediaException("A VP9 frame shows a reference slot that holds no picture.");
        _reorder.Enqueue(ReadFrame(rf.DpbSlot, 0, 0, rf.Width, rf.Height, _pts, _duration, YuvColor.FromVp9(_colorSpace, _fullRange, rf.Height)), _pts.Ticks);
    }

    /// <summary>Fills the picture parameters (VADecPictureParameterBufferVP9).</summary>
    internal static void FillPicture(ref VaDecPictureParameterBufferVp9 pp, Vp9FrameHeader h, uint surface, Vp9Ref?[] refs, Func<Vp9Ref, uint> surfaceOf)
    {
        pp = default;
        pp.FrameWidth = (ushort)h.Width;
        pp.FrameHeight = (ushort)h.Height;
        for (var i = 0; i < 8; i++)
        {
            pp.ReferenceFrames[i] = refs[i] is { } r ? surfaceOf(r) : 0xFFFFFFFF;
        }

        var f = new VaBits();
        f.Put(h.SubsamplingX != 0);
        f.Put(h.SubsamplingY != 0);
        f.Put(h.FrameType != 0);
        f.Put(h.ShowFrame);
        f.Put(h.ErrorResilientMode);
        f.Put(h.IntraOnly);
        f.Put(h.AllowHighPrecisionMv);
        f.Put(3, h.InterpolationFilter);
        f.Put(h.FrameParallelDecodingMode);
        f.Put(2, h.ResetFrameContext);
        f.Put(h.RefreshFrameContext);
        f.Put(2, h.FrameContextIdx);
        f.Put(h.SegmentationEnabled);
        f.Put(h.SegmentationTemporalUpdate);
        f.Put(h.SegmentationUpdateMap);
        for (var i = 0; i < 3; i++)
        {
            f.Put(3, h.FrameIsIntra ? 0 : h.RefFrameIdx[i]);
            f.Put(h.RefFrameSignBias[i + 1] != 0);
        }

        f.Put(h.BaseQIdx == 0 && h.DeltaQYDc == 0 && h.DeltaQUvDc == 0 && h.DeltaQUvAc == 0);   // Lossless
        pp.PicFields = f.Value;
        pp.FilterLevel = (byte)h.LoopFilterLevel;
        pp.SharpnessLevel = (byte)h.LoopFilterSharpness;
        pp.Log2TileRows = (byte)h.TileRowsLog2;
        pp.Log2TileColumns = (byte)h.TileColsLog2;
        pp.FrameHeaderLengthInBytes = (byte)Math.Min(h.UncompressedSize, 255);
        pp.FirstPartitionSize = (ushort)h.HeaderSizeInBytes;
        for (var i = 0; i < 7; i++)
        {
            pp.MbSegmentTreeProbs[i] = h.SegmentationTreeProbs[i];
        }

        for (var i = 0; i < 3; i++)
        {
            pp.SegmentPredProbs[i] = h.SegmentationPredProb[i];
        }

        pp.Profile = (byte)h.Profile;
        pp.BitDepth = (byte)h.BitDepth;
    }

    /// <summary>Fills the slice parameters: the whole frame is one slice, and each of the eight segments carries its resolved loop filter levels and quantizer scales.</summary>
    internal static void FillSlice(ref VaSliceParameterBufferVp9 sp, Vp9FrameHeader h, int frameLength)
    {
        sp = default;
        sp.SliceDataSize = (uint)frameLength;
        sp.SliceDataOffset = 0;
        sp.SliceDataFlag = 0;
        var shift = h.LoopFilterLevel >> 5;   // clause 8.8.1: nShift comes from the frame's level
        for (var seg = 0; seg < 8; seg++)
        {
            bool Active(int feature) => h.SegmentationEnabled && (h.FeatureEnabled[seg] & (1 << feature)) != 0;
            ref var sg = ref sp.SegParam[seg];

            // Loop filter levels, LvlLookup[segment][ref][mode].
            var lvlSeg = h.LoopFilterLevel;
            if (Active(1))
            {
                var data = h.FeatureData[seg * 4 + 1];
                lvlSeg = Math.Clamp(h.SegmentationAbsOrDeltaUpdate ? data : lvlSeg + data, 0, 63);
            }

            for (var r = 0; r < 4; r++)
            {
                for (var m = 0; m < 2; m++)
                {
                    int level;
                    if (!h.LoopFilterDeltaEnabled)
                    {
                        level = lvlSeg;
                    }
                    else if (r == 0)
                    {
                        level = Math.Clamp(lvlSeg + (h.LoopFilterRefDeltas[0] << shift), 0, 63);
                    }
                    else
                    {
                        level = Math.Clamp(lvlSeg + (h.LoopFilterRefDeltas[r] << shift) + (h.LoopFilterModeDeltas[m] << shift), 0, 63);
                    }

                    sg.FilterLevel[r * 2 + m] = (byte)level;
                }
            }

            // Quantizer scales (clause 8.6.1: get_qindex, dc_q, ac_q).
            var q = h.BaseQIdx;
            if (Active(0))
            {
                var data = h.FeatureData[seg * 4];
                q = Math.Clamp(h.SegmentationAbsOrDeltaUpdate ? data : h.BaseQIdx + data, 0, 255);
            }

            sg.LumaDcQuantScale = (short)Vp9QuantTables.DcQ(h.BitDepth, q + h.DeltaQYDc);
            sg.LumaAcQuantScale = (short)Vp9QuantTables.AcQ(h.BitDepth, q);
            sg.ChromaDcQuantScale = (short)Vp9QuantTables.DcQ(h.BitDepth, q + h.DeltaQUvDc);
            sg.ChromaAcQuantScale = (short)Vp9QuantTables.AcQ(h.BitDepth, q + h.DeltaQUvAc);

            // segment_flags: segment_reference_enabled, segment_reference (2 bits), segment_reference_skipped.
            var fl = new VaBits();
            fl.Put(Active(2));
            fl.Put(2, Active(2) ? h.FeatureData[seg * 4 + 2] : 0);
            fl.Put(Active(3));
            sg.SegmentFlags = (ushort)fl.Value;
        }
    }
}
