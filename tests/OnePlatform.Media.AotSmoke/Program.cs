using OnePlatform.Media;

// Opens each file given on the command line, decodes all its sound and pictures and prints what came out. Exit code 1 on a decode
// failure; a codec the system lacks is reported as unsupported and is not a failure.
var failed = false;
Console.WriteLine("canPlayType audio/mp4 mp4a.40.2: " + MediaCapabilities.CanPlayType("audio/mp4; codecs=\"mp4a.40.2\""));
Console.WriteLine("canPlayType video/mp4 avc1.64001f: " + MediaCapabilities.CanPlayType("video/mp4; codecs=\"avc1.64001f\""));
foreach (var path in args)
{
    try
    {
        using var reader = MediaReader.Open(path);
        long frames = 0, audioFrames = 0;
        var lastVideo = TimeSpan.Zero;
        while (reader.TryReadVideoFrame(out var f))
        {
            lastVideo = f!.Time;
            frames++;
            f.Dispose();
        }

        while (reader.TryReadAudio(out var b))
        {
            audioFrames += b!.Frames;
            b.Dispose();
        }

        reader.Seek(TimeSpan.FromSeconds(1));
        var afterSeek = reader.TryReadVideoFrame(out var g);
        g?.Dispose();
        Console.WriteLine($"{Path.GetFileName(path)}: duration {reader.Info.Duration}, {frames} pictures (last at {lastVideo}), {audioFrames} sound frames, picture after seek {afterSeek}");
    }
    catch (MediaUnsupportedException ex)
    {
        Console.WriteLine($"{Path.GetFileName(path)}: unsupported ({ex.Codec}): {ex.Message}");
    }
    catch (MediaException ex)
    {
        Console.WriteLine($"{Path.GetFileName(path)}: FAILED {ex.Message}");
        failed = true;
    }
}

return failed ? 1 : 0;
