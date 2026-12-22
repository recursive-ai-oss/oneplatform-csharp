using System.Net.Http;
using OneAudio;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.IsoBmff;
using OneMediaApi = RecursiveAI.OneMedia.Media;

namespace OnePlatform.Media;

/// <summary>Turns compressed pictures into <see cref="VideoFrame"/>s, one codec and one stream per instance. Used on Linux, where the driver decodes and OneMedia demuxes.</summary>
internal interface IVideoDecoder : IDisposable
{
    /// <summary>Feeds one access unit as the container stores it. Pictures that are ready, in presentation order, are added to <paramref name="output"/>.</summary>
    void Decode(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration, List<VideoFrame> output);

    /// <summary>The stream ended: adds every picture still held for reordering.</summary>
    void Flush(List<VideoFrame> output);

    /// <summary>Forgets reference pictures, after a seek to a keyframe.</summary>
    void Reset();
}

// Linux: OneMedia reads the container, OneAudio decodes sound, and pictures are decoded by the graphics driver's video decode queue.
internal sealed class LinuxMediaBackend : MediaBackend
{
    private readonly MediaInfo _info;
    private readonly string? _downloaded;
    private readonly string _path;
    private MediaFile? _videoFile;
    private MediaTrack? _videoTrack;
    private IVideoDecoder? _decoder;
    private readonly List<VideoFrame> _ready = [];
    private int _readyAt;
    private bool _videoEnded;
    private bool _flushed;
    private TimeSpan _videoFloor;

    private MediaFile? _audioFile;
    private IAudioDecoder? _audio;
    private int _audioChannels;
    private int _audioRate;
    private long _audioFrame;

    // An MP4's frame rate is in its sample durations (stts). The demuxer's figure can count the shift that composition offsets give B-pictures
    // as playing time, so the rate is taken from the durations of the first samples. It reads them, so the file is only good for probing after.
    private static double FrameRate(MediaFile file, MediaTrack track)
    {
        if (track.FrameRate is not { } stated || stated <= 0)
        {
            return 0;
        }

        if (file.Demuxer is not IsoBmffDemuxer iso)
        {
            return stated;
        }

        for (var i = 0; i < file.Tracks.Count; i++)
        {
            iso.SetTrackEnabled(i, i == track.Index);
        }

        var count = 0;
        var seconds = 0.0;
        while (count < 120 && iso.TryReadPacket(out var packet) && packet.Info.Duration is { IsKnown: true, Ticks: > 0 } duration)
        {
            seconds += (double)duration.Ticks / duration.Timescale;
            count++;
        }

        return count > 0 ? count / seconds : stated;
    }

