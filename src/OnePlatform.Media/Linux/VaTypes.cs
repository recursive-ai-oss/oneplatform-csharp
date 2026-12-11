using System.Runtime.CompilerServices;

namespace OnePlatform.Media.Linux;

// The parameter buffers libva takes for video decode, laid out as libva's public headers (va.h, va_dec_hevc.h, va_dec_vp9.h,
// va_dec_av1.h) define them. Bit-field unions are plain 32-bit words here; the Pack helpers place each flag at the bit the header's
// declaration order gives it (C bit-fields are filled from the least significant bit on the little-endian targets libva runs on).
// Arrays of structs are InlineArray types, arrays of integers are fixed buffers, so every struct is blittable.

[InlineArray(8)] internal struct VaArray8<T> { private T _e; }

[InlineArray(15)] internal struct VaArray15<T> { private T _e; }

[InlineArray(16)] internal struct VaArray16<T> { private T _e; }

[InlineArray(32)] internal struct VaArray32<T> { private T _e; }

[InlineArray(7)] internal struct VaArray7<T> { private T _e; }

/// <summary>Placement of flags and small fields in the 32-bit words libva declares as bit-field unions.</summary>
internal ref struct VaBits
{
    private uint _v;
    private int _at;

    public readonly uint Value => _v;

    public void Put(int bits, int value)
    {
        _v |= ((uint)value & (uint)((1UL << bits) - 1)) << _at;
        _at += bits;
    }

    public void Put(bool flag) => Put(1, flag ? 1 : 0);
}

/// <summary>VAPictureH264: a decoded picture the picture or its slices name (clause 8.2.1 order counts, flags per va.h).</summary>
internal struct VaPictureH264
{
    public const uint Invalid = 1, TopField = 2, BottomField = 4, ShortTerm = 8, LongTerm = 0x10, NonExisting = 0x20;

    public uint PictureId;
    public uint FrameIdx;
    public uint Flags;
    public int TopFieldOrderCnt;
    public int BottomFieldOrderCnt;
    public uint Reserved0, Reserved1, Reserved2, Reserved3;

    public static VaPictureH264 None => new() { PictureId = 0xFFFFFFFF, Flags = Invalid };
}

internal unsafe struct VaPictureParameterBufferH264
{
    public VaPictureH264 CurrPic;
    public VaArray16<VaPictureH264> ReferenceFrames;
    public ushort PictureWidthInMbsMinus1;
    public ushort PictureHeightInMbsMinus1;
    public byte BitDepthLumaMinus8;
    public byte BitDepthChromaMinus8;
    public byte NumRefFrames;
    public uint SeqFields;
    public byte NumSliceGroupsMinus1;
    public byte SliceGroupMapType;
    public ushort SliceGroupChangeRateMinus1;
    public sbyte PicInitQpMinus26;
    public sbyte PicInitQsMinus26;
    public sbyte ChromaQpIndexOffset;
    public sbyte SecondChromaQpIndexOffset;
    public uint PicFields;
    public ushort FrameNum;
    public fixed uint Reserved[8];
}

internal unsafe struct VaIqMatrixBufferH264
{
    public fixed byte ScalingList4x4[6 * 16];
    public fixed byte ScalingList8x8[2 * 64];
    public fixed uint Reserved[4];
}

