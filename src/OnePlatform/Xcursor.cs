using System.Buffers.Binary;

namespace OnePlatform;

/// <summary>One picture of a cursor theme file: premultiplied ARGB pixels, the hotspot and the nominal size the theme drew it for.</summary>
internal sealed class XcursorImage
{
    public XcursorImage(int width, int height, int hotX, int hotY, int nominalSize, uint[] pixels)
    {
        Width = width;
        Height = height;
        HotX = hotX;
        HotY = hotY;
        NominalSize = nominalSize;
        Pixels = pixels;
    }

    public int Width { get; }

    public int Height { get; }

    public int HotX { get; }

    public int HotY { get; }

    public int NominalSize { get; }

    /// <summary>Row-major, premultiplied alpha, one <c>uint</c> per pixel as <c>0xAARRGGBB</c> (the format <c>wl_shm</c> calls ARGB8888).</summary>
    public uint[] Pixels { get; }
}

/// <summary>
/// Reads the Xcursor file format (the layout written by the Xcursor library's <c>xcursorgen</c>: a "Xcur" header, a table of contents of
/// typed chunks, and image chunks of type 0xfffd0002). Every offset and size comes from the file, so each is checked.
/// </summary>
internal static class XcursorFile
{
    private const uint Magic = 0x72756358; // "Xcur" read as a little-endian uint
    private const uint ImageType = 0xfffd0002;
    private const int MaxFileBytes = 16 << 20;
    private const int MaxEntries = 4096;
    private const int MaxSide = 1024;

    /// <summary>
    /// Picks the picture drawn for the size nearest to <paramref name="nominalSize"/>, first frame of an animation. Null when the data
    /// is not a well-formed Xcursor file or has no image; a malformed file never throws.
    /// </summary>
    public static XcursorImage? Parse(ReadOnlySpan<byte> data, int nominalSize)
    {
        if (data.Length < 16 || data.Length > MaxFileBytes || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
        {
            return null;
        }

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (headerSize < 16 || headerSize > data.Length || count > MaxEntries)
        {
            return null;
        }

        // Find the size the theme offers that is nearest to the wanted one, then the first image of that size.
        long best = -1;
        uint bestSize = 0;
        long bestPosition = 0;
        for (uint i = 0; i < count; i++)
        {
            var at = (long)headerSize + (long)i * 12;
            if (at + 12 > data.Length)
            {
                return null;
            }

            var type = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)at..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)(at + 4)..]);
            var position = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)(at + 8)..]);
            if (type != ImageType)
            {
                continue;
            }

            var distance = Math.Abs((long)size - nominalSize);
            if (best < 0 || distance < best)
            {
                best = distance;
                bestSize = size;
                bestPosition = position;
            }
            else if (size == bestSize && position < bestPosition)
            {
                // Animated cursors repeat a size; the earliest frame is the still picture.
                bestPosition = position;
            }
        }

        return best < 0 ? null : ReadImage(data, bestPosition);
    }

    private static XcursorImage? ReadImage(ReadOnlySpan<byte> data, long position)
    {
        // Chunk header: header size, type, subtype (the nominal size), version; then width, height, xhot, yhot, delay.
        if (position < 0 || position + 36 > data.Length)
        {
            return null;
        }

        var p = (int)position;
        var chunkHeader = BinaryPrimitives.ReadUInt32LittleEndian(data[p..]);
        var type = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 4)..]);
        var subtype = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 8)..]);
        var width = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 16)..]);
        var height = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 20)..]);
        var xhot = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 24)..]);
        var yhot = BinaryPrimitives.ReadUInt32LittleEndian(data[(p + 28)..]);
        if (type != ImageType || chunkHeader < 36 || width == 0 || height == 0 || width > MaxSide || height > MaxSide || xhot >= width || yhot >= height)
        {
            return null;
        }

        var start = position + chunkHeader;
        var bytes = (long)width * height * 4;
        if (start + bytes > data.Length)
        {
            return null;
        }

        var pixels = new uint[width * height];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)(start + i * 4L)..]);
        }

        return new XcursorImage((int)width, (int)height, (int)xhot, (int)yhot, (int)subtype, pixels);
    }
}

/// <summary>
/// Finds cursor pictures the way the freedesktop Icon Theme and Xcursor conventions lay them out: <c>&lt;dir&gt;/&lt;theme&gt;/cursors/&lt;name&gt;</c>,
/// with themes chained through <c>Inherits=</c> in <c>index.theme</c> and <c>default</c> as the last theme. Nothing here throws for a
/// missing or unreadable file; the result is null and the caller draws the built-in arrow.
/// </summary>
internal sealed class XcursorTheme
{
    private readonly string[] _themes;
    private readonly string[] _dirs;
    private readonly Dictionary<(SystemCursor, int), XcursorImage?> _cache = [];

    public XcursorTheme(string? theme, IReadOnlyList<string> searchDirs)
    {
        _dirs = [.. searchDirs];
        _themes = ResolveChain(string.IsNullOrWhiteSpace(theme) ? "default" : theme.Trim(), _dirs);
    }