    private LinuxMediaBackend(string path, string? downloaded)
    {
        _downloaded = downloaded;
        _path = path;
        try
        {
            MediaTrackInfo? video = null;
            MediaTrackInfo? audio = null;
            TimeSpan? duration = null;
            using (var probe = OneMediaApi.Open(path))
            {
                if (probe.Duration is { } d && d > TimeSpan.Zero)
                {
                    duration = d;
                }

                if (probe.Video is { } vt)
                {
                    _videoTrack = vt;
                    var codec = vt.Rfc6381Codec() ?? vt.Codec.Name;
                    video = new MediaTrackInfo(MediaTrackKind.Video, codec, vt.Width ?? 0, vt.Height ?? 0, FrameRate(probe, vt), 0, 0) { Rotation = vt.RotationDegrees ?? 0 };
                }

                if (probe.Audio is { } at)
                {
                    audio = new MediaTrackInfo(MediaTrackKind.Audio, at.Rfc6381Codec() ?? at.Codec.Name, 0, 0, 0, at.SampleRate ?? 0, at.Channels ?? 0);
                }
            }

            if (video is not null)
            {
                _videoFile = OneMediaApi.Open(path);
                _videoTrack = _videoFile.Video;
                var track = _videoTrack!;
                for (var i = 0; i < _videoFile.Tracks.Count; i++)
                {
                    _videoFile.Demuxer!.SetTrackEnabled(i, i == track.Index);
                }

                // Opening the decoder is where a missing codec or driver shows up, so the caller sees it from Open and not from a blank frame.
                _decoder = LinuxVideo.Create(track);
            }

            if (audio is not null)
            {
                _audioFile = OneMediaApi.Open(path);
                try
                {
                    _audio = PcmAudioDecoder.TryCreate(_audioFile) ?? _audioFile.Decode();
                }
                catch (UnsupportedAudioFormatException ex)
                {
                    throw new MediaUnsupportedException(audio.Codec, $"No managed decoder for {audio.Codec} audio on Linux: {ex.Message}");
                }

                _audioChannels = _audio.Format.Channels;
                _audioRate = _audio.Format.SampleRate;
                audio = audio with { SampleRate = _audioRate, Channels = _audioChannels };
            }

            if (video is null && audio is null)
            {
                throw new MediaUnsupportedException(string.Empty, "OneMedia found no audio or video track in " + path + ".");
            }

            _info = new MediaInfo(duration, video, audio);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override MediaInfo Info => _info;

    public static MediaBackend Open(string location, bool isUrl)
    {
        string? tmp = null;
        var path = location;
        if (isUrl)
        {
            // OneMedia reads files; a URL is fetched whole into a temporary file first.
            tmp = Path.Combine(Path.GetTempPath(), "oneplatform-media-" + Guid.NewGuid().ToString("N") + Path.GetExtension(new Uri(location).AbsolutePath));
            try
            {
                using var http = new HttpClient();
                using var src = http.GetStreamAsync(location).GetAwaiter().GetResult();
                using var dst = File.Create(tmp);
                src.CopyTo(dst);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                TryDelete(tmp);
                throw new MediaException("Could not fetch " + location + ": " + ex.Message, ex);
            }

            path = tmp;
        }

        try
        {
            return new LinuxMediaBackend(path, tmp);
        }
        catch (MediaException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // OneMedia and OneAudio signal unreadable files with their own exception types; callers see one family.
            TryDelete(tmp);
            throw new MediaException("Could not read " + location + ": " + ex.Message, ex);
        }
    }

    public static bool Supports(CodecFamily f) => f switch
    {
        CodecFamily.Aac or CodecFamily.Mp3 or CodecFamily.Opus or CodecFamily.Vorbis or CodecFamily.Flac or CodecFamily.Pcm => true,
        CodecFamily.H264 or CodecFamily.Hevc or CodecFamily.Av1 or CodecFamily.Vp9 => LinuxVideo.Supports(f),
        _ => false,
    };

    public override void Seek(TimeSpan position)
    {
        if (_videoFile is not null)
        {
            DropReady();
            _decoder!.Reset();
            _videoFile.Demuxer!.Seek(MediaTime.FromTimeSpan(position), SeekMode.PreviousKeyframe);
            _videoEnded = false;
            _flushed = false;
            _videoFloor = position;
        }

        if (_audio is not null)
        {
            var target = (long)(position.TotalSeconds * _audioRate);
            _audioFrame = _audio.LengthFrames > 0 ? Math.Min(target, _audio.LengthFrames) : target;
            SeekAudio(_audioFrame);
        }
    }

    // MP3 reaches OneAudio as a byte stream built from packets, which cannot seek: the sound is reopened and read up to the target.
    private void SeekAudio(long frame)
    {
        try
        {
            _audio!.Seek(frame);
            return;
        }
        catch (NotSupportedException)
        {
        }

        _audio!.Dispose();
        _audioFile!.Dispose();
        _audioFile = OneMediaApi.Open(_path);
        _audio = PcmAudioDecoder.TryCreate(_audioFile) ?? _audioFile.Decode();
        var scratch = new float[4096 * _audioChannels];
        var left = frame;
        while (left > 0)
        {
            var n = _audio.Read(scratch.AsSpan(0, (int)Math.Min(left, 4096) * _audioChannels));
            if (n <= 0)
            {
                break;
            }

            left -= n;
        }
    }

    public override bool TryReadVideoFrame(out VideoFrame? frame)
    {
        frame = null;
        if (_videoFile is null)
        {
            return false;
        }

        while (true)
        {
            while (_readyAt < _ready.Count)
            {
                var f = _ready[_readyAt];
                _ready[_readyAt++] = null!;
                if (_videoFloor > TimeSpan.Zero && f.Duration > TimeSpan.Zero && f.Time + f.Duration <= _videoFloor)
                {
                    f.Dispose();
                    continue;
                }

                frame = f;
                return true;
            }

            _ready.Clear();
            _readyAt = 0;
            if (_videoEnded)
            {
                if (_flushed)
                {
                    return false;
                }

                _decoder!.Flush(_ready);
                _flushed = true;
                continue;
            }

            if (!_videoFile.Demuxer!.TryReadPacket(out var packet))
            {
                _videoEnded = true;
                continue;
            }

            var track = _videoTrack!;
            var pts = track.PresentationTime(packet.Info).ToTimeSpan();
            _decoder!.Decode(packet.Data, pts, packet.Info.Duration.IsKnown ? packet.Info.Duration.ToTimeSpan() : TimeSpan.Zero, _ready);
        }
    }

    public override bool TryReadAudio(out AudioBlock? block)
    {
        block = null;
        if (_audio is null)
        {
            return false;
        }

        const int Frames = 4096;
        var b = AudioBlock.Rent(Frames, _audioChannels, _audioRate, TimeSpan.FromSeconds((double)_audioFrame / _audioRate));
        var n = _audio.Read(System.Runtime.InteropServices.MemoryMarshal.AsMemory(b.Samples).Span);
        if (n <= 0)
        {
            b.Dispose();
            return false;
        }

        // Read returns frames; a short block at the end is returned whole.
        var kept = AudioBlock.Rent(n, _audioChannels, _audioRate, TimeSpan.FromSeconds((double)_audioFrame / _audioRate));
        b.Samples.Span[..(n * _audioChannels)].CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsMemory(kept.Samples).Span);
        b.Dispose();
        _audioFrame += n;
        block = kept;
        return true;
    }

    public override void Dispose()
    {
        DropReady();
        _decoder?.Dispose();
        _decoder = null;
        _audio?.Dispose();
        _audio = null;
        _audioFile?.Dispose();
        _audioFile = null;
        _videoFile?.Dispose();
        _videoFile = null;
        TryDelete(_downloaded);
    }

    private void DropReady()
    {
        for (var i = _readyAt; i < _ready.Count; i++)
        {
            _ready[i]?.Dispose();
        }

        _ready.Clear();
        _readyAt = 0;
    }

    private static void TryDelete(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class LinuxVideo
{
    /// <summary>
    /// <c>ONEPLATFORM_MEDIA_DECODER</c> narrows the decode API: <c>vulkan</c> or <c>vaapi</c> uses only that one, anything else (or nothing) tries Vulkan Video
    /// first and VA-API where Vulkan lacks the codec or a verified device.
    /// </summary>
    private static bool VulkanAllowed => Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_DECODER") != "vaapi";

    private static bool VaApiAllowed => Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_DECODER") != "vulkan";

    /// <summary>Opens a decoder for a track: Vulkan Video where a verified device has the codec, else VA-API where a driver does; when neither is there, <see cref="MediaUnsupportedException"/> names what was expected.</summary>
    public static IVideoDecoder Create(MediaTrack track)
    {
        var codec = track.Rfc6381Codec() ?? track.Codec.Name;
        var family = CodecFamilies.Of(codec);
        var config = track.Configuration.Data;
        var vulkan = VulkanAllowed && family is CodecFamily.H264 or CodecFamily.Hevc or CodecFamily.Av1 or CodecFamily.Vp9 && VulkanSupports(family);
        switch (family)
        {
            case CodecFamily.H264:
                return vulkan || !VaApiAllowed ? new Linux.VulkanH264Decoder(codec, config) : new Linux.VaH264Decoder(codec, config);
            case CodecFamily.Hevc:
                return vulkan || !VaApiAllowed ? new Linux.VulkanH265Decoder(codec, config) : new Linux.VaH265Decoder(codec, config);
            case CodecFamily.Av1:
                return vulkan || !VaApiAllowed ? new Linux.VulkanAv1Decoder(codec, config) : new Linux.VaAv1Decoder(codec, config);
            case CodecFamily.Vp9:
                return vulkan || !VaApiAllowed ? new Linux.VulkanVp9Decoder(codec) : new Linux.VaVp9Decoder(codec);
        }

        throw new MediaUnsupportedException(codec, $"No hardware decoder for {codec} video: H.264, H.265, AV1 and VP9 are implemented, through Vulkan Video decode or a VA-API driver.");
    }

    private static bool VulkanSupports(CodecFamily family) => family switch
    {
        CodecFamily.H264 => Linux.VulkanH264Decoder.Supported,
        CodecFamily.Hevc => Linux.VulkanH265Decoder.Supported,
        CodecFamily.Av1 => Linux.VulkanAv1Decoder.Supported,
        CodecFamily.Vp9 => Linux.VulkanVp9Decoder.Supported,
        _ => false,
    };

    public static bool Supports(CodecFamily family) => family switch
    {
        CodecFamily.H264 or CodecFamily.Hevc or CodecFamily.Av1 or CodecFamily.Vp9 =>
            (VulkanAllowed && VulkanSupports(family)) || (VaApiAllowed && VaSupports(family)),
        _ => false,
    };

    private static bool VaSupports(CodecFamily family) => family switch
    {
        CodecFamily.H264 => Linux.VaH264Decoder.Supported,
        CodecFamily.Hevc => Linux.VaH265Decoder.Supported,
        CodecFamily.Av1 => Linux.VaAv1Decoder.Supported,
        CodecFamily.Vp9 => Linux.VaVp9Decoder.Supported,
        _ => false,
    };
}
