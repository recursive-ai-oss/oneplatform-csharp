namespace OnePlatform.Media.Linux;

// AV1 sequence and frame headers and the reference state they depend on (AV1 Bitstream & Decoding Process Specification,
// clauses 5.5, 5.9 and 7.20/7.21), for 8-bit 4:2:0 streams. A graphics driver decodes the tiles, but the application
// supplies the parsed headers and the reference bookkeeping.

/// <summary>Reads bits MSB first from a byte span, with the AV1 descriptors f(n), su(n), ns(n), le(n), leb128() and uvlc().</summary>
internal ref struct Av1Bits
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public Av1Bits(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    public readonly int BitPosition => _pos;

    public readonly int BitsLeft => _data.Length * 8 - _pos;

    public int F(int n)
    {
        var v = 0;
        for (var i = 0; i < n; i++)
        {
            if (_pos >= _data.Length * 8)
            {
                throw new H264FormatException("An AV1 header ends early.");
            }

            v = (v << 1) | ((_data[_pos >> 3] >> (7 - (_pos & 7))) & 1);
            _pos++;
        }

        return v;
    }

    public bool Flag() => F(1) != 0;

    public int Su(int n)
    {
        var v = F(n);
        var sign = 1 << (n - 1);
        return (v & sign) != 0 ? v - 2 * sign : v;
    }

    public int Ns(int n)
    {
        var w = 0;
        var x = n;
        while (x != 0)
        {
            x >>= 1;
            w++;
        }

        var m = (1 << w) - n;
        var v = F(w - 1);
        if (v < m)
        {
            return v;
        }

        return (v << 1) - m + F(1);
    }

    public int Uvlc()
    {
        var zeros = 0;
        while (F(1) == 0)
        {
            if (++zeros >= 32)
            {
                return int.MaxValue;
            }
        }

        return zeros >= 31 ? int.MaxValue : F(zeros) + (1 << zeros) - 1;
    }

    public void ByteAlign() => _pos = (_pos + 7) & ~7;

    public readonly int BytePosition => (_pos + 7) >> 3;
}

internal sealed class Av1Sequence
{
    public byte[] Raw = [];
    public int Profile;
    public bool StillPicture, ReducedStillPictureHeader, TimingInfoPresent, DecoderModelInfoPresent, InitialDisplayDelayPresent, EqualPictureInterval;
    public int NumUnitsInDisplayTick, TimeScale, NumTicksPerPictureMinus1;
    public int BufferDelayLengthMinus1, BufferRemovalTimeLengthMinus1, FramePresentationTimeLengthMinus1;
    public int OperatingPointsCntMinus1;
    public int[] OperatingPointIdc = new int[32];
    public bool[] DecoderModelPresentForThisOp = new bool[32];
    public int[] SeqLevelIdx = new int[32];
    public int FrameWidthBitsMinus1, FrameHeightBitsMinus1, MaxFrameWidthMinus1, MaxFrameHeightMinus1;
    public bool FrameIdNumbersPresent;
    public int DeltaFrameIdLengthMinus2, AdditionalFrameIdLengthMinus1;
    public bool Use128, EnableFilterIntra, EnableIntraEdgeFilter, EnableInterintraCompound, EnableMaskedCompound, EnableWarpedMotion, EnableDualFilter;
    public bool EnableOrderHint, EnableJntComp, EnableRefFrameMvs, EnableSuperres, EnableCdef, EnableRestoration, FilmGrainParamsPresent;
    public int SeqForceScreenContentTools = 2, SeqForceIntegerMv = 2, OrderHintBits;
    public int BitDepth = 8;
    public bool MonoChrome, ColorRange, SeparateUvDeltaQ, ColorDescriptionPresent;
    public int SubsamplingX = 1, SubsamplingY = 1, ColorPrimaries = 2, TransferCharacteristics = 2, MatrixCoefficients = 2, ChromaSamplePosition;
    public int NumPlanes => MonoChrome ? 1 : 3;

