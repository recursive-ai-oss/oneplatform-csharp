namespace OnePlatform.Media;

/// <summary>What this system can decode, for answering HTML's <c>canPlayType</c> and choosing between sources.</summary>
public static class MediaCapabilities
{
    /// <summary>
    /// Answers whether a MIME type with an optional RFC 6381 <c>codecs</c> parameter (<c>video/mp4; codecs="avc1.64001f, mp4a.40.2"</c>)
    /// can be decoded here. It does not open anything. A known container with no codecs named is "maybe"; every named codec decodable
    /// is "probably"; an unknown container or any codec the system lacks is "no".
    /// </summary>
    /// <param name="type">The MIME type, parameters allowed.</param>
    /// <returns>The answer; never throws.</returns>
    public static MediaSupport CanPlayType(string type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return MediaSupport.No;
        }

        if (!MediaTypeParser.TryParse(type, out var mime, out var codecs))
        {
            return MediaSupport.No;
        }

        var containers = Containers(mime);
        if (containers == ContainerKind.None)
        {
            return MediaSupport.No;
        }

        if (codecs.Count == 0)
        {
            return MediaSupport.Maybe;
        }

        foreach (var codec in codecs)
        {
            var family = CodecFamilies.Of(codec);
            if (family == CodecFamily.Unknown || !SupportsCodec(family, containers))
            {
                return MediaSupport.No;
            }
        }

        return MediaSupport.Probably;
    }

    private static bool SupportsCodec(CodecFamily family, ContainerKind container) =>
        (CodecFamilies.AllowedIn(family) & container) != 0 && PlatformCodecs.Supports(family);

    private static ContainerKind Containers(string mime) => mime switch
    {
        "video/mp4" or "audio/mp4" or "audio/x-m4a" or "audio/aac" or "video/quicktime" or "video/x-m4v" => ContainerKind.Iso,
        "video/webm" or "audio/webm" => ContainerKind.WebM,
        "video/x-matroska" or "audio/x-matroska" => ContainerKind.WebM,
        "audio/mpeg" or "audio/mp3" => ContainerKind.Mp3,
        "audio/ogg" or "video/ogg" or "application/ogg" or "audio/opus" => ContainerKind.Ogg,
        "audio/flac" or "audio/x-flac" => ContainerKind.Flac,
        "audio/wav" or "audio/wave" or "audio/x-wav" or "audio/vnd.wave" or "audio/aiff" or "audio/x-aiff" or "audio/x-caf" => ContainerKind.Wav,
        _ => ContainerKind.None,
    };
}

[Flags]
internal enum ContainerKind
{
    None = 0,
    Iso = 1,
    WebM = 2,
    Mp3 = 4,
    Ogg = 8,
    Flac = 16,
    Wav = 32,
}

internal enum CodecFamily
{
    Unknown,
    H264,
    Hevc,
    Av1,
    Vp9,
    Vp8,
    Aac,
    Mp3,
    Opus,
    Vorbis,
    Flac,
    Pcm,
}

internal static class CodecFamilies
{
    /// <summary>Maps an RFC 6381 codec string (or the names of <see cref="MediaTrackInfo.Codec"/>) to a family.</summary>
    public static CodecFamily Of(string codec)
    {
        var c = codec.Trim().ToLowerInvariant();
        if (c.StartsWith("avc1", StringComparison.Ordinal) || c.StartsWith("avc3", StringComparison.Ordinal) || c == "h264")
        {
            return CodecFamily.H264;
        }

        if (c.StartsWith("hvc1", StringComparison.Ordinal) || c.StartsWith("hev1", StringComparison.Ordinal) || c == "hevc")
        {
            return CodecFamily.Hevc;
        }

        if (c.StartsWith("av01", StringComparison.Ordinal))
        {
            return CodecFamily.Av1;
        }

        if (c.StartsWith("vp09", StringComparison.Ordinal) || c == "vp9")
        {
            return CodecFamily.Vp9;
        }

        if (c == "vp8")
        {
            return CodecFamily.Vp8;
        }

        if (c.StartsWith("mp4a.40", StringComparison.Ordinal) || c == "aac")
        {
            return CodecFamily.Aac;
        }

        if (c == "mp3" || c == "mp4a.6b" || c == "mp4a.69")
        {
            return CodecFamily.Mp3;
        }

        return c switch
        {
            "opus" => CodecFamily.Opus,
            "vorbis" => CodecFamily.Vorbis,
            "flac" => CodecFamily.Flac,
            "1" or "pcm" => CodecFamily.Pcm,
            _ => CodecFamily.Unknown,
        };
    }

    /// <summary>The containers a codec is carried in, by the web's rules.</summary>
    public static ContainerKind AllowedIn(CodecFamily f) => f switch
    {
        CodecFamily.H264 or CodecFamily.Hevc => ContainerKind.Iso | ContainerKind.WebM,
        CodecFamily.Av1 => ContainerKind.Iso | ContainerKind.WebM,
        CodecFamily.Vp9 or CodecFamily.Vp8 => ContainerKind.WebM | ContainerKind.Iso,
        CodecFamily.Aac => ContainerKind.Iso | ContainerKind.WebM,
        CodecFamily.Mp3 => ContainerKind.Iso | ContainerKind.Mp3 | ContainerKind.WebM,
        CodecFamily.Opus => ContainerKind.Ogg | ContainerKind.WebM | ContainerKind.Iso,
        CodecFamily.Vorbis => ContainerKind.Ogg | ContainerKind.WebM,
        CodecFamily.Flac => ContainerKind.Flac | ContainerKind.Ogg | ContainerKind.Iso | ContainerKind.WebM,
        CodecFamily.Pcm => ContainerKind.Wav,
        _ => ContainerKind.None,
    };
}

internal static class MediaTypeParser
{
    public static bool TryParse(string type, out string mime, out List<string> codecs)
    {
        codecs = [];
        mime = string.Empty;
        var parts = type.Split(';');
        mime = parts[0].Trim().ToLowerInvariant();
        if (mime.Length == 0 || !mime.Contains('/'))
        {
            return false;
        }

        for (var i = 1; i < parts.Length; i++)
        {
            var p = parts[i].Trim();
            var eq = p.IndexOf('=');
            if (eq <= 0 || !p[..eq].Trim().Equals("codecs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var list = p[(eq + 1)..].Trim().Trim('"', '\'');
            foreach (var c in list.Split(','))
            {
                var t = c.Trim();
                if (t.Length > 0)
                {
                    codecs.Add(t);
                }
            }
        }

        return true;
    }
}

internal static class PlatformCodecs
{
    /// <summary>Whether this system decodes the codec: asked of the system where it can say, otherwise a table of what the OS ships.</summary>
    public static bool Supports(CodecFamily f)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsMediaBackend.Supports(f);
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            return AppleMediaBackend.Supports(f);
        }

        if (OnePlatform.RunningOn.Android)
        {
            return AndroidMediaBackend.Supports(f);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxMediaBackend.Supports(f);
        }

        return false;
    }
}
