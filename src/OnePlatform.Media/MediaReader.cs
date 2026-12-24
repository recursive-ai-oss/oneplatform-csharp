namespace OnePlatform.Media;

/// <summary>
/// Opens a media file or URL and hands out decoded video frames and decoded sound, using the operating system's decoders. It never
/// draws or plays anything: the caller owns the clock, and decides when to read the next frame or block and where to show or play it.
/// </summary>
/// <remarks>
/// <para>Video and sound are separate streams read independently, so a caller can run them on one thread or two. A reader is not
/// thread-safe: at most one call at a time, from any thread (not necessarily the UI thread). Every read can block while the
/// decoder works or the network answers, so call it off the UI thread.</para>
/// <para>Formats come from the system: Media Foundation on Windows, AVFoundation on macOS and iOS, and on Linux the managed
/// OneMedia and OneAudio libraries for sound and the driver's hardware decoder for video. A file the system cannot decode throws
/// <see cref="MediaUnsupportedException"/>; there are no bundled codecs.</para>
/// </remarks>
public sealed class MediaReader : IDisposable
{
    private readonly MediaBackend _backend;
    private readonly string? _spoolFile;
    private readonly object _gate = new();
    private bool _disposed;

    private MediaReader(MediaBackend backend, string? spoolFile, string location, bool isUrl)
    {
        _backend = backend;
        _spoolFile = spoolFile;
        var info = backend.Info;
        if (info.Video is { Rotation: 0 } v && MediaProbe.Video(location, isUrl).Rotation is var turn and not 0)
        {
            // The system decoders do not report a track header's rotation alike (or at all), so every system reads it the same way.
            info = info with { Video = v with { Rotation = turn } };
        }

        Info = info;
    }

    /// <summary>What the source contains.</summary>
    public MediaInfo Info { get; }