    public static Av1Sequence Parse(ReadOnlySpan<byte> payload)
    {
        var s = new Av1Sequence { Raw = payload.ToArray() };
        var r = new Av1Bits(payload);
        s.Profile = r.F(3);
        s.StillPicture = r.Flag();
        s.ReducedStillPictureHeader = r.Flag();
        if (s.ReducedStillPictureHeader)
        {
            s.SeqLevelIdx[0] = r.F(5);
        }
        else
        {
            s.TimingInfoPresent = r.Flag();
            if (s.TimingInfoPresent)
            {
                s.NumUnitsInDisplayTick = (r.F(16) << 16) | r.F(16);
                s.TimeScale = (r.F(16) << 16) | r.F(16);
                s.EqualPictureInterval = r.Flag();
                if (s.EqualPictureInterval)
                {
                    s.NumTicksPerPictureMinus1 = r.Uvlc();
                }

                s.DecoderModelInfoPresent = r.Flag();
                if (s.DecoderModelInfoPresent)
                {
                    s.BufferDelayLengthMinus1 = r.F(5);
                    r.F(16);
                    r.F(16);   // num_units_in_decoding_tick
                    s.BufferRemovalTimeLengthMinus1 = r.F(5);
                    s.FramePresentationTimeLengthMinus1 = r.F(5);
                }
            }

            s.InitialDisplayDelayPresent = r.Flag();
            s.OperatingPointsCntMinus1 = r.F(5);
            for (var i = 0; i <= s.OperatingPointsCntMinus1; i++)
            {
                s.OperatingPointIdc[i] = r.F(12);
                s.SeqLevelIdx[i] = r.F(5);
                if (s.SeqLevelIdx[i] > 7)
                {
                    r.F(1);
                }

                if (s.DecoderModelInfoPresent)
                {
                    s.DecoderModelPresentForThisOp[i] = r.Flag();
                    if (s.DecoderModelPresentForThisOp[i])
                    {
                        var n = s.BufferDelayLengthMinus1 + 1;
                        r.F(n);
                        r.F(n);
                        r.F(1);
                    }
                }

                if (s.InitialDisplayDelayPresent && r.Flag())
                {
                    r.F(4);
                }
            }
        }

        s.FrameWidthBitsMinus1 = r.F(4);
        s.FrameHeightBitsMinus1 = r.F(4);
        s.MaxFrameWidthMinus1 = r.F(s.FrameWidthBitsMinus1 + 1);
        s.MaxFrameHeightMinus1 = r.F(s.FrameHeightBitsMinus1 + 1);
        s.FrameIdNumbersPresent = !s.ReducedStillPictureHeader && r.Flag();
        if (s.FrameIdNumbersPresent)
        {
            s.DeltaFrameIdLengthMinus2 = r.F(4);
            s.AdditionalFrameIdLengthMinus1 = r.F(3);
        }

        s.Use128 = r.Flag();
        s.EnableFilterIntra = r.Flag();
        s.EnableIntraEdgeFilter = r.Flag();
        if (!s.ReducedStillPictureHeader)
        {
            s.EnableInterintraCompound = r.Flag();
            s.EnableMaskedCompound = r.Flag();
            s.EnableWarpedMotion = r.Flag();
            s.EnableDualFilter = r.Flag();
            s.EnableOrderHint = r.Flag();
            if (s.EnableOrderHint)
            {
                s.EnableJntComp = r.Flag();
                s.EnableRefFrameMvs = r.Flag();
            }

            s.SeqForceScreenContentTools = r.Flag() ? 2 : r.F(1);
            if (s.SeqForceScreenContentTools > 0)
            {
                s.SeqForceIntegerMv = r.Flag() ? 2 : r.F(1);
            }
            else
            {
                s.SeqForceIntegerMv = 2;
            }

            if (s.EnableOrderHint)
            {
                s.OrderHintBits = r.F(3) + 1;
            }
        }

        s.EnableSuperres = r.Flag();
        s.EnableCdef = r.Flag();
        s.EnableRestoration = r.Flag();

        // color_config()
        var high = r.Flag();
        if (s.Profile == 2 && high)
        {
            s.BitDepth = r.Flag() ? 12 : 10;
        }
        else
        {
            s.BitDepth = high ? 10 : 8;
        }

        s.MonoChrome = s.Profile != 1 && r.Flag();
        s.ColorDescriptionPresent = r.Flag();
        if (s.ColorDescriptionPresent)
        {
            s.ColorPrimaries = r.F(8);
            s.TransferCharacteristics = r.F(8);
            s.MatrixCoefficients = r.F(8);
        }

        if (s.MonoChrome)
        {
            s.ColorRange = r.Flag();
            s.SubsamplingX = s.SubsamplingY = 1;
        }
        else
        {
            if (s.ColorPrimaries == 1 && s.TransferCharacteristics == 13 && s.MatrixCoefficients == 0)
            {
                s.ColorRange = true;
                s.SubsamplingX = s.SubsamplingY = 0;
            }
            else
            {
                s.ColorRange = r.Flag();
                if (s.Profile == 0)
                {
                    s.SubsamplingX = s.SubsamplingY = 1;
                }
                else if (s.Profile == 1)
                {
                    s.SubsamplingX = s.SubsamplingY = 0;
                }
                else if (s.BitDepth == 12)
                {
                    s.SubsamplingX = r.F(1);
                    s.SubsamplingY = s.SubsamplingX != 0 ? r.F(1) : 0;
                }
                else
                {
                    s.SubsamplingX = 1;
                    s.SubsamplingY = 0;
                }

                if (s.SubsamplingX != 0 && s.SubsamplingY != 0)
                {
                    s.ChromaSamplePosition = r.F(2);
                }
            }

            s.SeparateUvDeltaQ = r.Flag();
        }

        s.FilmGrainParamsPresent = r.Flag();
        return s;
    }
}

/// <summary>The state a decoded frame leaves in a reference slot (clause 7.20) that later frame headers read.</summary>
internal sealed class Av1Ref
{
    public int DpbSlot;
    public int FrameId, UpscaledWidth, FrameWidth, FrameHeight, RenderWidth, RenderHeight, MiCols, MiRows, FrameType, OrderHint;
    public bool Showable, DisableFrameEndUpdateCdf, SegmentationEnabled;
    public int[] SavedOrderHints = new int[8];
    public int[] SavedGmParams = new int[48];   // [ref 0..7][6]
    public sbyte[] LoopFilterRefDeltas = [1, 0, 0, 0, -1, 0, -1, -1];
    public sbyte[] LoopFilterModeDeltas = [0, 0];
    public byte[] FeatureEnabled = new byte[8];
    public short[] FeatureData = new short[64];
    public byte[]? Nv12;      // the picture, kept when it may be shown later without being decoded again
    public int CodedW, CodedH;
}

internal sealed class Av1FrameHeader
{
    public bool ShowExistingFrame;
    public int FrameToShow;
    public int FrameType;
    public bool ShowFrame, ShowableFrame, ErrorResilientMode, DisableCdfUpdate, AllowScreenContentTools, ForceIntegerMv, FrameSizeOverrideFlag;
    public bool AllowIntrabc, FrameRefsShortSignaling, AllowHighPrecisionMv, IsMotionModeSwitchable, UseRefFrameMvs, DisableFrameEndUpdateCdf;
    public bool AllowWarpedMotion, ReducedTxSet, ReferenceSelect, SkipModePresent, IsFilterSwitchable, UseSuperres, RenderAndFrameSizeDifferent;
    public bool BufferRemovalTimePresent;
    public int CurrentFrameId, OrderHint, PrimaryRefFrame = 7, RefreshFrameFlags, InterpolationFilter, TxMode, CodedDenom;
    public int[] RefFrameIdx = new int[7];
    public int[] OrderHints = new int[8];
    public int[] RefFrameSignBias = new int[8];
    public uint[] ExpectedFrameId = new uint[8];
    public int FrameWidth, FrameHeight, UpscaledWidth, RenderWidth, RenderHeight, MiCols, MiRows, SuperresDenom = 8;
    public bool FrameIsIntra;