internal unsafe struct VaSliceParameterBufferH264
{
    public uint SliceDataSize;
    public uint SliceDataOffset;
    public uint SliceDataFlag;
    public ushort SliceDataBitOffset;
    public ushort FirstMbInSlice;
    public byte SliceType;
    public byte DirectSpatialMvPredFlag;
    public byte NumRefIdxL0ActiveMinus1;
    public byte NumRefIdxL1ActiveMinus1;
    public byte CabacInitIdc;
    public sbyte SliceQpDelta;
    public byte DisableDeblockingFilterIdc;
    public sbyte SliceAlphaC0OffsetDiv2;
    public sbyte SliceBetaOffsetDiv2;
    public VaArray32<VaPictureH264> RefPicList0;
    public VaArray32<VaPictureH264> RefPicList1;
    public byte LumaLog2WeightDenom;
    public byte ChromaLog2WeightDenom;
    public byte LumaWeightL0Flag;
    public fixed short LumaWeightL0[32];
    public fixed short LumaOffsetL0[32];
    public byte ChromaWeightL0Flag;
    public fixed short ChromaWeightL0[32 * 2];
    public fixed short ChromaOffsetL0[32 * 2];
    public byte LumaWeightL1Flag;
    public fixed short LumaWeightL1[32];
    public fixed short LumaOffsetL1[32];
    public byte ChromaWeightL1Flag;
    public fixed short ChromaWeightL1[32 * 2];
    public fixed short ChromaOffsetL1[32 * 2];
    public fixed uint Reserved[4];
}

/// <summary>VAPictureHEVC.</summary>
internal struct VaPictureHevc
{
    public const uint Invalid = 1, LongTermReference = 8, StCurrBefore = 0x10, StCurrAfter = 0x20, LtCurr = 0x40;

    public uint PictureId;
    public int PicOrderCnt;
    public uint Flags;
    public uint Reserved0, Reserved1, Reserved2, Reserved3;

    public static VaPictureHevc None => new() { PictureId = 0xFFFFFFFF, Flags = Invalid };
}

internal unsafe struct VaPictureParameterBufferHevc
{
    public VaPictureHevc CurrPic;
    public VaArray15<VaPictureHevc> ReferenceFrames;
    public ushort PicWidthInLumaSamples;
    public ushort PicHeightInLumaSamples;
    public uint PicFields;
    public byte SpsMaxDecPicBufferingMinus1;
    public byte BitDepthLumaMinus8;
    public byte BitDepthChromaMinus8;
    public byte PcmSampleBitDepthLumaMinus1;
    public byte PcmSampleBitDepthChromaMinus1;
    public byte Log2MinLumaCodingBlockSizeMinus3;
    public byte Log2DiffMaxMinLumaCodingBlockSize;
    public byte Log2MinTransformBlockSizeMinus2;
    public byte Log2DiffMaxMinTransformBlockSize;
    public byte Log2MinPcmLumaCodingBlockSizeMinus3;
    public byte Log2DiffMaxMinPcmLumaCodingBlockSize;
    public byte MaxTransformHierarchyDepthIntra;
    public byte MaxTransformHierarchyDepthInter;
    public sbyte InitQpMinus26;
    public byte DiffCuQpDeltaDepth;
    public sbyte PpsCbQpOffset;
    public sbyte PpsCrQpOffset;
    public byte Log2ParallelMergeLevelMinus2;
    public byte NumTileColumnsMinus1;
    public byte NumTileRowsMinus1;
    public fixed ushort ColumnWidthMinus1[19];
    public fixed ushort RowHeightMinus1[21];
    public uint SliceParsingFields;
    public byte Log2MaxPicOrderCntLsbMinus4;
    public byte NumShortTermRefPicSets;
    public byte NumLongTermRefPicSps;
    public byte NumRefIdxL0DefaultActiveMinus1;
    public byte NumRefIdxL1DefaultActiveMinus1;
    public sbyte PpsBetaOffsetDiv2;
    public sbyte PpsTcOffsetDiv2;
    public byte NumExtraSliceHeaderBits;
    public uint StRpsBits;
    public fixed uint Reserved[8];
}

internal unsafe struct VaIqMatrixBufferHevc
{
    public fixed byte ScalingList4x4[6 * 16];
    public fixed byte ScalingList8x8[6 * 64];
    public fixed byte ScalingList16x16[6 * 64];
    public fixed byte ScalingList32x32[2 * 64];
    public fixed byte ScalingListDC16x16[6];
    public fixed byte ScalingListDC32x32[2];
    public fixed uint Reserved[4];
}

