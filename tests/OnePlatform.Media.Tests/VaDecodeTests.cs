using System.Runtime.InteropServices;
using OnePlatform.Media.Linux;
using RecursiveAI.OneMedia;
using OneMediaApi = RecursiveAI.OneMedia.Media;

namespace OnePlatform.Media.Tests;

/// <summary>A VA-API device that records what the decoders send and fills surfaces with mid-grey, so the whole decoder path runs without a GPU.</summary>
internal sealed class FakeVaDevice(params int[] profiles) : IVaDevice
{
    public readonly List<FakeVaSession> Sessions = [];

    public string Name => "fake";

    public bool Supports(int profile) => Array.IndexOf(profiles, profile) >= 0;

    public IVaSession Open(int profile, int bitDepth, int width, int height, int surfaces)
    {
        var s = new FakeVaSession(profile, bitDepth, width, height, surfaces);
        Sessions.Add(s);
        return s;
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeVaSession(int profile, int bitDepth, int width, int height, int surfaces) : IVaSession
{
    public readonly int Profile = profile, BitDepth = bitDepth, Width = width, Height = height, Surfaces = surfaces;
    public readonly List<(int Target, byte[] Picture, byte[] Iq, byte[] Slices, int SliceCount, byte[] Data)> Calls = [];
    public bool Disposed;

    public uint SurfaceId(int index) => 0x100u + (uint)index;

    public void Decode(int target, ReadOnlySpan<byte> pictureParams, ReadOnlySpan<byte> iqMatrix, ReadOnlySpan<byte> sliceParams, int sliceCount, ReadOnlySpan<byte> sliceData)
    {
        Assert.InRange(target, 0, Surfaces - 1);
        Calls.Add((target, pictureParams.ToArray(), iqMatrix.ToArray(), sliceParams.ToArray(), sliceCount, sliceData.ToArray()));
    }

    public unsafe void Read(int surface, int w, int h, byte* planes)
    {
        Assert.Equal(Width, w);
        Assert.Equal(Height, h);
        var n = w * h * 3 / 2 * (BitDepth > 8 ? 2 : 1);
        new Span<byte>(planes, n).Fill(0x80);
    }

    public void Dispose() => Disposed = true;

    public T Picture<T>(int call) where T : unmanaged => MemoryMarshal.Read<T>(Calls[call].Picture);

    public T Slice<T>(int call, int i) where T : unmanaged => MemoryMarshal.Read<T>(Calls[call].Slices.AsSpan(i * Marshal.SizeOf<T>()));
}

/// <summary>A collection that runs with no other test, for tests that change what every decoder sees.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideVaApi
{
    /// <summary>The collection's name.</summary>
    public const string Name = "Process-wide VA-API state";
}

/// <summary>
/// Runs each decoder over the committed clips against a recording device: every picture's parameter buffers are checked for the values the
/// stream's headers and the libva headers call for. Nothing here opens a graphics device. These tests install a fake device and set an
/// environment variable for the whole process, so the collection runs alone: no other test may open a decoder meanwhile.
/// </summary>
[Collection(ProcessWideVaApi.Name)]
public unsafe class VaDecodeTests : IDisposable
{
    private readonly FakeVaDevice _dev = new(VaProfile.H264High, VaProfile.H264Main, VaProfile.H264ConstrainedBaseline, VaProfile.H264High10, VaProfile.HevcMain, VaProfile.HevcMain10, VaProfile.Vp9Profile0, VaProfile.Vp9Profile2, VaProfile.Av1Profile0);

    public VaDecodeTests() => VaApi.TestDevice = () => _dev;

    public void Dispose()
    {
        VaApi.TestDevice = null;
        GC.SuppressFinalize(this);
    }

    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", name);

    private static (List<VideoFrame> Frames, int Packets) Run(string clip, Func<MediaTrack, IVideoDecoder> make)
    {
        using var media = OneMediaApi.Open(Data(clip), TestContext.Current.CancellationToken);
        var track = media.Video!;
        for (var i = 0; i < media.Tracks.Count; i++)
        {
            media.Demuxer!.SetTrackEnabled(i, i == track.Index);
        }

        using var dec = make(track);
        var frames = new List<VideoFrame>();
        var packets = 0;
        while (media.Demuxer!.TryReadPacket(out var packet))
        {
            packets++;
            dec.Decode(packet.Data, track.PresentationTime(packet.Info).ToTimeSpan(), packet.Info.Duration.IsKnown ? packet.Info.Duration.ToTimeSpan() : TimeSpan.Zero, frames);
        }

        dec.Flush(frames);
        return (frames, packets);
    }

    private static string Codec(MediaTrack t) => t.Rfc6381Codec() ?? t.Codec.Name;

    [Theory]
    [InlineData("bars8-h264.mp4", VaProfile.H264High, 8)]
    [InlineData("h264-baseline.mp4", VaProfile.H264ConstrainedBaseline, 8)]
    [InlineData("h264-aac.mp4", VaProfile.H264High, 8)]
    public void H264PicturesCarryTheirHeadersValues(string clip, int profile, int depth)
    {
        var (frames, packets) = Run(clip, t => new VaH264Decoder(Codec(t), t.Configuration.Data));
        try
        {
            Assert.Equal(packets, frames.Count);
            var s = _dev.Sessions[^1];
            Assert.Equal(profile, s.Profile);
            Assert.Equal(depth, s.BitDepth);
            Assert.Equal(packets, s.Calls.Count);
            var first = s.Picture<VaPictureParameterBufferH264>(0);
            Assert.Equal(0u, first.CurrPic.Flags);
            Assert.Equal(s.SurfaceId(s.Calls[0].Target), first.CurrPic.PictureId);
            Assert.Equal(0xFFFFFFFFu, first.ReferenceFrames[0].PictureId);   // an IDR has nothing to refer to
            Assert.Equal((s.Width / 16) - 1, first.PictureWidthInMbsMinus1);

            var sawInter = false;
            for (var c = 0; c < s.Calls.Count; c++)
            {
                var pic = s.Picture<VaPictureParameterBufferH264>(c);
                var slice = s.Slice<VaSliceParameterBufferH264>(c, 0);
                var type = slice.SliceType;
                var entropy = (pic.PicFields & 1) != 0;
                // The slice data starts after the header; with CABAC the bits up to the next byte boundary are all ones (clause 7.3.4).
                var nal = s.Calls[c].Data.AsSpan((int)slice.SliceDataOffset, (int)slice.SliceDataSize);
                var rbsp = H264Nal.Rbsp(nal);
                var headerBits = slice.SliceDataBitOffset - 8;
                Assert.InRange(headerBits, 1, rbsp.Length * 8);
                if (entropy)
                {
                    for (var bit = headerBits; (bit & 7) != 0; bit++)
                    {
                        Assert.Equal(1, (rbsp[bit >> 3] >> (7 - (bit & 7))) & 1);
                    }
                }

                if (type is 0 or 1)
                {
                    sawInter = true;
                    var n0 = slice.NumRefIdxL0ActiveMinus1 + 1;
                    for (var i = 0; i < n0; i++)
                    {
                        Assert.NotEqual(0xFFFFFFFFu, slice.RefPicList0[i].PictureId);
                    }

                    Assert.Equal(0xFFFFFFFFu, slice.RefPicList0[n0].PictureId);
                    if (type == 1)
                    {
                        for (var i = 0; i <= slice.NumRefIdxL1ActiveMinus1; i++)
                        {
                            Assert.NotEqual(0xFFFFFFFFu, slice.RefPicList1[i].PictureId);
                        }
                    }

                    // Every list entry is one of the picture's reference frames.
                    for (var i = 0; i < n0; i++)
                    {
                        var id = slice.RefPicList0[i].PictureId;
                        var found = false;
                        for (var k = 0; k < 16; k++)
                        {
                            found |= pic.ReferenceFrames[k].PictureId == id;
                        }

                        Assert.True(found);
                    }
                }
            }

            Assert.True(sawInter || packets < 2);
        }
        finally
        {
            foreach (var f in frames)
            {
                f.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("bars8-h265.mp4", VaProfile.HevcMain)]
    [InlineData("bars10-h265.mp4", VaProfile.HevcMain10)]
    [InlineData("h265.mp4", VaProfile.HevcMain)]
    public void H265PicturesCarryTheirHeadersValues(string clip, int profile)
    {
        var (frames, packets) = Run(clip, t => new VaH265Decoder(Codec(t), t.Configuration.Data));
        try
        {
            Assert.Equal(packets, frames.Count);
            var s = _dev.Sessions[^1];
            Assert.Equal(profile, s.Profile);
            Assert.Equal(s.Calls.Count, packets);
            var sawInter = false;
            for (var c = 0; c < s.Calls.Count; c++)
            {
                var pic = s.Picture<VaPictureParameterBufferHevc>(c);
                var slice = s.Slice<VaSliceParameterBufferHevc>(c, 0);
                Assert.Equal(s.SurfaceId(s.Calls[c].Target), pic.CurrPic.PictureId);
                Assert.True(slice.SliceDataByteOffset > 2 && slice.SliceDataByteOffset < slice.SliceDataSize);
                var type = (slice.LongSliceFlags >> 2) & 3;
                var last = s.Slice<VaSliceParameterBufferHevc>(c, s.Calls[c].SliceCount - 1);
                Assert.Equal(1u, last.LongSliceFlags & 1);   // LastSliceOfPic
                if (type != 2)
                {
                    sawInter = true;
                    var used = 0;
                    for (var k = 0; k < 15; k++)
                    {
                        used += pic.ReferenceFrames[k].PictureId != 0xFFFFFFFFu ? 1 : 0;
                    }

                    for (var i = 0; i <= slice.NumRefIdxL0ActiveMinus1; i++)
                    {
                        Assert.InRange((int)slice.RefPicList[i], 0, used - 1);
                    }
                }

                // The alignment bit that ends the header sits in the last header byte, so that byte is not zero.
                var nal = s.Calls[c].Data.AsSpan((int)slice.SliceDataOffset, (int)slice.SliceDataSize);
                var rbsp = H264Nal.Rbsp(nal, 2);
                Assert.NotEqual(0, rbsp[(int)slice.SliceDataByteOffset - 2 - 1]);
            }

            Assert.True(sawInter || packets < 2);
        }
        finally
        {
            foreach (var f in frames)
            {
                f.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("bars8-vp9.mp4", VaProfile.Vp9Profile0, 8)]
    [InlineData("bars10-vp9.mp4", VaProfile.Vp9Profile2, 10)]
    [InlineData("vp9.mp4", VaProfile.Vp9Profile0, 8)]
    public void Vp9FramesCarryTheirHeadersValues(string clip, int profile, int depth)
    {
        var (frames, packets) = Run(clip, t => new VaVp9Decoder(Codec(t)));
        try
        {
            Assert.True(frames.Count > 0 && packets > 0);
            var s = _dev.Sessions[^1];
            Assert.Equal(profile, s.Profile);
            Assert.Equal(depth, s.BitDepth);
            var key = s.Picture<VaDecPictureParameterBufferVp9>(0);
            Assert.Equal(depth, key.BitDepth);
            Assert.Equal(0u, (key.PicFields >> 2) & 1);   // frame_type: a key frame first
            Assert.True(key.FrameWidth > 0 && key.FrameHeight > 0);
            Assert.True(key.FrameHeaderLengthInBytes > 0 && key.FirstPartitionSize > 0);
            var seg = s.Slice<VaSliceParameterBufferVp9>(0, 0);
            Assert.Equal((uint)s.Calls[0].Data.Length, seg.SliceDataSize);
            Assert.Equal(depth == 8 ? 1336 : 5347, Vp9QuantTables.DcQ(depth, 255));
            Assert.Equal(depth == 8 ? 1828 : 7312, Vp9QuantTables.AcQ(depth, 255));
            // With no segmentation every segment holds the base quantizer's scales.
            Assert.Equal(seg.SegParam[0].LumaAcQuantScale, seg.SegParam[7].LumaAcQuantScale);
            Assert.True(seg.SegParam[0].LumaAcQuantScale > 0);
        }
        finally
        {
            foreach (var f in frames)
            {
                f.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("bars8-av1.mp4", 8)]
    [InlineData("bars10-av1.mp4", 10)]
    [InlineData("av1.mp4", 8)]
    public void Av1FramesCarryTheirHeadersValues(string clip, int depth)
    {
        var (frames, packets) = Run(clip, t => new VaAv1Decoder(Codec(t), t.Configuration.Data));
        try
        {
            Assert.True(frames.Count > 0 && packets > 0);
            var s = _dev.Sessions[^1];
            Assert.Equal(VaProfile.Av1Profile0, s.Profile);
            Assert.Equal(depth, s.BitDepth);
            var pic = s.Picture<VaDecPictureParameterBufferAv1>(0);
            Assert.Equal(depth == 8 ? 0 : 1, pic.BitDepthIdx);
            Assert.Equal(s.SurfaceId(s.Calls[0].Target), pic.CurrentFrame);
            Assert.Equal(0u, pic.PicInfoFields & 3);   // key frame
            Assert.Equal(8, pic.SuperresScaleDenominator);
            for (var c = 0; c < s.Calls.Count; c++)
            {
                var call = s.Calls[c];
                var p = s.Picture<VaDecPictureParameterBufferAv1>(c);
                Assert.Equal(p.TileCols * p.TileRows, call.SliceCount);
                for (var i = 0; i < call.SliceCount; i++)
                {
                    var sl = s.Slice<VaSliceParameterBufferAv1>(c, i);
                    Assert.True(sl.SliceDataSize > 0 && sl.SliceDataOffset + sl.SliceDataSize <= call.Data.Length);
                    Assert.Equal(i / p.TileCols, sl.TileRow);
                    Assert.Equal(i % p.TileCols, sl.TileColumn);
                }
            }
        }
        finally
        {
            foreach (var f in frames)
            {
                f.Dispose();
            }
        }
    }

    [Fact]
    public void FramesAreConvertedFromTheReadBackPlanes()
    {
        var (frames, _) = Run("bars8-h264.mp4", t => new VaH264Decoder(Codec(t), t.Configuration.Data));
        try
        {
            // The fake fills every surface with luma and chroma 128: a grey of about 130 once the limited range is expanded.
            var f = frames[0];
            Assert.Equal(_dev.Sessions[^1].Width >= f.Width ? f.Width : 0, f.Width);
            var px = f.Pixels.Span;
            Assert.InRange(px[0], 120, 140);
            Assert.Equal(255, px[3]);
        }
        finally
        {
            foreach (var f in frames)
            {
                f.Dispose();
            }
        }
    }

    [Fact]
    public void AMissingCodecIsATypedErrorNamingWhatWasExpected()
    {
        var only264 = new FakeVaDevice(VaProfile.H264High);
        VaApi.TestDevice = () => only264;
        var ex = Assert.Throws<MediaUnsupportedException>(() => new VaVp9Decoder("vp09.00.10.08"));
        Assert.Contains("libva", ex.Message);
        Assert.Contains("VP9", ex.Message);
        Assert.Contains("Vulkan", ex.Message);
        Assert.False(VaVp9Decoder.Supported);
        Assert.True(VaH264Decoder.Supported);
    }

    [Fact]
    public void ADriverThatLacksTheStreamsProfileIsATypedErrorAtTheFirstPicture()
    {
        // Main 10 is there but the clip is 8-bit High: the device decodes only 10-bit H.265, so opening H.264 already fails.
        VaApi.TestDevice = () => new FakeVaDevice(VaProfile.HevcMain10);
        Assert.Throws<MediaUnsupportedException>(() => Run("bars8-h264.mp4", t => new VaH264Decoder(Codec(t), t.Configuration.Data)));
    }

    [Fact]
    public void SwitchingVaApiOffFindsNoDevice()
    {
        VaApi.TestDevice = null;
        var old = Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VAAPI");
        Environment.SetEnvironmentVariable("ONEPLATFORM_MEDIA_VAAPI", "0");
        try
        {
            // Without the switch this would try the machine's render nodes; with it the loader reports nothing and no device is opened.
            Assert.Null(VaApi.TryLoad());
            Assert.False(VaH264Decoder.Supported);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ONEPLATFORM_MEDIA_VAAPI", old);
        }
    }

    [Fact]
    public void ResetForgetsReferencesSoASeekedStreamStartsClean()
    {
        using var media = OneMediaApi.Open(Data("bars8-h264.mp4"), TestContext.Current.CancellationToken);
        var track = media.Video!;
        for (var i = 0; i < media.Tracks.Count; i++)
        {
            media.Demuxer!.SetTrackEnabled(i, i == track.Index);
        }

        using var dec = new VaH264Decoder(Codec(track), track.Configuration.Data);
        var frames = new List<VideoFrame>();
        var n = 0;
        while (n < 6 && media.Demuxer!.TryReadPacket(out var p))
        {
            dec.Decode(p.Data, TimeSpan.FromMilliseconds(40 * n++), TimeSpan.FromMilliseconds(40), frames);
        }

        dec.Reset();
        media.Demuxer!.Seek(MediaTime.FromTimeSpan(TimeSpan.Zero), SeekMode.PreviousKeyframe);
        var before = _dev.Sessions[^1].Calls.Count;
        Assert.True(media.Demuxer.TryReadPacket(out var first));
        dec.Decode(first.Data, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), frames);
        var pic = _dev.Sessions[^1].Picture<VaPictureParameterBufferH264>(before);
        Assert.Equal(0xFFFFFFFFu, pic.ReferenceFrames[0].PictureId);
        foreach (var f in frames)
        {
            f.Dispose();
        }
    }
}
