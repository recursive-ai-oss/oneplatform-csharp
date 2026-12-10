using System.Linq;
using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes H.264 with the graphics driver's Vulkan Video decode queue (Vulkan specification, "Video Decode Operations" and
/// "H.264 Decode Operations"): 8-bit 4:2:0 frame pictures. The application keeps the decoded picture buffer, so
/// <see cref="H264Dpb"/> does the picture order and reference marking and this class hands the result to the driver.
/// </summary>
internal sealed unsafe class VulkanH264Decoder : VulkanDecoderBase
{
    private readonly int _lengthSize;
    private readonly Dictionary<int, H264Sps> _sps = [];
    private readonly Dictionary<int, H264Pps> _pps = [];
    private readonly H264Dpb _dpb = new();
    private long _frames;

    protected override string CodecExtension => Vk.VK_KHR_VIDEO_DECODE_H264_EXTENSION_NAME;

    protected override string CodecLabel => "H.264";

    protected override void InitProfile()
    {
        var hp = (VkVideoDecodeH264ProfileInfoKHR*)_codecProfile;
        *hp = VkVideoDecodeH264ProfileInfoKHR.Init();
        hp->stdProfileIdc = Vk.STD_VIDEO_H264_PROFILE_IDC_HIGH;
        hp->pictureLayout = 0;   // VK_VIDEO_DECODE_H264_PICTURE_LAYOUT_PROGRESSIVE_KHR
        _profile->videoCodecOperation = (int)Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H264_BIT_KHR;
        _profile->pNext = hp;
        var cp = (VkVideoDecodeH264CapabilitiesKHR*)_codecCaps;
        *cp = VkVideoDecodeH264CapabilitiesKHR.Init();
    }

    public VulkanH264Decoder(string codecName, ReadOnlyMemory<byte> avcC)
        : base(codecName, VulkanVideo.Pick(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H264_BIT_KHR, codecName, "H.264", "h264", out var api), api)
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

