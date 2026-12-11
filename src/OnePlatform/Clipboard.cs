using System.Linq;
using System.Text;

namespace OnePlatform;

/// <summary>Which system selection a clipboard call talks to.</summary>
public enum ClipboardSelection : byte
{
    /// <summary>The ordinary clipboard: copy and paste.</summary>
    Clipboard,

    /// <summary>The "primary" selection of X11: the text last highlighted, pasted with the middle button. Other systems do not have it.</summary>
    Primary,
}

/// <summary>
/// What the system clipboard carries besides plain text: HTML, a list of files and formats named by media type. Build one and pass it to
/// <see cref="PlatformClipboard.Set"/> so every format is offered together.
/// </summary>
public sealed class ClipboardContent
{
    private readonly Dictionary<string, byte[]> _custom = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plain text, offered to programs that do not understand the richer formats.</summary>
    public string? Text { get; set; }

    /// <summary>An HTML fragment (the markup that goes inside <c>body</c>), as UTF-16 text.</summary>
    public string? Html { get; set; }

    /// <summary>Absolute paths of files, as a file manager copies them.</summary>
    public IReadOnlyList<string>? Files { get; set; }

    /// <summary>
    /// An image as a PNG file's bytes, offered under the system's own image formats (<c>image/png</c> on Linux, <c>PNG</c> and the bitmap formats
    /// on Windows, the PNG and TIFF pasteboard types on Apple systems). Bytes that are not a PNG, or are larger than
    /// <see cref="PlatformClipboard.MaxDataBytes"/>, are left out of the write.
    /// </summary>
    public byte[]? ImagePng { get; set; }

    /// <summary>Formats named by media type, such as <c>application/x-notes-item</c>; see <see cref="SetData"/>.</summary>
    public IReadOnlyDictionary<string, byte[]> Custom => _custom;

    /// <summary>Adds or replaces a format named by media type.</summary>
    /// <param name="mime">A media type of the form <c>type/subtype</c>, at most 127 characters of letters, digits and <c>!#$&amp;^_.+-</c>. Names of the formats above are rejected: set the property instead.</param>
    /// <param name="data">The bytes; at most <see cref="PlatformClipboard.MaxDataBytes"/>.</param>
    /// <exception cref="ArgumentException">The name or the size is not allowed.</exception>
    public void SetData(string mime, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ClipboardFormats.CheckCustomName(mime);
        if (data.Length > PlatformClipboard.MaxDataBytes)
        {
            throw new ArgumentException("The data is longer than PlatformClipboard.MaxDataBytes.", nameof(data));
        }

        _custom[mime] = data;
    }
}

/// <summary>
/// The system clipboard. Reads and writes are synchronous; use it from the thread that runs the
/// <see cref="PlatformApp"/>. Text another program owns is fetched from it on demand, so a read can wait (up to about a second) for a slow
/// owner, and it is served to other programs while the application keeps pumping events.
/// </summary>
public sealed class PlatformClipboard
{
    /// <summary>The longest text read or written, in UTF-8 bytes. Longer clipboard content is treated as absent.</summary>
    public const int MaxTextBytes = 4 * 1024 * 1024;

    /// <summary>The largest HTML, file list or custom format read or written, in bytes. Larger content is treated as absent.</summary>
    public const int MaxDataBytes = 16 * 1024 * 1024;

    private readonly PlatformBackend _backend;

    internal PlatformClipboard(PlatformBackend backend) => _backend = backend;

    /// <summary>True when the system has a clipboard the application can reach. A headless run keeps a private in-process clipboard, so it is true there; it is false on a Wayland compositor with no data-device support.</summary>
    public bool IsAvailable => _backend.ClipboardAvailable;

    /// <summary>Whether <paramref name="selection"/> exists on this system.</summary>
    public bool Supports(ClipboardSelection selection) => _backend.ClipboardSupports(selection);