internal unsafe struct VaSliceParameterBufferHevc
{
    public uint SliceDataSize;
    public uint SliceDataOffset;
    public uint SliceDataFlag;
    public uint SliceDataByteOffset;
    public uint SliceSegmentAddress;
    public fixed byte RefPicList[2 * 15];
    public uint LongSliceFlags;
    public byte CollocatedRefIdx;
    public byte NumRefIdxL0ActiveMinus1;
    public byte NumRefIdxL1ActiveMinus1;
    public sbyte SliceQpDelta;
    public sbyte SliceCbQpOffset;
    public sbyte SliceCrQpOffset;
    public sbyte SliceBetaOffsetDiv2;
    public sbyte SliceTcOffsetDiv2;
    public byte LumaLog2WeightDenom;
    public sbyte DeltaChromaLog2WeightDenom;
    public fixed sbyte DeltaLumaWeightL0[15];
    public fixed sbyte LumaOffsetL0[15];
    public fixed sbyte DeltaChromaWeightL0[15 * 2];
    public fixed sbyte ChromaOffsetL0[15 * 2];
    public fixed sbyte DeltaLumaWeightL1[15];
    public fixed sbyte LumaOffsetL1[15];
    public fixed sbyte DeltaChromaWeightL1[15 * 2];
    public fixed sbyte ChromaOffsetL1[15 * 2];
    public byte FiveMinusMaxNumMergeCand;
    public ushort NumEntryPointOffsets;
    public ushort EntryOffsetToSubsetArray;
    public ushort SliceDataNumEmuPrevnBytes;
    public fixed uint Reserved[2];
}

internal unsafe struct VaDecPictureParameterBufferVp9
{
    public ushort FrameWidth;
    public ushort FrameHeight;
    public fixed uint ReferenceFrames[8];
    public uint PicFields;
    public byte FilterLevel;
    public byte SharpnessLevel;
    public byte Log2TileRows;
    public byte Log2TileColumns;
    public byte FrameHeaderLengthInBytes;
    public ushort FirstPartitionSize;
    public fixed byte MbSegmentTreeProbs[7];
    public fixed byte SegmentPredProbs[3];
    public byte Profile;
    public byte BitDepth;
    public fixed uint Reserved[8];
}

internal unsafe struct VaSegmentParameterVp9
{
    public ushort SegmentFlags;
    public fixed byte FilterLevel[4 * 2];
    public short LumaAcQuantScale;
    public short LumaDcQuantScale;
    public short ChromaAcQuantScale;
    public short ChromaDcQuantScale;
    public fixed uint Reserved[4];
}

internal unsafe struct VaSliceParameterBufferVp9
{
    public uint SliceDataSize;
    public uint SliceDataOffset;
    public uint SliceDataFlag;
    public VaArray8<VaSegmentParameterVp9> SegParam;
    public fixed uint Reserved[4];
}

internal unsafe struct VaSegmentationStructAv1
{
    public uint SegmentInfoFields;
    public fixed short FeatureData[8 * 8];
    public fixed byte FeatureMask[8];
    public fixed uint Reserved[4];
}

internal unsafe struct VaFilmGrainStructAv1
{
    public uint FilmGrainInfoFields;
    public ushort GrainSeed;
    public byte NumYPoints;
    public fixed byte PointYValue[14];
    public fixed byte PointYScaling[14];
    public byte NumCbPoints;
    public fixed byte PointCbValue[10];
    public fixed byte PointCbScaling[10];
    public byte NumCrPoints;
    public fixed byte PointCrValue[10];
    public fixed byte PointCrScaling[10];
    public fixed sbyte ArCoeffsY[24];
    public fixed sbyte ArCoeffsCb[25];
    public fixed sbyte ArCoeffsCr[25];
    public byte CbMult;
    public byte CbLumaMult;
    public ushort CbOffset;
    public byte CrMult;
    public byte CrLumaMult;
    public ushort CrOffset;
    public fixed uint Reserved[4];
}