        try
        {
            CreateDevice();
            if (_sps.Count > 0)
            {
                var first = _sps.Values.First();
                CheckSupported(first);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool Supported => VulkanVideo.Devices(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H264_BIT_KHR).Count > 0;

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        var nals = H264Nal.Split(sample, _lengthSize);
        var slices = new List<(int Start, int Length)>();
        foreach (var (start, length) in nals)
        {
            var type = sample[start] & 31;
            switch (type)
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

        var h = H264SliceHeader.Parse(sample.Slice(slices[0].Start, slices[0].Length), id => _pps.GetValueOrDefault(id), id => _sps.GetValueOrDefault(id));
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
        EnsureSession(sps.CodedWidth, sps.CodedHeight, Math.Max(sps.MaxNumRefFrames, 1) + 1);
        _reorderDepth = sps.ReorderDepth;
        if (h.IsIdr)
        {
            _dpb.Reset();
            Array.Clear(_slotBusy);
        }

        var (top, bottom) = _dpb.ComputePoc(h, sps, out var frameNumOffset);
        var slot = FreeSlot();
        VideoFrame frame;
        try
        {
            frame = DecodePicture(sample, slices, h, sps, pps, slot, top, bottom, pts, duration);
        }
        catch (MediaException ex) when (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
        {
            throw new MediaException($"{ex.Message} [picture {_frames}: frame_num {h.FrameNum}, type {h.SliceType}, idr {h.IsIdr}, ref_idc {h.NalRefIdc}, poc {top}/{bottom}, slot {slot}, refs {_dpb.Refs.Count}, slices {slices.Count}, coincide {_coincide}, {sps.CodedWidth}x{sps.CodedHeight} profile {sps.ProfileIdc} level {sps.LevelIdc} refframes {sps.MaxNumRefFrames}]", ex);
        }

        foreach (var freed in _dpb.Mark(h, sps, slot, top, bottom, frameNumOffset))
        {
            _slotBusy[freed] = false;
        }

        _slotBusy[slot] = h.NalRefIdc != 0 && _dpb.Refs.Exists(r => r.Slot == slot);
        _reorder.Enqueue(frame, pts.Ticks);
        _frames++;
    }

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
                    if (!_sps.TryGetValue(s.Id, out var old) || !old.Raw.AsSpan().SequenceEqual(s.Raw))
                    {
                        _sps[s.Id] = s;
                        _paramsDirty = true;
                    }

                    break;
                }

                case 8:
                {
                    var p = H264Pps.Parse(nal, id => _sps.GetValueOrDefault(id));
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
            throw new MediaException("The H.264 parameter sets are damaged: " + ex.Message, ex);
        }
    }

    private void CheckSupported(H264Sps sps)
    {
        if (sps.ChromaFormatIdc != 1 || sps.BitDepthLuma != 8 || sps.BitDepthChroma != 8)
        {
            throw new MediaUnsupportedException(_codec, $"The H.264 stream is {sps.BitDepthLuma}-bit with chroma format {sps.ChromaFormatIdc}; only 8-bit 4:2:0 is decoded.");
        }
    }


    private static int LevelEnum(int levelIdc) => levelIdc switch
    {
        <= 10 => 0, 11 => 1, 12 => 2, 13 => 3, 20 => 4, 21 => 5, 22 => 6, 30 => 7, 31 => 8, 32 => 9,
        40 => 10, 41 => 11, 42 => 12, 50 => 13, 51 => 14, 52 => 15, 60 => 16, 61 => 17, _ => 18,
    };

    protected override void CreateParameters()
    {
        if (_params != 0)
        {
            _api.vkDeviceWaitIdle(_device);
            _api.vkDestroyVideoSessionParametersKHR(_device, _params, null);
            _params = 0;
        }

        var spsList = _sps.Values.ToList();
        var ppsList = _pps.Values.Where(p => _sps.ContainsKey(p.SpsId)).ToList();
        var sps = new StdVideoH264SequenceParameterSet[spsList.Count];
        var spsLists = new StdVideoH264ScalingLists[spsList.Count];
        var offsets = new nint[spsList.Count];
        var pps = new StdVideoH264PictureParameterSet[ppsList.Count];
        var ppsLists = new StdVideoH264ScalingLists[ppsList.Count];
        try
        {
            fixed (StdVideoH264ScalingLists* psl = spsLists)
            fixed (StdVideoH264ScalingLists* ppl = ppsLists)
            {
                for (var i = 0; i < spsList.Count; i++)
                {
                    var s = spsList[i];
                    var d = new StdVideoH264SequenceParameterSet();
                    d.flags.constraint_set0_flag = (s.ConstraintFlags & 0x80) != 0;
                    d.flags.constraint_set1_flag = (s.ConstraintFlags & 0x40) != 0;
                    d.flags.constraint_set2_flag = (s.ConstraintFlags & 0x20) != 0;
                    d.flags.constraint_set3_flag = (s.ConstraintFlags & 0x10) != 0;
                    d.flags.constraint_set4_flag = (s.ConstraintFlags & 0x08) != 0;
                    d.flags.constraint_set5_flag = (s.ConstraintFlags & 0x04) != 0;
                    d.flags.direct_8x8_inference_flag = s.Direct8x8;
                    d.flags.mb_adaptive_frame_field_flag = s.Mbaff;
                    d.flags.frame_mbs_only_flag = s.FrameMbsOnly;
                    d.flags.delta_pic_order_always_zero_flag = s.DeltaPicOrderAlwaysZero;
                    d.flags.separate_colour_plane_flag = s.SeparateColourPlane;
                    d.flags.gaps_in_frame_num_value_allowed_flag = s.GapsAllowed;
                    d.flags.qpprime_y_zero_transform_bypass_flag = s.QpprimeBypass;
                    d.flags.frame_cropping_flag = s.Cropping;
                    d.flags.seq_scaling_matrix_present_flag = s.ScalingMatrixPresent;
                    d.profile_idc = s.ProfileIdc;
                    d.level_idc = LevelEnum(s.LevelIdc);
                    d.chroma_format_idc = s.ChromaFormatIdc;
                    d.seq_parameter_set_id = (byte)s.Id;
                    d.bit_depth_luma_minus8 = (byte)(s.BitDepthLuma - 8);
                    d.bit_depth_chroma_minus8 = (byte)(s.BitDepthChroma - 8);
                    d.log2_max_frame_num_minus4 = (byte)(s.Log2MaxFrameNum - 4);
                    d.pic_order_cnt_type = s.PocType;
                    d.offset_for_non_ref_pic = s.OffsetForNonRefPic;
                    d.offset_for_top_to_bottom_field = s.OffsetForTopToBottom;
                    d.log2_max_pic_order_cnt_lsb_minus4 = (byte)Math.Max(s.Log2MaxPocLsb - 4, 0);
                    d.num_ref_frames_in_pic_order_cnt_cycle = (byte)s.OffsetForRefFrame.Length;
                    d.max_num_ref_frames = (byte)s.MaxNumRefFrames;
                    d.pic_width_in_mbs_minus1 = (uint)(s.WidthMbs - 1);
                    d.pic_height_in_map_units_minus1 = (uint)(s.HeightMapUnits - 1);
                    d.frame_crop_left_offset = (uint)s.CropLeft;
                    d.frame_crop_right_offset = (uint)s.CropRight;
                    d.frame_crop_top_offset = (uint)s.CropTop;
                    d.frame_crop_bottom_offset = (uint)s.CropBottom;
                    if (s.OffsetForRefFrame.Length > 0)
                    {
                        var mem = (int*)NativeMemory.Alloc((nuint)(s.OffsetForRefFrame.Length * 4));
                        offsets[i] = (nint)mem;
                        for (var k = 0; k < s.OffsetForRefFrame.Length; k++)
                        {
                            mem[k] = s.OffsetForRefFrame[k];
                        }

                        d.pOffsetForRefFrame = mem;
                    }

                    if (s.ScalingMatrixPresent)
                    {
                        FillLists(&psl[i], s.ScalingPresentMask, s.ScalingUseDefaultMask, s.ScalingList4x4, s.ScalingList8x8);
                        d.pScalingLists = &psl[i];
                    }

                    sps[i] = d;
                }

                for (var i = 0; i < ppsList.Count; i++)
                {
                    var p = ppsList[i];
                    var d = new StdVideoH264PictureParameterSet();
                    d.flags.transform_8x8_mode_flag = p.Transform8x8;
                    d.flags.redundant_pic_cnt_present_flag = p.RedundantPicCntPresent;
                    d.flags.constrained_intra_pred_flag = p.ConstrainedIntraPred;
                    d.flags.deblocking_filter_control_present_flag = p.DeblockingFilterControlPresent;
                    d.flags.weighted_pred_flag = p.WeightedPred;
                    d.flags.bottom_field_pic_order_in_frame_present_flag = p.BottomFieldPicOrderInFramePresent;
                    d.flags.entropy_coding_mode_flag = p.EntropyCoding;
                    d.flags.pic_scaling_matrix_present_flag = p.ScalingMatrixPresent;
                    d.seq_parameter_set_id = (byte)p.SpsId;
                    d.pic_parameter_set_id = (byte)p.Id;
                    d.num_ref_idx_l0_default_active_minus1 = (byte)(p.NumRefIdxL0Default - 1);
                    d.num_ref_idx_l1_default_active_minus1 = (byte)(p.NumRefIdxL1Default - 1);
                    d.weighted_bipred_idc = p.WeightedBipredIdc;
                    d.pic_init_qp_minus26 = (sbyte)p.PicInitQpMinus26;
                    d.pic_init_qs_minus26 = (sbyte)p.PicInitQsMinus26;
                    d.chroma_qp_index_offset = (sbyte)p.ChromaQpIndexOffset;
                    d.second_chroma_qp_index_offset = (sbyte)p.SecondChromaQpIndexOffset;
                    if (p.ScalingMatrixPresent)
                    {
                        FillLists(&ppl[i], p.ScalingPresentMask, p.ScalingUseDefaultMask, p.ScalingList4x4, p.ScalingList8x8);
                        d.pScalingLists = &ppl[i];
                    }

                    pps[i] = d;
                }

                fixed (StdVideoH264SequenceParameterSet* psps = sps)
                fixed (StdVideoH264PictureParameterSet* ppps = pps)
                {
                    var add = VkVideoDecodeH264SessionParametersAddInfoKHR.Init();
                    add.stdSPSCount = (uint)sps.Length;
                    add.pStdSPSs = psps;
                    add.stdPPSCount = (uint)pps.Length;
                    add.pStdPPSs = ppps;
                    var h = VkVideoDecodeH264SessionParametersCreateInfoKHR.Init();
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
            }
        }
        finally
        {
            foreach (var o in offsets)
            {
                if (o != 0)
                {
                    NativeMemory.Free((void*)o);
                }
            }
        }

        _paramsDirty = false;
    }

    private static void FillLists(StdVideoH264ScalingLists* dst, ushort present, ushort useDefault, byte[] l4, byte[] l8)
    {
        *dst = default;
        dst->scaling_list_present_mask = present;
        dst->use_default_scaling_matrix_mask = useDefault;
        for (var i = 0; i < 6 * 16; i++)
        {
            dst->ScalingList4x4[i] = l4[i];
        }

        for (var i = 0; i < 6 * 64; i++)
        {
            dst->ScalingList8x8[i] = l8[i];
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
        var drop = _dpb.Refs.Count > 0 ? _dpb.Refs[0] : null;
        if (drop is not null)
        {
            _dpb.Refs.Remove(drop);
            _slotBusy[drop.Slot] = false;
            return drop.Slot;
        }

        throw new MediaException("The decoded picture buffer is full.");
    }

    private VideoFrame DecodePicture(ReadOnlySpan<byte> sample, List<(int Start, int Length)> slices, H264SliceHeader h, H264Sps sps, H264Pps pps,
        int slot, int pocTop, int pocBottom, TimeSpan pts, TimeSpan duration)
    {
        // Bitstream: each slice NAL unit behind a start code, the buffer padded to the device's size alignment with zeros.
        long need = 0;
        foreach (var (_, length) in slices)
        {
            need += length + 4;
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
            offsets[i] = (uint)o;
            _bitstreamMap[o] = 0;
            _bitstreamMap[o + 1] = 0;
            _bitstreamMap[o + 2] = 0;
            _bitstreamMap[o + 3] = 1;
            sample.Slice(slices[i].Start, slices[i].Length).CopyTo(new Span<byte>(_bitstreamMap + o + 4, slices[i].Length));
            o += slices[i].Length + 4;
        }

        new Span<byte>(_bitstreamMap + o, (int)(padded - o)).Clear();

        var isRef = h.NalRefIdc != 0;
        var refs = _dpb.Refs;
        var nRefs = refs.Count;
        var refRes = stackalloc VkVideoPictureResourceInfoKHR[nRefs + 2];
        var refSlots = stackalloc VkVideoReferenceSlotInfoKHR[nRefs + 2];
        var dpbInfo = stackalloc VkVideoDecodeH264DpbSlotInfoKHR[nRefs + 2];
        var stdRef = stackalloc StdVideoDecodeH264ReferenceInfo[nRefs + 2];
        var codedExtent = new VkExtent2D { width = (uint)_codedW, height = (uint)_codedH };

        for (var i = 0; i < nRefs; i++)
        {
            var r = refs[i];
            refRes[i] = VkVideoPictureResourceInfoKHR.Init();
            refRes[i].codedExtent = codedExtent;
            refRes[i].imageViewBinding = _view[r.Slot];
            stdRef[i] = default;
            stdRef[i].flags.used_for_long_term_reference = r.IsLong;
            stdRef[i].FrameNum = (ushort)(r.IsLong ? r.LongTermIdx : r.FrameNum);
            stdRef[i].PicOrderCnt[0] = r.PocTop;
            stdRef[i].PicOrderCnt[1] = r.PocBottom;
            dpbInfo[i] = VkVideoDecodeH264DpbSlotInfoKHR.Init();
            dpbInfo[i].pStdReferenceInfo = &stdRef[i];
            refSlots[i] = VkVideoReferenceSlotInfoKHR.Init();
            refSlots[i].pNext = &dpbInfo[i];
            refSlots[i].slotIndex = r.Slot;
            refSlots[i].pPictureResource = &refRes[i];
        }

        var curStd = new StdVideoDecodeH264ReferenceInfo();
        curStd.flags.used_for_long_term_reference = h.IsIdr && h.LongTermReference;
        curStd.FrameNum = (ushort)h.FrameNum;
        curStd.PicOrderCnt[0] = pocTop;
        curStd.PicOrderCnt[1] = pocBottom;
        var curDpb = VkVideoDecodeH264DpbSlotInfoKHR.Init();
        curDpb.pStdReferenceInfo = &curStd;

        var pic = new StdVideoDecodeH264PictureInfo();
        pic.flags.is_intra = h.IsIntra;
        pic.flags.IdrPicFlag = h.IsIdr;
        pic.flags.is_reference = isRef;
        pic.seq_parameter_set_id = (byte)sps.Id;
        pic.pic_parameter_set_id = (byte)pps.Id;
        pic.frame_num = (ushort)h.FrameNum;
        pic.idr_pic_id = (ushort)h.IdrPicId;
        pic.PicOrderCnt[0] = pocTop;
        pic.PicOrderCnt[1] = pocBottom;
        var h264Pic = VkVideoDecodeH264PictureInfoKHR.Init();
        h264Pic.pStdPictureInfo = &pic;
        h264Pic.sliceCount = (uint)slices.Count;
        h264Pic.pSliceOffsets = offsets;

        RunDecode(&h264Pic, padded, slot, isRef, refSlots, nRefs, &curDpb);

        var f = VideoFrame.Rent(sps.Width, sps.Height, pts, duration);
        YuvConvert.Nv12ToBgra(_readbackMap, _codedW, _codedH, sps.CropX, sps.CropY, sps.Width, sps.Height, f.Writable, sps.Height >= 720);
        return f;
    }

}

internal static unsafe class YuvConvert
{
    /// <summary>Converts a two-plane 8-bit 4:2:0 picture (luma, then interleaved Cb/Cr) in limited range to opaque BGRA, cropping to the visible rectangle.</summary>
    public static void Nv12ToBgra(byte* nv12, int codedW, int codedH, int cropX, int cropY, int w, int h, Span<byte> bgra, bool bt709)
    {
        var luma = nv12;
        var chroma = nv12 + codedW * codedH;
        int rv = bt709 ? 459 : 409, gu = bt709 ? 55 : 100, gv = bt709 ? 136 : 208, bu = bt709 ? 541 : 516;
        for (var y = 0; y < h; y++)
        {
            var sy = y + cropY;
            var yRow = luma + sy * codedW;
            var cRow = chroma + (sy >> 1) * codedW;
            var o = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var sx = x + cropX;
                var c = 298 * (yRow[sx] - 16) + 128;
                var cb = cRow[(sx & ~1)] - 128;
                var cr = cRow[(sx & ~1) + 1] - 128;
                bgra[o] = Clamp((c + bu * cb) >> 8);
                bgra[o + 1] = Clamp((c - gu * cb - gv * cr) >> 8);
                bgra[o + 2] = Clamp((c + rv * cr) >> 8);
                bgra[o + 3] = 255;
                o += 4;
            }
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
