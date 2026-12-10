namespace OnePlatform.Media.Linux;

// VP9 frame headers and the reference state they depend on (VP9 Bitstream & Decoding Process Specification, clauses 6.2 and 7.2),
// for 8-bit 4:2:0 streams. A graphics driver decodes the compressed header and the tiles; the application supplies the
// uncompressed header's fields and the reference bookkeeping.

internal ref struct Vp9Bits
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public Vp9Bits(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    /// <summary>Whole bytes consumed so far, counting a started byte.</summary>
    public readonly int BytePosition => (_pos + 7) >> 3;

    public int F(int n)
    {
        var v = 0;
        for (var i = 0; i < n; i++)
        {
            if (_pos >= _data.Length * 8)
            {
                throw new H264FormatException("A VP9 frame header ends early.");
            }

            v = (v << 1) | ((_data[_pos >> 3] >> (7 - (_pos & 7))) & 1);
            _pos++;
        }

        return v;
    }

    public bool Flag() => F(1) != 0;

    /// <summary>su(n): n magnitude bits, then a sign bit.</summary>
    public int Su(int n)
    {
        var v = F(n);
        return Flag() ? -v : v;
    }
}

/// <summary>What the decoder remembers of a picture held in one of the eight reference slots.</summary>
internal sealed class Vp9Ref
{
    public int DpbSlot;
    public int Width, Height;

    /// <summary>The picture as NV12, kept only for a frame that is not shown when it is decoded, so a later show_existing_frame can show it.</summary>
    public byte[]? Nv12;
}

/// <summary>The fields of one uncompressed header (clause 6.2).</summary>
internal sealed class Vp9FrameHeader
{
    public int Profile;
    public bool ShowExistingFrame;
    public int FrameToShow;
    public int FrameType;                 // 0 key, 1 non-key
    public bool ShowFrame, ErrorResilientMode, IntraOnly;
    public int ResetFrameContext;
    public int RefreshFrameFlags;
    public int[] RefFrameIdx = new int[3];
    public int[] RefFrameSignBias = new int[4];   // by reference frame: 1 last, 2 golden, 3 altref
    public bool AllowHighPrecisionMv;
    public int InterpolationFilter;       // StdVideoVP9InterpolationFilter values
    public bool RefreshFrameContext, FrameParallelDecodingMode;
    public int FrameContextIdx;
    public int BitDepth = 8, ColorSpace, SubsamplingX = 1, SubsamplingY = 1;
    public bool ColorRange;
    public int Width, Height, RenderWidth, RenderHeight;
    public int LoopFilterLevel, LoopFilterSharpness;
    public bool LoopFilterDeltaEnabled, LoopFilterDeltaUpdate;
    public int UpdateRefDeltaMask, UpdateModeDeltaMask;
    public int[] LoopFilterRefDeltas = [1, 0, -1, -1];
    public int[] LoopFilterModeDeltas = [0, 0];
    public int BaseQIdx, DeltaQYDc, DeltaQUvDc, DeltaQUvAc;
    public bool SegmentationEnabled, SegmentationUpdateMap, SegmentationTemporalUpdate, SegmentationUpdateData, SegmentationAbsOrDeltaUpdate;
    public byte[] SegmentationTreeProbs = new byte[7];
    public byte[] SegmentationPredProb = new byte[3];
    public byte[] FeatureEnabled = new byte[8];   // a bit per feature
    public short[] FeatureData = new short[32];   // [segment * 4 + feature]
    public int TileColsLog2, TileRowsLog2;
    public int HeaderSizeInBytes;         // the compressed header
    public int UncompressedSize;          // bytes of this header
    public bool UsePrevFrameMvs;

    public bool FrameIsIntra => FrameType == 0 || IntraOnly;
}

/// <summary>The state that carries from frame to frame while headers are parsed.</summary>
internal sealed class Vp9State
{
    public readonly Vp9Ref?[] Refs = new Vp9Ref?[8];
    public int LastWidth, LastHeight;
    public bool LastShowFrame;
    public bool LastIntraOnly;
    public bool HaveLast;

    // Persistent loop filter and segmentation values (clause 7.2: they carry until setup_past_independence resets them).
    private readonly int[] _lfRef = [1, 0, -1, -1];
    private readonly int[] _lfMode = [0, 0];
    private readonly byte[] _featureEnabled = new byte[8];
    private readonly short[] _featureData = new short[32];
    private readonly byte[] _treeProbs = new byte[7];
    private readonly byte[] _predProb = new byte[3];
    private bool _absOrDelta;
    private int _bitDepth = 8, _colorSpace = 2, _sx = 1, _sy = 1;
    private bool _colorRange;

    public void Reset()
    {
        Array.Clear(Refs);
        HaveLast = false;
    }

    private void PastIndependence()
    {
        Array.Clear(_featureEnabled);
        Array.Clear(_featureData);
        _absOrDelta = false;
        _lfRef[0] = 1;
        _lfRef[1] = 0;
        _lfRef[2] = -1;
        _lfRef[3] = -1;
        _lfMode[0] = 0;
        _lfMode[1] = 0;
    }

