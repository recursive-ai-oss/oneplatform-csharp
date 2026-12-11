using System.Linq;
using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes H.265 (HEVC) with the graphics driver's Vulkan Video decode queue (Vulkan specification, "H.265 Decode Operations"):
/// 8-bit 4:2:0 pictures. <see cref="H265Dpb"/> does the picture order and reference picture sets; this class hands the result to the driver.
/// </summary>
internal sealed unsafe class VulkanH265Decoder : VulkanDecoderBase
{
    private readonly int _lengthSize;
    private readonly Dictionary<int, H265Vps> _vps = [];
    private readonly Dictionary<int, H265Sps> _sps = [];
    private readonly Dictionary<int, H265Pps> _pps = [];
    private readonly H265Dpb _dpb = new();
    private long _frames;

    protected override string CodecExtension => Vk.VK_KHR_VIDEO_DECODE_H265_EXTENSION_NAME;

    protected override string CodecLabel => "H.265";

    protected override void InitProfile()
    {
        var hp = (VkVideoDecodeH265ProfileInfoKHR*)_codecProfile;
        *hp = VkVideoDecodeH265ProfileInfoKHR.Init();
        hp->stdProfileIdc = _bitDepth > 8 ? Vk.STD_VIDEO_H265_PROFILE_IDC_MAIN_10 : Vk.STD_VIDEO_H265_PROFILE_IDC_MAIN;
        _profile->videoCodecOperation = (int)Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H265_BIT_KHR;
        _profile->pNext = hp;
        var cp = (VkVideoDecodeH265CapabilitiesKHR*)_codecCaps;
        *cp = VkVideoDecodeH265CapabilitiesKHR.Init();
    }