internal unsafe struct VaWarpedMotionParamsAv1
{
    public int WmType;
    public fixed int WmMat[8];
    public byte Invalid;
    public fixed uint Reserved[4];
}

internal unsafe struct VaDecPictureParameterBufferAv1
{
    public byte Profile;
    public byte OrderHintBitsMinus1;
    public byte BitDepthIdx;
    public byte MatrixCoefficients;
    public uint SeqInfoFields;
    public uint CurrentFrame;
    public uint CurrentDisplayPicture;
    public byte AnchorFramesNum;
    public uint* AnchorFramesList;
    public ushort FrameWidthMinus1;
    public ushort FrameHeightMinus1;
    public ushort OutputFrameWidthInTilesMinus1;
    public ushort OutputFrameHeightInTilesMinus1;
    public fixed uint RefFrameMap[8];
    public fixed byte RefFrameIdx[7];
    public byte PrimaryRefFrame;
    public byte OrderHint;
    public VaSegmentationStructAv1 SegInfo;
    public VaFilmGrainStructAv1 FilmGrainInfo;
    public byte TileCols;
    public byte TileRows;
    public fixed ushort WidthInSbsMinus1[63];
    public fixed ushort HeightInSbsMinus1[63];
    public ushort TileCountMinus1;
    public ushort ContextUpdateTileId;
    public uint PicInfoFields;
    public byte SuperresScaleDenominator;
    public byte InterpFilter;
    public fixed byte FilterLevel[2];
    public byte FilterLevelU;
    public byte FilterLevelV;
    public byte LoopFilterInfoFields;
    public fixed sbyte RefDeltas[8];
    public fixed sbyte ModeDeltas[2];
    public byte BaseQindex;
    public sbyte YDcDeltaQ;
    public sbyte UDcDeltaQ;
    public sbyte UAcDeltaQ;
    public sbyte VDcDeltaQ;
    public sbyte VAcDeltaQ;
    public ushort QmatrixFields;
    public uint ModeControlFields;
    public byte CdefDampingMinus3;
    public byte CdefBits;
    public fixed byte CdefYStrengths[8];
    public fixed byte CdefUvStrengths[8];
    public ushort LoopRestorationFields;
    public VaArray7<VaWarpedMotionParamsAv1> Wm;
    public fixed uint Reserved[8];
}

internal unsafe struct VaSliceParameterBufferAv1
{
    public uint SliceDataSize;
    public uint SliceDataOffset;
    public uint SliceDataFlag;
    public ushort TileRow;
    public ushort TileColumn;
    public ushort TgStart;
    public ushort TgEnd;
    public byte AnchorFrameIdx;
    public ushort TileIdxInTileList;
    public fixed uint Reserved[4];
}

/// <summary>VAImageFormat.</summary>
internal unsafe struct VaImageFormat
{
    public uint Fourcc;
    public uint ByteOrder;
    public uint BitsPerPixel;
    public uint Depth;
    public uint RedMask, GreenMask, BlueMask, AlphaMask;
    public fixed uint Reserved[4];
}

/// <summary>VAImage: a surface's pixels as a buffer with plane pitches and offsets.</summary>
internal unsafe struct VaImage
{
    public uint ImageId;
    public VaImageFormat Format;
    public uint Buf;
    public ushort Width;
    public ushort Height;
    public uint DataSize;
    public uint NumPlanes;
    public fixed uint Pitches[3];
    public fixed uint Offsets[3];
    public int NumPaletteEntries;
    public int EntryBytes;
    public fixed sbyte ComponentOrder[4];
    public fixed uint Reserved[4];
}

/// <summary>VASurfaceAttrib with an integer value.</summary>
internal struct VaSurfaceAttrib
{
    public int Type;
    public uint Flags;
    public int ValueType;
    public long Value;
}

internal struct VaConfigAttrib
{
    public int Type;
    public uint Value;
}
