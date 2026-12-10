using System.Text;

namespace OnePlatform;

/// <summary>
/// Parsers and writers for the formats drags carry: the URI list of RFC 2483, the Windows <c>HDROP</c> file list (DROPFILES) and the
/// <c>HTML Format</c> clipboard text. Input comes from other programs, so every read is bounds-checked and a malformed entry is skipped.
/// </summary>
internal static class DragUri
{
    /// <summary>The media type without parameters, lower-case compare is the caller's business.</summary>
    public static string BaseType(string format)
    {
        var i = format.IndexOf(';');
        return (i < 0 ? format : format[..i]).Trim();
    }

    /// <summary>The text of a UTF-16 block up to its first NUL (or all of it).</summary>
    public static string Utf16Z(byte[] bytes)
    {
        var s = Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1);
        var z = s.IndexOf('\0');
        return z < 0 ? s : s[..z];
    }

    /// <summary>The text of a single-byte (system code page, read as UTF-8) block up to its first NUL.</summary>
    public static string AnsiZ(byte[] bytes)
    {
        var s = Encoding.UTF8.GetString(bytes);
        var z = s.IndexOf('\0');
        return z < 0 ? s : s[..z];
    }

    public static string Utf8(byte[] bytes)
    {
        var s = Encoding.UTF8.GetString(bytes);
        return s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s;
    }

    /// <summary>
    /// Reads a <c>text/uri-list</c> (RFC 2483 section 5): lines end in CRLF (LF alone is accepted), lines that start with <c>#</c> are comments,
    /// empty lines are ignored. <c>file:</c> URIs become paths; the rest are returned as written.
    /// </summary>
    public static (List<string> Files, List<string> Urls) ParseList(ReadOnlySpan<byte> bytes)
    {
        var files = new List<string>();
        var urls = new List<string>();
        var text = Encoding.UTF8.GetString(bytes);
        var count = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line[0] == '#' || line.Contains('\0'))
            {
                continue;
            }

            if (++count > DragFormats.MaxUris)
            {
                break;
            }

            if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (FileUriToPath(line) is { } path)
                {
                    files.Add(path);
                }
            }
            else
            {
                urls.Add(line);
            }
        }

        return (files, urls);
    }

    /// <summary>The path a <c>file:</c> URI names (RFC 8089), or null when it is for another host or malformed.</summary>
    public static string? FileUriToPath(string uri)
    {
        var rest = uri["file:".Length..];
        string path;
        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            var slash = rest.IndexOf('/', 2);
            var host = slash < 0 ? rest[2..] : rest[2..slash];
            if (host.Length > 0 && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            path = slash < 0 ? "/" : rest[slash..];
        }
        else
        {
            path = rest;
        }

        var q = path.IndexOfAny(['?', '#']);
        if (q >= 0)
        {
            path = path[..q];
        }

        var decoded = PercentDecode(path);
        if (decoded is null || decoded.Contains('\0'))
        {
            return null;
        }

        // A Windows drive path arrives as /C:/dir/file.
        if (decoded.Length >= 3 && decoded[0] == '/' && char.IsAsciiLetter(decoded[1]) && decoded[2] == ':')
        {
            decoded = decoded[1..];
        }

        // Paths on Windows use backslashes; the URI form is the same everywhere.
        if (OperatingSystem.IsWindows() && decoded.Length >= 2 && char.IsAsciiLetter(decoded[0]) && decoded[1] == ':')
        {
            decoded = decoded.Replace('/', '\\');
        }

        return decoded.Length == 0 ? null : decoded;
    }

    /// <summary>Decodes %XX escapes as UTF-8 bytes; null when an escape is malformed or the bytes are not valid UTF-8.</summary>
    public static string? PercentDecode(string s)
    {
        if (s.IndexOf('%') < 0)
        {
            return s;
        }

        var bytes = new List<byte>(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '%')
            {
                if (i + 2 >= s.Length)
                {
                    return null;
                }

                if (!TryHex(s[i + 1], out var hi) || !TryHex(s[i + 2], out var lo))
                {
                    return null;
                }

                bytes.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else
            {
                var len = char.IsHighSurrogate(c) && i + 1 < s.Length ? 2 : 1;
                var n = Encoding.UTF8.GetByteCount(s.AsSpan(i, len));
                var buf = new byte[n];
                Encoding.UTF8.GetBytes(s.AsSpan(i, len), buf);
                bytes.AddRange(buf);
                i += len - 1;
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetString([.. bytes]);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool TryHex(char c, out int v)
    {
        v = c switch { >= '0' and <= '9' => c - '0', >= 'a' and <= 'f' => c - 'a' + 10, >= 'A' and <= 'F' => c - 'A' + 10, _ => -1 };
        return v >= 0;
    }

    /// <summary>Writes a list of files and links as a URI list: CRLF after every line.</summary>
    public static string FormatList(IEnumerable<string> files, IEnumerable<string> urls)
    {
        var sb = new StringBuilder();
        foreach (var f in files)
        {
            sb.Append(PathToFileUri(f)).Append("\r\n");
        }

        foreach (var u in urls)
        {
            sb.Append(u).Append("\r\n");
        }

        return sb.ToString();
    }

    /// <summary>A <c>file:</c> URI for an absolute path, with everything but unreserved characters and <c>/</c> escaped.</summary>
    public static string PathToFileUri(string path)
    {
        var p = path.Replace('\\', '/');
        var sb = new StringBuilder("file://");
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
        {
            sb.Append('/');
        }

        foreach (var b in Encoding.UTF8.GetBytes(p))
        {
            if (b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'/' or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~' or (byte)':')
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2"));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Reads a Windows <c>CF_HDROP</c> block (a DROPFILES header, then paths each ended by NUL and the list by a second NUL; UTF-16 when
    /// <c>fWide</c> is set, the system code page otherwise, read here as UTF-8). Returns the paths; a short or inconsistent block gives what was
    /// read before the problem.
    /// </summary>
    public static List<string> ParseHdrop(ReadOnlySpan<byte> block)
    {
        var paths = new List<string>();
        const int Header = 20; // DWORD pFiles; POINT pt; BOOL fNC; BOOL fWide.
        if (block.Length < Header)
        {
            return paths;
        }

        var offset = BitConverter.ToUInt32(block[..4]);
        var wide = BitConverter.ToUInt32(block.Slice(16, 4)) != 0;
        if (offset < Header || offset > block.Length)
        {
            return paths;
        }

        var data = block[(int)offset..];
        if (wide)
        {
            var start = 0;
            for (var i = 0; i + 1 < data.Length && paths.Count < DragFormats.MaxUris; i += 2)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    if (i == start)
                    {
                        break;
                    }

                    paths.Add(Encoding.Unicode.GetString(data[start..i]));
                    start = i + 2;
                }
            }
        }
        else
        {
            var start = 0;
            for (var i = 0; i < data.Length && paths.Count < DragFormats.MaxUris; i++)
            {
                if (data[i] == 0)
                {
                    if (i == start)
                    {
                        break;
                    }

                    paths.Add(Encoding.UTF8.GetString(data[start..i]));
                    start = i + 1;
                }
            }
        }

        return paths;
    }

    /// <summary>Builds a UTF-16 <c>CF_HDROP</c> block for a list of paths.</summary>
    public static byte[] FormatHdrop(IEnumerable<string> paths)
    {
        var body = new MemoryStream();
        foreach (var p in paths)
        {
            body.Write(Encoding.Unicode.GetBytes(p));
            body.Write([0, 0]);
        }

        body.Write([0, 0]);
        var result = new byte[20 + (int)body.Length];
        BitConverter.TryWriteBytes(result.AsSpan(0, 4), 20u);
        BitConverter.TryWriteBytes(result.AsSpan(16, 4), 1u);
        body.ToArray().CopyTo(result, 20);
        return result;
    }

    /// <summary>
    /// Reads the fragment of a Windows <c>HTML Format</c> block: a text header (<c>StartFragment:</c>, <c>EndFragment:</c>, byte offsets from the
    /// start of the block) followed by the document. Without usable offsets the whole body after the header is returned. Null when the block is not
    /// UTF-8 text or has nothing.
    /// </summary>
    public static string? ParseHtmlFormat(ReadOnlySpan<byte> block)
    {
        var text = Encoding.UTF8.GetString(block);
        var start = HeaderValue(text, "StartFragment:");
        var end = HeaderValue(text, "EndFragment:");
        if (start >= 0 && end >= start && end <= block.Length)
        {
            return Encoding.UTF8.GetString(block[start..end]);
        }

        var html = HeaderValue(text, "StartHTML:");
        if (html >= 0 && html < block.Length)
        {
            return Encoding.UTF8.GetString(block[html..]);
        }

        var tag = text.IndexOf('<');
        return tag < 0 ? null : text[tag..];
    }

    private static int HeaderValue(string text, string key)
    {
        var i = text.IndexOf(key, StringComparison.Ordinal);
        if (i < 0)
        {
            return -1;
        }

        i += key.Length;
        var j = i;
        while (j < text.Length && char.IsAsciiDigit(text[j]))
        {
            j++;
        }

        return j > i && j - i <= 10 && int.TryParse(text.AsSpan(i, j - i), out var v) ? v : -1;
    }

    /// <summary>Wraps an HTML fragment as a Windows <c>HTML Format</c> block with its offsets filled in.</summary>
    public static byte[] FormatHtml(string fragment)
    {
        const string Pre = "<html><body>\r\n<!--StartFragment-->";
        const string Post = "<!--EndFragment-->\r\n</body></html>";
        const string Template = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        var headerLength = string.Format(System.Globalization.CultureInfo.InvariantCulture, Template, 0, 0, 0, 0).Length;
        var fragmentBytes = Encoding.UTF8.GetByteCount(fragment);
        var startHtml = headerLength;
        var startFragment = startHtml + Pre.Length;
        var endFragment = startFragment + fragmentBytes;
        var endHtml = endFragment + Post.Length;
        var all = string.Format(System.Globalization.CultureInfo.InvariantCulture, Template, startHtml, endHtml, startFragment, endFragment) + Pre + fragment + Post;
        return Encoding.UTF8.GetBytes(all);
    }
}
