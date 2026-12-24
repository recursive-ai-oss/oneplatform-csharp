using OneAudio;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia;
using OneMediaApi = RecursiveAI.OneMedia.Media;

namespace OnePlatform.Media;

/// <summary>
/// Plays a sound file through OneMedia's packets and a managed decoder: uncompressed WAV, AIFF and CAF on every operating system, and MP3 and
/// FLAC where the system's decoder is not exact enough (<see cref="TryOpenCompressed"/>).
/// </summary>
internal sealed class PcmFileBackend : MediaBackend
{
    private readonly string _path;
    private MediaFile _file;
    private IAudioDecoder _pcm;
    private readonly MediaInfo _info;
    private long _frame;

    private PcmFileBackend(string path, MediaFile file, IAudioDecoder pcm, MediaInfo info)
    {
        _path = path;
        _file = file;
        _pcm = pcm;
        _info = info;
    }

    public override MediaInfo Info => _info;

    /// <summary>The backend when the file is uncompressed sound that OneMedia describes, else null (the system decoders try it).</summary>
    public static PcmFileBackend? TryOpen(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".wav" or ".wave" or ".aif" or ".aiff" or ".aifc" or ".caf"))
        {
            return null;
        }

        MediaFile? file = null;
        try
        {
            file = OneMediaApi.Open(path);
            if (file.Video is not null || PcmAudioDecoder.TryCreate(file) is not { } pcm)
            {
                file.Dispose();
                return null;
            }

            return Make(path, file, pcm, "pcm");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            file?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// The backend when the file is MP3 or FLAC sound that the managed decoders read, else null. Media Foundation returns an MP3's encoder delay
    /// and padding as sound and lands a seek in a FLAC file late.
    /// </summary>
    public static PcmFileBackend? TryOpenCompressed(string path)
    {
        MediaFile? file = null;
        try
        {
            file = OneMediaApi.Open(path);
            var codec = file.Video is null ? file.Audio?.Codec.Name : null;
            if (codec is not ("mp3" or "flac"))
            {
                file.Dispose();
                return null;
            }

            return Make(path, file, file.Decode(), codec);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            file?.Dispose();
            return null;
        }
    }

    private static PcmFileBackend Make(string path, MediaFile file, IAudioDecoder decoder, string codec)
    {
        var f = decoder.Format;
        TimeSpan? duration = decoder.LengthFrames >= 0 ? TimeSpan.FromSeconds((double)decoder.LengthFrames / f.SampleRate) : file.Duration;
        var info = new MediaInfo(duration, null, new MediaTrackInfo(MediaTrackKind.Audio, codec, 0, 0, 0, f.SampleRate, f.Channels));
        return new PcmFileBackend(path, file, decoder, info);
    }

    public override void Seek(TimeSpan position)
    {
        var f = _pcm.Format;
        var target = (long)(position.TotalSeconds * f.SampleRate);
        _frame = _pcm.LengthFrames >= 0 ? Math.Min(target, _pcm.LengthFrames) : target;
        try
        {
            _pcm.Seek(_frame);
            return;
        }
        catch (NotSupportedException)
        {
        }

        // MP3 reaches its decoder as a byte stream built from packets, which cannot seek: the sound is reopened and read up to the target.
        _pcm.Dispose();
        _file.Dispose();
        _file = OneMediaApi.Open(_path);
        _pcm = _file.Decode();
        var scratch = new float[4096 * f.Channels];
        for (var left = _frame; left > 0;)
        {
            var n = _pcm.Read(scratch.AsSpan(0, (int)Math.Min(left, 4096) * f.Channels));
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
        return false;
    }

    public override bool TryReadAudio(out AudioBlock? block)
    {
        block = null;
        var f = _pcm.Format;
        const int Frames = 4096;
        var b = AudioBlock.Rent(Frames, f.Channels, f.SampleRate, TimeSpan.FromSeconds((double)_frame / f.SampleRate));
        var n = _pcm.Read(System.Runtime.InteropServices.MemoryMarshal.AsMemory(b.Samples).Span);
        if (n <= 0)
        {
            b.Dispose();
            return false;
        }

        var kept = AudioBlock.Rent(n, f.Channels, f.SampleRate, TimeSpan.FromSeconds((double)_frame / f.SampleRate));
        b.Samples.Span[..(n * f.Channels)].CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsMemory(kept.Samples).Span);
        b.Dispose();
        _frame += n;
        block = kept;
        return true;
    }

    public override void Dispose()
    {
        _pcm.Dispose();
        _file.Dispose();
    }
}
