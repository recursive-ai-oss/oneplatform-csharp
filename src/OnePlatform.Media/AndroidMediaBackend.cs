using System.Runtime.InteropServices;

namespace OnePlatform.Media;

// Android: MediaExtractor reads the container and MediaCodec decodes, both reached through the JNI function table
// (android.media reference). Each stream (video, sound) has its own extractor and codec, since the two are read at different paces.
// A JNI environment belongs to one thread, so each call attaches the calling thread on first use.
internal sealed unsafe class AndroidMediaBackend : MediaBackend
{
    [ThreadStatic]
    private static AndroidJni? t_jni;

    private readonly MediaInfo _info;
    private readonly CodecStream? _video;
    private readonly CodecStream? _audio;
    private bool _disposed;

    private AndroidMediaBackend(string location, bool isUrl)
    {
        var jni = Jni();
        try
        {
            var probe = new CodecStream(jni, location, wantVideo: true) { StreamColor = MediaProbe.Video(location, isUrl).Color };
            var audio = new CodecStream(jni, location, wantVideo: false);
            _video = probe.Valid ? probe : Drop(probe);
            _audio = audio.Valid ? audio : Drop(audio);
            if (_video is null && _audio is null)
            {
                throw new MediaUnsupportedException(string.Empty, "MediaExtractor found no audio or video track in " + location + ".");
            }

            _video?.StartCodec();
            _audio?.StartCodec();
            var duration = _video?.DurationUs ?? _audio?.DurationUs;
            _info = new MediaInfo(
                duration is > 0 ? TimeSpan.FromTicks(duration.Value * 10) : null,
                _video is null ? null : new MediaTrackInfo(MediaTrackKind.Video, _video.CodecName, _video.Width, _video.Height, _video.FrameRate, 0, 0),
                _audio is null ? null : new MediaTrackInfo(MediaTrackKind.Audio, _audio.CodecName, 0, 0, 0, _audio.SampleRate, _audio.Channels));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override MediaInfo Info => _info;

    public static MediaBackend Open(string location, bool isUrl) => new AndroidMediaBackend(location, isUrl);

    /// <summary>The codec families MediaCodec decodes on this Android release (the platform guarantees H.264, AAC and the royalty-free codecs; others depend on the device).</summary>
    public static bool Supports(CodecFamily f) => f switch
    {
        CodecFamily.H264 or CodecFamily.Hevc or CodecFamily.Aac or CodecFamily.Mp3 or CodecFamily.Opus or CodecFamily.Vorbis or CodecFamily.Flac or CodecFamily.Pcm or CodecFamily.Vp8 or CodecFamily.Vp9 => true,
        CodecFamily.Av1 => OperatingSystem.IsAndroidVersionAtLeast(29),
        _ => false,
    };

    private static CodecStream? Drop(CodecStream s)
    {
        s.Dispose(Jni());
        return null;
    }

    private static AndroidJni Jni()
    {
        if (t_jni is { } j)
        {
            return j;
        }

        var host = AndroidActivityHost.Current ?? throw new MediaUnsupportedException(string.Empty, "Media decoding on Android needs the running activity (PlatformApp.Run).");
        t_jni = AndroidJni.AttachUntilThreadExit(host.JavaVm) ?? throw new MediaException("The Java VM refused to attach the decoding thread.");
        return t_jni;
    }

    public override void Seek(TimeSpan position)
    {
        var us = position.Ticks / 10;
        _video?.Seek(Jni(), us);
        _audio?.Seek(Jni(), us);
    }

    public override bool TryReadVideoFrame(out VideoFrame? frame)
    {
        frame = _video?.ReadVideo(Jni());
        return frame is not null;
    }

    public override bool TryReadAudio(out AudioBlock? block)
    {
        block = _audio?.ReadAudio(Jni());
        return block is not null;
    }

    public override void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var jni = Jni();
        _video?.Dispose(jni);
        _audio?.Dispose(jni);
    }

    private static string CodecNameOf(string mime) => mime switch
    {
        "video/avc" => "avc1",
        "video/hevc" => "hvc1",
        "video/av01" => "av01",
        "video/x-vnd.on2.vp9" => "vp09",
        "video/x-vnd.on2.vp8" => "vp8",
        "audio/mp4a-latm" => "mp4a.40.2",
        "audio/mpeg" => "mp3",
        "audio/opus" => "opus",
        "audio/vorbis" => "vorbis",
        "audio/flac" => "flac",
        "audio/raw" => "pcm",
        _ => mime,
    };

    /// <summary>One extractor and codec pair for the first video or the first audio track.</summary>
    private sealed class CodecStream
    {
        private const int InfoTryAgain = -1, InfoFormatChanged = -2, InfoBuffersChanged = -3;
        private const int FlagEos = 4;
        private const long TimeoutUs = 10_000;

        private readonly AndroidJni _jni;
        private readonly bool _isVideo;
        private nint _extractor, _codec, _format, _bufferInfo;
        private nint _mReadSample, _mSampleTime, _mAdvance, _mSeekTo, _mDequeueIn, _mGetIn, _mQueueIn, _mDequeueOut, _mGetOut, _mGetImage, _mRelease, _mFlush;
        private nint _fOffset, _fSize, _fPts, _fFlags;
        private bool _inputEnded, _outputEnded;
        private long _floorUs = -1;
        private VideoFrame? _held;
        private int _outRate, _outChannels, _outBits = 16;
        private int _standard, _range;   // MediaFormat color-standard and color-range: 0 when the stream does not say
        private int _produced;

        public bool Valid { get; private set; }

        public string CodecName { get; private set; } = "";

        public int Width { get; private set; }

        public int Height { get; private set; }

        public double FrameRate { get; private set; }

        public int SampleRate { get; private set; }

        public int Channels { get; private set; }

        public long? DurationUs { get; private set; }

        private string _mime = "";

        public CodecStream(AndroidJni jni, string location, bool wantVideo)
        {
            _jni = jni;
            _isVideo = wantVideo;
            // Class and string references made while opening are local to this call; only the globals made below outlive it.
            jni.PushFrame(64);
            try
            {
                Open(jni, location, wantVideo);
            }
            finally
            {
                jni.PopFrame();
            }
        }

        private void Open(AndroidJni jni, string location, bool wantVideo)
        {
            var exCls = jni.FindClass("android/media/MediaExtractor");
            var ctor = jni.GetMethodId(exCls, "<init>", "()V");
            var ex = jni.NewObject(exCls, ctor);
            if (ex == 0)
            {
                throw new MediaException("MediaExtractor could not be created.");
            }

            _extractor = jni.ToGlobal(ex);
            jni.ResetThrew();
            var setSource = jni.GetMethodId(exCls, "setDataSource", "(Ljava/lang/String;)V");
            var path = jni.NewString(location);
            jni.CallVoid(_extractor, setSource, path);
            jni.DeleteLocal(path);
            if (jni.Threw)
            {
                throw new MediaException("MediaExtractor could not open " + location + ".");
            }

            var count = jni.CallInt(_extractor, jni.GetMethodId(exCls, "getTrackCount", "()I"));
            var getFormat = jni.GetMethodId(exCls, "getTrackFormat", "(I)Landroid/media/MediaFormat;");
            var fmtCls = jni.FindClass("android/media/MediaFormat");
            var getString = jni.GetMethodId(fmtCls, "getString", "(Ljava/lang/String;)Ljava/lang/String;");
            var getInt = jni.GetMethodId(fmtCls, "getInteger", "(Ljava/lang/String;)I");
            var getLong = jni.GetMethodId(fmtCls, "getLong", "(Ljava/lang/String;)J");
            var contains = jni.GetMethodId(fmtCls, "containsKey", "(Ljava/lang/String;)Z");
            var prefix = wantVideo ? "video/" : "audio/";
            for (var i = 0; i < count; i++)
            {
                var fmt = jni.CallObject(_extractor, getFormat, i);
                if (fmt == 0)
                {
                    continue;
                }

                var mime = GetString(jni, fmt, getString, "mime");
                if (mime is null || !mime.StartsWith(prefix, StringComparison.Ordinal))
                {
                    jni.DeleteLocal(fmt);
                    continue;
                }

                _mime = mime;
                CodecName = CodecNameOf(mime);
                int Int(string key) => GetInt(jni, fmt, contains, getInt, key);
                if (wantVideo)
                {
                    Width = Int("width");
                    Height = Int("height");
                    FrameRate = Int("frame-rate");
                    var std = Int("color-standard");
                    var range = Int("color-range");
                    _standard = std is 1 or 2 or 4 or 6 ? std : 0;
                    _range = range is 1 or 2 ? range : 0;
                }
                else
                {
                    SampleRate = Int("sample-rate");
                    Channels = Int("channel-count");
                    _outRate = SampleRate;
                    _outChannels = Channels;
                }

                var key = jni.NewString("durationUs");
                if (jni.CallBool(fmt, contains, key))
                {
                    DurationUs = jni.CallLong(fmt, getLong, key);
                }

                jni.DeleteLocal(key);
                _format = jni.ToGlobal(fmt);
                jni.CallVoid(_extractor, jni.GetMethodId(exCls, "selectTrack", "(I)V"), i);
                Valid = true;
                break;
            }

            _mReadSample = jni.GetMethodId(exCls, "readSampleData", "(Ljava/nio/ByteBuffer;I)I");
            _mSampleTime = jni.GetMethodId(exCls, "getSampleTime", "()J");
            _mAdvance = jni.GetMethodId(exCls, "advance", "()Z");
            _mSeekTo = jni.GetMethodId(exCls, "seekTo", "(JI)V");
        }

        private static string? GetString(AndroidJni jni, nint fmt, nint method, string key)
        {
            var k = jni.NewString(key);
            var s = jni.CallObject(fmt, method, k);
            jni.DeleteLocal(k);
            var text = s == 0 ? null : jni.GetString(s);
            if (s != 0)
            {
                jni.DeleteLocal(s);
            }

            return text;
        }

        private static int GetInt(AndroidJni jni, nint fmt, nint contains, nint getInt, string key)
        {
            var k = jni.NewString(key);
            var v = jni.CallBool(fmt, contains, k) ? jni.CallInt(fmt, getInt, k) : 0;
            jni.DeleteLocal(k);
            return v;
        }

        /// <summary>Creates, configures and starts the decoder for the selected track.</summary>
        public void StartCodec()
        {
            _jni.PushFrame(32);
            try
            {
                StartCodecCore(_jni);
            }
            finally
            {
                _jni.PopFrame();
            }
        }

        private void StartCodecCore(AndroidJni jni)
        {
            var codecCls = jni.FindClass("android/media/MediaCodec");
            var create = jni.GetStaticMethodId(codecCls, "createDecoderByType", "(Ljava/lang/String;)Landroid/media/MediaCodec;");
            var mime = jni.NewString(_mime);
            jni.ResetThrew();
            var codec = jni.CallStaticObject(codecCls, create, mime);
            jni.DeleteLocal(mime);
            if (codec == 0)
            {
                throw new MediaUnsupportedException(CodecName, $"No MediaCodec decoder for {_mime} on this device.");
            }

            _codec = jni.ToGlobal(codec);
            jni.CallVoid(_codec, jni.GetMethodId(codecCls, "configure", "(Landroid/media/MediaFormat;Landroid/view/Surface;Landroid/media/MediaCrypto;I)V"), _format, 0, 0, 0);
            if (jni.Threw)
            {
                throw new MediaUnsupportedException(CodecName, $"MediaCodec could not configure a {_mime} decoder for this stream: {jni.LastException}.");
            }

            jni.CallVoid(_codec, jni.GetMethodId(codecCls, "start", "()V"));
            if (jni.Threw)
            {
                throw new MediaUnsupportedException(CodecName, $"MediaCodec could not start the {_mime} decoder: {jni.LastException}.");
            }

            _mDequeueIn = jni.GetMethodId(codecCls, "dequeueInputBuffer", "(J)I");
            _mGetIn = jni.GetMethodId(codecCls, "getInputBuffer", "(I)Ljava/nio/ByteBuffer;");
            _mQueueIn = jni.GetMethodId(codecCls, "queueInputBuffer", "(IIIJI)V");
            _mDequeueOut = jni.GetMethodId(codecCls, "dequeueOutputBuffer", "(Landroid/media/MediaCodec$BufferInfo;J)I");
            _mGetOut = _isVideo ? 0 : jni.GetMethodId(codecCls, "getOutputBuffer", "(I)Ljava/nio/ByteBuffer;");
            _mGetImage = _isVideo ? jni.GetMethodId(codecCls, "getOutputImage", "(I)Landroid/media/Image;") : 0;
            _mRelease = jni.GetMethodId(codecCls, "releaseOutputBuffer", "(IZ)V");
            _mFlush = jni.GetMethodId(codecCls, "flush", "()V");
            var infoCls = jni.FindClass("android/media/MediaCodec$BufferInfo");
            var info = jni.NewObject(infoCls, jni.GetMethodId(infoCls, "<init>", "()V"));
            _bufferInfo = jni.ToGlobal(info);
            _fOffset = jni.GetFieldId(infoCls, "offset", "I");
            _fSize = jni.GetFieldId(infoCls, "size", "I");
            _fPts = jni.GetFieldId(infoCls, "presentationTimeUs", "J");
            _fFlags = jni.GetFieldId(infoCls, "flags", "I");
        }

        private const long SeekLeadUs = 1_000_000;

        public void Seek(AndroidJni jni, long us)
        {
            jni.ResetThrew();
            // SEEK_TO_PREVIOUS_SYNC, asked a second early. The extractor finds the last sample shown at or before the target and backs up
            // in decode order to a sync sample; when a picture that is itself a sync point has leading pictures (an open GOP, common in
            // H.265 with B-frames) the one it finds is that sync point, and the decoder starting there drops the leading pictures and can lose
            // the one at the target. Starting a second earlier lands on the sync point before it, so every picture from the target on is decoded.
            jni.CallVoid(_extractor, _mSeekTo, Math.Max(0, us - SeekLeadUs), 0);
            jni.CallVoid(_codec, _mFlush);
            ThrowIfRaised(jni, "seeking");
            _inputEnded = false;
            _outputEnded = false;
            _floorUs = us;
            _held?.Dispose();
            _held = null;
        }

        // Feeds the codec every input buffer it offers without waiting.
        private void Feed(AndroidJni jni)
        {
            while (!_inputEnded)
            {
                jni.PushFrame(8);
                try
                {
                    if (!FeedOne(jni))
                    {
                        return;
                    }
                }
                finally
                {
                    jni.PopFrame();
                }
            }
        }

        // A Java exception inside a call is cleared by the JNI wrapper and shows as a zero result; without this check a codec in the
        // Released or Error state would be asked for pictures forever.
        private void ThrowIfRaised(AndroidJni jni, string what)
        {
            if (jni.Threw)
            {
                // A decoder that fails before its first picture usually cannot handle the stream's profile or level on this device.
                if (_produced == 0)
                {
                    throw new MediaUnsupportedException(CodecName, $"MediaCodec's {_mime} decoder failed on this stream while {what}: {jni.LastException ?? "a Java exception was raised"}.");
                }

                throw new MediaException($"MediaCodec failed while {what}: {jni.LastException ?? "a Java exception was raised"}.");
            }
        }

        private bool FeedOne(AndroidJni jni)
        {
            {
                jni.ResetThrew();
                var index = jni.CallInt(_codec, _mDequeueIn, 0);
                ThrowIfRaised(jni, "taking an input buffer");
                if (index < 0)
                {
                    return false;
                }

                var buffer = jni.CallObject(_codec, _mGetIn, index);
                ThrowIfRaised(jni, "getting an input buffer");
                var size = buffer == 0 ? -1 : jni.CallInt(_extractor, _mReadSample, buffer, 0);
                if (buffer != 0)
                {
                    jni.DeleteLocal(buffer);
                }

                if (size < 0)
                {
                    jni.CallVoid(_codec, _mQueueIn, index, 0, 0, 0, FlagEos);
                    _inputEnded = true;
                }
                else
                {
                    var pts = jni.CallLong(_extractor, _mSampleTime);
                    jni.CallVoid(_codec, _mQueueIn, index, 0, size, pts, 0);
                    ThrowIfRaised(jni, "queueing a sample");
                    jni.CallBool(_extractor, _mAdvance);
                }

                return true;
            }
        }

        public VideoFrame? ReadVideo(AndroidJni jni)
        {
            if (_held is not null)
            {
                var h = _held;
                _held = null;
                return h;
            }

            VideoFrame? candidate = null;
            while (true)
            {
                var f = NextFrame(jni);
                if (f is null)
                {
                    return candidate;   // the end: a frame shown at the target is still owed
                }

                var us = f.Time.Ticks / 10;
                if (_floorUs >= 0 && us <= _floorUs)
                {
                    // Before the seek target: only the last one at or before it is shown.
                    candidate?.Dispose();
                    candidate = f;
                    continue;
                }

                _floorUs = -1;
                if (candidate is not null)
                {
                    _held = f;
                    return candidate;
                }

                return f;
            }
        }

        private VideoFrame? NextFrame(AndroidJni jni)
        {
            while (!_outputEnded)
            {
                Feed(jni);
                jni.ResetThrew();
                var index = jni.CallInt(_codec, _mDequeueOut, _bufferInfo, TimeoutUs);
                ThrowIfRaised(jni, "decoding video");
                if (index == InfoFormatChanged)
                {
                    ReadOutputFormat(jni);
                    continue;
                }

                if (index == InfoTryAgain || index == InfoBuffersChanged)
                {
                    continue;
                }

                if (index < 0)
                {
                    throw new MediaException("MediaCodec reported an error while decoding video.");
                }

                var size = jni.GetIntField(_bufferInfo, _fSize);
                var flags = jni.GetIntField(_bufferInfo, _fFlags);
                var pts = jni.GetLongField(_bufferInfo, _fPts);
                if ((flags & FlagEos) != 0)
                {
                    _outputEnded = true;
                }

                VideoFrame? frame = null;
                if (size > 0)
                {
                    frame = ConvertImage(jni, index, pts);
                }

                jni.CallVoid(_codec, _mRelease, index, 0);
                ThrowIfRaised(jni, "releasing a picture");
                if (frame is not null)
                {
                    _produced++;
                    return frame;
                }
            }

            return null;
        }

        // Image planes (android.media.Image): Y, then U and V with their own row and pixel strides (planar or interleaved).
        private VideoFrame? ConvertImage(AndroidJni jni, int index, long ptsUs)
        {
            jni.PushFrame(32);
            try
            {
                return ConvertImageCore(jni, index, ptsUs);
            }
            finally
            {
                jni.PopFrame();
            }
        }

        private VideoFrame? ConvertImageCore(AndroidJni jni, int index, long ptsUs)
        {
            var image = jni.CallObject(_codec, _mGetImage, index);
            if (image == 0)
            {
                return null;
            }

            var imgCls = jni.GetObjectClass(image);
            var planes = jni.CallObject(image, jni.GetMethodId(imgCls, "getPlanes", "()[Landroid/media/Image$Plane;"));
            var crop = jni.CallObject(image, jni.GetMethodId(imgCls, "getCropRect", "()Landroid/graphics/Rect;"));
            var rectCls = jni.GetObjectClass(crop);
            int Rect(string n) => jni.GetIntField(crop, jni.GetFieldId(rectCls, n, "I"));
            int left = Rect("left"), top = Rect("top"), right = Rect("right"), bottom = Rect("bottom");
            var w = right - left;
            var h = bottom - top;
            if (planes == 0 || jni.GetArrayLength(planes) < 3 || w <= 0 || h <= 0)
            {
                jni.CallVoid(image, jni.GetMethodId(imgCls, "close", "()V"));
                return null;
            }

            var planeCls = jni.FindClass("android/media/Image$Plane");
            var getBuf = jni.GetMethodId(planeCls, "getBuffer", "()Ljava/nio/ByteBuffer;");
            var getRow = jni.GetMethodId(planeCls, "getRowStride", "()I");
            var getPix = jni.GetMethodId(planeCls, "getPixelStride", "()I");
            var ptr = new byte*[3];
            var row = new int[3];
            var pix = new int[3];
            var locals = new List<nint>();
            for (var i = 0; i < 3; i++)
            {
                var pl = jni.GetObjectArrayElement(planes, i);
                var buf = jni.CallObject(pl, getBuf);
                ptr[i] = (byte*)jni.GetDirectBufferAddress(buf);
                row[i] = jni.CallInt(pl, getRow);
                pix[i] = jni.CallInt(pl, getPix);
                locals.Add(pl);
                locals.Add(buf);
            }

            VideoFrame? f = null;
            if (ptr[0] != null && ptr[1] != null && ptr[2] != null)
            {
                f = VideoFrame.Rent(w, h, TimeSpan.FromTicks(ptsUs * 10), TimeSpan.Zero);
                YuvToBgra(ptr, row, pix, left, top, w, h, f.Writable, Color(h));
            }

            foreach (var l in locals)
            {
                jni.DeleteLocal(l);
            }

            jni.CallVoid(image, jni.GetMethodId(imgCls, "close", "()V"));
            jni.DeleteLocal(planes);
            jni.DeleteLocal(crop);
            jni.DeleteLocal(image);
            return f;
        }

        // The stream's colour description as MediaFormat reports it (android.media.MediaFormat: COLOR_STANDARD_BT709 = 1, BT601_PAL = 2,
        // BT601_NTSC = 4, BT2020 = 6; COLOR_RANGE_FULL = 1, LIMITED = 2); a stream that says nothing is judged by its height.
        private YuvColor Color(int height)
        {
            // The stream's own header wins: some decoders report codes outside the documented set for streams that do say.
            if (StreamColor.IsSignalled)
            {
                return YuvColor.FromMatrixCoefficients(StreamColor.Matrix, StreamColor.FullRange, height);
            }

            var matrix = _standard switch { 1 => 1, 2 => 5, 4 => 6, 6 => 9, _ => 2 };
            return YuvColor.FromMatrixCoefficients(matrix, _range == 1, height);
        }

        /// <summary>The colour description read from the file's own stream header (H.273 code points), when it carries one.</summary>
        public RecursiveAI.OneMedia.Codecs.ColorInfo StreamColor { get; set; }

        private static void YuvToBgra(byte*[] p, int[] row, int[] pix, int left, int top, int w, int h, Span<byte> bgra, YuvColor color)
        {
            var m = new YuvMatrix(color, 8);
            for (var y = 0; y < h; y++)
            {
                var sy = y + top;
                for (var x = 0; x < w; x++)
                {
                    var sx = x + left;
                    m.Write(bgra, (y * w + x) * 4, p[0][sy * row[0] + sx * pix[0]], p[1][(sy >> 1) * row[1] + (sx >> 1) * pix[1]], p[2][(sy >> 1) * row[2] + (sx >> 1) * pix[2]]);
                }
            }
        }

        public AudioBlock? ReadAudio(AndroidJni jni)
        {
            while (!_outputEnded)
            {
                Feed(jni);
                jni.ResetThrew();
                var index = jni.CallInt(_codec, _mDequeueOut, _bufferInfo, TimeoutUs);
                ThrowIfRaised(jni, "decoding sound");
                if (index == InfoTryAgain || index == InfoBuffersChanged)
                {
                    continue;
                }

                if (index == InfoFormatChanged)
                {
                    ReadOutputFormat(jni);
                    continue;
                }

                if (index < 0)
                {
                    throw new MediaException("MediaCodec reported an error while decoding sound.");
                }

                var offset = jni.GetIntField(_bufferInfo, _fOffset);
                var size = jni.GetIntField(_bufferInfo, _fSize);
                var flags = jni.GetIntField(_bufferInfo, _fFlags);
                var pts = jni.GetLongField(_bufferInfo, _fPts);
                if ((flags & FlagEos) != 0)
                {
                    _outputEnded = true;
                }

                AudioBlock? block = null;
                if (size > 0)
                {
                    jni.PushFrame(8);
                    try
                    {
                        var buf = jni.CallObject(_codec, _mGetOut, index);
                        var addr = (byte*)jni.GetDirectBufferAddress(buf);
                        if (addr != null)
                        {
                            block = ToBlock(addr + offset, size, pts);
                        }
                    }
                    finally
                    {
                        jni.PopFrame();
                    }
                }

                jni.CallVoid(_codec, _mRelease, index, 0);
                ThrowIfRaised(jni, "releasing a sound buffer");
                if (block is not null)
                {
                    _produced++;
                    return block;
                }
            }

            return null;
        }

        private void ReadOutputFormat(AndroidJni jni)
        {
            jni.PushFrame(16);
            try
            {
                ReadOutputFormatCore(jni);
            }
            finally
            {
                jni.PopFrame();
            }
        }

        private void ReadOutputFormatCore(AndroidJni jni)
        {
            var codecCls = jni.GetObjectClass(_codec);
            var fmt = jni.CallObject(_codec, jni.GetMethodId(codecCls, "getOutputFormat", "()Landroid/media/MediaFormat;"));
            if (fmt == 0)
            {
                return;
            }

            var fmtCls = jni.FindClass("android/media/MediaFormat");
            var contains = jni.GetMethodId(fmtCls, "containsKey", "(Ljava/lang/String;)Z");
            var getInt = jni.GetMethodId(fmtCls, "getInteger", "(Ljava/lang/String;)I");
            var rate = GetInt(jni, fmt, contains, getInt, "sample-rate");
            var ch = GetInt(jni, fmt, contains, getInt, "channel-count");
            var enc = GetInt(jni, fmt, contains, getInt, "pcm-encoding");
            var std = GetInt(jni, fmt, contains, getInt, "color-standard");
            var range = GetInt(jni, fmt, contains, getInt, "color-range");
            _standard = std is 1 or 2 or 4 or 6 ? std : _standard;
            _range = range is 1 or 2 ? range : _range;
            _outRate = rate > 0 ? rate : _outRate;
            _outChannels = ch > 0 ? ch : _outChannels;
            _outBits = enc == 4 ? 32 : enc == 3 ? 8 : 16;   // ENCODING_PCM_FLOAT, ENCODING_PCM_8BIT, else 16-bit
            jni.DeleteLocal(fmt);
        }

        private AudioBlock? ToBlock(byte* data, int bytes, long ptsUs)
        {
            var bps = _outBits / 8;
            var frames = bytes / (bps * _outChannels);
            if (frames <= 0)
            {
                return null;
            }

            var time = TimeSpan.FromTicks(ptsUs * 10);
            var skip = 0;
            if (_floorUs >= 0)
            {
                // After a seek the codec resumes at an earlier packet: drop the sound before the target.
                var before = (long)((_floorUs - ptsUs) * (double)_outRate / 1_000_000);
                if (before >= frames)
                {
                    return null;
                }

                if (before > 0)
                {
                    skip = (int)before;
                    time += TimeSpan.FromSeconds((double)skip / _outRate);
                }

                _floorUs = -1;
            }

            var n = frames - skip;
            var b = AudioBlock.Rent(n, _outChannels, _outRate, time);
            var dst = MemoryMarshal.AsMemory(b.Samples).Span;
            var total = n * _outChannels;
            var src = data + skip * _outChannels * bps;
            for (var i = 0; i < total; i++)
            {
                dst[i] = _outBits switch
                {
                    32 => ((float*)src)[i],
                    8 => (src[i] - 128) / 128f,
                    _ => ((short*)src)[i] / 32768f,
                };
            }

            return b;
        }

        public void Dispose(AndroidJni jni)
        {
            jni.PushFrame(16);
            try
            {
                if (_codec != 0)
                {
                    var cls = jni.GetObjectClass(_codec);
                    jni.CallVoid(_codec, jni.GetMethodId(cls, "stop", "()V"));
                    jni.CallVoid(_codec, jni.GetMethodId(cls, "release", "()V"));
                    jni.DeleteGlobal(_codec);
                    _codec = 0;
                }

                if (_extractor != 0)
                {
                    var cls = jni.GetObjectClass(_extractor);
                    jni.CallVoid(_extractor, jni.GetMethodId(cls, "release", "()V"));
                    jni.DeleteGlobal(_extractor);
                    _extractor = 0;
                }

                if (_format != 0)
                {
                    jni.DeleteGlobal(_format);
                    _format = 0;
                }

                if (_bufferInfo != 0)
                {
                    jni.DeleteGlobal(_bufferInfo);
                    _bufferInfo = 0;
                }
            }
            finally
            {
                jni.PopFrame();
            }

            _held?.Dispose();
            _held = null;
        }
    }
}