    /// <summary>The text on the clipboard, or null when there is none, it is not text, it is too long, or its owner did not answer in time.</summary>
    public string? GetText(ClipboardSelection selection = ClipboardSelection.Clipboard) =>
        Supports(selection) ? _backend.ClipboardGet(selection) : null;

    /// <summary>Puts text on the clipboard and keeps serving it until another program takes the clipboard. Returns false when the system refused or the text is longer than <see cref="MaxTextBytes"/>.</summary>
    public bool SetText(string text, ClipboardSelection selection = ClipboardSelection.Clipboard)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Supports(selection) && Encoding.UTF8.GetByteCount(text) <= MaxTextBytes && _backend.ClipboardSet(selection, text);
    }

    /// <summary>
    /// The HTML another program copied, as the markup fragment (on Windows the part between the fragment markers of the HTML Format;
    /// elsewhere the <c>text/html</c> or <c>public.html</c> content). Null when there is none or it is too long.
    /// </summary>
    public string? GetHtml(ClipboardSelection selection = ClipboardSelection.Clipboard) =>
        Read(selection, ClipboardFormats.Html) is { } b ? ClipboardFormats.DecodeHtml(b) : null;

    /// <summary>
    /// The files another program copied (Windows <c>CF_HDROP</c>, macOS file URLs, <c>text/uri-list</c> elsewhere) as local paths. Entries that
    /// are not local files are left out. Null when the clipboard holds no file list.
    /// </summary>
    public IReadOnlyList<string>? GetFiles(ClipboardSelection selection = ClipboardSelection.Clipboard) =>
        Read(selection, ClipboardFormats.UriList) is { } b ? ClipboardFormats.DecodeFiles(b) : null;

    /// <summary>The bytes of a format named by media type (see <see cref="ClipboardContent.SetData"/>), or null when the clipboard does not carry it.</summary>
    /// <exception cref="ArgumentException">The name is not a valid media type.</exception>
    public byte[]? GetData(string mime, ClipboardSelection selection = ClipboardSelection.Clipboard)
    {
        ClipboardFormats.CheckCustomName(mime);
        return Read(selection, mime);
    }

    /// <summary>Whether the clipboard carries <paramref name="mime"/> (<c>text/html</c>, <c>text/uri-list</c> or a custom name) without fetching it.</summary>
    public bool Has(string mime, ClipboardSelection selection = ClipboardSelection.Clipboard) =>
        Supports(selection) && _backend.ClipboardHas(selection, mime);

    /// <summary>
    /// Replaces the clipboard with everything in <paramref name="content"/>, offered together so a program takes the richest format it knows.
    /// Returns false when the system refused, nothing was set, or the system has no place for a format (the formats it can hold are still set).
    /// </summary>
    public bool Set(ClipboardContent content, ClipboardSelection selection = ClipboardSelection.Clipboard)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!Supports(selection))
        {
            return false;
        }

        var formats = ClipboardFormats.Encode(content);
        return formats.Count > 0 && _backend.ClipboardSetFormats(selection, formats);
    }

    /// <summary>
    /// The image another program copied, as a PNG file's bytes. Windows bitmaps (<c>CF_DIBV5</c>, <c>CF_DIB</c>) and the TIFF type on Apple systems
    /// are converted. Null when the clipboard holds no image, the system cannot say (a browser without clipboard permission), or the image is
    /// larger than <see cref="MaxDataBytes"/>.
    /// </summary>
    public byte[]? GetImage(ClipboardSelection selection = ClipboardSelection.Clipboard) =>
        Read(selection, ClipboardFormats.Png) is { } b && ImageFormats.LooksLikePng(b) ? b : null;

    /// <summary>Whether the clipboard carries an image, without fetching it.</summary>
    public bool HasImage(ClipboardSelection selection = ClipboardSelection.Clipboard) =>
        Supports(selection) && _backend.ClipboardHas(selection, ClipboardFormats.Png);

    /// <summary>
    /// Puts an image on the clipboard in every image format the system uses, so any program can paste it. Returns false when the system refused,
    /// when it has no image clipboard for this application (Android needs the provider described in the mobile docs; a browser needs a user
    /// gesture), or when the image is larger than <see cref="MaxDataBytes"/>.
    /// </summary>
    /// <param name="png">A PNG file's bytes.</param>
    /// <param name="selection">Which selection to write.</param>
    /// <exception cref="ArgumentException">The bytes are not a PNG file.</exception>
    public bool SetImage(byte[] png, ClipboardSelection selection = ClipboardSelection.Clipboard)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (!ImageFormats.TryPngSize(png, out _, out _))
        {
            throw new ArgumentException("The bytes are not a PNG file.", nameof(png));
        }

        return Set(new ClipboardContent { ImagePng = png }, selection);
    }

    /// <summary>Puts HTML on the clipboard with a plain-text alternative.</summary>
    public bool SetHtml(string html, string? plainText = null, ClipboardSelection selection = ClipboardSelection.Clipboard)
    {
        ArgumentNullException.ThrowIfNull(html);
        return Set(new ClipboardContent { Html = html, Text = plainText }, selection);
    }

    /// <summary>Puts a list of files on the clipboard, as a file manager's copy does. The paths should be absolute.</summary>
    public bool SetFiles(IReadOnlyList<string> paths, ClipboardSelection selection = ClipboardSelection.Clipboard)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Set(new ClipboardContent { Files = paths }, selection);
    }

    private byte[]? Read(ClipboardSelection selection, string mime) =>
        Supports(selection) && _backend.ClipboardGetData(selection, mime) is { } data && data.Length <= MaxDataBytes ? data : null;
}