    private static void SyncCode(ref Vp9Bits r)
    {
        if (r.F(8) != 0x49 || r.F(8) != 0x83 || r.F(8) != 0x42)
        {
            throw new H264FormatException("A VP9 frame has a bad sync code.");
        }
    }

    private void ColorConfig(ref Vp9Bits r, Vp9FrameHeader h)
    {
        h.BitDepth = h.Profile >= 2 ? (r.Flag() ? 12 : 10) : 8;
        h.ColorSpace = r.F(3);
        if (h.ColorSpace != 7)
        {
            h.ColorRange = r.Flag();
            if (h.Profile is 1 or 3)
            {
                h.SubsamplingX = r.F(1);
                h.SubsamplingY = r.F(1);
                r.F(1);
            }
            else
            {
                h.SubsamplingX = h.SubsamplingY = 1;
            }
        }
        else
        {
            h.ColorRange = true;
            if (h.Profile is 1 or 3)
            {
                h.SubsamplingX = h.SubsamplingY = 0;
                r.F(1);
            }
        }

        _bitDepth = h.BitDepth;
        _colorSpace = h.ColorSpace;
        _sx = h.SubsamplingX;
        _sy = h.SubsamplingY;
        _colorRange = h.ColorRange;
    }

    private static void FrameSize(ref Vp9Bits r, Vp9FrameHeader h)
    {
        h.Width = r.F(16) + 1;
        h.Height = r.F(16) + 1;
    }

    private static void RenderSize(ref Vp9Bits r, Vp9FrameHeader h)
    {
        if (r.Flag())
        {
            h.RenderWidth = r.F(16) + 1;
            h.RenderHeight = r.F(16) + 1;
        }
        else
        {
            h.RenderWidth = h.Width;
            h.RenderHeight = h.Height;
        }
    }

