using RecursiveAI.OneMedia;
using OneMediaApi = RecursiveAI.OneMedia.Media;

namespace OnePlatform.Media;

/// <summary>Plays a WAV, AIFF or CAF file with uncompressed sound through OneMedia's packets, on every operating system.</summary>
internal sealed class PcmFileBackend : MediaBackend
{
    private readonly MediaFile _file;
    private readonly PcmAudioDecoder _pcm;
    private readonly MediaInfo _info;
    private long _frame;

    private PcmFileBackend(MediaFile file, PcmAudioDecoder pcm, MediaInfo info)
    {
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

            var f = pcm.Format;
            TimeSpan? duration = pcm.LengthFrames >= 0 ? TimeSpan.FromSeconds((double)pcm.LengthFrames / f.SampleRate) : null;
            var info = new MediaInfo(duration, null, new MediaTrackInfo(MediaTrackKind.Audio, "pcm", 0, 0, 0, f.SampleRate, f.Channels));
            return new PcmFileBackend(file, pcm, info);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            file?.Dispose();
            return null;
        }
    }

    public override void Seek(TimeSpan position)
    {
        var f = _pcm.Format;
        var target = (long)(position.TotalSeconds * f.SampleRate);
        _frame = _pcm.LengthFrames >= 0 ? Math.Min(target, _pcm.LengthFrames) : target;
        _pcm.Seek(_frame);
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