    /// <summary>The theme from <c>XCURSOR_THEME</c> and the directories from <c>XCURSOR_PATH</c> or the standard icon directories.</summary>
    public static XcursorTheme FromEnvironment()
    {
        var path = Environment.GetEnvironmentVariable("XCURSOR_PATH");
        string[] dirs;
        if (!string.IsNullOrEmpty(path))
        {
            dirs = path.Split(':', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            var list = new List<string>();
            if (!string.IsNullOrEmpty(dataHome))
            {
                list.Add(Path.Combine(dataHome, "icons"));
            }
            else if (!string.IsNullOrEmpty(home))
            {
                list.Add(Path.Combine(home, ".local/share/icons"));
            }

            if (!string.IsNullOrEmpty(home))
            {
                list.Add(Path.Combine(home, ".icons"));
            }

            var dataDirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
            foreach (var d in string.IsNullOrEmpty(dataDirs) ? ["/usr/local/share", "/usr/share"] : dataDirs.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                list.Add(Path.Combine(d, "icons"));
            }

            list.Add("/usr/share/pixmaps");
            dirs = [.. list];
        }

        return new XcursorTheme(Environment.GetEnvironmentVariable("XCURSOR_THEME"), dirs);
    }

    /// <summary>The nominal size in pixels: <c>XCURSOR_SIZE</c> when it is a sensible number, else 24.</summary>
    public static int NominalSizeFromEnvironment()
        => int.TryParse(Environment.GetEnvironmentVariable("XCURSOR_SIZE"), out var n) && n is >= 8 and <= 256 ? n : 24;

    /// <summary>
    /// The picture for a shape at the nominal size (pixels), trying each theme name of the shape in each theme, then the default arrow.
    /// Null when the system has no usable theme file at all.
    /// </summary>
    public XcursorImage? Load(SystemCursor cursor, int nominalSize)
    {
        if (_cache.TryGetValue((cursor, nominalSize), out var cached))
        {
            return cached;
        }

        var image = Find(CursorMaps.ThemeNames(cursor), nominalSize);
        if (image is null && cursor != SystemCursor.Default)
        {
            image = Load(SystemCursor.Default, nominalSize);
        }

        _cache[(cursor, nominalSize)] = image;
        return image;
    }

    private XcursorImage? Find(string[] names, int nominalSize)
    {
        // A theme that has none of a shape's names yields to the theme it inherits, so a theme can supply only the shapes it redraws.
        foreach (var theme in _themes)
        {
            foreach (var name in names)
            {
                foreach (var dir in _dirs)
                {
                    var file = Path.Combine(dir, theme, "cursors", name);
                    try
                    {
                        if (File.Exists(file) && XcursorFile.Parse(File.ReadAllBytes(file), nominalSize) is { } image)
                        {
                            return image;
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // An unreadable file is as good as a missing one.
                    }
                }
            }
        }

        return null;
    }

    private static string[] ResolveChain(string first, string[] dirs)
    {
        var chain = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(first);
        while (pending.Count > 0 && chain.Count < 16)
        {
            var theme = pending.Dequeue();
            if (theme.Length == 0 || theme.Contains('/') || theme.Contains("..") || chain.Contains(theme))
            {
                continue;
            }

            chain.Add(theme);
            foreach (var dir in dirs)
            {
                foreach (var parent in ReadInherits(Path.Combine(dir, theme, "index.theme")))
                {
                    pending.Enqueue(parent);
                }
            }
        }

        if (!chain.Contains("default"))
        {
            chain.Add("default");
        }

        return [.. chain];
    }

    private static IEnumerable<string> ReadInherits(string indexFile)
    {
        string[] lines;
        try
        {
            if (!File.Exists(indexFile) || new FileInfo(indexFile).Length > 1 << 20)
            {
                yield break;
            }

            lines = File.ReadAllLines(indexFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("Inherits", StringComparison.Ordinal) && line.IndexOf('=') is var eq and > 0 && line[..eq].Trim() == "Inherits")
            {
                foreach (var name in line[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    yield return name;
                }
            }
        }
    }
}

/// <summary>A small arrow drawn in code, shown when no theme file can be found so the pointer never disappears.</summary>
internal static class BuiltInCursor
{
    // '#' is black, '.' is white, ' ' is clear. The hotspot is the top-left tip.
    private static readonly string[] Art =
    [
        "#           ",
        "##          ",
        "#.#         ",
        "#..#        ",
        "#...#       ",
        "#....#      ",
        "#.....#     ",
        "#......#    ",
        "#.......#   ",
        "#........#  ",
        "#.....#####.",
        "#..#..#     ",
        "#.# #..#    ",
        "##  #..#    ",
        "#    #..#   ",
        "     #..#   ",
        "      ##    ",
    ];

    /// <summary>The arrow scaled up by a whole factor (at least 1).</summary>
    public static XcursorImage Arrow(int scale)
    {
        scale = Math.Clamp(scale, 1, 8);
        var w = Art[0].Length * scale;
        var h = Art.Length * scale;
        var pixels = new uint[w * h];
        for (var y = 0; y < h; y++)
        {
            var row = Art[y / scale];
            for (var x = 0; x < w; x++)
            {
                pixels[y * w + x] = row[x / scale] switch { '#' => 0xFF000000u, '.' => 0xFFFFFFFFu, _ => 0u };
            }
        }

        return new XcursorImage(w, h, 0, 0, 24 * scale, pixels);
    }
}
