using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OnePlatform.Media;

// Media Foundation's source reader (Microsoft Learn: IMFSourceReader, "Using the Source Reader to Process Media Data"). The COM
// interfaces are called through their vtables by index, so nothing needs built-in COM or reflection. Indexes are the order of the
// methods in mfobjects.h and mfreadwrite.h: IUnknown 0-2, IMFAttributes 3-32, then the interface's own methods.
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsMediaBackend : MediaBackend
{
    private const uint VideoStream = 0xFFFFFFFC;      // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    private const uint AudioStream = 0xFFFFFFFD;      // MF_SOURCE_READER_FIRST_AUDIO_STREAM
    private const uint AllStreams = 0xFFFFFFFE;       // MF_SOURCE_READER_ALL_STREAMS
    private const uint MediaSource = 0xFFFFFFFF;      // MF_SOURCE_READER_MEDIASOURCE
    private const uint EndOfStream = 0x2;
    private const int HrNoMoreTypes = unchecked((int)0xC00D36B9);      // MF_E_NO_MORE_TYPES
    private const int HrInvalidStream = unchecked((int)0xC00D36B3);   // MF_E_INVALIDSTREAMNUMBER: the file has no stream of that kind

    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid Channels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid SamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid PresentationDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid FormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid FormatP010 = new("30313050-0000-0010-8000-00aa00389b71");
    private static readonly Guid FormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid FormatFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private static readonly object s_startLock = new();
    private static bool s_started;

    private nint _reader;
    private readonly MediaInfo _info;
    private readonly string _location;
    private readonly bool _isUrl;

    // Whether a sample has been read from this source reader, which makes it unsafe to move it in an MP3 or Windows Media stream (see Seek).
    private bool _read;
    private readonly bool _seekOnNewReader;
    private readonly int _width;
    private readonly int _height;
    // The decoder's picture can be larger than what is shown (H.265's coded height is a multiple of the block size); the aperture is the shown part.
    private readonly int _codedWidth;
    private readonly int _codedHeight;
    private readonly int _cropX;
    private readonly int _cropY;
    private readonly int _stride;
    // Pictures come out of the reader as NV12 (8 bit) or P010 (10 bit) and are converted here with the stream's own matrix and range, because
    // Media Foundation's converter takes every stream for BT.601. 0 means the reader could only give RGB32, which is copied as it is.
    private readonly int _yuvBits;
    private readonly YuvColor _yuvColor;
    private readonly int _channels;
    private readonly int _rate;
    private long _videoFloor;     // 100 ns; frames that end before this are dropped after a seek
    private long _audioFloor;     // 100 ns; sound before this is trimmed after a seek
    // Media Foundation's MPEG-4 source reports the stored timestamps and does not apply the edit list, so a clip whose pictures are
    // reordered starts at the reorder delay instead of zero. Each stream's first sample is taken as the start of the presentation
    // when it is within half a second of zero.
    private long _videoOrigin;    // 100 ns
    private long _audioOrigin;    // 100 ns
    private bool _videoDone;
    private bool _audioDone;

    public WindowsMediaBackend(string location, bool isUrl = false, bool findOrigins = true)
    {
        _location = location;
        _isUrl = isUrl;
        Startup();
        nint attrs = 0;
        Check(MFCreateAttributes(&attrs, 1), "MFCreateAttributes");
        try
        {
            // Lets the reader insert the colour converter and resampler, so asking for BGRA and float PCM works for any decodable source.
            Check(SetUInt32(attrs, EnableVideoProcessing, 1), "enable video processing");
            nint reader;
            var hr = MFCreateSourceReaderFromURL(location, attrs, &reader);
            if (hr != 0)
            {
                throw Translate(hr, string.Empty, "open " + location);
            }

            _reader = reader;
        }
        finally
        {
            Release(attrs);
        }

        try
        {
            MediaTrackInfo? video = null;
            MediaTrackInfo? audio = null;
            Check(SetStreamSelection(AllStreams, 0), "deselect streams");
            if (TryNativeType(VideoStream, out var vt))
            {
                var codec = CodecName(GetGuid(vt, SubType), video: true);
                var nativeAperture = TryAperture(vt, out var nx, out var ny, out var nw, out var nh);
                Release(vt);
                var probe = MediaProbe.Describe(location, isUrl);
                // The decoder's own formats first; RGB32 stays as the last resort for a stream the reader cannot hand over as 4:2:0.
                var wanted = probe.BitDepth > 8 ? new[] { (FormatP010, 10), (FormatNv12, 8), (FormatRgb32, 0) } : new[] { (FormatNv12, 8), (FormatRgb32, 0) };
                var failure = 0;
                foreach (var (format, bits) in wanted)
                {
                    nint type = 0;
                    Check(MFCreateMediaType(&type), "MFCreateMediaType");
                    try
                    {
                        SetGuid(type, MajorType, MediaTypeVideo);
                        SetGuid(type, SubType, format);
                        failure = SetCurrentMediaType(VideoStream, type);
                    }
                    finally
                    {
                        Release(type);
                    }

                    if (failure == 0)
                    {
                        _yuvBits = bits;
                        break;
                    }
                }

                if (failure != 0)
                {
                    throw Translate(failure, codec, "decode " + codec + " video");
                }

                Check(SetStreamSelection(VideoStream, 1), "select video");
                var cur = CurrentType(VideoStream);
                var size = GetUInt64(cur, FrameSize);
                _codedWidth = _width = (int)(size >> 32);
                _codedHeight = _height = (int)(size & 0xFFFFFFFF);
                var pixelBytes = _yuvBits > 8 ? 2 : _yuvBits == 8 ? 1 : 4;
                var stride = (int)(uint)GetUInt32(cur, DefaultStride, (uint)(_width * pixelBytes));
                _stride = stride == 0 ? _width * pixelBytes : stride;
                var ax = nx; var ay = ny; var aw = nw; var ah = nh;
                if ((nativeAperture || TryAperture(cur, out ax, out ay, out aw, out ah)) && aw > 0 && ah > 0 && ax >= 0 && ay >= 0 && ax + aw <= _codedWidth && ay + ah <= _codedHeight)
                {
                    _cropX = ax;
                    _cropY = ay;
                    _width = aw;
                    _height = ah;
                }

                if (_yuvBits != 0)
                {
                    var c = probe.Color;
                    _yuvColor = YuvColor.FromMatrixCoefficients(c.IsSignalled ? c.Matrix : 2, c.IsSignalled && c.FullRange, _height);
                }

                var rate = GetUInt64(cur, FrameRate);
                var fps = (rate & 0xFFFFFFFF) == 0 ? 0 : (double)(rate >> 32) / (rate & 0xFFFFFFFF);
                Release(cur);
                video = new MediaTrackInfo(MediaTrackKind.Video, codec, _width, _height, fps, 0, 0);
            }

            if (TryNativeType(AudioStream, out var at))
            {
                var subtype = GetGuid(at, SubType);
                var codec = CodecName(subtype, video: false);
                _seekOnNewReader = SeeksOnNewReader(subtype);
                Release(at);
                nint pcm = 0;
                Check(MFCreateMediaType(&pcm), "MFCreateMediaType");
                try
                {
                    SetGuid(pcm, MajorType, MediaTypeAudio);
                    SetGuid(pcm, SubType, FormatFloat);
                    var hr = SetCurrentMediaType(AudioStream, pcm);
                    if (hr != 0)
                    {
                        throw Translate(hr, codec, "decode " + codec + " audio");
                    }
                }
                finally
                {
                    Release(pcm);
                }

                Check(SetStreamSelection(AudioStream, 1), "select audio");
                var cur = CurrentType(AudioStream);
                _channels = (int)GetUInt32(cur, Channels, 2);
                _rate = (int)GetUInt32(cur, SamplesPerSecond, 48000);
                Release(cur);
                audio = new MediaTrackInfo(MediaTrackKind.Audio, codec, 0, 0, 0, _rate, _channels);
            }

            if (video is null && audio is null)
            {
                throw new MediaUnsupportedException(string.Empty, "Media Foundation found no audio or video stream it can decode in " + location + ".");
            }

            _info = new MediaInfo(ReadDuration(), video, audio);
            if (findOrigins)
            {
                Probe(video is not null, audio is not null);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override MediaInfo Info => _info;

    // Reads the first sample of each stream to learn where it starts, then goes back to the beginning. This is also where a
    // codec that cannot be decoded shows up, so it fails Open and not the first read.
    private void Probe(bool video, bool audio)
    {
        const long HalfSecond = 5_000_000;
        if (video && ReadSample(VideoStream, out var vs, out var vt, out _) && vs != 0)
        {
            Release(vs);
            _videoOrigin = vt is > 0 and < HalfSecond ? vt : 0;
        }

        if (audio && ReadSample(AudioStream, out var a, out var at, out _) && a != 0)
        {
            Release(a);
            _audioOrigin = at is > 0 and < HalfSecond ? at : 0;
        }

        Seek(TimeSpan.Zero);
    }

    public static bool Supports(CodecFamily f)
    {
        // Ask Media Foundation for a decoder transform of the codec (MFTEnumEx, MFT_CATEGORY_VIDEO_DECODER / AUDIO_DECODER).
        try
        {
            Startup();
            return f switch
            {
                CodecFamily.H264 => HasDecoder(true, "34363248-0000-0010-8000-00aa00389b71"),
                CodecFamily.Hevc => HasDecoder(true, "43564548-0000-0010-8000-00aa00389b71"),
                CodecFamily.Av1 => HasDecoder(true, "31305641-0000-0010-8000-00aa00389b71"),
                CodecFamily.Vp9 => HasDecoder(true, "30395056-0000-0010-8000-00aa00389b71"),
                CodecFamily.Aac => HasDecoder(false, "00001610-0000-0010-8000-00aa00389b71"),
                CodecFamily.Mp3 => HasDecoder(false, "00000055-0000-0010-8000-00aa00389b71"),
                CodecFamily.Flac => HasDecoder(false, "0000f1ac-0000-0010-8000-00aa00389b71"),
                CodecFamily.Opus => HasDecoder(false, "0000704f-0000-0010-8000-00aa00389b71"),
                CodecFamily.Pcm => true,
                _ => false,
            };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MediaException)
        {
            return false;
        }
    }

    public override void Seek(TimeSpan position)
    {
        // Media Foundation's MP3 and Windows Media sources can leave the next ReadSample waiting for ever when the reader is moved after a sample was read
        // (now and then, on some Windows systems). A reader that has not read yet moves safely, so the seek is made on a new one.
        if (_read && _seekOnNewReader)
        {
            Reopen();
        }

        var t = position.Ticks;
        var pv = new PropVariant { Vt = 20, Value = t + (_info.Video is not null ? _videoOrigin : _audioOrigin) };   // VT_I8, 100 ns units; one seek serves both streams, so video's origin wins
        var timeFormat = Guid.Empty;
        Check(((delegate* unmanaged<nint, Guid*, PropVariant*, int>)Vtbl(_reader)[8])(_reader, &timeFormat, &pv), "seek");
        _videoFloor = t;
        _audioFloor = t;
        _videoDone = false;
        _audioDone = false;
    }

    // The WAVE format tags of MP3 (0x55) and of the Windows Media Audio voice (0x0A), standard, professional and lossless (0x160 to 0x163) codecs.
    private static bool SeeksOnNewReader(Guid subtype) => BitConverter.ToUInt32(subtype.ToByteArray(), 0) is 0x55 or 0x0A or (>= 0x160 and <= 0x163);

    private void Reopen()
    {
        using var fresh = new WindowsMediaBackend(_location, _isUrl, findOrigins: false);
        (_reader, fresh._reader) = (fresh._reader, _reader);
        _read = false;
    }

    public override bool TryReadVideoFrame(out VideoFrame? frame)
    {
        frame = null;
        while (!_videoDone)
        {
            if (!ReadSample(VideoStream, out var sample, out var time, out var end))
            {
                _videoDone = true;
                return false;
            }

            if (sample == 0)
            {
                if (end)
                {
                    _videoDone = true;
                }

                continue;
            }

            time -= _videoOrigin;
            try
            {
                long dur = 0;
                ((delegate* unmanaged<nint, long*, int>)Vtbl(sample)[37])(sample, &dur);
                if (_videoFloor > 0 && dur > 0 && time + dur <= _videoFloor)
                {
                    continue;   // decoded from the keyframe before the seek target: not shown
                }

                frame = CopyFrame(sample, time, dur);
                return true;
            }
            finally
            {
                Release(sample);
            }
        }

        return false;
    }

    public override bool TryReadAudio(out AudioBlock? block)
    {
        block = null;
        while (!_audioDone)
        {
            if (!ReadSample(AudioStream, out var sample, out var time, out var end))
            {
                _audioDone = true;
                return false;
            }

            if (sample == 0)
            {
                if (end)
                {
                    _audioDone = true;
                }

                continue;
            }

            time -= _audioOrigin;
            try
            {
                nint buffer = 0;
                Check(((delegate* unmanaged<nint, nint*, int>)Vtbl(sample)[41])(sample, &buffer), "contiguous buffer");
                try
                {
                    byte* data;
                    uint max, len;
                    Check(((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Vtbl(buffer)[3])(buffer, &data, &max, &len), "lock audio buffer");
                    try
                    {
                        var frames = (int)(len / (uint)(4 * _channels));
                        var skip = 0;
                        if (_audioFloor > time)
                        {
                            skip = (int)Math.Min(frames, (_audioFloor - time) * _rate / TimeSpan.TicksPerSecond);
                        }

                        if (skip >= frames)
                        {
                            continue;
                        }

                        var keep = frames - skip;
                        var b = AudioBlock.Rent(keep, _channels, _rate, TimeSpan.FromTicks(time + (long)skip * TimeSpan.TicksPerSecond / _rate));
                        new ReadOnlySpan<float>(data + (long)skip * _channels * 4, keep * _channels).CopyTo(MemoryMarshal.AsMemory(b.Samples).Span);
                        block = b;
                        return true;
                    }
                    finally
                    {
                        ((delegate* unmanaged<nint, int>)Vtbl(buffer)[4])(buffer);
                    }
                }
                finally
                {
                    Release(buffer);
                }
            }
            finally
            {
                Release(sample);
            }
        }

        return false;
    }

    public override void Dispose()
    {
        var r = _reader;
        _reader = 0;
        if (r != 0)
        {
            Release(r);
        }
    }

    private VideoFrame CopyFrame(nint sample, long time, long duration)
    {
        nint buffer = 0;
        Check(((delegate* unmanaged<nint, nint*, int>)Vtbl(sample)[41])(sample, &buffer), "contiguous buffer");
        try
        {
            byte* data;
            uint max, len;
            Check(((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Vtbl(buffer)[3])(buffer, &data, &max, &len), "lock video buffer");
            try
            {
                var rowBytes = _width * 4;
                var stride = Math.Abs(_stride);
                if (_yuvBits != 0)
                {
                    var bytes = _yuvBits > 8 ? 2 : 1;
                    // Both planes use the stride; the chroma plane has half as many rows.
                    if ((long)stride * (_codedHeight + (_codedHeight + 1) / 2) > len || (long)(_cropX + _width) * bytes > stride)
                    {
                        throw new MediaException("Media Foundation returned a picture smaller than its media type states.");
                    }

                    var picture = VideoFrame.Rent(_width, _height, TimeSpan.FromTicks(time), TimeSpan.FromTicks(duration));
                    Linux.YuvConvert.ToBgra(data, _yuvBits, _codedWidth, _codedHeight, _cropX, _cropY, _width, _height, picture.Writable, _yuvColor, stride);
                    return picture;
                }

                if ((long)stride * (_codedHeight - 1) + (long)(_cropX + _width) * 4 > len)
                {
                    throw new MediaException("Media Foundation returned a picture smaller than its media type states.");
                }

                var f = VideoFrame.Rent(_width, _height, TimeSpan.FromTicks(time), TimeSpan.FromTicks(duration));
                var dst = f.Writable;
                for (var y = 0; y < _height; y++)
                {
                    // A negative default stride means the picture is stored bottom-up, starting with its last row.
                    var srcRow = _stride < 0 ? _codedHeight - 1 - (y + _cropY) : y + _cropY;
                    var src = new ReadOnlySpan<byte>(data + (long)srcRow * stride + (long)_cropX * 4, rowBytes);
                    var row = dst.Slice(y * rowBytes, rowBytes);
                    src.CopyTo(row);
                    for (var x = 3; x < rowBytes; x += 4)
                    {
                        row[x] = 255;   // RGB32 leaves the fourth byte undefined
                    }
                }

                return f;
            }
            finally
            {
                ((delegate* unmanaged<nint, int>)Vtbl(buffer)[4])(buffer);
            }
        }
        finally
        {
            Release(buffer);
        }
    }

    private bool ReadSample(uint stream, out nint sample, out long time, out bool end)
    {
        uint actual, flags;
        long ts;
        nint s;
        var hr = ((delegate* unmanaged<nint, uint, uint, uint*, uint*, long*, nint*, int>)Vtbl(_reader)[9])(_reader, stream, 0, &actual, &flags, &ts, &s);
        if (hr != 0)
        {
            throw Translate(hr, string.Empty, "decode");
        }

        _read = true;
        sample = s;
        time = ts;
        end = (flags & EndOfStream) != 0;
        return !(end && s == 0);
    }

    private TimeSpan? ReadDuration()
    {
        var pv = new PropVariant();
        var id = PresentationDuration;
        var hr = ((delegate* unmanaged<nint, uint, Guid*, PropVariant*, int>)Vtbl(_reader)[12])(_reader, MediaSource, &id, &pv);
        return hr == 0 && pv.Vt == 21 && pv.Value > 0 ? TimeSpan.FromTicks(pv.Value) : null;
    }

    private bool TryNativeType(uint stream, out nint type)
    {
        nint t;
        var hr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)Vtbl(_reader)[5])(_reader, stream, 0, &t);
        type = t;
        if (hr == 0)
        {
            return true;
        }

        if (hr == HrNoMoreTypes || hr == HrInvalidStream)
        {
            return false;
        }

        throw Translate(hr, string.Empty, "read stream types");
    }

    private nint CurrentType(uint stream)
    {
        nint t;
        Check(((delegate* unmanaged<nint, uint, nint*, int>)Vtbl(_reader)[6])(_reader, stream, &t), "current media type");
        return t;
    }

    private int SetStreamSelection(uint stream, int selected) =>
        ((delegate* unmanaged<nint, uint, int, int>)Vtbl(_reader)[4])(_reader, stream, selected);

    private int SetCurrentMediaType(uint stream, nint type) =>
        ((delegate* unmanaged<nint, uint, uint*, nint, int>)Vtbl(_reader)[7])(_reader, stream, null, type);

    private static bool HasDecoder(bool video, string subtype)
    {
        var category = video ? new Guid("d6c02d4b-6833-45b4-971a-05a4b04bab91") : new Guid("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");
        var input = new MftRegisterTypeInfo { MajorType = video ? MediaTypeVideo : MediaTypeAudio, SubType = new Guid(subtype) };
        nint* activate = null;
        uint count = 0;
        // MFT_ENUM_FLAG_SYNCMFT | ASYNCMFT | HARDWARE | SORTANDFILTER-free: any decoder counts.
        var hr = MFTEnumEx(category, 0x1 | 0x2 | 0x4, &input, null, &activate, &count);
        if (hr != 0)
        {
            return false;
        }

        for (uint i = 0; i < count; i++)
        {
            Release(activate[i]);
        }

        if (activate != null)
        {
            CoTaskMemFree(activate);
        }

        return count > 0;
    }

    private static string CodecName(Guid subtype, bool video)
    {
        // The data of the first field is the four-character code (video) or the WAVE format tag (audio) for the base GUIDs.
        var b = subtype.ToByteArray();
        var d1 = BitConverter.ToUInt32(b, 0);
        if (video)
        {
            return d1 switch
            {
                0x34363248 or 0x31435641 or 0x34363248 + 0x1000 => "avc1",
                0x43564548 or 0x31637668 => "hvc1",
                0x31305641 => "av01",
                0x30395056 => "vp09",
                0x30385056 => "vp8",
                _ => FourCc(d1),
            };
        }

        return d1 switch
        {
            0x1610 or 0xFF or 0x1600 => "mp4a.40.2",
            0x55 => "mp3",
            0xF1AC => "flac",
            0x704F => "opus",
            0x1 or 0x3 => "pcm",
            0x6574 => "vorbis",
            _ => "unknown",
        };
    }

    private static string FourCc(uint v)
    {
        Span<char> c = stackalloc char[4];
        for (var i = 0; i < 4; i++)
        {
            var ch = (char)((v >> (8 * i)) & 0xFF);
            c[i] = ch is >= ' ' and < (char)127 ? char.ToLowerInvariant(ch) : '?';
        }

        return new string(c);
    }

    private static MediaException Translate(int hr, string codec, string doing)
    {
        // MF_E_UNSUPPORTED_BYTESTREAM_TYPE, MF_E_TOPO_CODEC_NOT_FOUND, MF_E_INVALIDMEDIATYPE, MF_E_UNSUPPORTED_FORMAT, MF_E_NOT_FOUND-free.
        if (hr is unchecked((int)0xC00D36C4) or unchecked((int)0xC00D5212) or unchecked((int)0xC00D36B4) or unchecked((int)0xC00D36B2) or unchecked((int)0xC00D36E6))
        {
            return new MediaUnsupportedException(codec, $"Media Foundation has no decoder to {doing} (HRESULT 0x{hr:X8}); expected a Media Foundation decoder for {(codec.Length == 0 ? "this container" : codec)}.");
        }

        return new MediaException($"Media Foundation failed to {doing} (HRESULT 0x{hr:X8}).");
    }

    private static void Check(int hr, string doing)
    {
        if (hr < 0)
        {
            throw Translate(hr, string.Empty, doing);
        }
    }

    private static void Startup()
    {
        lock (s_startLock)
        {
            if (s_started)
            {
                return;
            }

            // COINIT_MULTITHREADED; a thread that is already apartment-threaded answers RPC_E_CHANGED_MODE, which is fine for MF.
            _ = CoInitializeEx(0, 0);
            Check(MFStartup(0x00020070, 0), "MFStartup");
            s_started = true;
        }
    }

    private static nint* Vtbl(nint com) => *(nint**)com;

    private static void Release(nint com) => ((delegate* unmanaged<nint, uint>)Vtbl(com)[2])(com);

    // The display aperture, an MFVideoArea, 16 bytes: x and y offsets (16.16 fixed point, each a 16-bit fraction then a 16-bit value) and the size.
    private static bool TryAperture(nint attrs, out int x, out int y, out int w, out int h)
    {
        // MF_MT_MINIMUM_DISPLAY_APERTURE, else MF_MT_GEOMETRIC_APERTURE.
        var keys = stackalloc Guid[2] { new Guid("d7388766-18fe-48c6-a177-ee894867c8c4"), new Guid("66758743-7e5f-400d-980a-aa8596c85696") };
        var buf = stackalloc byte[16];
        uint written = 0;
        x = y = w = h = 0;
        var found = false;
        for (var i = 0; i < 2 && !found; i++)
        {
            var key = keys[i];
            found = ((delegate* unmanaged<nint, Guid*, byte*, uint, uint*, int>)Vtbl(attrs)[15])(attrs, &key, buf, 16, &written) == 0 && written == 16;
        }

        if (!found)
        {
            return false;
        }

        x = *(short*)(buf + 2);
        y = *(short*)(buf + 6);
        w = *(int*)(buf + 8);
        h = *(int*)(buf + 12);
        return true;
    }

    private static int SetUInt32(nint attrs, Guid key, uint value) => ((delegate* unmanaged<nint, Guid*, uint, int>)Vtbl(attrs)[21])(attrs, &key, value);

    private static void SetGuid(nint attrs, Guid key, Guid value) => Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Vtbl(attrs)[24])(attrs, &key, &value), "set attribute");

    private static uint GetUInt32(nint attrs, Guid key, uint fallback)
    {
        uint v;
        return ((delegate* unmanaged<nint, Guid*, uint*, int>)Vtbl(attrs)[7])(attrs, &key, &v) == 0 ? v : fallback;
    }

    private static ulong GetUInt64(nint attrs, Guid key)
    {
        ulong v;
        return ((delegate* unmanaged<nint, Guid*, ulong*, int>)Vtbl(attrs)[8])(attrs, &key, &v) == 0 ? v : 0;
    }

    private static Guid GetGuid(nint attrs, Guid key)
    {
        Guid v;
        return ((delegate* unmanaged<nint, Guid*, Guid*, int>)Vtbl(attrs)[10])(attrs, &key, &v) == 0 ? v : Guid.Empty;
    }

    // PROPVARIANT on 64-bit Windows: 2 bytes type, 6 reserved, then a 16-byte union of which the 64-bit integer cases use the first 8.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)]
        public ushort Vt;

        [FieldOffset(8)]
        public long Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftRegisterTypeInfo
    {
        public Guid MajorType;
        public Guid SubType;
    }

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateAttributes(nint* attributes, uint initialSize);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMediaType(nint* type);

    [LibraryImport("mfplat.dll")]
    private static partial int MFTEnumEx(Guid category, uint flags, MftRegisterTypeInfo* input, MftRegisterTypeInfo* output, nint** activate, uint* count);

    [LibraryImport("mfreadwrite.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateSourceReaderFromURL(string url, nint attributes, nint* reader);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint options);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(void* p);
}