    public VulkanH265Decoder(string codecName, ReadOnlyMemory<byte> hvcC)
        : base(codecName, VulkanVideo.Pick(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H265_BIT_KHR, codecName, "H.265", "h265", out var api), api)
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
            _lengthSize = 0;   // Annex B: parameter sets travel in the stream
        }

        try
        {
            CreateDevice();
            foreach (var s in _sps.Values)
            {
                CheckSupported(s);
                break;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool Supported => VulkanVideo.Devices(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H265_BIT_KHR).Count > 0;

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
                case 32:
                {
                    var v = H265Vps.Parse(nal);
                    if (!_vps.TryGetValue(v.Id, out var old) || !old.Raw.AsSpan().SequenceEqual(v.Raw))
                    {
                        _vps[v.Id] = v;
                        _paramsDirty = true;
                    }

                    break;
                }

                case 33:
                {
                    var s = H265Sps.Parse(nal);
                    if (!_sps.TryGetValue(s.Id, out var old) || !old.Raw.AsSpan().SequenceEqual(s.Raw))
                    {
                        _sps[s.Id] = s;
                        _paramsDirty = true;
                    }

                    break;
                }

                case 34:
                {
                    var p = H265Pps.Parse(nal);
                    if (!_pps.TryGetValue(p.Id, out var old) || !old.Raw.AsSpan().SequenceEqual(p.Raw))
                    {
                        _pps[p.Id] = p;
                        _paramsDirty = true;
                    }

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

        _bitDepth = sps.BitDepthLuma;
    }

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        var nals = H264Nal.Split(sample, _lengthSize);
        var slices = new List<(int Start, int Length)>();
        foreach (var (start, length) in nals)
        {
            if (length < 3)
            {
                continue;
            }

            var type = (sample[start] >> 1) & 63;
            switch (type)
            {
                case 32 or 33 or 34:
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

        H265SliceHeader h;
        try
        {
            h = H265SliceHeader.Parse(sample.Slice(slices[0].Start, slices[0].Length), id => _pps.GetValueOrDefault(id), id => _sps.GetValueOrDefault(id));
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The H.265 slice header is damaged: " + ex.Message, ex);
        }

        if (!h.FirstSliceSegment)
        {
            return;
        }

        var pps = _pps[h.PpsId];
        var sps = _sps[pps.SpsId];
        CheckSupported(sps);
        if (!_vps.ContainsKey(sps.VpsId))
        {
            // A stream without a VPS (allowed in practice): the SPS carries the same limits.
            _vps[sps.VpsId] = new H265Vps { Id = sps.VpsId, MaxSubLayersMinus1 = sps.MaxSubLayersMinus1, TemporalIdNesting = sps.TemporalIdNesting, Ptl = sps.Ptl, SubLayerOrderingInfoPresent = sps.SubLayerOrderingInfoPresent, MaxDecPicBufferingMinus1 = sps.MaxDecPicBufferingMinus1, MaxNumReorder = sps.MaxNumReorder, MaxLatencyIncreasePlus1 = sps.MaxLatencyIncreasePlus1 };
            _paramsDirty = true;
        }

        EnsureSession(sps.CodedWidth, sps.CodedHeight, Math.Max(sps.DpbSize, 2) + 1);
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

        var fallback = _dpb.Refs.Count > 0 ? _dpb.Refs[0] : null;
        if (fallback is null && !h.IsIrap)
        {
            return;   // nothing to predict from
        }

        var slot = FreeSlot();
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
        {
            Trace($"h265 pic {_frames}: nal {h.NalType} tid {h.TemporalId} poc {poc} slot {slot} refs {string.Join(",", _dpb.Refs.Select(r => r.Poc + "@" + r.Slot))} before {rps.StCurrBefore.Count} after {rps.StCurrAfter.Count} slices {slices.Count} bytes {Convert.ToHexString(sample.Slice(slices[0].Start, Math.Min(12, slices[0].Length)))} stbits {h.NumBitsForStRps}");
        }

        VideoFrame frame;
        try
        {
            frame = DecodePicture(sample, slices, h, sps, pps, slot, poc, rps, fallback, pts, duration);
        }
        catch (MediaException ex) when (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
        {
            throw new MediaException($"{ex.Message} [picture {_frames}: nal {h.NalType}, poc {poc}, slot {slot}, refs {_dpb.Refs.Count}, slices {slices.Count}, coincide {_coincide}, {sps.CodedWidth}x{sps.CodedHeight} profile {sps.Ptl.ProfileIdc} level {sps.Ptl.LevelIdc} dpb {sps.DpbSize}]", ex);
        }

        _dpb.Refs.Add(new H265RefPic { Slot = slot, Poc = poc });
        _slotBusy[slot] = true;
        _frames++;
        if (h.PicOutput)
        {
            _reorder.Enqueue(frame, pts.Ticks);
        }
        else
        {
            frame.Dispose();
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

    private VideoFrame DecodePicture(ReadOnlySpan<byte> sample, List<(int Start, int Length)> slices, H265SliceHeader h, H265Sps sps, H265Pps pps,
        int slot, int poc, H265Rps rps, H265RefPic? fallback, TimeSpan pts, TimeSpan duration)
    {
        long need = 0;
        foreach (var (_, length) in slices)
        {
            need += length + 3;
        }

        var padded = (need + (long)_bitAlignSize - 1) / (long)_bitAlignSize * (long)_bitAlignSize;
        if (padded > _bitstreamSize)
        {
            _api.vkDeviceWaitIdle(_device);
            GrowBitstream(Math.Max(padded, _bitstreamSize * 2));
        }

        var offsets = stackalloc uint[slices.Count];
        long o = 0;
        for (var i = 0; i < slices.Count; i++)
        {
            // The driver skips a three-byte start code and the two-byte NAL header when it reads the slice header itself.
            offsets[i] = (uint)o;
            _bitstreamMap[o] = 0;
            _bitstreamMap[o + 1] = 0;
            _bitstreamMap[o + 2] = 1;
            sample.Slice(slices[i].Start, slices[i].Length).CopyTo(new Span<byte>(_bitstreamMap + o + 3, slices[i].Length));
            o += slices[i].Length + 3;
        }

        new Span<byte>(_bitstreamMap + o, (int)(padded - o)).Clear();

        // Every picture the buffer holds is named when coding begins; the decode call lists the ones this picture refers to.
        var refs = _dpb.Refs;
        var nRefs = refs.Count;
        var codedExtent = new VkExtent2D { width = (uint)_codedW, height = (uint)_codedH };
        var refRes = stackalloc VkVideoPictureResourceInfoKHR[nRefs + 1];
        var beginSlots = stackalloc VkVideoReferenceSlotInfoKHR[nRefs + 2];
        var dpbInfo = stackalloc VkVideoDecodeH265DpbSlotInfoKHR[nRefs + 1];
        var stdRef = stackalloc StdVideoDecodeH265ReferenceInfo[nRefs + 1];
        for (var i = 0; i < nRefs; i++)
        {
            var r = refs[i];
            refRes[i] = VkVideoPictureResourceInfoKHR.Init();
            refRes[i].codedExtent = codedExtent;
            refRes[i].imageViewBinding = _view[r.Slot];
            stdRef[i] = default;
            stdRef[i].flags.used_for_long_term_reference = r.IsLong;
            stdRef[i].PicOrderCntVal = r.Poc;
            dpbInfo[i] = VkVideoDecodeH265DpbSlotInfoKHR.Init();
            dpbInfo[i].pStdReferenceInfo = &stdRef[i];
            beginSlots[i] = VkVideoReferenceSlotInfoKHR.Init();
            beginSlots[i].pNext = &dpbInfo[i];
            beginSlots[i].slotIndex = r.Slot;
            beginSlots[i].pPictureResource = &refRes[i];
        }

        var pic = new StdVideoDecodeH265PictureInfo();
        pic.flags.IrapPicFlag = h.IsIrap;
        pic.flags.IdrPicFlag = h.IsIdr;
        pic.flags.IsReference = true;
        pic.flags.short_term_ref_pic_set_sps_flag = h.ShortTermRpsFromSps;
        pic.sps_video_parameter_set_id = (byte)sps.VpsId;
        pic.pps_seq_parameter_set_id = (byte)sps.Id;
        pic.pps_pic_parameter_set_id = (byte)pps.Id;
        pic.PicOrderCntVal = poc;
        pic.NumBitsForSTRefPicSetInSlice = (ushort)h.NumBitsForStRps;
        if (h.StRps is { Inter: true } inter && !h.ShortTermRpsFromSps)
        {
            var idx = sps.StRps.Count - (inter.DeltaIdxMinus1 + 1);
            pic.NumDeltaPocsOfRefRpsIdx = (byte)(idx >= 0 && idx < sps.StRps.Count ? sps.StRps[idx].NumDeltaPocs : 0);
        }

        for (var i = 0; i < 8; i++)
        {
            pic.RefPicSetStCurrBefore[i] = 0xFF;
            pic.RefPicSetStCurrAfter[i] = 0xFF;
            pic.RefPicSetLtCurr[i] = 0xFF;
        }

        // The decode call lists each picture once, whichever sets name it.
        var used = new List<int>();
        void Name(List<H265RefPic?> list, byte* dst)
        {
            for (var i = 0; i < list.Count && i < 8; i++)
            {
                var r = list[i] ?? fallback;
                if (r is null)
                {
                    continue;
                }

                dst[i] = (byte)r.Slot;
                var at = refs.IndexOf(r);
                if (at >= 0 && !used.Contains(at))
                {
                    used.Add(at);
                }
            }
        }

        Name(rps.StCurrBefore, pic.RefPicSetStCurrBefore);
        Name(rps.StCurrAfter, pic.RefPicSetStCurrAfter);
        Name(rps.LtCurr, pic.RefPicSetLtCurr);
        var decodeSlots = stackalloc VkVideoReferenceSlotInfoKHR[used.Count + 1];
        for (var i = 0; i < used.Count; i++)
        {
            decodeSlots[i] = beginSlots[used[i]];
        }

        var curStd = new StdVideoDecodeH265ReferenceInfo();
        curStd.PicOrderCntVal = poc;
        var curDpb = VkVideoDecodeH265DpbSlotInfoKHR.Init();
        curDpb.pStdReferenceInfo = &curStd;
        var h265Pic = VkVideoDecodeH265PictureInfoKHR.Init();
        h265Pic.pStdPictureInfo = &pic;
        h265Pic.sliceSegmentCount = (uint)slices.Count;
        h265Pic.pSliceSegmentOffsets = offsets;

        RunDecode(&h265Pic, padded, slot, true, decodeSlots, used.Count, beginSlots, nRefs, &curDpb);

        var w = sps.CropWidth;
        var ht = sps.CropHeight;
        var f = VideoFrame.Rent(w, ht, pts, duration);
        YuvConvert.ToBgra(_readbackMap, _bitDepth, _codedW, _codedH, sps.CropX, sps.CropY, w, ht, f.Writable, YuvColor.FromMatrixCoefficients(sps.MatrixCoefficients, sps.FullRange, ht));
        return f;
    }

    // Session parameters: the stream's VPS, SPS and PPS as the driver's structures, with their arrays in native memory freed afterwards.
    protected override void CreateParameters()
    {
        if (_params != 0)
        {
            _api.vkDeviceWaitIdle(_device);
            _api.vkDestroyVideoSessionParametersKHR(_device, _params, null);
            _params = 0;
        }

        var arena = new List<nint>();
        T* Alloc<T>(int n = 1) where T : unmanaged
        {
            var p = (T*)NativeMemory.AllocZeroed((nuint)(Math.Max(n, 1) * sizeof(T)));
            arena.Add((nint)p);
            return p;
        }

        try
        {
            var vpsList = _vps.Values.ToList();
            var spsList = _sps.Values.ToList();
            var ppsList = _pps.Values.Where(p => _sps.ContainsKey(p.SpsId)).ToList();
            var vps = Alloc<StdVideoH265VideoParameterSet>(vpsList.Count);
            var sps = Alloc<StdVideoH265SequenceParameterSet>(spsList.Count);
            var pps = Alloc<StdVideoH265PictureParameterSet>(ppsList.Count);

            for (var i = 0; i < vpsList.Count; i++)
            {
                var v = vpsList[i];
                vps[i].flags.vps_temporal_id_nesting_flag = v.TemporalIdNesting;
                vps[i].flags.vps_sub_layer_ordering_info_present_flag = v.SubLayerOrderingInfoPresent;
                vps[i].vps_video_parameter_set_id = (byte)v.Id;
                vps[i].vps_max_sub_layers_minus1 = (byte)v.MaxSubLayersMinus1;
                vps[i].pProfileTierLevel = Ptl(v.Ptl, Alloc<StdVideoH265ProfileTierLevel>());
                vps[i].pDecPicBufMgr = DecPicBuf(v.MaxDecPicBufferingMinus1, v.MaxNumReorder, v.MaxLatencyIncreasePlus1, Alloc<StdVideoH265DecPicBufMgr>());
            }

            for (var i = 0; i < spsList.Count; i++)
            {
                var s = spsList[i];
                ref var d = ref sps[i];
                d.flags.sps_temporal_id_nesting_flag = s.TemporalIdNesting;
                d.flags.separate_colour_plane_flag = s.SeparateColourPlane;
                d.flags.conformance_window_flag = s.ConformanceWindow;
                d.flags.sps_sub_layer_ordering_info_present_flag = s.SubLayerOrderingInfoPresent;
                d.flags.scaling_list_enabled_flag = s.ScalingListEnabled;
                d.flags.sps_scaling_list_data_present_flag = s.ScalingListDataPresent;
                d.flags.amp_enabled_flag = s.Amp;
                d.flags.sample_adaptive_offset_enabled_flag = s.Sao;
                d.flags.pcm_enabled_flag = s.Pcm;
                d.flags.pcm_loop_filter_disabled_flag = s.PcmLoopFilterDisabled;
                d.flags.long_term_ref_pics_present_flag = s.LongTermRefPicsPresent;
                d.flags.sps_temporal_mvp_enabled_flag = s.TemporalMvp;
                d.flags.strong_intra_smoothing_enabled_flag = s.StrongIntraSmoothing;
                d.chroma_format_idc = s.ChromaFormatIdc;
                d.pic_width_in_luma_samples = (uint)s.Width;
                d.pic_height_in_luma_samples = (uint)s.Height;
                d.sps_video_parameter_set_id = (byte)s.VpsId;
                d.sps_max_sub_layers_minus1 = (byte)s.MaxSubLayersMinus1;
                d.sps_seq_parameter_set_id = (byte)s.Id;
                d.bit_depth_luma_minus8 = (byte)(s.BitDepthLuma - 8);
                d.bit_depth_chroma_minus8 = (byte)(s.BitDepthChroma - 8);
                d.log2_max_pic_order_cnt_lsb_minus4 = (byte)(s.Log2MaxPocLsb - 4);
                d.log2_min_luma_coding_block_size_minus3 = (byte)(s.Log2MinCb - 3);
                d.log2_diff_max_min_luma_coding_block_size = (byte)s.Log2DiffCb;
                d.log2_min_luma_transform_block_size_minus2 = (byte)(s.Log2MinTb - 2);
                d.log2_diff_max_min_luma_transform_block_size = (byte)s.Log2DiffTb;
                d.max_transform_hierarchy_depth_inter = (byte)s.MaxTransformHierarchyDepthInter;
                d.max_transform_hierarchy_depth_intra = (byte)s.MaxTransformHierarchyDepthIntra;
                d.num_short_term_ref_pic_sets = (byte)s.StRps.Count;
                d.num_long_term_ref_pics_sps = (byte)s.LtRefPicPocLsbSps.Length;
                if (s.Pcm)
                {
                    d.pcm_sample_bit_depth_luma_minus1 = (byte)(s.PcmBitDepthLuma - 1);
                    d.pcm_sample_bit_depth_chroma_minus1 = (byte)(s.PcmBitDepthChroma - 1);
                    d.log2_min_pcm_luma_coding_block_size_minus3 = (byte)(s.Log2MinPcm - 3);
                    d.log2_diff_max_min_pcm_luma_coding_block_size = (byte)s.Log2DiffPcm;
                }

                d.conf_win_left_offset = (uint)s.ConfLeft;
                d.conf_win_right_offset = (uint)s.ConfRight;
                d.conf_win_top_offset = (uint)s.ConfTop;
                d.conf_win_bottom_offset = (uint)s.ConfBottom;
                d.pProfileTierLevel = Ptl(s.Ptl, Alloc<StdVideoH265ProfileTierLevel>());
                d.pDecPicBufMgr = DecPicBuf(s.MaxDecPicBufferingMinus1, s.MaxNumReorder, s.MaxLatencyIncreasePlus1, Alloc<StdVideoH265DecPicBufMgr>());
                if (s.ScalingLists is not null)
                {
                    d.pScalingLists = Lists(s.ScalingLists, Alloc<StdVideoH265ScalingLists>());
                }

                if (s.StRps.Count > 0)
                {
                    var rp = Alloc<StdVideoH265ShortTermRefPicSet>(s.StRps.Count);
                    for (var k = 0; k < s.StRps.Count; k++)
                    {
                        Rps(s.StRps[k], &rp[k]);
                    }

                    d.pShortTermRefPicSet = rp;
                }

                if (s.LongTermRefPicsPresent)
                {
                    var lt = Alloc<StdVideoH265LongTermRefPicsSps>();
                    for (var k = 0; k < s.LtRefPicPocLsbSps.Length; k++)
                    {
                        lt->lt_ref_pic_poc_lsb_sps[k] = (uint)s.LtRefPicPocLsbSps[k];
                        if (s.UsedByCurrPicLtSps[k])
                        {
                            lt->used_by_curr_pic_lt_sps_flag |= 1u << k;
                        }
                    }

                    d.pLongTermRefPicsSps = lt;
                }
            }

            for (var i = 0; i < ppsList.Count; i++)
            {
                var p = ppsList[i];
                ref var d = ref pps[i];
                var sp = _sps[p.SpsId];
                d.flags.dependent_slice_segments_enabled_flag = p.DependentSliceSegmentsEnabled;
                d.flags.output_flag_present_flag = p.OutputFlagPresent;
                d.flags.sign_data_hiding_enabled_flag = p.SignDataHiding;
                d.flags.cabac_init_present_flag = p.CabacInitPresent;
                d.flags.constrained_intra_pred_flag = p.ConstrainedIntraPred;
                d.flags.transform_skip_enabled_flag = p.TransformSkip;
                d.flags.cu_qp_delta_enabled_flag = p.CuQpDeltaEnabled;
                d.flags.pps_slice_chroma_qp_offsets_present_flag = p.SliceChromaQpOffsetsPresent;
                d.flags.weighted_pred_flag = p.WeightedPred;
                d.flags.weighted_bipred_flag = p.WeightedBipred;
                d.flags.transquant_bypass_enabled_flag = p.TransquantBypass;
                d.flags.tiles_enabled_flag = p.TilesEnabled;
                d.flags.entropy_coding_sync_enabled_flag = p.EntropyCodingSync;
                d.flags.uniform_spacing_flag = p.UniformSpacing;
                d.flags.loop_filter_across_tiles_enabled_flag = p.LoopFilterAcrossTiles;
                d.flags.pps_loop_filter_across_slices_enabled_flag = p.LoopFilterAcrossSlices;
                d.flags.deblocking_filter_control_present_flag = p.DeblockingControlPresent;
                d.flags.deblocking_filter_override_enabled_flag = p.DeblockingOverrideEnabled;
                d.flags.pps_deblocking_filter_disabled_flag = p.DeblockingDisabled;
                d.flags.pps_scaling_list_data_present_flag = p.ScalingListDataPresent;
                d.flags.lists_modification_present_flag = p.ListsModificationPresent;
                d.flags.slice_segment_header_extension_present_flag = p.SliceHeaderExtensionPresent;
                d.pps_pic_parameter_set_id = (byte)p.Id;
                d.pps_seq_parameter_set_id = (byte)p.SpsId;
                d.sps_video_parameter_set_id = (byte)sp.VpsId;
                d.num_extra_slice_header_bits = (byte)p.NumExtraSliceHeaderBits;
                d.num_ref_idx_l0_default_active_minus1 = (byte)p.NumRefIdxL0DefaultMinus1;
                d.num_ref_idx_l1_default_active_minus1 = (byte)p.NumRefIdxL1DefaultMinus1;
                d.init_qp_minus26 = (sbyte)p.InitQpMinus26;
                d.diff_cu_qp_delta_depth = (byte)p.DiffCuQpDeltaDepth;
                d.pps_cb_qp_offset = (sbyte)p.CbQpOffset;
                d.pps_cr_qp_offset = (sbyte)p.CrQpOffset;
                d.pps_beta_offset_div2 = (sbyte)p.BetaOffsetDiv2;
                d.pps_tc_offset_div2 = (sbyte)p.TcOffsetDiv2;
                d.log2_parallel_merge_level_minus2 = (byte)p.Log2ParallelMergeLevelMinus2;
                d.num_tile_columns_minus1 = (byte)p.NumTileColumnsMinus1;
                d.num_tile_rows_minus1 = (byte)p.NumTileRowsMinus1;
                for (var k = 0; k < 19; k++)
                {
                    d.column_width_minus1[k] = (ushort)p.ColumnWidthMinus1[k];
                }

                for (var k = 0; k < 21; k++)
                {
                    d.row_height_minus1[k] = (ushort)p.RowHeightMinus1[k];
                }

                if (p.ScalingLists is not null)
                {
                    d.pScalingLists = Lists(p.ScalingLists, Alloc<StdVideoH265ScalingLists>());
                }
                else if (sp.ScalingListEnabled && !sp.ScalingListDataPresent)
                {
                    d.pScalingLists = null;
                }
            }

            var add = VkVideoDecodeH265SessionParametersAddInfoKHR.Init();
            add.stdVPSCount = (uint)vpsList.Count;
            add.pStdVPSs = vps;
            add.stdSPSCount = (uint)spsList.Count;
            add.pStdSPSs = sps;
            add.stdPPSCount = (uint)ppsList.Count;
            add.pStdPPSs = pps;
            var h = VkVideoDecodeH265SessionParametersCreateInfoKHR.Init();
            h.maxStdVPSCount = 16;
            h.maxStdSPSCount = 32;
            h.maxStdPPSCount = 256;
            h.pParametersAddInfo = &add;
            var ci = VkVideoSessionParametersCreateInfoKHR.Init();
            ci.pNext = &h;
            ci.videoSession = _session;
            ulong prm;
            Check(_api.vkCreateVideoSessionParametersKHR(_device, &ci, null, &prm), "vkCreateVideoSessionParametersKHR");
            _params = prm;
        }
        finally
        {
            foreach (var a in arena)
            {
                NativeMemory.Free((void*)a);
            }
        }

        _paramsDirty = false;
    }

    private static StdVideoH265ProfileTierLevel* Ptl(H265ProfileTierLevel p, StdVideoH265ProfileTierLevel* d)
    {
        d->flags.general_tier_flag = p.Tier;
        d->flags.general_progressive_source_flag = p.Progressive;
        d->flags.general_interlaced_source_flag = p.Interlaced;
        d->flags.general_non_packed_constraint_flag = p.NonPacked;
        d->flags.general_frame_only_constraint_flag = p.FrameOnly;
        d->general_profile_idc = p.ProfileIdc;
        d->general_level_idc = p.LevelIdc switch
        {
            <= 30 => Vk.STD_VIDEO_H265_LEVEL_IDC_1_0, <= 60 => Vk.STD_VIDEO_H265_LEVEL_IDC_2_0, <= 63 => Vk.STD_VIDEO_H265_LEVEL_IDC_2_1,
            <= 90 => Vk.STD_VIDEO_H265_LEVEL_IDC_3_0, <= 93 => Vk.STD_VIDEO_H265_LEVEL_IDC_3_1, <= 120 => Vk.STD_VIDEO_H265_LEVEL_IDC_4_0,
            <= 123 => Vk.STD_VIDEO_H265_LEVEL_IDC_4_1, <= 150 => Vk.STD_VIDEO_H265_LEVEL_IDC_5_0, <= 153 => Vk.STD_VIDEO_H265_LEVEL_IDC_5_1,
            <= 156 => Vk.STD_VIDEO_H265_LEVEL_IDC_5_2, <= 180 => Vk.STD_VIDEO_H265_LEVEL_IDC_6_0, <= 183 => Vk.STD_VIDEO_H265_LEVEL_IDC_6_1,
            _ => Vk.STD_VIDEO_H265_LEVEL_IDC_6_2,
        };
        return d;
    }

    private static StdVideoH265DecPicBufMgr* DecPicBuf(int[] dec, int[] reorder, long[] latency, StdVideoH265DecPicBufMgr* d)
    {
        for (var i = 0; i < 7; i++)
        {
            d->max_dec_pic_buffering_minus1[i] = (byte)dec[i];
            d->max_num_reorder_pics[i] = (byte)reorder[i];
            d->max_latency_increase_plus1[i] = (uint)latency[i];
        }

        return d;
    }

    private static StdVideoH265ScalingLists* Lists(H265ScalingLists l, StdVideoH265ScalingLists* d)
    {
        for (var i = 0; i < l.L4.Length; i++)
        {
            d->ScalingList4x4[i] = l.L4[i];
        }

        for (var i = 0; i < l.L8.Length; i++)
        {
            d->ScalingList8x8[i] = l.L8[i];
            d->ScalingList16x16[i] = l.L16[i];
        }

        for (var i = 0; i < l.L32.Length; i++)
        {
            d->ScalingList32x32[i] = l.L32[i];
        }

        for (var i = 0; i < 6; i++)
        {
            d->ScalingListDCCoef16x16[i] = l.Dc16[i];
        }

        for (var i = 0; i < 2; i++)
        {
            d->ScalingListDCCoef32x32[i] = l.Dc32[i];
        }

        return d;
    }

    // Both the coded syntax and the derived pictures are given, so a driver may use either.
    private static void Rps(H265ShortTermRps s, StdVideoH265ShortTermRefPicSet* d)
    {
        d->flags.inter_ref_pic_set_prediction_flag = s.Inter;
        d->flags.delta_rps_sign = s.DeltaRpsSign;
        d->delta_idx_minus1 = (uint)s.DeltaIdxMinus1;
        d->abs_delta_rps_minus1 = (ushort)s.AbsDeltaRpsMinus1;
        d->use_delta_flag = s.UseDeltaMask;
        d->used_by_curr_pic_flag = s.UsedByCurrMask;
        d->num_negative_pics = (byte)s.NumNegative;
        d->num_positive_pics = (byte)s.NumPositive;
        var prev = 0;
        ushort used = 0;
        for (var i = 0; i < s.NumNegative; i++)
        {
            d->delta_poc_s0_minus1[i] = (ushort)(prev - s.DeltaPocS0[i] - 1);
            prev = s.DeltaPocS0[i];
            if (s.UsedS0[i])
            {
                used |= (ushort)(1 << i);
            }
        }

        d->used_by_curr_pic_s0_flag = used;
        prev = 0;
        used = 0;
        for (var i = 0; i < s.NumPositive; i++)
        {
            d->delta_poc_s1_minus1[i] = (ushort)(s.DeltaPocS1[i] - prev - 1);
            prev = s.DeltaPocS1[i];
            if (s.UsedS1[i])
            {
                used |= (ushort)(1 << i);
            }
        }

        d->used_by_curr_pic_s1_flag = used;
    }
}