    // Tiles
    public int TileCols, TileRows, TileColsLog2, TileRowsLog2, ContextUpdateTileId, TileSizeBytes = 4;
    public bool UniformTileSpacing;
    public ushort[] MiColStarts = new ushort[65], MiRowStarts = new ushort[65], WidthInSbsMinus1 = new ushort[64], HeightInSbsMinus1 = new ushort[64];
    public int NumTiles => TileCols * TileRows;

    // Quantization
    public int BaseQIdx, DeltaQYDc, DeltaQUDc, DeltaQUAc, DeltaQVDc, DeltaQVAc, QmY, QmU, QmV;
    public bool UsingQmatrix, DiffUvDelta, DeltaQPresent, DeltaLfPresent, DeltaLfMulti;
    public int DeltaQRes, DeltaLfRes;

    // Segmentation
    public bool SegmentationEnabled, SegmentationUpdateMap, SegmentationTemporalUpdate, SegmentationUpdateData;
    public byte[] FeatureEnabled = new byte[8];
    public short[] FeatureData = new short[64];

    // Loop filter, CDEF, restoration
    public bool CodedLossless, AllLossless, LoopFilterDeltaEnabled, LoopFilterDeltaUpdate;
    public byte[] LoopFilterLevel = new byte[4];
    public int LoopFilterSharpness, UpdateRefDeltaMask, UpdateModeDeltaMask;
    public sbyte[] LoopFilterRefDeltas = [1, 0, 0, 0, -1, 0, -1, -1];
    public sbyte[] LoopFilterModeDeltas = [0, 0];
    public int CdefDampingMinus3, CdefBits;
    public byte[] CdefYPri = new byte[8], CdefYSec = new byte[8], CdefUvPri = new byte[8], CdefUvSec = new byte[8];
    public int[] FrameRestorationType = new int[3];
    public ushort[] LoopRestorationSize = new ushort[3];
    public bool UsesLr, UsesChromaLr;
    public int[] SkipModeFrame = new int[2];
    public byte[] GmType = new byte[8];
    public int[] GmParams = new int[48];

    /// <summary>Bytes the frame header occupies in its OBU payload (clause 5.9 plus byte alignment).</summary>
    public int HeaderBytes;
}

/// <summary>Parses frame headers against the reference slots (spec 5.9) and updates the slots once a frame is decoded.</summary>
internal sealed class Av1State
{
    public readonly Av1Ref?[] Refs = new Av1Ref?[8];
    public readonly bool[] RefValid = new bool[8];
    public readonly int[] RefOrderHint = new int[8];
    public Av1Sequence? Seq;

    public void Reset()
    {
        Array.Clear(Refs);
        Array.Clear(RefValid);
        Array.Clear(RefOrderHint);
    }

    internal int RelativeDist(int a, int b)
    {
        if (Seq is null || !Seq.EnableOrderHint)
        {
            return 0;
        }

        var diff = a - b;
        var m = 1 << (Seq.OrderHintBits - 1);
        return (diff & (m - 1)) - (diff & m);
    }

    private static int TileLog2(int blk, int target)
    {
        var k = 0;
        while ((blk << k) < target)
        {
            k++;
        }

        return k;
    }

