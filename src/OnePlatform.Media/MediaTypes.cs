using System.Buffers;

namespace OnePlatform.Media;

/// <summary>What a track carries.</summary>
public enum MediaTrackKind
{
    /// <summary>Pictures.</summary>
    Video,

    /// <summary>Sound.</summary>
    Audio,
}

/// <summary>The answer of <see cref="MediaCapabilities.CanPlayType"/>, with the meaning of HTML's <c>canPlayType</c>.</summary>
public enum MediaSupport
{
    /// <summary>The container or a named codec cannot be decoded here ("").</summary>
    No,

    /// <summary>The container is known, but no codec was named, or a codec is only possibly decodable ("maybe").</summary>
    Maybe,

    /// <summary>The container and every named codec can be decoded here ("probably").</summary>
    Probably,
}

/// <summary>One audio or video stream of a media file.</summary>
/// <param name="Kind">Video or audio.</param>
/// <param name="Codec">The codec as the system names it: a four-character code such as <c>avc1</c>, <c>hvc1</c>, <c>av01</c> or <c>vp09</c> for video, <c>mp4a.40.2</c>, <c>mp3</c>, <c>opus</c>, <c>vorbis</c>, <c>flac</c> for audio, or <c>unknown</c>.</param>
/// <param name="Width">Video: the coded width in pixels (after the pixel aspect ratio is ignored). Audio: 0.</param>
/// <param name="Height">Video: the coded height in pixels. Audio: 0.</param>
/// <param name="FrameRate">Video: frames per second when the file states one, else 0. Audio: 0.</param>
/// <param name="SampleRate">Audio: frames per second of the decoded sound in Hz, as <see cref="MediaReader.TryReadAudio"/> delivers it. Video: 0.</param>
/// <param name="Channels">Audio: the channel count of the decoded sound. Video: 0.</param>
public sealed record MediaTrackInfo(MediaTrackKind Kind, string Codec, int Width, int Height, double FrameRate, int SampleRate, int Channels)
{
    /// <summary>
    /// Video: how many degrees clockwise (0, 90, 180 or 270) a player turns the pictures for display, as the container's track header states
    /// (ISO/IEC 14496-12 matrix), so a phone's portrait clip reports 90. It is read the same way on every system and is never applied:
    /// <see cref="VideoFrame"/> pixels are as decoded and <see cref="Width"/> and <see cref="Height"/> are the coded size. 0 when the file
    /// states none, for audio, and for a URL on Windows, macOS, iOS and Android (the file is not opened a second time to read it).
    /// </summary>
    public int Rotation { get; init; }
}

/// <summary>What a media file contains, known as soon as it is opened.</summary>
/// <param name="Duration">The length of the presentation, or null when the source does not say (a live stream). It is what the file's headers state or an estimate made from the file, not a promise that this much can be read.</param>
/// <param name="Video">The video track that <see cref="MediaReader.TryReadVideoFrame"/> reads, or null for sound only.</param>
/// <param name="Audio">The audio track that <see cref="MediaReader.TryReadAudio"/> reads, or null for silent video.</param>
public sealed record MediaInfo(TimeSpan? Duration, MediaTrackInfo? Video, MediaTrackInfo? Audio);

/// <summary>
/// One decoded picture: premultiplied BGRA, 8 bits per channel, rows top to bottom, <c>Width * 4</c> bytes per row with no padding.
/// It owns a pooled buffer; dispose it when the pixels have been copied or uploaded.
/// </summary>
public sealed class VideoFrame : IDisposable
{
    private byte[]? _buffer;
    private readonly int _length;

    internal VideoFrame(byte[] pooled, int width, int height, TimeSpan time, TimeSpan duration)
    {
        _buffer = pooled;
        _length = checked(width * height * 4);
        Width = width;
        Height = height;
        Time = time;
        Duration = duration;
    }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>When the picture is shown, from the start of the presentation.</summary>
    public TimeSpan Time { get; }

    /// <summary>How long it is shown, or zero when the file does not say.</summary>
    public TimeSpan Duration { get; }

    /// <summary>The pixels. Valid until <see cref="Dispose"/>.</summary>
    /// <exception cref="ObjectDisposedException">The frame was disposed.</exception>
    public ReadOnlyMemory<byte> Pixels => _buffer is null ? throw new ObjectDisposedException(nameof(VideoFrame)) : _buffer.AsMemory(0, _length);

    internal Span<byte> Writable => _buffer is null ? throw new ObjectDisposedException(nameof(VideoFrame)) : _buffer.AsSpan(0, _length);