/// <summary>Text conversions the clipboard backends share. They hold no state, so the logic is testable on any host.</summary>
internal static class ClipboardText
{
    private static readonly UTF8Encoding Utf8 = new(false, false);

    /// <summary>Decodes UTF-8 from another program. Invalid sequences become U+FFFD; NULs end the text (C programs append one).</summary>
    public static string FromUtf8(ReadOnlySpan<byte> bytes)
    {
        var nul = bytes.IndexOf((byte)0);
        if (nul >= 0)
        {
            bytes = bytes[..nul];
        }

        return Utf8.GetString(bytes);
    }

    /// <summary>Decodes ISO 8859-1, the "STRING" selection target.</summary>
    public static string FromLatin1(ReadOnlySpan<byte> bytes)
    {
        var nul = bytes.IndexOf((byte)0);
        if (nul >= 0)
        {
            bytes = bytes[..nul];
        }

        return string.Create(bytes.Length, bytes.ToArray(), static (span, b) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = (char)b[i];
            }
        });
    }

    /// <summary>Encodes as ISO 8859-1; characters outside it become '?'.</summary>
    public static byte[] ToLatin1(string text)
    {
        var bytes = new byte[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            bytes[i] = text[i] <= 0xFF ? (byte)text[i] : (byte)'?';
        }

        return bytes;
    }

    /// <summary>Windows text uses CR LF line ends; converts lone LF (and lone CR) to CR LF.</summary>
    public static string ToCrLf(string text)
    {
        if (text.IndexOfAny(['\r', '\n']) < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                sb.Append("\r\n");
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
            }
            else if (c == '\n')
            {
                sb.Append("\r\n");
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Converts CR LF (and lone CR) line ends to LF, the form the rest of the engine uses.</summary>
    public static string FromCrLf(string text)
    {
        if (text.IndexOf('\r', StringComparison.Ordinal) < 0)
        {
            return text;
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }
}

/// <summary>One format of a clipboard write: a media type and its bytes in the form this library shares across systems.</summary>
internal readonly record struct ClipboardFormat(string Mime, byte[] Data);

/// <summary>Format names and conversions every clipboard backend shares. Stateless, so testable on any host.</summary>
internal static class ClipboardFormats
{
    public const string Text = "text/plain";
    public const string Html = "text/html";
    public const string UriList = "text/uri-list";
    public const string Png = "image/png";

    /// <summary>The most files one clipboard write carries.</summary>
    public const int MaxFiles = 4096;

    /// <summary>Rejects names that are not a media type or collide with a named format.</summary>
    public static void CheckCustomName(string mime)
    {
        ArgumentNullException.ThrowIfNull(mime);
        var slash = mime.IndexOf('/');
        if (mime.Length is 0 or > 127 || slash <= 0 || slash == mime.Length - 1 || mime.IndexOf('/', slash + 1) >= 0)
        {
            throw new ArgumentException("A clipboard format is named like a media type: type/subtype.", nameof(mime));
        }

        foreach (var c in mime)
        {
            if (c != '/' && !(char.IsAsciiLetterOrDigit(c) || "!#$&^_.+-".Contains(c, StringComparison.Ordinal)))
            {
                throw new ArgumentException("A clipboard format name holds letters, digits and !#$&^_.+- only.", nameof(mime));
            }
        }
    }

    /// <summary>True for the names the dedicated properties own.</summary>
    public static bool IsNamed(string mime) =>
        mime.Equals(Text, StringComparison.OrdinalIgnoreCase) || mime.Equals(Html, StringComparison.OrdinalIgnoreCase) || mime.Equals(UriList, StringComparison.OrdinalIgnoreCase) || mime.Equals(Png, StringComparison.OrdinalIgnoreCase);

    /// <summary>The formats a write offers, in the shared form (UTF-8 text, UTF-8 HTML, CRLF URI list).</summary>
    public static List<ClipboardFormat> Encode(ClipboardContent content)
    {
        var list = new List<ClipboardFormat>();
        var total = 0L;
        if (content.Text is { } text && Encoding.UTF8.GetByteCount(text) is var tb && tb <= PlatformClipboard.MaxTextBytes)
        {
            list.Add(new ClipboardFormat(Text, Encoding.UTF8.GetBytes(text)));
        }

        if (content.Html is { } html)
        {
            var b = Encoding.UTF8.GetBytes(html);
            if (b.Length <= PlatformClipboard.MaxDataBytes)
            {
                list.Add(new ClipboardFormat(Html, b));
                total += b.Length;
            }
        }

        if (content.Files is { Count: > 0 } files)
        {
            var uris = DragUri.FormatList(files.Take(MaxFiles).Where(static f => !string.IsNullOrEmpty(f) && !f.Contains('\0', StringComparison.Ordinal)), []);
            if (uris.Length > 0)
            {
                list.Add(new ClipboardFormat(UriList, Encoding.UTF8.GetBytes(uris)));
            }
        }

        if (content.ImagePng is { } png && png.Length <= PlatformClipboard.MaxDataBytes && ImageFormats.TryPngSize(png, out _, out _))
        {
            list.Add(new ClipboardFormat(Png, png));
        }

        foreach (var (mime, data) in content.Custom)
        {
            total += data.Length;
            if (total <= PlatformClipboard.MaxDataBytes * 2L)
            {
                list.Add(new ClipboardFormat(mime, data));
            }
        }

        return list;
    }

    /// <summary>HTML text from the shared form: UTF-8 with an optional byte-order mark.</summary>
    public static string? DecodeHtml(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        // Some programs offer text/html as UTF-16 with a byte-order mark.
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
        }

        // Programs written in C often end the text with a NUL; it is not part of the markup.
        return DragUri.Utf8(bytes).TrimEnd('\0');
    }

    /// <summary>The local paths in a URI list, or null when the list names no local file.</summary>
    public static IReadOnlyList<string>? DecodeFiles(byte[] bytes) => DragUri.ParseList(bytes).Files is { Count: > 0 } f ? f : null;
}
