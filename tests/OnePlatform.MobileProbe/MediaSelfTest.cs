using OnePlatform.Media;

namespace OnePlatform.MobileProbe;

/// <summary>
/// Decodes the clips in a folder with the system's own decoders and checks them: the stream info, every picture's size and time, the colours of
/// the test bars in the first, a middle and the last picture, a seek, the length and level of the sound, and <see cref="MediaCapabilities.CanPlayType"/>.
/// Each clip prints one "probe: media NAME ok|FAILED|unsupported detail" line.
/// </summary>
internal static class MediaSelfTest
{
    // SMPTE bars: seven bars of the top two thirds, white, yellow, cyan, green, magenta, red, blue, at 75 per cent (188 of 255 after the decoders' conversion).
    private static readonly (int R, int G, int B)[] Bars = [(1, 1, 1), (1, 1, 0), (0, 1, 1), (0, 1, 0), (1, 0, 1), (1, 0, 0), (0, 0, 1)];

    public static void Run(string dir)
    {
        Console.WriteLine($"probe: media start dir={dir}");
        foreach (var path in Directory.GetFiles(dir).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".png", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var detail = Check(path, name);
                Console.WriteLine($"probe: media {name} ok {detail}");
            }
            catch (MediaUnsupportedException ex)
            {
                Console.WriteLine($"probe: media {name} unsupported {Flat(ex.Message)}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"probe: media {name} FAILED {ex.GetType().Name}: {Flat(ex.Message)}");
            }
        }

        try
        {
            Console.WriteLine($"probe: media thread-exit {ThreadExit(dir)}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"probe: media thread-exit FAILED {ex.GetType().Name}: {Flat(ex.Message)}");
        }

        Console.WriteLine("probe: media done");
    }

    // A thread that decodes and then ends must not take the process down: the platform detaches it from the Java VM as it exits.
    private static string ThreadExit(string dir)
    {
        var clip = Path.Combine(dir, "bars8-h264.mp4");
        var done = 0;
        Exception? failure = null;
        for (var i = 0; i < 5; i++)
        {
            var t = new Thread(() =>
            {
                try
                {
                    using var r = MediaReader.Open(clip);
                    if (!r.TryReadVideoFrame(out var f))
                    {
                        throw new InvalidOperationException("no picture");
                    }

                    f!.Dispose();
                    Interlocked.Increment(ref done);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            t.Start();
            t.Join();
        }

        Thread.Sleep(1000);   // the destructor runs as the thread ends; a refusal would have ended the process by now
        if (failure is not null)
        {
            throw failure;
        }

        return $"ok {done} short-lived decoding threads ended";
    }

    private static string Flat(string s) => s.Replace('\n', ' ').Replace('\r', ' ');

    private static string Check(string path, string name)
    {
        using var r = MediaReader.Open(path);
        var info = r.Info;
        var sb = new System.Text.StringBuilder();
        sb.Append($"duration={info.Duration?.TotalSeconds:0.00}s");
        if (info.Video is { } v)
        {
            sb.Append($" video={v.Codec} {v.Width}x{v.Height} fps={v.FrameRate:0.##} rot={v.Rotation}");
            var times = new List<TimeSpan>();
            var bars = name.StartsWith("bars", StringComparison.Ordinal);
            var checkedAt = new List<int>();
            while (r.TryReadVideoFrame(out var f))
            {
                using (f)
                {
                    if (f!.Width != v.Width || f.Height != v.Height || f.Pixels.Length != f.Width * f.Height * 4)
                    {
                        throw new InvalidOperationException($"frame {times.Count} is {f.Width}x{f.Height}");
                    }

                    if (bars && (times.Count == 0 || times.Count == 7 || times.Count == 19))
                    {
                        CheckBars(f, times.Count);
                        checkedAt.Add(times.Count);
                    }
                    else if (!bars && times.Count == 3)
                    {
                        CheckNotBlank(f);
                    }

                    times.Add(f.Time);
                }
            }

            if (times.Count == 0)
            {
                throw new InvalidOperationException("no pictures");
            }

            for (var i = 1; i < times.Count; i++)
            {
                if (times[i] <= times[i - 1])
                {
                    throw new InvalidOperationException($"picture {i} at {times[i]} is not after {times[i - 1]}");
                }
            }

            if (name.Contains("h265", StringComparison.Ordinal)) { sb.Append(" times=" + string.Join(",", times.Select(t => t.Ticks / 10))); }
            sb.Append($" frames={times.Count} last={times[^1].TotalSeconds:0.00}s bars-checked={string.Join(',', checkedAt)}");

            // Seek to 1.0 s: the next picture is the one shown at that time.
            r.Seek(TimeSpan.FromSeconds(1.0));
            if (!r.TryReadVideoFrame(out var s))
            {
                throw new InvalidOperationException("no picture after the seek");
            }

            using (s)
            {
                var step = times.Count > 1 ? (times[1] - times[0]).TotalSeconds : 0.1;
                if (Math.Abs(s!.Time.TotalSeconds - 1.0) > 0.002)
                {
                    var more = new List<long>();
                    while (more.Count < 5 && r.TryReadVideoFrame(out var extra))
                    {
                        more.Add(extra!.Time.Ticks / 10);
                        extra.Dispose();
                    }

                    throw new InvalidOperationException($"after Seek(1.0) the picture is at {s.Time.Ticks / 10} us, then {string.Join(",", more)}");
                }

                if (bars)
                {
                    CheckBars(s, -1);
                }

                sb.Append($" seek1.0->{s.Time.TotalSeconds:0.000}");
            }
        }

        if (info.Audio is { } a)
        {
            long frames = 0;
            var peak = 0f;
            var last = TimeSpan.Zero;
            while (r.TryReadAudio(out var b))
            {
                using (b)
                {
                    if (b!.Channels != a.Channels || b.SampleRate != a.SampleRate)
                    {
                        throw new InvalidOperationException("audio format changed");
                    }

                    if (b.Time < last - TimeSpan.FromMilliseconds(1))
                    {
                        throw new InvalidOperationException("audio time went backwards");
                    }

                    last = b.Time;
                    frames += b.Frames;
                    foreach (var x in b.Samples.Span)
                    {
                        peak = Math.Max(peak, Math.Abs(x));
                    }
                }
            }

            sb.Append($" audio={a.Codec} {a.SampleRate}Hz x{a.Channels} length={(double)frames / a.SampleRate:0.00}s peak={peak:0.00}");
            if (peak < 0.05f || peak > 1.0f)
            {
                throw new InvalidOperationException("the sound is silent or clipped: peak " + peak);
            }

            r.Seek(TimeSpan.FromSeconds(0.5));
            if (!r.TryReadAudio(out var sb2))
            {
                throw new InvalidOperationException("no sound after the seek");
            }

            using (sb2)
            {
                if (Math.Abs(sb2!.Time.TotalSeconds - 0.5) > 0.05)
                {
                    throw new InvalidOperationException($"after Seek(0.5) the sound starts at {sb2.Time.TotalSeconds:0.000}");
                }

                sb.Append($" seek0.5->{sb2.Time.TotalSeconds:0.000}");
            }
        }

        return sb.ToString();
    }

    private static void CheckNotBlank(VideoFrame f)
    {
        var px = f.Pixels.Span;
        var distinct = new HashSet<int>();
        for (var i = 0; i < px.Length; i += 4 * 97)
        {
            distinct.Add(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16));
        }

        if (distinct.Count <= 8)
        {
            throw new InvalidOperationException("the picture looks blank");
        }
    }

    private static void CheckBars(VideoFrame f, int index)
    {
        var px = f.Pixels.Span;
        var barWidth = f.Width / 7.0;
        for (var i = 0; i < 7; i++)
        {
            var x = (int)(barWidth * (i + 0.5));
            var y = f.Height / 4;
            var o = (y * f.Width + x) * 4;
            var (er, eg, eb) = Bars[i];
            int b = px[o], g = px[o + 1], rr = px[o + 2];
            if (Math.Abs(rr - er * 188) > 14 || Math.Abs(g - eg * 188) > 14 || Math.Abs(b - eb * 188) > 14 || px[o + 3] != 255)
            {
                throw new InvalidOperationException($"picture {index} bar {i} is rgb({rr},{g},{b}), expected about ({er * 188},{eg * 188},{eb * 188})");
            }
        }
    }
}