    public Av1FrameHeader Parse(ReadOnlySpan<byte> payload, int temporalId, int spatialId)
    {
        var seq = Seq ?? throw new H264FormatException("An AV1 frame arrives before a sequence header.");
        var r = new Av1Bits(payload);
        var h = new Av1FrameHeader();
        var idLen = seq.FrameIdNumbersPresent ? seq.AdditionalFrameIdLengthMinus1 + seq.DeltaFrameIdLengthMinus2 + 3 : 0;
        const int AllFrames = 255;
        if (seq.ReducedStillPictureHeader)
        {
            h.FrameType = 0;
            h.FrameIsIntra = true;
            h.ShowFrame = true;
        }
        else
        {
            h.ShowExistingFrame = r.Flag();
            if (h.ShowExistingFrame)
            {
                h.FrameToShow = r.F(3);
                if (seq.DecoderModelInfoPresent && !seq.EqualPictureInterval)
                {
                    r.F(seq.FramePresentationTimeLengthMinus1 + 1);
                }

                if (seq.FrameIdNumbersPresent)
                {
                    r.F(idLen);
                }

                var rf = Refs[h.FrameToShow] ?? throw new H264FormatException("An AV1 frame shows a reference slot that holds no picture.");
                h.FrameType = rf.FrameType;
                if (h.FrameType == 0)
                {
                    h.RefreshFrameFlags = AllFrames;
                }

                return h;
            }

            h.FrameType = r.F(2);
            h.FrameIsIntra = h.FrameType is 0 or 2;
            h.ShowFrame = r.Flag();
            if (h.ShowFrame && seq.DecoderModelInfoPresent && !seq.EqualPictureInterval)
            {
                r.F(seq.FramePresentationTimeLengthMinus1 + 1);
            }

            h.ShowableFrame = h.ShowFrame ? h.FrameType != 0 : r.Flag();
            h.ErrorResilientMode = h.FrameType == 3 || (h.FrameType == 0 && h.ShowFrame) || r.Flag();
        }

        if (h.FrameType == 0 && h.ShowFrame)
        {
            for (var i = 0; i < 8; i++)
            {
                RefValid[i] = false;
                RefOrderHint[i] = 0;
            }
        }

        h.DisableCdfUpdate = r.Flag();
        h.AllowScreenContentTools = seq.SeqForceScreenContentTools == 2 ? r.Flag() : seq.SeqForceScreenContentTools != 0;
        if (h.AllowScreenContentTools)
        {
            h.ForceIntegerMv = seq.SeqForceIntegerMv == 2 ? r.Flag() : seq.SeqForceIntegerMv != 0;
        }

        if (h.FrameIsIntra)
        {
            h.ForceIntegerMv = true;
        }

        if (seq.FrameIdNumbersPresent)
        {
            h.CurrentFrameId = r.F(idLen);
        }

        h.FrameSizeOverrideFlag = h.FrameType == 3 || (!seq.ReducedStillPictureHeader && r.Flag());
        h.OrderHint = r.F(seq.OrderHintBits);
        h.PrimaryRefFrame = h.FrameIsIntra || h.ErrorResilientMode ? 7 : r.F(3);
        if (seq.DecoderModelInfoPresent)
        {
            h.BufferRemovalTimePresent = r.Flag();
            if (h.BufferRemovalTimePresent)
            {
                for (var op = 0; op <= seq.OperatingPointsCntMinus1; op++)
                {
                    if (seq.DecoderModelPresentForThisOp[op])
                    {
                        var idc = seq.OperatingPointIdc[op];
                        var inT = ((idc >> temporalId) & 1) != 0;
                        var inS = ((idc >> (spatialId + 8)) & 1) != 0;
                        if (idc == 0 || (inT && inS))
                        {
                            r.F(seq.BufferRemovalTimeLengthMinus1 + 1);
                        }
                    }
                }
            }
        }

        h.RefreshFrameFlags = h.FrameType == 3 || (h.FrameType == 0 && h.ShowFrame) ? AllFrames : r.F(8);
        if (!h.FrameIsIntra || h.RefreshFrameFlags != AllFrames)
        {
            if (h.ErrorResilientMode && seq.EnableOrderHint)
            {
                for (var i = 0; i < 8; i++)
                {
                    var hint = r.F(seq.OrderHintBits);
                    if (hint != RefOrderHint[i] || !RefValid[i])
                    {
                        // The stream says this slot holds a frame it does not (a lost frame): treat it as empty.
                        RefValid[i] = false;
                        RefOrderHint[i] = hint;
                    }
                }
            }
        }

        if (h.FrameIsIntra)
        {
            FrameSize(ref r, h, seq);
            RenderSize(ref r, h);
            if (h.AllowScreenContentTools && h.UpscaledWidth == h.FrameWidth)
            {
                h.AllowIntrabc = r.Flag();
            }
        }
        else
        {
            if (seq.EnableOrderHint)
            {
                h.FrameRefsShortSignaling = r.Flag();
                if (h.FrameRefsShortSignaling)
                {
                    var last = r.F(3);
                    var gold = r.F(3);
                    SetFrameRefs(h, seq, last, gold);
                }
            }

            for (var i = 0; i < 7; i++)
            {
                if (!h.FrameRefsShortSignaling)
                {
                    h.RefFrameIdx[i] = r.F(3);
                }

                if (seq.FrameIdNumbersPresent)
                {
                    var delta = r.F(seq.DeltaFrameIdLengthMinus2 + 2) + 1;
                    h.ExpectedFrameId[i + 1] = (uint)((h.CurrentFrameId + (1 << idLen) - delta) % (1 << idLen));
                }
            }

            if (h.FrameSizeOverrideFlag && !h.ErrorResilientMode)
            {
                FrameSizeWithRefs(ref r, h, seq);
            }
            else
            {
                FrameSize(ref r, h, seq);
                RenderSize(ref r, h);
            }

            h.AllowHighPrecisionMv = !h.ForceIntegerMv && r.Flag();
            h.IsFilterSwitchable = r.Flag();
            h.InterpolationFilter = h.IsFilterSwitchable ? 4 : r.F(2);
            h.IsMotionModeSwitchable = r.Flag();
            h.UseRefFrameMvs = !(h.ErrorResilientMode || !seq.EnableRefFrameMvs) && r.Flag();
            for (var i = 0; i < 7; i++)
            {
                var rf = Refs[h.RefFrameIdx[i]];
                var hint = RefOrderHint[h.RefFrameIdx[i]];
                h.OrderHints[i + 1] = hint;
                h.RefFrameSignBias[i + 1] = seq.EnableOrderHint && RelativeDist(hint, h.OrderHint) > 0 ? 1 : 0;
                if (rf is null)
                {
                    throw new H264FormatException("An AV1 inter frame refers to a reference slot that holds no picture.");
                }
            }
        }

        h.DisableFrameEndUpdateCdf = seq.ReducedStillPictureHeader || h.DisableCdfUpdate || r.Flag();

        Av1Ref? primary = null;
        if (h.PrimaryRefFrame != 7)
        {
            primary = Refs[h.RefFrameIdx[h.PrimaryRefFrame]];
        }

        // setup_past_independence() or load_previous()
        if (primary is not null)
        {
            Array.Copy(primary.LoopFilterRefDeltas, h.LoopFilterRefDeltas, 8);
            Array.Copy(primary.LoopFilterModeDeltas, h.LoopFilterModeDeltas, 2);
            Array.Copy(primary.FeatureEnabled, h.FeatureEnabled, 8);
            Array.Copy(primary.FeatureData, h.FeatureData, 64);
        }

        TileInfo(ref r, h, seq);
        QuantizationParams(ref r, h, seq);
        SegmentationParams(ref r, h);
        if (h.BaseQIdx > 0)
        {
            h.DeltaQPresent = r.Flag();
        }

        if (h.DeltaQPresent)
        {
            h.DeltaQRes = r.F(2);
            if (!h.AllowIntrabc)
            {
                h.DeltaLfPresent = r.Flag();
            }

            if (h.DeltaLfPresent)
            {
                h.DeltaLfRes = r.F(2);
                h.DeltaLfMulti = r.Flag();
            }
        }

        h.CodedLossless = true;
        for (var seg = 0; seg < 8; seg++)
        {
            var q = h.BaseQIdx;
            if (h.SegmentationEnabled && h.FeatureEnabled[seg] != 0 && (h.FeatureEnabled[seg] & 1) != 0)
            {
                q = Math.Clamp(h.BaseQIdx + h.FeatureData[seg * 8], 0, 255);
            }

            if (!(q == 0 && h.DeltaQYDc == 0 && h.DeltaQUAc == 0 && h.DeltaQUDc == 0 && h.DeltaQVAc == 0 && h.DeltaQVDc == 0))
            {
                h.CodedLossless = false;
            }
        }

        h.AllLossless = h.CodedLossless && h.FrameWidth == h.UpscaledWidth;
        LoopFilterParams(ref r, h, seq);
        CdefParams(ref r, h, seq);
        LrParams(ref r, h, seq);
        h.TxMode = h.CodedLossless ? 0 : (r.Flag() ? 2 : 1);
        h.ReferenceSelect = !h.FrameIsIntra && r.Flag();
        SkipModeParams(ref r, h, seq);
        h.AllowWarpedMotion = !(h.FrameIsIntra || h.ErrorResilientMode || !seq.EnableWarpedMotion) && r.Flag();
        h.ReducedTxSet = r.Flag();
        GlobalMotionParams(ref r, h, primary);
        FilmGrainParams(ref r, h, seq);
        r.ByteAlign();
        h.HeaderBytes = r.BytePosition;
        return h;
    }