    /// <summary>Opens a file path, a <c>file:</c> URL or an <c>http:</c> or <c>https:</c> URL. Network sources are read by the system's own network stack where its decoder takes a URL.</summary>
    /// <param name="pathOrUrl">An absolute or relative file path, or a URL.</param>
    /// <exception cref="ArgumentException">The string is empty.</exception>
    /// <exception cref="FileNotFoundException">A file path does not exist.</exception>
    /// <exception cref="MediaUnsupportedException">No decoder for the container or codec on this system.</exception>
    /// <exception cref="MediaException">The source is damaged or unreachable.</exception>
    public static MediaReader Open(string pathOrUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrUrl);
        var location = pathOrUrl;
        if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            location = uri.LocalPath;
        }

        var isUrl = location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!isUrl && !File.Exists(location))
        {
            throw new FileNotFoundException("The media file does not exist.", location);
        }

        return new MediaReader(MediaBackend.Create(location, isUrl), null, location, isUrl);
    }

    /// <summary>
    /// Opens media from a stream. The system decoders want a file or a URL, so the stream is copied to a temporary file that is
    /// deleted when the reader is disposed.
    /// </summary>
    /// <param name="stream">A readable stream positioned at the start of the media. The caller keeps ownership.</param>
    /// <param name="extension">The file extension (with the dot, such as <c>.mp4</c>) that helps the system pick the container, or null.</param>
    /// <exception cref="MediaUnsupportedException">No decoder for the container or codec on this system.</exception>
    /// <exception cref="MediaException">The source is damaged.</exception>
    public static MediaReader Open(Stream stream, string? extension = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var ext = string.IsNullOrEmpty(extension) ? ".bin" : (extension[0] == '.' ? extension : "." + extension);
        var path = Path.Combine(Path.GetTempPath(), "oneplatform-media-" + Guid.NewGuid().ToString("N") + ext);
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.CopyTo(file);
            }

            return new MediaReader(MediaBackend.Create(path, false), path, path, false);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <summary>
    /// Moves to a time. The next video frame is the one shown at that time (the keyframe before it is decoded and the frames
    /// between are dropped), and the next sound block starts at that time. Seeking past the end makes both streams report the end.
    /// </summary>
    /// <param name="position">Time from the start; clamped to zero and to <see cref="MediaInfo.Duration"/>.</param>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    /// <exception cref="MediaException">The source cannot seek.</exception>
    public void Seek(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (position < TimeSpan.Zero)
        {
            position = TimeSpan.Zero;
        }

        if (Info.Duration is { } d && position > d)
        {
            position = d;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                _backend.Seek(position);
            }
            catch (Exception ex) when (IsDecodingError(ex))
            {
                throw new MediaException("Could not seek: " + ex.Message, ex);
            }
        }
    }

    /// <summary>Decodes the next picture in presentation order.</summary>
    /// <param name="frame">The picture, which the caller disposes; null when this returns false.</param>
    /// <returns>False at the end of the video, or when the source has no video.</returns>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    /// <exception cref="MediaException">The video is damaged.</exception>
    public bool TryReadVideoFrame(out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Info.Video is null)
        {
            frame = null;
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                return _backend.TryReadVideoFrame(out frame);
            }
            catch (Exception ex) when (IsDecodingError(ex))
            {
                throw new MediaException("The video is damaged: " + ex.Message, ex);
            }
        }
    }

    /// <summary>Decodes the next run of sound in presentation order, as float samples at the rate and channel count in <see cref="MediaInfo.Audio"/>.</summary>
    /// <param name="block">The sound, which the caller disposes; null when this returns false.</param>
    /// <returns>False at the end of the sound, or when the source has none.</returns>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    /// <exception cref="MediaException">The sound is damaged.</exception>
    public bool TryReadAudio(out AudioBlock? block)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Info.Audio is null)
        {
            block = null;
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                return _backend.TryReadAudio(out block);
            }
            catch (Exception ex) when (IsDecodingError(ex))
            {
                throw new MediaException("The sound is damaged: " + ex.Message, ex);
            }
        }
    }

    /// <summary>Releases the decoders and deletes the temporary file of a stream source. Safe to call more than once and from any thread: it waits for a read or seek in progress on another thread, which then finds the reader disposed.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _backend.Dispose();
        }

        if (_spoolFile is not null)
        {
            TryDelete(_spoolFile);
        }
    }

    // The container and sound libraries have their own exception types; callers of this reader see one family.
    private static bool IsDecodingError(Exception ex) => ex is OneAudio.OneAudioException or RecursiveAI.OneMedia.MediaException;

    private static void TryDelete(string path)
    {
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

/// <summary>The decoders a reader drives, one per operating system.</summary>
internal abstract class MediaBackend : IDisposable
{
    public abstract MediaInfo Info { get; }

    public abstract void Seek(TimeSpan position);

    public abstract bool TryReadVideoFrame(out VideoFrame? frame);

    public abstract bool TryReadAudio(out AudioBlock? block);

    public abstract void Dispose();

    public static MediaBackend Create(string location, bool isUrl)
    {
        // Uncompressed sound (WAV, AIFF, CAF) is read the same way on every system: the OS stacks differ in which of these they open.
        if (!isUrl && PcmFileBackend.TryOpen(location) is { } pcm)
        {
            return pcm;
        }

        if (OperatingSystem.IsWindows())
        {
            return !isUrl && PcmFileBackend.TryOpenCompressed(location) is { } managed ? managed : new WindowsMediaBackend(location, isUrl);
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            return new AppleMediaBackend(location, isUrl);
        }

        if (OnePlatform.RunningOn.Android)
        {
            return AndroidMediaBackend.Open(location, isUrl);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxMediaBackend.Open(location, isUrl);
        }

        throw new MediaUnsupportedException(string.Empty, "No media decoder is available on this platform (expected Media Foundation, AVFoundation or a Linux decode API).");
    }
}