    /// <summary>Returns the buffer to the pool. Safe to call more than once; not thread-safe.</summary>
    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b is not null)
        {
            ArrayPool<byte>.Shared.Return(b);
        }
    }

    internal static VideoFrame Rent(int width, int height, TimeSpan time, TimeSpan duration) =>
        new(ArrayPool<byte>.Shared.Rent(checked(width * height * 4)), width, height, time, duration);
}

/// <summary>A run of decoded sound: 32-bit float samples in -1..1, interleaved by channel. It owns a pooled buffer; dispose it when the samples have been copied.</summary>
public sealed class AudioBlock : IDisposable
{
    private float[]? _buffer;
    private readonly int _count;

    internal AudioBlock(float[] pooled, int frames, int channels, int sampleRate, TimeSpan time)
    {
        _buffer = pooled;
        Frames = frames;
        Channels = channels;
        SampleRate = sampleRate;
        _count = checked(frames * channels);
        Time = time;
    }

    /// <summary>The time of the first frame, from the start of the presentation.</summary>
    public TimeSpan Time { get; }

    /// <summary>Frames per second in Hz.</summary>
    public int SampleRate { get; }

    /// <summary>Channels per frame.</summary>
    public int Channels { get; }

    /// <summary>Number of frames (one sample per channel each).</summary>
    public int Frames { get; }

    /// <summary>The samples: <see cref="Frames"/> times <see cref="Channels"/> values. Valid until <see cref="Dispose"/>.</summary>
    /// <exception cref="ObjectDisposedException">The block was disposed.</exception>
    public ReadOnlyMemory<float> Samples => _buffer is null ? throw new ObjectDisposedException(nameof(AudioBlock)) : _buffer.AsMemory(0, _count);

    /// <summary>Returns the buffer to the pool. Safe to call more than once; not thread-safe.</summary>
    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b is not null)
        {
            ArrayPool<float>.Shared.Return(b);
        }
    }

    internal static AudioBlock Rent(int frames, int channels, int sampleRate, TimeSpan time) =>
        new(ArrayPool<float>.Shared.Rent(checked(frames * channels)), frames, channels, sampleRate, time);
}

/// <summary>The source could not be opened or decoded.</summary>
public class MediaException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MediaException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with the failure that caused it.</summary>
    public MediaException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// The system has no decoder for the container, codec or platform. The message names what was expected (for example "Media Foundation
/// decoder for hvc1"), so a missing codec is never a silent blank frame.
/// </summary>
public sealed class MediaUnsupportedException : MediaException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="codec">The codec or container that could not be decoded, or empty when the whole platform has no decoder.</param>
    /// <param name="message">What was expected and where.</param>
    public MediaUnsupportedException(string codec, string message) : base(message)
    {
        Codec = codec;
    }

    /// <summary>The codec or container that could not be decoded; empty when the platform has no decoder at all.</summary>
    public string Codec { get; }
}

internal static class MediaProbe
{
    /// <summary>
    /// Reads the clockwise display rotation and the colour description of the first video track of a local file with OneMedia. Rotation is 0 when
    /// the container states none; the colour is unspecified when the stream's header carries none. A file OneMedia cannot read gives the defaults.
    /// </summary>
    public static (int Rotation, RecursiveAI.OneMedia.Codecs.ColorInfo Color) Video(string location, bool isUrl)
    {
        var p = Describe(location, isUrl);
        return (p.Rotation, p.Color);
    }

    /// <summary>The same as <see cref="Video"/> plus the bits per luma sample the header states (0 when it does not or the file cannot be read).</summary>
    public static (int Rotation, RecursiveAI.OneMedia.Codecs.ColorInfo Color, int BitDepth) Describe(string location, bool isUrl)
    {
        if (isUrl)
        {
            return (0, RecursiveAI.OneMedia.Codecs.ColorInfo.Unspecified, 0);
        }

        try
        {
            using var file = RecursiveAI.OneMedia.Media.Open(location);
            var r = file.Video?.RotationDegrees ?? 0;
            var codec = file.Video?.DescribeCodec();
            var color = codec?.Color ?? RecursiveAI.OneMedia.Codecs.ColorInfo.Unspecified;
            return (r is 90 or 180 or 270 ? r : 0, color, codec?.BitDepth ?? 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Both are advice for the caller; a container OneMedia cannot read still plays through the system decoder.
            return (0, RecursiveAI.OneMedia.Codecs.ColorInfo.Unspecified, 0);
        }
    }
}