    /// <summary>Reads the uncompressed header of the frame that begins <paramref name="frame"/>. A show_existing_frame header is one byte.</summary>
    public Vp9FrameHeader Parse(ReadOnlySpan<byte> frame)
    {
        var r = new Vp9Bits(frame);
        var h = new Vp9FrameHeader();
        if (r.F(2) != 2)
        {
            throw new H264FormatException("A VP9 frame does not start with the frame marker.");
        }

        var low = r.F(1);
        var high = r.F(1);
        h.Profile = (high << 1) + low;
        if (h.Profile == 3 && r.F(1) != 0)
        {
            throw new H264FormatException("A VP9 profile 3 frame sets a reserved bit.");
        }

        h.ShowExistingFrame = r.Flag();
        if (h.ShowExistingFrame)
        {
            h.FrameToShow = r.F(3);
            h.UncompressedSize = r.BytePosition;
            return h;
        }

        h.FrameType = r.F(1);
        h.ShowFrame = r.Flag();
        h.ErrorResilientMode = r.Flag();
        h.BitDepth = _bitDepth;
        h.ColorSpace = _colorSpace;
        h.SubsamplingX = _sx;
        h.SubsamplingY = _sy;
        h.ColorRange = _colorRange;
        if (h.FrameType == 0)
        {
            SyncCode(ref r);
            ColorConfig(ref r, h);
            FrameSize(ref r, h);
            RenderSize(ref r, h);
            h.RefreshFrameFlags = 0xFF;
        }
        else
        {
            h.IntraOnly = !h.ShowFrame && r.Flag();
            h.ResetFrameContext = h.ErrorResilientMode ? 0 : r.F(2);
            if (h.IntraOnly)
            {
                SyncCode(ref r);
                if (h.Profile > 0)
                {
                    ColorConfig(ref r, h);
                }
                else
                {
                    h.BitDepth = 8;
                    h.ColorSpace = 1;
                    h.SubsamplingX = h.SubsamplingY = 1;
                    _bitDepth = 8;
                    _colorSpace = 1;
                    _sx = _sy = 1;
                }

                h.RefreshFrameFlags = r.F(8);
                FrameSize(ref r, h);
                RenderSize(ref r, h);
            }
            else
            {
                h.RefreshFrameFlags = r.F(8);
                for (var i = 0; i < 3; i++)
                {
                    h.RefFrameIdx[i] = r.F(3);
                    h.RefFrameSignBias[1 + i] = r.F(1);
                }

                var found = false;
                for (var i = 0; i < 3 && !found; i++)
                {
                    if (r.Flag())
                    {
                        var rf = Refs[h.RefFrameIdx[i]] ?? throw new H264FormatException("A VP9 frame refers to a reference slot that holds no picture.");
                        h.Width = rf.Width;
                        h.Height = rf.Height;
                        found = true;
                    }
                }

                if (!found)
                {
                    FrameSize(ref r, h);
                }

                RenderSize(ref r, h);
                h.AllowHighPrecisionMv = r.Flag();
                h.InterpolationFilter = r.Flag() ? 4 : (r.F(2) switch { 0 => 1, 1 => 0, 2 => 2, _ => 3 });
            }
        }

        if (!h.ErrorResilientMode)
        {
            h.RefreshFrameContext = r.Flag();
            h.FrameParallelDecodingMode = r.Flag();
        }
        else
        {
            h.FrameParallelDecodingMode = true;
        }

        h.FrameContextIdx = r.F(2);
        if (h.FrameIsIntra || h.ErrorResilientMode)
        {
            PastIndependence();
        }

        // Clause 7.2: motion vectors of the previous frame are used when it had the same size, was shown and was not intra-only.
        h.UsePrevFrameMvs = HaveLast && LastWidth == h.Width && LastHeight == h.Height && !LastIntraOnly && LastShowFrame && !h.ErrorResilientMode;

        // loop_filter_params
        h.LoopFilterLevel = r.F(6);
        h.LoopFilterSharpness = r.F(3);
        h.LoopFilterDeltaEnabled = r.Flag();
        if (h.LoopFilterDeltaEnabled)
        {
            h.LoopFilterDeltaUpdate = r.Flag();
            if (h.LoopFilterDeltaUpdate)
            {
                for (var i = 0; i < 4; i++)
                {
                    if (r.Flag())
                    {
                        h.UpdateRefDeltaMask |= 1 << i;
                        _lfRef[i] = r.Su(6);
                    }
                }

                for (var i = 0; i < 2; i++)
                {
                    if (r.Flag())
                    {
                        h.UpdateModeDeltaMask |= 1 << i;
                        _lfMode[i] = r.Su(6);
                    }
                }
            }
        }

        Array.Copy(_lfRef, h.LoopFilterRefDeltas, 4);
        Array.Copy(_lfMode, h.LoopFilterModeDeltas, 2);

        // quantization_params
        h.BaseQIdx = r.F(8);
        h.DeltaQYDc = ReadDeltaQ(ref r);
        h.DeltaQUvDc = ReadDeltaQ(ref r);
        h.DeltaQUvAc = ReadDeltaQ(ref r);

        // segmentation_params
        h.SegmentationEnabled = r.Flag();
        if (h.SegmentationEnabled)
        {
            h.SegmentationUpdateMap = r.Flag();
            if (h.SegmentationUpdateMap)
            {
                for (var i = 0; i < 7; i++)
                {
                    _treeProbs[i] = r.Flag() ? (byte)r.F(8) : (byte)255;
                }

                h.SegmentationTemporalUpdate = r.Flag();
                for (var i = 0; i < 3; i++)
                {
                    _predProb[i] = h.SegmentationTemporalUpdate && r.Flag() ? (byte)r.F(8) : (byte)255;
                }
            }

            h.SegmentationUpdateData = r.Flag();
            if (h.SegmentationUpdateData)
            {
                _absOrDelta = r.Flag();
                Array.Clear(_featureEnabled);
                Array.Clear(_featureData);
                ReadOnlySpan<int> bits = [8, 6, 2, 0];
                ReadOnlySpan<bool> signed = [true, true, false, false];
                for (var i = 0; i < 8; i++)
                {
                    for (var j = 0; j < 4; j++)
                    {
                        if (r.Flag())
                        {
                            _featureEnabled[i] |= (byte)(1 << j);
                            var v = r.F(bits[j]);
                            if (signed[j] && r.Flag())
                            {
                                v = -v;
                            }

                            _featureData[i * 4 + j] = (short)v;
                        }
                    }
                }
            }
        }

        h.SegmentationAbsOrDeltaUpdate = _absOrDelta;
        Array.Copy(_treeProbs, h.SegmentationTreeProbs, 7);
        Array.Copy(_predProb, h.SegmentationPredProb, 3);
        Array.Copy(_featureEnabled, h.FeatureEnabled, 8);
        Array.Copy(_featureData, h.FeatureData, 32);

        // tile_info
        var miCols = (h.Width + 7) >> 3;
        var sb64Cols = (miCols + 7) >> 3;
        var minLog2 = 0;
        while ((64 << minLog2) < sb64Cols)
        {
            minLog2++;
        }

        var maxLog2 = 1;
        while ((sb64Cols >> maxLog2) >= 4)
        {
            maxLog2++;
        }

        maxLog2--;
        h.TileColsLog2 = minLog2;
        while (h.TileColsLog2 < maxLog2)
        {
            if (!r.Flag())
            {
                break;
            }

            h.TileColsLog2++;
        }

        h.TileRowsLog2 = r.F(1);
        if (h.TileRowsLog2 == 1)
        {
            h.TileRowsLog2 += r.F(1);
        }

        h.HeaderSizeInBytes = r.F(16);
        h.UncompressedSize = r.BytePosition;
        if (h.HeaderSizeInBytes == 0)
        {
            throw new H264FormatException("A VP9 frame has an empty compressed header.");
        }

        return h;
    }

    private static int ReadDeltaQ(ref Vp9Bits r) => r.Flag() ? r.Su(4) : 0;

    /// <summary>Records what the next frame's header needs from this one, after the frame was decoded.</summary>
    public void FrameDone(Vp9FrameHeader h)
    {
        LastWidth = h.Width;
        LastHeight = h.Height;
        LastShowFrame = h.ShowFrame;
        LastIntraOnly = h.IntraOnly;
        HaveLast = true;
    }
}
