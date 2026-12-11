using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// Decodes AV1 with the graphics driver's Vulkan Video decode queue (Vulkan specification, "AV1 Decode Operations"): 8-bit 4:2:0
/// main-profile frames at the sequence's full size. The frame headers are parsed by <see cref="Av1State"/>; the driver decodes the
/// tiles. Film grain is not applied.
/// </summary>
internal sealed unsafe class VulkanAv1Decoder : VulkanDecoderBase
{
    private const int RefSlots = 8;

    private readonly Av1State _st = new();
    private long _frames;
    private TimeSpan _pts, _duration;

    protected override string CodecExtension => Vk.VK_KHR_VIDEO_DECODE_AV1_EXTENSION_NAME;

    protected override string CodecLabel => "AV1";

    protected override void InitProfile()
    {
        var hp = (VkVideoDecodeAV1ProfileInfoKHR*)_codecProfile;
        *hp = VkVideoDecodeAV1ProfileInfoKHR.Init();
        hp->stdProfile = Vk.STD_VIDEO_AV1_PROFILE_MAIN;   // 10-bit 4:2:0 is Main too
        hp->filmGrainSupport = 0;
        _profile->videoCodecOperation = (int)Vk.VK_VIDEO_CODEC_OPERATION_DECODE_AV1_BIT_KHR;
        _profile->pNext = hp;
        var cp = (VkVideoDecodeAV1CapabilitiesKHR*)_codecCaps;
        *cp = VkVideoDecodeAV1CapabilitiesKHR.Init();
    }

