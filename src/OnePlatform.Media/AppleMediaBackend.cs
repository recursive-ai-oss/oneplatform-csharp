using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using OnePlatform.Cocoa;

namespace OnePlatform.Media;

// AVFoundation's asset reader (Apple developer documentation: AVAssetReader, AVAssetReaderTrackOutput) reached through the
// Objective-C runtime. Video and sound each get their own reader on the same asset so either can be read ahead of the other
// without the reader holding the other's samples in memory. An AVAssetReader cannot seek, so Seek starts a new one with a time range.
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal sealed unsafe partial class AppleMediaBackend : MediaBackend
{
    private const string AvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";
    private const string CoreMedia = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";
    private const uint Bgra = 0x42475241;     // kCVPixelFormatType_32BGRA
    private const uint LinearPcm = 0x6C70636D; // kAudioFormatLinearPCM

    private static bool s_loaded;

    private nint _asset;
    private nint _videoTrack;
    private nint _audioTrack;
    private readonly MediaInfo _info;
    private readonly int _rate;
    private readonly int _channels;
    private nint _videoReader;
    private nint _audioReader;
    private nint _videoOutput;
    private nint _audioOutput;
    private TimeSpan _videoStart;
    private TimeSpan _audioStart;
    private double _videoFloor;
    private bool _decodedPicture;
    private double _audioFloor;

    public AppleMediaBackend(string location, bool isUrl)
    {
        Load();
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var nsUrl = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel(isUrl ? "URLWithString:" : "fileURLWithPath:"), ObjC.NSString(location));
            if (nsUrl == 0)
            {
                throw new MediaException("The location is not a valid URL or path: " + location);
            }

            _asset = ObjC.objc_retain(Msg.Obj(ObjC.Class("AVURLAsset"), ObjC.Sel("URLAssetWithURL:options:"), nsUrl, (nint)0));
            var videos = Msg.Obj(_asset, ObjC.Sel("tracksWithMediaType:"), ObjC.NSString("vide"));
            var audios = Msg.Obj(_asset, ObjC.Sel("tracksWithMediaType:"), ObjC.NSString("soun"));
            MediaTrackInfo? video = null;
            MediaTrackInfo? audio = null;
            if (Count(videos) > 0)
            {
                _videoTrack = ObjC.objc_retain(Msg.Obj(videos, ObjC.Sel("objectAtIndex:"), (nuint)0));
                var codec = CodecOf(_videoTrack, true);
                // AVFoundation calls an AV1 track decodable on a Mac that has no AV1 decoder, and only reading it then fails.
                if (Msg.Flag(_videoTrack, ObjC.Sel("isDecodable")) == 0 || (codec == "av01" && !Supports(CodecFamily.Av1)))
                {
                    throw new MediaUnsupportedException(codec, $"AVFoundation cannot decode {codec} video here; expected an AVFoundation or VideoToolbox decoder for it.");
                }

                var size = Msg.Ret<CGSize>(_videoTrack, ObjC.Sel("naturalSize"));
                video = new MediaTrackInfo(MediaTrackKind.Video, codec, (int)Math.Round(size.Width), (int)Math.Round(size.Height), Msg.Flt(_videoTrack, ObjC.Sel("nominalFrameRate")), 0, 0);
            }

            if (Count(audios) > 0)
            {
                _audioTrack = ObjC.objc_retain(Msg.Obj(audios, ObjC.Sel("objectAtIndex:"), (nuint)0));
                var codec = CodecOf(_audioTrack, false);
                if (Msg.Flag(_audioTrack, ObjC.Sel("isDecodable")) == 0)
                {
                    throw new MediaUnsupportedException(codec, $"AVFoundation cannot decode {codec} audio here; expected an AVFoundation decoder for it.");
                }

                var formats = Msg.Obj(_audioTrack, ObjC.Sel("formatDescriptions"));
                var asbd = Count(formats) > 0 ? CMAudioFormatDescriptionGetStreamBasicDescription(Msg.Obj(formats, ObjC.Sel("objectAtIndex:"), (nuint)0)) : null;
                _rate = asbd is null || asbd->SampleRate < 1 ? 48000 : (int)asbd->SampleRate;
                _channels = asbd is null || asbd->Channels < 1 ? 2 : (int)asbd->Channels;
                audio = new MediaTrackInfo(MediaTrackKind.Audio, codec, 0, 0, 0, _rate, _channels);
            }

            if (video is null && audio is null)
            {
                throw new MediaUnsupportedException(string.Empty, "AVFoundation found no audio or video track it can decode in " + location + ".");
            }

            var dur = Msg.Ret<CMTime>(_asset, ObjC.Sel("duration"));
            _info = new MediaInfo(dur.IsNumeric && dur.Seconds > 0 ? TimeSpan.FromSeconds(dur.Seconds) : null, video, audio);
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public override MediaInfo Info => _info;

    public static bool Supports(CodecFamily f) => f switch
    {
        CodecFamily.H264 or CodecFamily.Hevc or CodecFamily.Aac or CodecFamily.Mp3 or CodecFamily.Pcm or CodecFamily.Flac => true,
        // Apple decodes AV1 only in hardware that has it, which the system's version does not tell.
        CodecFamily.Av1 => (OperatingSystem.IsMacOSVersionAtLeast(14) || OperatingSystem.IsIOSVersionAtLeast(17)) && VTIsHardwareDecodeSupported(0x61763031 /* av01 */) != 0,
        CodecFamily.Vp9 => OperatingSystem.IsMacOSVersionAtLeast(11),
        CodecFamily.Opus => OperatingSystem.IsMacOSVersionAtLeast(11),
        _ => false,
    };

    public override void Seek(TimeSpan position)
    {
        FinishVideo();
        FinishAudio();
        // Video starts a little early so the keyframe's followers reach the target; frames before it are dropped on read.
        _videoStart = position > TimeSpan.FromSeconds(0.25) ? position - TimeSpan.FromSeconds(0.25) : TimeSpan.Zero;
        _audioStart = position;
        _videoFloor = position.TotalSeconds;
        _audioFloor = position.TotalSeconds;
    }

    public override bool TryReadVideoFrame(out VideoFrame? frame)
    {
        frame = null;
        if (_videoTrack == 0)
        {
            return false;
        }

        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            if (_videoReader == 0)
            {
                StartReader(_videoTrack, VideoSettings(), _videoStart, _info.Video!.Codec, out _videoReader, out _videoOutput);
            }

            while (true)
            {
                var sb = Msg.Obj(_videoOutput, ObjC.Sel("copyNextSampleBuffer"));
                if (sb == 0)
                {
                    ThrowIfFailed(_videoReader, _info.Video!.Codec);
                    return false;
                }

                try
                {
                    var pts = CMSampleBufferGetPresentationTimeStamp(sb).Seconds;
                    var dur = CMSampleBufferGetDuration(sb);
                    var d = dur.IsNumeric && dur.Seconds > 0 ? dur.Seconds : (_info.Video is { FrameRate: > 0 } v ? 1.0 / v.FrameRate : 1.0 / 30);
                    if (_videoFloor > 0 && pts + d <= _videoFloor)
                    {
                        continue;
                    }

                    var pb = CMSampleBufferGetImageBuffer(sb);
                    if (pb == 0)
                    {
                        continue;
                    }

                    frame = CopyPicture(pb, pts, d);
                    _decodedPicture = true;
                    return true;
                }
                finally
                {
                    CFRelease(sb);
                }
            }
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public override bool TryReadAudio(out AudioBlock? block)
    {
        block = null;
        if (_audioTrack == 0)
        {
            return false;
        }

        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            if (_audioReader == 0)
            {
                StartReader(_audioTrack, AudioSettings(), _audioStart, _info.Audio!.Codec, out _audioReader, out _audioOutput);
            }

            while (true)
            {
                var sb = Msg.Obj(_audioOutput, ObjC.Sel("copyNextSampleBuffer"));
                if (sb == 0)
                {
                    ThrowIfFailed(_audioReader, _info.Audio!.Codec);
                    return false;
                }

                try
                {
                    var pts = CMSampleBufferGetPresentationTimeStamp(sb).Seconds;
                    var frames = (int)CMSampleBufferGetNumSamples(sb);
                    var bb = CMSampleBufferGetDataBuffer(sb);
                    if (frames <= 0 || bb == 0)
                    {
                        continue;
                    }

                    var len = (int)CMBlockBufferGetDataLength(bb);
                    var have = len / (4 * _channels);
                    frames = Math.Min(frames, have);
                    var skip = _audioFloor > pts ? (int)Math.Min(frames, Math.Round((_audioFloor - pts) * _rate)) : 0;
                    if (skip >= frames)
                    {
                        continue;
                    }

                    var keep = frames - skip;
                    var b = AudioBlock.Rent(keep, _channels, _rate, TimeSpan.FromSeconds(pts + (double)skip / _rate));
                    fixed (float* dst = MemoryMarshal.AsMemory(b.Samples).Span)
                    {
                        var status = CMBlockBufferCopyDataBytes(bb, (nuint)(skip * _channels * 4), (nuint)(keep * _channels * 4), dst);
                        if (status != 0)
                        {
                            b.Dispose();
                            throw new MediaException($"CoreMedia could not copy decoded sound (status {status}).");
                        }
                    }

                    block = b;
                    return true;
                }
                finally
                {
                    CFRelease(sb);
                }
            }
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public override void Dispose()
    {
        FinishVideo();
        FinishAudio();
        // Cleared as they are released, so a second Dispose releases nothing twice.
        var objects = new[] { _videoTrack, _audioTrack, _asset };
        _videoTrack = 0;
        _audioTrack = 0;
        _asset = 0;
        foreach (var o in objects)
        {
            if (o != 0)
            {
                ObjC.objc_release(o);
            }
        }
    }

    private static VideoFrame CopyPicture(nint pixelBuffer, double pts, double duration)
    {
        _ = CVPixelBufferLockBaseAddress(pixelBuffer, 1);
        try
        {
            var w = (int)CVPixelBufferGetWidth(pixelBuffer);
            var h = (int)CVPixelBufferGetHeight(pixelBuffer);
            var stride = (int)CVPixelBufferGetBytesPerRow(pixelBuffer);
            var basePtr = (byte*)CVPixelBufferGetBaseAddress(pixelBuffer);
            if (basePtr is null || stride < w * 4)
            {
                throw new MediaException("CoreVideo returned a picture with no readable pixels.");
            }

            var f = VideoFrame.Rent(w, h, TimeSpan.FromSeconds(pts), TimeSpan.FromSeconds(duration));
            var dst = f.Writable;
            for (var y = 0; y < h; y++)
            {
                new ReadOnlySpan<byte>(basePtr + (long)y * stride, w * 4).CopyTo(dst.Slice(y * w * 4, w * 4));
            }

            return f;
        }
        finally
        {
            _ = CVPixelBufferUnlockBaseAddress(pixelBuffer, 1);
        }
    }

    private void StartReader(nint track, nint settings, TimeSpan start, string codec, out nint reader, out nint output)
    {
        nint error = 0;
        // The reader is the autoreleased result of a factory method; keep it for as long as this backend reads from it.
        var asset = Msg.Obj(track, ObjC.Sel("asset"));
        reader = ObjC.objc_retain(Msg.Obj(ObjC.Class("AVAssetReader"), ObjC.Sel("assetReaderWithAsset:error:"), asset, (nint)(&error)));
        if (reader == 0)
        {
            throw new MediaException("AVFoundation could not create a reader: " + Describe(error));
        }

        output = Msg.Obj(ObjC.Class("AVAssetReaderTrackOutput"), ObjC.Sel("assetReaderTrackOutputWithTrack:outputSettings:"), track, settings);
        if (output == 0 || Msg.Flag(reader, ObjC.Sel("canAddOutput:"), output) == 0)
        {
            throw new MediaUnsupportedException(string.Empty, "AVFoundation cannot read decoded samples from this track.");
        }

        Msg.Void(reader, ObjC.Sel("addOutput:"), output);
        ObjC.objc_retain(output);
        if (start > TimeSpan.Zero)
        {
            var range = new CMTimeRange { Start = CMTime.FromSeconds(start.TotalSeconds), Duration = new CMTime { Flags = 5 } };   // valid | positive infinity
            Msg.Void(reader, ObjC.Sel("setTimeRange:"), range);
        }

        if (Msg.Flag(reader, ObjC.Sel("startReading")) == 0)
        {
            throw Failure("AVFoundation could not start reading", Msg.Obj(reader, ObjC.Sel("error")), codec);
        }
    }

    private void ThrowIfFailed(nint reader, string codec)
    {
        // AVAssetReaderStatusFailed = 3
        if (Msg.Obj(reader, ObjC.Sel("status")) == 3)
        {
            throw Failure("AVFoundation failed to decode", Msg.Obj(reader, ObjC.Sel("error")), codec);
        }
    }

    private MediaException Failure(string what, nint error, string codec)
    {
        var domain = error == 0 ? string.Empty : ObjC.ToManaged(Msg.Obj(error, ObjC.Sel("domain")));
        var code = error == 0 ? 0 : (long)Msg.Ret<nint>(error, ObjC.Sel("code"));
        var message = $"{what}: {Describe(error)} ({domain} {code})";
        return AppleMediaErrors.MeansNoDecoder(domain, code, codec, _decodedPicture)
            ? new MediaUnsupportedException(codec, $"AVFoundation cannot decode {codec} here. {message}")
            : new MediaException(message);
    }

    private void FinishVideo()
    {
        Drop(ref _videoReader, ref _videoOutput);
    }

    private void FinishAudio()
    {
        Drop(ref _audioReader, ref _audioOutput);
    }

    private static void Drop(ref nint reader, ref nint output)
    {
        if (reader != 0)
        {
            Msg.Void(reader, ObjC.Sel("cancelReading"));
            ObjC.objc_release(reader);
            reader = 0;
        }

        if (output != 0)
        {
            ObjC.objc_release(output);
            output = 0;
        }
    }

    private static nint VideoSettings()
    {
        var dict = Msg.Obj(ObjC.Class("NSMutableDictionary"), ObjC.Sel("dictionary"));
        Msg.Void(dict, ObjC.Sel("setObject:forKey:"), Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithUnsignedInt:"), Bgra), Constant(CoreVideo, "kCVPixelBufferPixelFormatTypeKey"));
        return dict;
    }

    private nint AudioSettings()
    {
        var dict = Msg.Obj(ObjC.Class("NSMutableDictionary"), ObjC.Sel("dictionary"));
        var number = ObjC.Class("NSNumber");
        void Set(string key, nint value) => Msg.Void(dict, ObjC.Sel("setObject:forKey:"), value, Constant(AvFoundation, key));
        nint UInt(uint v) => Msg.Obj(number, ObjC.Sel("numberWithUnsignedInt:"), v);
        nint Bool(bool v) => Msg.Obj(number, ObjC.Sel("numberWithBool:"), (byte)(v ? 1 : 0));
        Set("AVFormatIDKey", UInt(LinearPcm));
        Set("AVLinearPCMBitDepthKey", UInt(32));
        Set("AVLinearPCMIsFloatKey", Bool(true));
        Set("AVLinearPCMIsBigEndianKey", Bool(false));
        Set("AVLinearPCMIsNonInterleaved", Bool(false));
        Set("AVSampleRateKey", Msg.Obj(number, ObjC.Sel("numberWithDouble:"), (double)_rate));
        Set("AVNumberOfChannelsKey", UInt((uint)_channels));
        return dict;
    }

    private static nint Constant(string library, string symbol)
    {
        var lib = NativeLibrary.Load(library);
        return NativeLibrary.TryGetExport(lib, symbol, out var p) ? *(nint*)p : throw new MediaException($"The system library lacks {symbol}.");
    }

    private static string CodecOf(nint track, bool video)
    {
        var formats = Msg.Obj(track, ObjC.Sel("formatDescriptions"));
        if (Count(formats) == 0)
        {
            return "unknown";
        }

        var fourCc = CMFormatDescriptionGetMediaSubType(Msg.Obj(formats, ObjC.Sel("objectAtIndex:"), (nuint)0));
        if (video)
        {
            return fourCc switch
            {
                0x61766331 => "avc1",
                0x68766331 or 0x68657631 => "hvc1",
                0x61763031 => "av01",
                0x76703039 => "vp09",
                _ => FourCc(fourCc),
            };
        }

        return fourCc switch
        {
            0x61616320 or 0x6D703461 => "mp4a.40.2",
            0x2E6D7033 or 0x6D703320 => "mp3",
            0x664C6143 => "flac",
            0x4F707573 => "opus",
            0x6C70636D => "pcm",
            _ => FourCc(fourCc),
        };
    }

    private static string FourCc(uint v)
    {
        Span<char> c = stackalloc char[4];
        for (var i = 0; i < 4; i++)
        {
            var ch = (char)((v >> (24 - 8 * i)) & 0xFF);
            c[i] = ch is >= ' ' and < (char)127 ? char.ToLowerInvariant(ch) : '?';
        }

        return new string(c);
    }

    private static string Describe(nint nsError) => nsError == 0 ? "unknown error" : ObjC.ToManaged(Msg.Obj(nsError, ObjC.Sel("localizedDescription")));

    private static nuint Count(nint array) => array == 0 ? 0 : Msg.UL(array, ObjC.Sel("count"));

    private static void Load()
    {
        if (s_loaded)
        {
            return;
        }

        // AVFoundation links Foundation, so its classes resolve once the three frameworks are loaded; AppKit is not needed (and does not exist on iOS).
        foreach (var path in new[] { "/System/Library/Frameworks/Foundation.framework/Foundation", AvFoundation, CoreMedia, CoreVideo })
        {
            if (!NativeLibrary.TryLoad(path, out _))
            {
                throw new MediaUnsupportedException(string.Empty, $"{path} is missing; expected AVFoundation on this system.");
            }
        }

        s_loaded = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMTime
    {
        public long Value;
        public int Timescale;
        public uint Flags;
        public long Epoch;

        public readonly bool IsNumeric => (Flags & 1) != 0 && (Flags & 0x1C) == 0 && Timescale != 0;

        public readonly double Seconds => Timescale == 0 ? 0 : (double)Value / Timescale;

        public static CMTime FromSeconds(double s) => new() { Value = (long)Math.Round(s * 90000), Timescale = 90000, Flags = 1 };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMTimeRange
    {
        public CMTime Start;
        public CMTime Duration;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;

        public readonly uint Channels => ChannelsPerFrame;
    }

    [LibraryImport("/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox")]
    private static partial byte VTIsHardwareDecodeSupported(uint codecType);

    [LibraryImport(CoreMedia)]
    private static partial uint CMFormatDescriptionGetMediaSubType(nint description);

    [LibraryImport(CoreMedia)]
    private static partial StreamDescription* CMAudioFormatDescriptionGetStreamBasicDescription(nint description);

    [LibraryImport(CoreMedia)]
    private static partial CMTime CMSampleBufferGetPresentationTimeStamp(nint sampleBuffer);

    [LibraryImport(CoreMedia)]
    private static partial CMTime CMSampleBufferGetDuration(nint sampleBuffer);

    [LibraryImport(CoreMedia)]
    private static partial nint CMSampleBufferGetImageBuffer(nint sampleBuffer);

    [LibraryImport(CoreMedia)]
    private static partial nint CMSampleBufferGetDataBuffer(nint sampleBuffer);

    [LibraryImport(CoreMedia)]
    private static partial nint CMSampleBufferGetNumSamples(nint sampleBuffer);

    [LibraryImport(CoreMedia)]
    private static partial nuint CMBlockBufferGetDataLength(nint blockBuffer);

    [LibraryImport(CoreMedia)]
    private static partial int CMBlockBufferCopyDataBytes(nint blockBuffer, nuint offset, nuint length, void* destination);

    [LibraryImport(CoreVideo)]
    private static partial int CVPixelBufferLockBaseAddress(nint pixelBuffer, ulong flags);

    [LibraryImport(CoreVideo)]
    private static partial int CVPixelBufferUnlockBaseAddress(nint pixelBuffer, ulong flags);

    [LibraryImport(CoreVideo)]
    private static partial void* CVPixelBufferGetBaseAddress(nint pixelBuffer);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetBytesPerRow(nint pixelBuffer);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetWidth(nint pixelBuffer);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetHeight(nint pixelBuffer);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(nint obj);
}

// Apart from the backend, which is only for Apple systems, so that the rule can be tested anywhere.
internal static class AppleMediaErrors
{
    // AVErrorDecoderNotFound says so itself. AVErrorDecodeFailed is also what damaged data gives, except that a machine which claims an AV1
    // decoder it cannot use (a virtual one) reports it for the first picture of a sound file.
    internal static bool MeansNoDecoder(string domain, long code, string codec, bool decodedPicture) =>
        domain == "AVFoundationErrorDomain" && (code == -11833 || (code == -11821 && codec == "av01" && !decodedPicture));
}
