using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes VP9 with the graphics driver's Vulkan Video decode queue (Vulkan specification, "VP9 Decode Operations"): profile 0
/// (8-bit 4:2:0) frames at the size of the last key frame. <see cref="Vp9State"/> parses the uncompressed headers; the driver
/// parses the compressed header and decodes the tiles. A VP9 session has no parameter sets, so none are created.
/// </summary>
internal sealed unsafe class VulkanVp9Decoder : VulkanDecoderBase
{
    private const int RefSlots = 8;

    private readonly Vp9State _st = new();
    private long _frames;
    private TimeSpan _pts, _duration;

    protected override string CodecExtension => Vk.VK_KHR_VIDEO_DECODE_VP9_EXTENSION_NAME;

    protected override string CodecLabel => "VP9";

    private int _colorSpace;
    private bool _fullRange;

    protected override void InitProfile()
    {
        var hp = (VkVideoDecodeVP9ProfileInfoKHR*)_codecProfile;
        *hp = VkVideoDecodeVP9ProfileInfoKHR.Init();
        hp->stdProfile = _bitDepth > 8 ? Vk.STD_VIDEO_VP9_PROFILE_2 : Vk.STD_VIDEO_VP9_PROFILE_0;
        _profile->videoCodecOperation = (int)Vk.VK_VIDEO_CODEC_OPERATION_DECODE_VP9_BIT_KHR;
        _profile->pNext = hp;
        var cp = (VkVideoDecodeVP9CapabilitiesKHR*)_codecCaps;
        *cp = VkVideoDecodeVP9CapabilitiesKHR.Init();
    }