    public VulkanAv1Decoder(string codecName, ReadOnlyMemory<byte> av1C)
        : base(codecName, VulkanVideo.Pick(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_AV1_BIT_KHR, codecName, "AV1", "av1", out var api), api)
    {
        // av1C: four bytes of profile and level, then the sequence header OBU (and other configuration OBUs).
        var cfg = av1C.Span;
        if (cfg.Length > 4)
        {
            var obus = cfg[4..];
            foreach (var o in Obus(obus))
            {
                if (o.Type == 1)
                {
                    AddSequence(obus.Slice(o.PayloadStart, o.PayloadLength));
                }
            }
        }

        try
        {
            CreateDevice();
            if (_st.Seq is { } s)
            {
                CheckSupported(s);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool Supported => VulkanVideo.Devices(Vk.VK_VIDEO_CODEC_OPERATION_DECODE_AV1_BIT_KHR).Count > 0;

    public override void Reset()
    {
        base.Reset();
        _st.Reset();
    }

    internal readonly record struct Obu(int Type, int Start, int End, int PayloadStart, int PayloadLength, int TemporalId, int SpatialId, bool HasExtension);

    internal static List<Obu> Obus(ReadOnlySpan<byte> data)
    {
        var list = new List<Obu>();
        var p = 0;
        while (p < data.Length)
        {
            var start = p;
            var b = data[p++];
            if ((b & 0x80) != 0)
            {
                break;   // forbidden bit: not an OBU stream
            }

            var type = (b >> 3) & 15;
            var ext = (b & 4) != 0;
            var hasSize = (b & 2) != 0;
            int tid = 0, sid = 0;
            if (ext)
            {
                if (p >= data.Length)
                {
                    break;
                }

                tid = data[p] >> 5;
                sid = (data[p] >> 3) & 3;
                p++;
            }

            long size;
            if (hasSize)
            {
                size = 0;
                var shift = 0;
                while (true)
                {
                    if (p >= data.Length || shift > 28)
                    {
                        return list;
                    }

                    var v = data[p++];
                    size |= (long)(v & 0x7F) << shift;
                    shift += 7;
                    if ((v & 0x80) == 0)
                    {
                        break;
                    }
                }
            }
            else
            {
                size = data.Length - p;
            }

            if (size < 0 || size > data.Length - p)
            {
                break;
            }

            list.Add(new Obu(type, start, p + (int)size, p, (int)size, tid, sid, ext));
            p += (int)size;
        }

        return list;
    }

    private void AddSequence(ReadOnlySpan<byte> payload)
    {
        try
        {
            var s = Av1Sequence.Parse(payload);
            if (_st.Seq is null || !_st.Seq.Raw.AsSpan().SequenceEqual(s.Raw))
            {
                _st.Seq = s;
                _paramsDirty = true;
            }
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The AV1 sequence header is damaged: " + ex.Message, ex);
        }
    }

    private int _matrix = 2;
    private bool _fullRange;

    private void CheckSupported(Av1Sequence s)
    {
        if (s.Profile != 0 || s.BitDepth is not (8 or 10) || s.MonoChrome || s.SubsamplingX != 1 || s.SubsamplingY != 1)
        {
            throw new MediaUnsupportedException(_codec, $"The AV1 stream is profile {s.Profile}, {s.BitDepth}-bit{(s.MonoChrome ? ", monochrome" : "")}; only 8-bit and 10-bit 4:2:0 main profile are decoded.");
        }

        _bitDepth = s.BitDepth;
        _matrix = s.MatrixCoefficients;
        _fullRange = s.ColorRange;
    }

    internal sealed class Pending
    {
        public Av1FrameHeader Header = null!;
        public List<Obu> Obus = [];
        public List<(int Obu, int Offset, int Size)> Tiles = [];
        public int TilesSeen;
    }

    protected override void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration)
    {
        _pts = pts;
        _duration = duration;
        Pending? cur = null;
        foreach (var o in Obus(sample))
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
            if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
            {
                Trace($"av1 obu type {o.Type} size {o.PayloadLength}");
            }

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

                    cur = new Pending { Header = h };
                    cur.Obus.Add(o);
                    if (o.Type == 6)
                    {
                        TileGroup(cur, payload, h.HeaderBytes, 0);
                    }

                    break;
                }

                case 4:
                    if (cur is not null)
                    {
                        cur.Obus.Add(o);
                        TileGroup(cur, payload, 0, cur.Obus.Count - 1);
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

    internal static void TileGroup(Pending p, ReadOnlySpan<byte> payload, int from, int obuIndex)
    {
        var h = p.Header;
        var r = new Av1Bits(payload[from..]);
        var tileBits = h.TileColsLog2 + h.TileRowsLog2;
        int start = 0, end = h.NumTiles - 1;
        if (h.NumTiles > 1 && r.Flag())
        {
            start = r.F(tileBits);
            end = r.F(tileBits);
        }

        r.ByteAlign();
        var pos = from + r.BytePosition;
        for (var t = start; t <= end; t++)
        {
            int size;
            if (t == end)
            {
                size = payload.Length - pos;
            }
            else
            {
                if (pos + h.TileSizeBytes > payload.Length)
                {
                    throw new MediaException("An AV1 tile group is damaged.");
                }

                size = 0;
                for (var i = 0; i < h.TileSizeBytes; i++)
                {
                    size |= payload[pos + i] << (8 * i);
                }

                size++;
                pos += h.TileSizeBytes;
            }

            if (size <= 0 || pos + size > payload.Length)
            {
                throw new MediaException("An AV1 tile is larger than its OBU.");
            }

            p.Tiles.Add((obuIndex, pos, size));
            pos += size;
            p.TilesSeen++;
        }
    }

    private void ShowExisting(Av1FrameHeader h)
    {
        var rf = _st.Refs[h.FrameToShow]!;
        if (rf.Nv12 is null)
        {
            throw new MediaException("An AV1 frame shows a picture that was not kept for display.");
        }

        var f = VideoFrame.Rent(rf.UpscaledWidth, rf.FrameHeight, _pts, _duration);
        fixed (byte* nv = rf.Nv12)
        {
            YuvConvert.ToBgra(nv, _bitDepth, rf.CodedW, rf.CodedH, 0, 0, rf.UpscaledWidth, rf.FrameHeight, f.Writable, YuvColor.FromMatrixCoefficients(_matrix, _fullRange, rf.FrameHeight));
        }

        _reorder.Enqueue(f, _pts.Ticks);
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

    private void DecodeFrame(ReadOnlySpan<byte> sample, Pending p)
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

        EnsureSession(sw, sh, RefSlots + 1);
        RefreshBusy();
        var slot = FreeSlot();

        // Bitstream: the frame header (or frame) OBU and each tile group OBU as they came.
        long need = 0;
        foreach (var o in p.Obus)
        {
            need += o.End - o.Start;
        }

        var padded = (need + (long)_bitAlignSize - 1) / (long)_bitAlignSize * (long)_bitAlignSize;
        if (padded > _bitstreamSize)
        {
            _api.vkDeviceWaitIdle(_device);
            GrowBitstream(Math.Max(padded, _bitstreamSize * 2));
        }

        var obuBase = new long[p.Obus.Count];
        long at = 0;
        for (var i = 0; i < p.Obus.Count; i++)
        {
            var o = p.Obus[i];
            obuBase[i] = at;
            sample[o.Start..o.End].CopyTo(new Span<byte>(_bitstreamMap + at, o.End - o.Start));
            at += o.End - o.Start;
        }

        new Span<byte>(_bitstreamMap + at, (int)(padded - at)).Clear();
        var nTiles = p.Tiles.Count;
        var tileOffsets = stackalloc uint[nTiles];
        var tileSizes = stackalloc uint[nTiles];
        for (var i = 0; i < nTiles; i++)
        {
            var (oi, off, size) = p.Tiles[i];
            tileOffsets[i] = (uint)(obuBase[oi] + (p.Obus[oi].PayloadStart - p.Obus[oi].Start) + off);
            tileSizes[i] = (uint)size;
        }

        // References: every distinct picture the reference slots hold.
        var begin = new List<Av1Ref>();
        for (var i = 0; i < RefSlots; i++)
        {
            if (_st.Refs[i] is { } r && !begin.Contains(r))
            {
                begin.Add(r);
            }
        }

        var nRefs = begin.Count;
        var codedExtent = new VkExtent2D { width = (uint)_codedW, height = (uint)_codedH };
        var refRes = stackalloc VkVideoPictureResourceInfoKHR[nRefs + 1];
        var beginSlots = stackalloc VkVideoReferenceSlotInfoKHR[nRefs + 2];
        var dpbInfo = stackalloc VkVideoDecodeAV1DpbSlotInfoKHR[nRefs + 1];
        var stdRef = stackalloc StdVideoDecodeAV1ReferenceInfo[nRefs + 1];
        for (var i = 0; i < nRefs; i++)
        {
            var r = begin[i];
            refRes[i] = VkVideoPictureResourceInfoKHR.Init();
            refRes[i].codedExtent = codedExtent;
            refRes[i].imageViewBinding = _view[r.DpbSlot];
            stdRef[i] = default;
            stdRef[i].flags.disable_frame_end_update_cdf = r.DisableFrameEndUpdateCdf;
            stdRef[i].flags.segmentation_enabled = r.SegmentationEnabled;
            stdRef[i].frame_type = (byte)r.FrameType;
            stdRef[i].RefFrameSignBias = (byte)(_st.RelativeDist(r.OrderHint, h.OrderHint) > 0 ? 1 : 0);
            stdRef[i].OrderHint = (byte)r.OrderHint;
            for (var k = 0; k < 8; k++)
            {
                stdRef[i].SavedOrderHints[k] = (byte)r.SavedOrderHints[k];
            }

            dpbInfo[i] = VkVideoDecodeAV1DpbSlotInfoKHR.Init();
            dpbInfo[i].pStdReferenceInfo = &stdRef[i];
            beginSlots[i] = VkVideoReferenceSlotInfoKHR.Init();
            beginSlots[i].pNext = &dpbInfo[i];
            beginSlots[i].slotIndex = r.DpbSlot;
            beginSlots[i].pPictureResource = &refRes[i];
        }

        // Std structures of the picture.
        var tileInfo = new StdVideoAV1TileInfo();
        tileInfo.flags.uniform_tile_spacing_flag = h.UniformTileSpacing;
        tileInfo.TileCols = (byte)h.TileCols;
        tileInfo.TileRows = (byte)h.TileRows;
        tileInfo.context_update_tile_id = (ushort)h.ContextUpdateTileId;
        tileInfo.tile_size_bytes_minus_1 = (byte)(h.TileSizeBytes - 1);
        fixed (ushort* colStarts = h.MiColStarts)
        fixed (ushort* rowStarts = h.MiRowStarts)
        fixed (ushort* widths = h.WidthInSbsMinus1)
        fixed (ushort* heights = h.HeightInSbsMinus1)
        {
            tileInfo.pMiColStarts = colStarts;
            tileInfo.pMiRowStarts = rowStarts;
            tileInfo.pWidthInSbsMinus1 = widths;
            tileInfo.pHeightInSbsMinus1 = heights;

            var quant = new StdVideoAV1Quantization();
            quant.flags.using_qmatrix = h.UsingQmatrix;
            quant.flags.diff_uv_delta = h.DiffUvDelta;
            quant.base_q_idx = (byte)h.BaseQIdx;
            quant.DeltaQYDc = (sbyte)h.DeltaQYDc;
            quant.DeltaQUDc = (sbyte)h.DeltaQUDc;
            quant.DeltaQUAc = (sbyte)h.DeltaQUAc;
            quant.DeltaQVDc = (sbyte)h.DeltaQVDc;
            quant.DeltaQVAc = (sbyte)h.DeltaQVAc;
            quant.qm_y = (byte)h.QmY;
            quant.qm_u = (byte)h.QmU;
            quant.qm_v = (byte)h.QmV;

            var seg = new StdVideoAV1Segmentation();
            for (var i = 0; i < 8; i++)
            {
                seg.FeatureEnabled[i] = h.FeatureEnabled[i];
            }

            for (var i = 0; i < 64; i++)
            {
                seg.FeatureData[i] = h.FeatureData[i];
            }

            var lf = new StdVideoAV1LoopFilter();
            lf.flags.loop_filter_delta_enabled = h.LoopFilterDeltaEnabled;
            lf.flags.loop_filter_delta_update = h.LoopFilterDeltaUpdate;
            for (var i = 0; i < 4; i++)
            {
                lf.loop_filter_level[i] = h.LoopFilterLevel[i];
            }

            lf.loop_filter_sharpness = (byte)h.LoopFilterSharpness;
            lf.update_ref_delta = (byte)h.UpdateRefDeltaMask;
            lf.update_mode_delta = (byte)h.UpdateModeDeltaMask;
            for (var i = 0; i < 8; i++)
            {
                lf.loop_filter_ref_deltas[i] = h.LoopFilterRefDeltas[i];
            }

            for (var i = 0; i < 2; i++)
            {
                lf.loop_filter_mode_deltas[i] = h.LoopFilterModeDeltas[i];
            }

            var cdef = new StdVideoAV1CDEF();
            cdef.cdef_damping_minus_3 = (byte)h.CdefDampingMinus3;
            cdef.cdef_bits = (byte)h.CdefBits;
            for (var i = 0; i < 8; i++)
            {
                cdef.cdef_y_pri_strength[i] = h.CdefYPri[i];
                cdef.cdef_y_sec_strength[i] = h.CdefYSec[i];
                cdef.cdef_uv_pri_strength[i] = h.CdefUvPri[i];
                cdef.cdef_uv_sec_strength[i] = h.CdefUvSec[i];
            }

            var lr = new StdVideoAV1LoopRestoration();
            for (var i = 0; i < 3; i++)
            {
                lr.FrameRestorationType[i] = h.FrameRestorationType[i];
                lr.LoopRestorationSize[i] = h.LoopRestorationSize[i];
            }

            var gm = new StdVideoAV1GlobalMotion();
            for (var i = 0; i < 8; i++)
            {
                gm.GmType[i] = h.GmType[i];
            }

            for (var i = 0; i < 48; i++)
            {
                gm.gm_params[i] = h.GmParams[i];
            }

            var pic = new StdVideoDecodeAV1PictureInfo();
            pic.flags.error_resilient_mode = h.ErrorResilientMode;
            pic.flags.disable_cdf_update = h.DisableCdfUpdate;
            pic.flags.use_superres = h.UseSuperres;
            pic.flags.render_and_frame_size_different = h.RenderAndFrameSizeDifferent;
            pic.flags.allow_screen_content_tools = h.AllowScreenContentTools;
            pic.flags.is_filter_switchable = h.IsFilterSwitchable;
            pic.flags.force_integer_mv = h.ForceIntegerMv;
            pic.flags.frame_size_override_flag = h.FrameSizeOverrideFlag;
            pic.flags.buffer_removal_time_present_flag = h.BufferRemovalTimePresent;
            pic.flags.allow_intrabc = h.AllowIntrabc;
            pic.flags.frame_refs_short_signaling = h.FrameRefsShortSignaling;
            pic.flags.allow_high_precision_mv = h.AllowHighPrecisionMv;
            pic.flags.is_motion_mode_switchable = h.IsMotionModeSwitchable;
            pic.flags.use_ref_frame_mvs = h.UseRefFrameMvs;
            pic.flags.disable_frame_end_update_cdf = h.DisableFrameEndUpdateCdf;
            pic.flags.allow_warped_motion = h.AllowWarpedMotion;
            pic.flags.reduced_tx_set = h.ReducedTxSet;
            pic.flags.reference_select = h.ReferenceSelect;
            pic.flags.skip_mode_present = h.SkipModePresent;
            pic.flags.delta_q_present = h.DeltaQPresent;
            pic.flags.delta_lf_present = h.DeltaLfPresent;
            pic.flags.delta_lf_multi = h.DeltaLfMulti;
            pic.flags.segmentation_enabled = h.SegmentationEnabled;
            pic.flags.segmentation_update_map = h.SegmentationUpdateMap;
            pic.flags.segmentation_temporal_update = h.SegmentationTemporalUpdate;
            pic.flags.segmentation_update_data = h.SegmentationUpdateData;
            pic.flags.UsesLr = h.UsesLr;
            pic.flags.usesChromaLr = h.UsesChromaLr;
            pic.flags.apply_grain = false;
            pic.frame_type = h.FrameType;
            pic.current_frame_id = (uint)h.CurrentFrameId;
            pic.OrderHint = (byte)h.OrderHint;
            pic.primary_ref_frame = (byte)h.PrimaryRefFrame;
            pic.refresh_frame_flags = (byte)h.RefreshFrameFlags;
            pic.interpolation_filter = h.InterpolationFilter;
            pic.TxMode = h.TxMode;
            pic.delta_q_res = (byte)h.DeltaQRes;
            pic.delta_lf_res = (byte)h.DeltaLfRes;
            pic.SkipModeFrame[0] = (byte)h.SkipModeFrame[0];
            pic.SkipModeFrame[1] = (byte)h.SkipModeFrame[1];
            pic.coded_denom = (byte)h.CodedDenom;
            for (var i = 0; i < 8; i++)
            {
                pic.OrderHints[i] = (byte)h.OrderHints[i];
                pic.expectedFrameId[i] = h.ExpectedFrameId[i];
            }

            pic.pTileInfo = &tileInfo;
            pic.pQuantization = &quant;
            pic.pSegmentation = &seg;
            pic.pLoopFilter = &lf;
            pic.pCDEF = &cdef;
            pic.pLoopRestoration = &lr;
            pic.pGlobalMotion = &gm;
            pic.pFilmGrain = null;

            var av1Pic = VkVideoDecodeAV1PictureInfoKHR.Init();
            av1Pic.pStdPictureInfo = &pic;
            for (var i = 0; i < 7; i++)
            {
                av1Pic.referenceNameSlotIndices[i] = h.FrameIsIntra ? -1 : _st.Refs[h.RefFrameIdx[i]]!.DpbSlot;
            }

            av1Pic.frameHeaderOffset = 0;
            av1Pic.tileCount = (uint)nTiles;
            av1Pic.pTileOffsets = tileOffsets;
            av1Pic.pTileSizes = tileSizes;

            // The decode call lists the pictures the frame's reference names point at.
            var used = new List<int>();
            if (!h.FrameIsIntra)
            {
                for (var i = 0; i < 7; i++)
                {
                    var r = _st.Refs[h.RefFrameIdx[i]]!;
                    var at2 = begin.IndexOf(r);
                    if (!used.Contains(at2))
                    {
                        used.Add(at2);
                    }
                }
            }

            var decodeSlots = stackalloc VkVideoReferenceSlotInfoKHR[used.Count + 1];
            for (var i = 0; i < used.Count; i++)
            {
                decodeSlots[i] = beginSlots[used[i]];
            }

            var curStd = new StdVideoDecodeAV1ReferenceInfo();
            curStd.flags.disable_frame_end_update_cdf = h.DisableFrameEndUpdateCdf;
            curStd.flags.segmentation_enabled = h.SegmentationEnabled;
            curStd.frame_type = (byte)h.FrameType;
            curStd.OrderHint = (byte)h.OrderHint;
            for (var k = 0; k < 8; k++)
            {
                curStd.SavedOrderHints[k] = (byte)h.OrderHints[k];
            }

            var curDpb = VkVideoDecodeAV1DpbSlotInfoKHR.Init();
            curDpb.pStdReferenceInfo = &curStd;

            if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
            {
                Trace($"av1 frame {_frames}: type {h.FrameType} show {h.ShowFrame} refresh {h.RefreshFrameFlags:x2} hint {h.OrderHint} primary {h.PrimaryRefFrame} tiles {nTiles} offs {tileOffsets[0]}/{tileSizes[0]} slot {slot} refs {nRefs} hdr {h.HeaderBytes} q {h.BaseQIdx} lr {h.UsesLr} cdef {h.CdefBits} refidx {string.Join(",", h.RefFrameIdx)} tx {h.TxMode} interp {h.InterpolationFilter}");
            }

            try
            {
                RunDecode(&av1Pic, padded, slot, true, decodeSlots, used.Count, beginSlots, nRefs, &curDpb);
            }
            catch (MediaException ex) when (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
            {
                throw new MediaException($"{ex.Message} [frame {_frames}: type {h.FrameType}, show {h.ShowFrame}, refresh {h.RefreshFrameFlags:x2}, order hint {h.OrderHint}, primary {h.PrimaryRefFrame}, tiles {nTiles}, slot {slot}, refs {nRefs}, {sw}x{sh}]", ex);
            }
        }

        // The slots this frame refreshes now hold it.
        var nr = new Av1Ref
        {
            DpbSlot = slot, FrameId = h.CurrentFrameId, UpscaledWidth = h.UpscaledWidth, FrameWidth = h.FrameWidth, FrameHeight = h.FrameHeight,
            RenderWidth = h.RenderWidth, RenderHeight = h.RenderHeight, MiCols = h.MiCols, MiRows = h.MiRows, FrameType = h.FrameType,
            OrderHint = h.OrderHint, Showable = h.ShowableFrame, DisableFrameEndUpdateCdf = h.DisableFrameEndUpdateCdf,
            SegmentationEnabled = h.SegmentationEnabled, CodedW = _codedW, CodedH = _codedH,
        };
        Array.Copy(h.OrderHints, nr.SavedOrderHints, 8);
        Array.Copy(h.GmParams, nr.SavedGmParams, 48);
        Array.Copy(h.LoopFilterRefDeltas, nr.LoopFilterRefDeltas, 8);
        Array.Copy(h.LoopFilterModeDeltas, nr.LoopFilterModeDeltas, 2);
        Array.Copy(h.FeatureEnabled, nr.FeatureEnabled, 8);
        Array.Copy(h.FeatureData, nr.FeatureData, 64);
        if (h.ShowableFrame && h.RefreshFrameFlags != 0)
        {
            nr.Nv12 = new byte[_codedW * _codedH * 3 / 2 * BytesPerSample];
            new ReadOnlySpan<byte>(_readbackMap, nr.Nv12.Length).CopyTo(nr.Nv12);
        }

        if (h.ShowFrame)
        {
            var f = VideoFrame.Rent(h.UpscaledWidth, h.FrameHeight, _pts, _duration);
            YuvConvert.ToBgra(_readbackMap, _bitDepth, _codedW, _codedH, 0, 0, h.UpscaledWidth, h.FrameHeight, f.Writable, YuvColor.FromMatrixCoefficients(_matrix, _fullRange, h.FrameHeight));
            _reorder.Enqueue(f, _pts.Ticks);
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
        _frames++;
    }

    protected override void CreateParameters()
    {
        if (_params != 0)
        {
            _api.vkDeviceWaitIdle(_device);
            _api.vkDestroyVideoSessionParametersKHR(_device, _params, null);
            _params = 0;
        }

        var s = _st.Seq ?? throw new MediaException("The AV1 stream has no sequence header.");
        var color = new StdVideoAV1ColorConfig();
        color.flags.mono_chrome = s.MonoChrome;
        color.flags.color_range = s.ColorRange;
        color.flags.separate_uv_delta_q = s.SeparateUvDeltaQ;
        color.flags.color_description_present_flag = s.ColorDescriptionPresent;
        color.BitDepth = (byte)s.BitDepth;
        color.subsampling_x = (byte)s.SubsamplingX;
        color.subsampling_y = (byte)s.SubsamplingY;
        color.color_primaries = s.ColorPrimaries;
        color.transfer_characteristics = s.TransferCharacteristics;
        color.matrix_coefficients = s.MatrixCoefficients;
        color.chroma_sample_position = s.ChromaSamplePosition;
        var timing = new StdVideoAV1TimingInfo();
        timing.flags.equal_picture_interval = s.EqualPictureInterval;
        timing.num_units_in_display_tick = (uint)s.NumUnitsInDisplayTick;
        timing.time_scale = (uint)s.TimeScale;
        timing.num_ticks_per_picture_minus_1 = (uint)s.NumTicksPerPictureMinus1;

        var d = new StdVideoAV1SequenceHeader();
        d.flags.still_picture = s.StillPicture;
        d.flags.reduced_still_picture_header = s.ReducedStillPictureHeader;
        d.flags.use_128x128_superblock = s.Use128;
        d.flags.enable_filter_intra = s.EnableFilterIntra;
        d.flags.enable_intra_edge_filter = s.EnableIntraEdgeFilter;
        d.flags.enable_interintra_compound = s.EnableInterintraCompound;
        d.flags.enable_masked_compound = s.EnableMaskedCompound;
        d.flags.enable_warped_motion = s.EnableWarpedMotion;
        d.flags.enable_dual_filter = s.EnableDualFilter;
        d.flags.enable_order_hint = s.EnableOrderHint;
        d.flags.enable_jnt_comp = s.EnableJntComp;
        d.flags.enable_ref_frame_mvs = s.EnableRefFrameMvs;
        d.flags.frame_id_numbers_present_flag = s.FrameIdNumbersPresent;
        d.flags.enable_superres = s.EnableSuperres;
        d.flags.enable_cdef = s.EnableCdef;
        d.flags.enable_restoration = s.EnableRestoration;
        d.flags.film_grain_params_present = s.FilmGrainParamsPresent;
        d.flags.timing_info_present_flag = s.TimingInfoPresent;
        d.flags.initial_display_delay_present_flag = s.InitialDisplayDelayPresent;
        d.seq_profile = s.Profile;
        d.frame_width_bits_minus_1 = (byte)s.FrameWidthBitsMinus1;
        d.frame_height_bits_minus_1 = (byte)s.FrameHeightBitsMinus1;
        d.max_frame_width_minus_1 = (ushort)s.MaxFrameWidthMinus1;
        d.max_frame_height_minus_1 = (ushort)s.MaxFrameHeightMinus1;
        d.delta_frame_id_length_minus_2 = (byte)s.DeltaFrameIdLengthMinus2;
        d.additional_frame_id_length_minus_1 = (byte)s.AdditionalFrameIdLengthMinus1;
        d.order_hint_bits_minus_1 = (byte)Math.Max(s.OrderHintBits - 1, 0);
        d.seq_force_integer_mv = (byte)s.SeqForceIntegerMv;
        d.seq_force_screen_content_tools = (byte)s.SeqForceScreenContentTools;
        d.pColorConfig = &color;
        d.pTimingInfo = s.TimingInfoPresent ? &timing : null;

        var h = VkVideoDecodeAV1SessionParametersCreateInfoKHR.Init();
        h.pStdSequenceHeader = &d;
        var ci = VkVideoSessionParametersCreateInfoKHR.Init();
        ci.pNext = &h;
        ci.videoSession = _session;
        ulong prm;
        Check(_api.vkCreateVideoSessionParametersKHR(_device, &ci, null, &prm), "vkCreateVideoSessionParametersKHR");
        _params = prm;
        _paramsDirty = false;
    }
}