    private static void FrameSize(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        if (h.FrameSizeOverrideFlag)
        {
            h.FrameWidth = r.F(seq.FrameWidthBitsMinus1 + 1) + 1;
            h.FrameHeight = r.F(seq.FrameHeightBitsMinus1 + 1) + 1;
        }
        else
        {
            h.FrameWidth = seq.MaxFrameWidthMinus1 + 1;
            h.FrameHeight = seq.MaxFrameHeightMinus1 + 1;
        }

        SuperresParams(ref r, h, seq);
        ComputeImageSize(h);
    }

    private static void SuperresParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        h.UseSuperres = seq.EnableSuperres && r.Flag();
        if (h.UseSuperres)
        {
            h.CodedDenom = r.F(3);
            h.SuperresDenom = h.CodedDenom + 9;
        }
        else
        {
            h.SuperresDenom = 8;
        }

        h.UpscaledWidth = h.FrameWidth;
        h.FrameWidth = (h.UpscaledWidth * 8 + h.SuperresDenom / 2) / h.SuperresDenom;
    }

    private static void ComputeImageSize(Av1FrameHeader h)
    {
        h.MiCols = 2 * ((h.FrameWidth + 7) >> 3);
        h.MiRows = 2 * ((h.FrameHeight + 7) >> 3);
    }

    private static void RenderSize(ref Av1Bits r, Av1FrameHeader h)
    {
        h.RenderAndFrameSizeDifferent = r.Flag();
        if (h.RenderAndFrameSizeDifferent)
        {
            h.RenderWidth = r.F(16) + 1;
            h.RenderHeight = r.F(16) + 1;
        }
        else
        {
            h.RenderWidth = h.UpscaledWidth;
            h.RenderHeight = h.FrameHeight;
        }
    }

    private void FrameSizeWithRefs(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        for (var i = 0; i < 7; i++)
        {
            if (r.Flag())
            {
                var rf = Refs[h.RefFrameIdx[i]] ?? throw new H264FormatException("An AV1 frame takes its size from an empty reference slot.");
                h.UpscaledWidth = rf.UpscaledWidth;
                h.FrameWidth = h.UpscaledWidth;
                h.FrameHeight = rf.FrameHeight;
                h.RenderWidth = rf.RenderWidth;
                h.RenderHeight = rf.RenderHeight;
                SuperresParams(ref r, h, seq);
                ComputeImageSize(h);
                return;
            }
        }

        FrameSize(ref r, h, seq);
        RenderSize(ref r, h);
    }

    // Clause 7.8: reference frames named by two indexes and the order hints.
    private void SetFrameRefs(Av1FrameHeader h, Av1Sequence seq, int last, int gold)
    {
        var idx = h.RefFrameIdx;
        for (var i = 0; i < 7; i++)
        {
            idx[i] = -1;
        }

        idx[0] = last;
        idx[3] = gold;
        var used = new bool[8];
        used[last] = true;
        used[gold] = true;
        var cur = 1 << (seq.OrderHintBits - 1);
        var shifted = new int[8];
        for (var i = 0; i < 8; i++)
        {
            shifted[i] = cur + RelativeDist(RefOrderHint[i], h.OrderHint);
        }

        int FindLatestBackward()
        {
            var rf = -1;
            var latest = 0;
            for (var i = 0; i < 8; i++)
            {
                var hint = shifted[i];
                if (!used[i] && hint >= cur && (rf < 0 || hint >= latest))
                {
                    rf = i;
                    latest = hint;
                }
            }

            return rf;
        }

        int FindEarliestBackward()
        {
            var rf = -1;
            var earliest = 0;
            for (var i = 0; i < 8; i++)
            {
                var hint = shifted[i];
                if (!used[i] && hint >= cur && (rf < 0 || hint < earliest))
                {
                    rf = i;
                    earliest = hint;
                }
            }

            return rf;
        }

        int FindLatestForward()
        {
            var rf = -1;
            var latest = 0;
            for (var i = 0; i < 8; i++)
            {
                var hint = shifted[i];
                if (!used[i] && hint < cur && (rf < 0 || hint >= latest))
                {
                    rf = i;
                    latest = hint;
                }
            }

            return rf;
        }

        var r = FindLatestBackward();
        if (r >= 0)
        {
            idx[6] = r;
            used[r] = true;
        }

        r = FindEarliestBackward();
        if (r >= 0)
        {
            idx[4] = r;
            used[r] = true;
        }

        r = FindEarliestBackward();
        if (r >= 0)
        {
            idx[5] = r;
            used[r] = true;
        }

        ReadOnlySpan<int> order = [1, 2, 4, 5, 6];   // LAST2, LAST3, BWDREF, ALTREF2, ALTREF as indexes into ref_frame_idx
        foreach (var n in order)
        {
            if (idx[n] < 0)
            {
                r = FindLatestForward();
                if (r >= 0)
                {
                    idx[n] = r;
                    used[r] = true;
                }
            }
        }

        r = -1;
        var earliestHint = 0;
        for (var i = 0; i < 8; i++)
        {
            var hint = shifted[i];
            if (r < 0 || hint < earliestHint)
            {
                r = i;
                earliestHint = hint;
            }
        }

        for (var i = 0; i < 7; i++)
        {
            if (idx[i] < 0)
            {
                idx[i] = r;
            }
        }
    }

    private static void TileInfo(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        var sbCols = seq.Use128 ? (h.MiCols + 31) >> 5 : (h.MiCols + 15) >> 4;
        var sbRows = seq.Use128 ? (h.MiRows + 31) >> 5 : (h.MiRows + 15) >> 4;
        var sbShift = seq.Use128 ? 5 : 4;
        var sbSize = sbShift + 2;
        var maxTileWidthSb = 4096 >> sbSize;
        var maxTileAreaSb = (4096 * 2304) >> (2 * sbSize);
        var minLog2TileCols = TileLog2(maxTileWidthSb, sbCols);
        var maxLog2TileCols = TileLog2(1, Math.Min(sbCols, 64));
        var maxLog2TileRows = TileLog2(1, Math.Min(sbRows, 64));
        var minLog2Tiles = Math.Max(minLog2TileCols, TileLog2(maxTileAreaSb, sbRows * sbCols));
        h.UniformTileSpacing = r.Flag();
        if (h.UniformTileSpacing)
        {
            h.TileColsLog2 = minLog2TileCols;
            while (h.TileColsLog2 < maxLog2TileCols && r.Flag())
            {
                h.TileColsLog2++;
            }

            var tileWidthSb = (sbCols + (1 << h.TileColsLog2) - 1) >> h.TileColsLog2;
            var i = 0;
            for (var start = 0; start < sbCols; start += tileWidthSb)
            {
                h.MiColStarts[i++] = (ushort)(start << sbShift);
            }

            h.MiColStarts[i] = (ushort)h.MiCols;
            h.TileCols = i;
            var minLog2TileRows = Math.Max(minLog2Tiles - h.TileColsLog2, 0);
            h.TileRowsLog2 = minLog2TileRows;
            while (h.TileRowsLog2 < maxLog2TileRows && r.Flag())
            {
                h.TileRowsLog2++;
            }

            var tileHeightSb = (sbRows + (1 << h.TileRowsLog2) - 1) >> h.TileRowsLog2;
            i = 0;
            for (var start = 0; start < sbRows; start += tileHeightSb)
            {
                h.MiRowStarts[i++] = (ushort)(start << sbShift);
            }

            h.MiRowStarts[i] = (ushort)h.MiRows;
            h.TileRows = i;
        }
        else
        {
            var widest = 0;
            var start = 0;
            var i = 0;
            for (; start < sbCols; i++)
            {
                h.MiColStarts[i] = (ushort)(start << sbShift);
                var maxWidth = Math.Min(sbCols - start, maxTileWidthSb);
                var size = r.Ns(maxWidth) + 1;
                widest = Math.Max(size, widest);
                start += size;
            }

            h.MiColStarts[i] = (ushort)h.MiCols;
            h.TileCols = i;
            h.TileColsLog2 = TileLog2(1, h.TileCols);
            maxTileAreaSb = minLog2Tiles > 0 ? (sbRows * sbCols) >> (minLog2Tiles + 1) : sbRows * sbCols;
            var maxTileHeightSb = Math.Max(maxTileAreaSb / widest, 1);
            start = 0;
            for (i = 0; start < sbRows; i++)
            {
                h.MiRowStarts[i] = (ushort)(start << sbShift);
                var maxHeight = Math.Min(sbRows - start, maxTileHeightSb);
                var size = r.Ns(maxHeight) + 1;
                start += size;
            }

            h.MiRowStarts[i] = (ushort)h.MiRows;
            h.TileRows = i;
            h.TileRowsLog2 = TileLog2(1, h.TileRows);
        }

        for (var i = 0; i < h.TileCols; i++)
        {
            h.WidthInSbsMinus1[i] = (ushort)(((h.MiColStarts[i + 1] - h.MiColStarts[i] + (1 << sbShift) - 1) >> sbShift) - 1);
        }

        for (var i = 0; i < h.TileRows; i++)
        {
            h.HeightInSbsMinus1[i] = (ushort)(((h.MiRowStarts[i + 1] - h.MiRowStarts[i] + (1 << sbShift) - 1) >> sbShift) - 1);
        }

        if (h.TileColsLog2 > 0 || h.TileRowsLog2 > 0)
        {
            h.ContextUpdateTileId = r.F(h.TileRowsLog2 + h.TileColsLog2);
            h.TileSizeBytes = r.F(2) + 1;
        }
    }

    private static void QuantizationParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        int ReadDeltaQ(ref Av1Bits b) => b.Flag() ? b.Su(7) : 0;
        h.BaseQIdx = r.F(8);
        h.DeltaQYDc = ReadDeltaQ(ref r);
        if (seq.NumPlanes > 1)
        {
            h.DiffUvDelta = seq.SeparateUvDeltaQ && r.Flag();
            h.DeltaQUDc = ReadDeltaQ(ref r);
            h.DeltaQUAc = ReadDeltaQ(ref r);
            if (h.DiffUvDelta)
            {
                h.DeltaQVDc = ReadDeltaQ(ref r);
                h.DeltaQVAc = ReadDeltaQ(ref r);
            }
            else
            {
                h.DeltaQVDc = h.DeltaQUDc;
                h.DeltaQVAc = h.DeltaQUAc;
            }
        }

        h.UsingQmatrix = r.Flag();
        if (h.UsingQmatrix)
        {
            h.QmY = r.F(4);
            h.QmU = r.F(4);
            h.QmV = seq.SeparateUvDeltaQ ? r.F(4) : h.QmU;
        }
    }

    private static void SegmentationParams(ref Av1Bits r, Av1FrameHeader h)
    {
        ReadOnlySpan<int> bits = [8, 6, 6, 6, 6, 3, 0, 0];
        ReadOnlySpan<bool> signed = [true, true, true, true, true, false, false, false];
        ReadOnlySpan<int> max = [255, 63, 63, 63, 63, 7, 0, 0];
        h.SegmentationEnabled = r.Flag();
        if (h.SegmentationEnabled)
        {
            if (h.PrimaryRefFrame == 7)
            {
                h.SegmentationUpdateMap = true;
                h.SegmentationTemporalUpdate = false;
                h.SegmentationUpdateData = true;
            }
            else
            {
                h.SegmentationUpdateMap = r.Flag();
                h.SegmentationTemporalUpdate = h.SegmentationUpdateMap && r.Flag();
                h.SegmentationUpdateData = r.Flag();
            }

            if (h.SegmentationUpdateData)
            {
                Array.Clear(h.FeatureEnabled);
                Array.Clear(h.FeatureData);
                for (var i = 0; i < 8; i++)
                {
                    for (var j = 0; j < 8; j++)
                    {
                        var enabled = r.Flag();
                        if (enabled)
                        {
                            h.FeatureEnabled[i] |= (byte)(1 << j);
                            int v;
                            if (signed[j])
                            {
                                v = Math.Clamp(r.Su(1 + bits[j]), -max[j], max[j]);
                            }
                            else
                            {
                                v = Math.Clamp(r.F(bits[j]), 0, max[j]);
                            }

                            h.FeatureData[i * 8 + j] = (short)v;
                        }
                    }
                }
            }
        }
        else
        {
            Array.Clear(h.FeatureEnabled);
            Array.Clear(h.FeatureData);
        }
    }

    private static void LoopFilterParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        if (h.CodedLossless || h.AllowIntrabc)
        {
            h.LoopFilterRefDeltas = [1, 0, 0, 0, -1, 0, -1, -1];
            h.LoopFilterModeDeltas = [0, 0];
            return;
        }

        h.LoopFilterLevel[0] = (byte)r.F(6);
        h.LoopFilterLevel[1] = (byte)r.F(6);
        if (seq.NumPlanes > 1 && (h.LoopFilterLevel[0] != 0 || h.LoopFilterLevel[1] != 0))
        {
            h.LoopFilterLevel[2] = (byte)r.F(6);
            h.LoopFilterLevel[3] = (byte)r.F(6);
        }

        h.LoopFilterSharpness = r.F(3);
        h.LoopFilterDeltaEnabled = r.Flag();
        if (h.LoopFilterDeltaEnabled)
        {
            h.LoopFilterDeltaUpdate = r.Flag();
            if (h.LoopFilterDeltaUpdate)
            {
                for (var i = 0; i < 8; i++)
                {
                    if (r.Flag())
                    {
                        h.UpdateRefDeltaMask |= 1 << i;
                        h.LoopFilterRefDeltas[i] = (sbyte)r.Su(7);
                    }
                }

                for (var i = 0; i < 2; i++)
                {
                    if (r.Flag())
                    {
                        h.UpdateModeDeltaMask |= 1 << i;
                        h.LoopFilterModeDeltas[i] = (sbyte)r.Su(7);
                    }
                }
            }
        }
    }

    private static void CdefParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        if (h.CodedLossless || h.AllowIntrabc || !seq.EnableCdef)
        {
            h.CdefBits = 0;
            h.CdefDampingMinus3 = 0;
            return;
        }

        h.CdefDampingMinus3 = r.F(2);
        h.CdefBits = r.F(2);
        for (var i = 0; i < 1 << h.CdefBits; i++)
        {
            h.CdefYPri[i] = (byte)r.F(4);
            var sec = r.F(2);
            h.CdefYSec[i] = (byte)(sec == 3 ? 4 : sec);
            if (seq.NumPlanes > 1)
            {
                h.CdefUvPri[i] = (byte)r.F(4);
                sec = r.F(2);
                h.CdefUvSec[i] = (byte)(sec == 3 ? 4 : sec);
            }
        }
    }

    private static void LrParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        if (h.AllLossless || h.AllowIntrabc || !seq.EnableRestoration)
        {
            return;
        }

        ReadOnlySpan<int> remap = [0, 3, 1, 2];
        for (var i = 0; i < seq.NumPlanes; i++)
        {
            h.FrameRestorationType[i] = remap[r.F(2)];
            if (h.FrameRestorationType[i] != 0)
            {
                h.UsesLr = true;
                if (i > 0)
                {
                    h.UsesChromaLr = true;
                }
            }
        }

        if (h.UsesLr)
        {
            var shift = 0;
            if (seq.Use128)
            {
                shift = r.F(1) + 1;
            }
            else
            {
                shift = r.F(1);
                if (shift != 0)
                {
                    shift += r.F(1);
                }
            }

            h.LoopRestorationSize[0] = (ushort)(256 >> (2 - shift));
            var uvShift = seq.SubsamplingX != 0 && seq.SubsamplingY != 0 && h.UsesChromaLr ? r.F(1) : 0;
            h.LoopRestorationSize[1] = (ushort)(h.LoopRestorationSize[0] >> uvShift);
            h.LoopRestorationSize[2] = h.LoopRestorationSize[1];
        }
    }

    private void SkipModeParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        var allowed = false;
        if (!(h.FrameIsIntra || !h.ReferenceSelect || !seq.EnableOrderHint))
        {
            int forwardIdx = -1, backwardIdx = -1, forwardHint = 0, backwardHint = 0;
            for (var i = 0; i < 7; i++)
            {
                var hint = RefOrderHint[h.RefFrameIdx[i]];
                if (RelativeDist(hint, h.OrderHint) < 0)
                {
                    if (forwardIdx < 0 || RelativeDist(hint, forwardHint) > 0)
                    {
                        forwardIdx = i;
                        forwardHint = hint;
                    }
                }
                else if (RelativeDist(hint, h.OrderHint) > 0 && (backwardIdx < 0 || RelativeDist(hint, backwardHint) < 0))
                {
                    backwardIdx = i;
                    backwardHint = hint;
                }
            }

            if (forwardIdx >= 0)
            {
                if (backwardIdx >= 0)
                {
                    allowed = true;
                    h.SkipModeFrame[0] = 1 + Math.Min(forwardIdx, backwardIdx);
                    h.SkipModeFrame[1] = 1 + Math.Max(forwardIdx, backwardIdx);
                }
                else
                {
                    var second = -1;
                    var secondHint = 0;
                    for (var i = 0; i < 7; i++)
                    {
                        var hint = RefOrderHint[h.RefFrameIdx[i]];
                        if (RelativeDist(hint, forwardHint) < 0 && (second < 0 || RelativeDist(hint, secondHint) > 0))
                        {
                            second = i;
                            secondHint = hint;
                        }
                    }

                    if (second >= 0)
                    {
                        allowed = true;
                        h.SkipModeFrame[0] = 1 + Math.Min(forwardIdx, second);
                        h.SkipModeFrame[1] = 1 + Math.Max(forwardIdx, second);
                    }
                }
            }
        }

        h.SkipModePresent = allowed && r.Flag();
    }

    private static void GlobalMotionParams(ref Av1Bits r, Av1FrameHeader h, Av1Ref? primary)
    {
        var prev = new int[48];
        for (var rf = 0; rf < 8; rf++)
        {
            for (var i = 0; i < 6; i++)
            {
                prev[rf * 6 + i] = i % 3 == 2 ? 1 << 16 : 0;
            }
        }

        if (!(h.FrameIsIntra || h.ErrorResilientMode) && primary is not null)
        {
            Array.Copy(primary.SavedGmParams, prev, 48);
        }

        for (var rf = 1; rf < 8; rf++)
        {
            h.GmType[rf] = 0;
            for (var i = 0; i < 6; i++)
            {
                h.GmParams[rf * 6 + i] = i % 3 == 2 ? 1 << 16 : 0;
            }
        }

        if (h.FrameIsIntra)
        {
            return;
        }

        for (var rf = 1; rf < 8; rf++)
        {
            int type;
            if (r.Flag())
            {
                type = r.Flag() ? 2 : (r.Flag() ? 1 : 3);
            }
            else
            {
                type = 0;
            }

            h.GmType[rf] = (byte)type;
            if (type >= 2)
            {
                ReadParam(ref r, h, prev, type, rf, 2);
                ReadParam(ref r, h, prev, type, rf, 3);
                if (type == 3)
                {
                    ReadParam(ref r, h, prev, type, rf, 4);
                    ReadParam(ref r, h, prev, type, rf, 5);
                }
                else
                {
                    h.GmParams[rf * 6 + 4] = -h.GmParams[rf * 6 + 3];
                    h.GmParams[rf * 6 + 5] = h.GmParams[rf * 6 + 2];
                }
            }

            if (type >= 1)
            {
                ReadParam(ref r, h, prev, type, rf, 0);
                ReadParam(ref r, h, prev, type, rf, 1);
            }
        }
    }

    private static void ReadParam(ref Av1Bits r, Av1FrameHeader h, int[] prev, int type, int rf, int idx)
    {
        var absBits = 12;
        var precBits = 15;
        if (idx < 2)
        {
            if (type == 1)
            {
                var hp = h.AllowHighPrecisionMv ? 0 : 1;
                absBits = 9 - hp;
                precBits = 3 - hp;
            }
            else
            {
                absBits = 12;
                precBits = 6;
            }
        }

        var precDiff = 16 - precBits;
        var round = idx % 3 == 2 ? 1 << 16 : 0;
        var sub = idx % 3 == 2 ? 1 << precBits : 0;
        var mx = 1 << absBits;
        var rr = (prev[rf * 6 + idx] >> precDiff) - sub;
        h.GmParams[rf * 6 + idx] = (DecodeSignedSubexpWithRef(ref r, -mx, mx + 1, rr) << precDiff) + round;
    }

    private static int DecodeSignedSubexpWithRef(ref Av1Bits r, int low, int high, int rr) => DecodeUnsignedSubexpWithRef(ref r, high - low, rr - low) + low;

    private static int DecodeUnsignedSubexpWithRef(ref Av1Bits r, int mx, int rr)
    {
        var v = DecodeSubexp(ref r, mx);
        return (rr << 1) <= mx ? InverseRecenter(rr, v) : mx - 1 - InverseRecenter(mx - 1 - rr, v);
    }

    private static int DecodeSubexp(ref Av1Bits r, int numSyms)
    {
        var i = 0;
        var mk = 0;
        const int K = 3;
        while (true)
        {
            var b2 = i != 0 ? K + i - 1 : K;
            var a = 1 << b2;
            if (numSyms <= mk + 3 * a)
            {
                return r.Ns(numSyms - mk) + mk;
            }

            if (r.Flag())
            {
                i++;
                mk += a;
            }
            else
            {
                return r.F(b2) + mk;
            }
        }
    }

    private static int InverseRecenter(int rr, int v) => v > 2 * rr ? v : (v & 1) != 0 ? rr - ((v + 1) >> 1) : rr + (v >> 1);

    // Film grain is parsed to find the end of the header; it is not applied (apply_grain is passed to the driver as 0).
    private static void FilmGrainParams(ref Av1Bits r, Av1FrameHeader h, Av1Sequence seq)
    {
        if (!seq.FilmGrainParamsPresent || (!h.ShowFrame && !h.ShowableFrame))
        {
            return;
        }

        if (!r.Flag())
        {
            return;
        }

        r.F(16);
        var update = h.FrameType != 1 || r.Flag();
        if (!update)
        {
            r.F(3);
            return;
        }

        var numY = r.F(4);
        for (var i = 0; i < numY; i++)
        {
            r.F(8);
            r.F(8);
        }

        var fromLuma = !seq.MonoChrome && r.Flag();
        var numCb = 0;
        var numCr = 0;
        if (!(seq.MonoChrome || fromLuma || (seq.SubsamplingX == 1 && seq.SubsamplingY == 1 && numY == 0)))
        {
            numCb = r.F(4);
            for (var i = 0; i < numCb; i++)
            {
                r.F(8);
                r.F(8);
            }

            numCr = r.F(4);
            for (var i = 0; i < numCr; i++)
            {
                r.F(8);
                r.F(8);
            }
        }

        r.F(2);
        var lag = r.F(2);
        var posLuma = 2 * lag * (lag + 1);
        var posChroma = posLuma;
        if (numY != 0)
        {
            posChroma = posLuma + 1;
            for (var i = 0; i < posLuma; i++)
            {
                r.F(8);
            }
        }

        if (fromLuma || numCb != 0)
        {
            for (var i = 0; i < posChroma; i++)
            {
                r.F(8);
            }
        }

        if (fromLuma || numCr != 0)
        {
            for (var i = 0; i < posChroma; i++)
            {
                r.F(8);
            }
        }

        r.F(2);
        r.F(2);
        if (numCb != 0)
        {
            r.F(8);
            r.F(8);
            r.F(9);
        }

        if (numCr != 0)
        {
            r.F(8);
            r.F(8);
            r.F(9);
        }

        r.F(1);
        r.F(1);
    }
}