    public VulkanVp9Decoder(string codecName)
        : base(codecName, VulkanVideo.Pick(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_VP9_BIT_KHR, codecName, "VP9", "vp9", out var api), api)
    {
        try
        {
            CreateDevice();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool Supported => VulkanVideo.Devices(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_VP9_BIT_KHR).Count > 0;

    public override void Reset()
    {
        base.Reset();
        _st.Reset();
    }

    /// <summary>Splits a sample into frames at its superframe index (VP9 Annex B), or returns the whole sample as one frame.</summary>
    internal static List<(int Start, int Length)> SplitSuperframe(ReadOnlySpan<byte> sample)
    {
        var list = new List<(int, int)>();
        if (sample.Length > 0)
        {
            var marker = sample[^1];
            if ((marker & 0xE0) == 0xC0)
            {
                var frames = (marker & 7) + 1;
                var mag = ((marker >> 3) & 3) + 1;
                var indexSize = 2 + mag * frames;
                if (sample.Length >= indexSize && sample[sample.Length - indexSize] == marker)
                {
                    var pos = sample.Length - indexSize + 1;
                    var at = 0;
                    var limit = sample.Length - indexSize;
                    for (var i = 0; i < frames; i++)
                    {
                        long size = 0;
                        for (var b = 0; b < mag; b++)
                        {
                            size |= (long)sample[pos++] << (8 * b);
                        }

                        if (size > limit - at)
                        {
                            throw new MediaException("A VP9 superframe index names more data than the sample holds.");
                        }

                        if (size > 0)
                        {
                            list.Add((at, (int)size));
                        }

                        at += (int)size;
                    }

                    return list;
                }
            }

            list.Add((0, sample.Length));
        }

        return list;
    }

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        _pts = pts;
        _duration = duration;
        foreach (var (start, length) in SplitSuperframe(sample))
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

    private int FreeSlot()
    {
        for (var i = 0; i < _slots; i++)
        {
            if (!_slotBusy[i])
            {
                return i;
            }
        }

        throw new MediaException("The decoded picture buffer is full.");
    }

    protected override void CreateParameters()
    {
        // VP9 has no parameter sets.
        _paramsDirty = false;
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

        _bitDepth = h.BitDepth;
        _colorSpace = h.ColorSpace;
        _fullRange = h.ColorRange;

        if (((h.Width | h.Height) & 1) != 0)
        {
            throw new MediaUnsupportedException(_codec, $"The VP9 stream has an odd picture size ({h.Width}x{h.Height}), which is not decoded.");
        }

        var resized = _session != 0 && (h.Width != _codedW || h.Height != _codedH);
        if (resized)
        {
            if (!h.FrameIsIntra)
            {
                throw new MediaUnsupportedException(_codec, $"The VP9 stream changes the frame size on an inter frame ({h.Width}x{h.Height} after {_codedW}x{_codedH}), which needs reference scaling.");
            }

            // A new size starts over: the pictures held at the old size are dropped with the session's images.
            Array.Clear(_st.Refs);
            Array.Clear(_slotBusy);
        }

        if (h.UncompressedSize + h.HeaderSizeInBytes >= frame.Length)
        {
            throw new MediaException("A VP9 frame has no tile data after its headers.");
        }

        EnsureSession(h.Width, h.Height, RefSlots + 1);
        RefreshBusy();
        var slot = FreeSlot();

        var padded = ((long)frame.Length + (long)_bitAlignSize - 1) / (long)_bitAlignSize * (long)_bitAlignSize;
        if (padded > _bitstreamSize)
        {
            _api.vkDeviceWaitIdle(_device);
            GrowBitstream(Math.Max(padded, _bitstreamSize * 2));
        }

        frame.CopyTo(new Span<byte>(_bitstreamMap, frame.Length));
        new Span<byte>(_bitstreamMap + frame.Length, (int)(padded - frame.Length)).Clear();

        // References: every distinct picture the slots hold.
        var begin = new List<Vp9Ref>();
        foreach (var r in _st.Refs)
        {
            if (r is not null && !begin.Contains(r))
            {
                begin.Add(r);
            }
        }

        var nRefs = begin.Count;
        var codedExtent = new VkExtent2D { width = (uint)_codedW, height = (uint)_codedH };
        var refRes = stackalloc VkVideoPictureResourceInfoKHR[nRefs + 1];
        var beginSlots = stackalloc VkVideoReferenceSlotInfoKHR[nRefs + 2];
        for (var i = 0; i < nRefs; i++)
        {
            refRes[i] = VkVideoPictureResourceInfoKHR.Init();
            refRes[i].codedExtent = codedExtent;
            refRes[i].imageViewBinding = _view[begin[i].DpbSlot];
            beginSlots[i] = VkVideoReferenceSlotInfoKHR.Init();
            beginSlots[i].slotIndex = begin[i].DpbSlot;
            beginSlots[i].pPictureResource = &refRes[i];
        }

        var color = new StdVideoVP9ColorConfig();
        color.flags.color_range = h.ColorRange;
        color.BitDepth = (byte)h.BitDepth;
        color.subsampling_x = (byte)h.SubsamplingX;
        color.subsampling_y = (byte)h.SubsamplingY;
        color.color_space = h.ColorSpace;

        var lf = new StdVideoVP9LoopFilter();
        lf.flags.loop_filter_delta_enabled = h.LoopFilterDeltaEnabled;
        lf.flags.loop_filter_delta_update = h.LoopFilterDeltaUpdate;
        lf.loop_filter_level = (byte)h.LoopFilterLevel;
        lf.loop_filter_sharpness = (byte)h.LoopFilterSharpness;
        lf.update_ref_delta = (byte)h.UpdateRefDeltaMask;
        lf.update_mode_delta = (byte)h.UpdateModeDeltaMask;
        for (var i = 0; i < 4; i++)
        {
            lf.loop_filter_ref_deltas[i] = (sbyte)h.LoopFilterRefDeltas[i];
        }

        for (var i = 0; i < 2; i++)
        {
            lf.loop_filter_mode_deltas[i] = (sbyte)h.LoopFilterModeDeltas[i];
        }

        var seg = new StdVideoVP9Segmentation();
        seg.flags.segmentation_update_map = h.SegmentationUpdateMap;
        seg.flags.segmentation_temporal_update = h.SegmentationTemporalUpdate;
        seg.flags.segmentation_update_data = h.SegmentationUpdateData;
        seg.flags.segmentation_abs_or_delta_update = h.SegmentationAbsOrDeltaUpdate;
        for (var i = 0; i < 7; i++)
        {
            seg.segmentation_tree_probs[i] = h.SegmentationTreeProbs[i];
        }

        for (var i = 0; i < 3; i++)
        {
            seg.segmentation_pred_prob[i] = h.SegmentationPredProb[i];
        }

        for (var i = 0; i < 8; i++)
        {
            seg.FeatureEnabled[i] = h.FeatureEnabled[i];
        }

        for (var i = 0; i < 32; i++)
        {
            seg.FeatureData[i] = h.FeatureData[i];
        }

        var pic = new StdVideoDecodeVP9PictureInfo();
        pic.flags.error_resilient_mode = h.ErrorResilientMode;
        pic.flags.intra_only = h.IntraOnly;
        pic.flags.allow_high_precision_mv = h.AllowHighPrecisionMv;
        pic.flags.refresh_frame_context = h.RefreshFrameContext;
        pic.flags.frame_parallel_decoding_mode = h.FrameParallelDecodingMode;
        pic.flags.segmentation_enabled = h.SegmentationEnabled;
        pic.flags.show_frame = h.ShowFrame;
        pic.flags.UsePrevFrameMvs = h.UsePrevFrameMvs;
        pic.profile = h.Profile;
        pic.frame_type = h.FrameType;
        pic.frame_context_idx = (byte)h.FrameContextIdx;
        pic.reset_frame_context = (byte)h.ResetFrameContext;
        pic.refresh_frame_flags = (byte)h.RefreshFrameFlags;
        var bias = 0;
        for (var i = 1; i < 4; i++)
        {
            bias |= h.RefFrameSignBias[i] << i;
        }

        pic.ref_frame_sign_bias_mask = (byte)bias;
        pic.interpolation_filter = h.InterpolationFilter;
        pic.base_q_idx = (byte)h.BaseQIdx;
        pic.delta_q_y_dc = (sbyte)h.DeltaQYDc;
        pic.delta_q_uv_dc = (sbyte)h.DeltaQUvDc;
        pic.delta_q_uv_ac = (sbyte)h.DeltaQUvAc;
        pic.tile_cols_log2 = (byte)h.TileColsLog2;
        pic.tile_rows_log2 = (byte)h.TileRowsLog2;
        pic.pColorConfig = &color;
        pic.pLoopFilter = &lf;
        pic.pSegmentation = &seg;

        var vp9Pic = VkVideoDecodeVP9PictureInfoKHR.Init();
        vp9Pic.pStdPictureInfo = &pic;
        var used = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            if (h.FrameIsIntra)
            {
                vp9Pic.referenceNameSlotIndices[i] = -1;
                continue;
            }

            var r = _st.Refs[h.RefFrameIdx[i]]!;
            vp9Pic.referenceNameSlotIndices[i] = r.DpbSlot;
            var at = begin.IndexOf(r);
            if (!used.Contains(at))
            {
                used.Add(at);
            }
        }

        vp9Pic.uncompressedHeaderOffset = 0;
        vp9Pic.compressedHeaderOffset = (uint)h.UncompressedSize;
        vp9Pic.tilesOffset = (uint)(h.UncompressedSize + h.HeaderSizeInBytes);

        var decodeSlots = stackalloc VkVideoReferenceSlotInfoKHR[used.Count + 1];
        for (var i = 0; i < used.Count; i++)
        {
            decodeSlots[i] = beginSlots[used[i]];
        }

        var isRef = h.RefreshFrameFlags != 0;
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
        {
            Trace($"vp9 frame {_frames}: type {h.FrameType} show {h.ShowFrame} intra_only {h.IntraOnly} refresh {h.RefreshFrameFlags:x2} refidx {string.Join(",", h.RefFrameIdx)} bias {bias:x} slot {slot} refs {nRefs} q {h.BaseQIdx} hdr {h.UncompressedSize}+{h.HeaderSizeInBytes} of {frame.Length} tiles {h.TileColsLog2}/{h.TileRowsLog2} ctx {h.FrameContextIdx}/{h.ResetFrameContext} prevmvs {h.UsePrevFrameMvs}");
        }

        try
        {
            RunDecode(&vp9Pic, padded, slot, isRef, decodeSlots, used.Count, beginSlots, nRefs, null);
        }
        catch (MediaException ex) when (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
        {
            throw new MediaException($"{ex.Message} [frame {_frames}: type {h.FrameType}, show {h.ShowFrame}, refresh {h.RefreshFrameFlags:x2}, slot {slot}, refs {nRefs}, {h.Width}x{h.Height}]", ex);
        }

        var nr = new Vp9Ref { DpbSlot = slot, Width = h.Width, Height = h.Height };
        if (!h.ShowFrame && isRef)
        {
            nr.Nv12 = new byte[_codedW * _codedH * 3 / 2 * BytesPerSample];
            new ReadOnlySpan<byte>(_readbackMap, nr.Nv12.Length).CopyTo(nr.Nv12);
        }

        if (h.ShowFrame)
        {
            var f = VideoFrame.Rent(h.Width, h.Height, _pts, _duration);
            YuvConvert.ToBgra(_readbackMap, _bitDepth, _codedW, _codedH, 0, 0, h.Width, h.Height, f.Writable, YuvColor.FromVp9(_colorSpace, _fullRange, h.Height));
            _reorder.Enqueue(f, _pts.Ticks);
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
        _frames++;
    }

    private void ShowExisting(Vp9FrameHeader h)
    {
        var rf = _st.Refs[h.FrameToShow] ?? throw new MediaException("A VP9 frame shows a reference slot that holds no picture.");
        if (rf.Nv12 is null)
        {
            throw new MediaException("A VP9 frame shows a picture that was not kept for display.");
        }

        var f = VideoFrame.Rent(rf.Width, rf.Height, _pts, _duration);
        fixed (byte* nv = rf.Nv12)
        {
            YuvConvert.ToBgra(nv, _bitDepth, rf.Width, rf.Height, 0, 0, rf.Width, rf.Height, f.Writable, YuvColor.FromVp9(_colorSpace, _fullRange, rf.Height));
        }

        _reorder.Enqueue(f, _pts.Ticks);
    }
}
