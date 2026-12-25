using System.Linq;
using System.Text;

namespace OnePlatform.Shell;

/// <summary>Builds the desktop entries and associations OnePlatform writes for autostart and URL schemes (Desktop Entry Specification, Shared MIME-info and Association specifications).</summary>
internal static class DesktopEntryText
{
    /// <summary>The key that marks a file as written here, so removing it never touches a file the user or a package made.</summary>
    public const string Marker = "X-OnePlatform-Generated";

    private static readonly System.Buffers.SearchValues<char> NeedsQuotes = System.Buffers.SearchValues.Create(" \t\n\r\"'\\><~|&;$*?#()`%=");

    /// <summary>An <c>Exec</c> value: the program quoted, then the arguments, each quoted too (Desktop Entry Specification, "The Exec key").</summary>
    public static string Exec(string program, IEnumerable<string> arguments, bool urlField) =>
        Exec(program, arguments, urlField ? "%u" : null);

    /// <summary>
    /// An <c>Exec</c> value ending in a field code such as <c>%U</c>, or none. The program is quoted only when it has to be: the generic mode of
    /// <c>xdg-open</c> takes the first word as it is written, quotes included.
    /// </summary>
    public static string Exec(string program, IEnumerable<string> arguments, string? fieldCode)
    {
        // The characters the specification reserves, and those that would need escaping.
        var sb = new StringBuilder(program.Length > 0 && program.AsSpan().IndexOfAny(NeedsQuotes) < 0 ? program : Quote(program));
        foreach (var a in arguments)
        {
            sb.Append(' ').Append(Quote(a));
        }

        if (fieldCode is not null)
        {
            sb.Append(' ').Append(fieldCode);
        }

        return sb.ToString();
    }

    // Two rounds of escaping, undone in turn by the reader: the quoting rule of the Exec key, then the escape rule of every string value,
    // which takes one backslash off each pair.
    private static string Quote(string s) => "\"" + Escape(s).Replace("\\", "\\\\", StringComparison.Ordinal) + "\"";

    private static string Escape(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal);

    /// <summary>Strips line breaks, which would end a value and start a new key.</summary>
    public static string OneLine(string s) => s.Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>The XDG autostart entry for an app.</summary>
    public static string Autostart(string name, string exec) =>
        "[Desktop Entry]\nType=Application\nName=" + OneLine(name) + "\nExec=" + OneLine(exec) + "\nTerminal=false\nX-GNOME-Autostart-enabled=true\n" + Marker + "=true\n";

    /// <summary>A launcher entry that only handles one URL scheme (it has no menu item of its own).</summary>
    public static string SchemeHandler(string name, string exec, string scheme) =>
        "[Desktop Entry]\nType=Application\nName=" + OneLine(name) + "\nExec=" + OneLine(exec) + "\nTerminal=false\nNoDisplay=true\nMimeType=x-scheme-handler/" + scheme + ";\n" + Marker + "=true\n";

    /// <summary>A launcher entry for the file types an app opens. It is listed in "Open with" but has no menu item of its own.</summary>
    public static string DocumentHandler(string name, string exec, IEnumerable<string> mimeTypes) =>
        "[Desktop Entry]\nType=Application\nName=" + OneLine(name) + "\nExec=" + OneLine(exec) + "\nTerminal=false\nNoDisplay=true\nMimeType=" + string.Concat(mimeTypes.Select(m => m + ";")) + "\n" + Marker + "=true\n";

    /// <summary>The MIME types a desktop file's <c>MimeType</c> key lists.</summary>
    public static IReadOnlyList<string> MimeTypesOf(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.TrimEnd('\r');
            if (l.StartsWith("MimeType=", StringComparison.Ordinal))
            {
                return [.. l[9..].Split(';', StringSplitOptions.RemoveEmptyEntries)];
            }
        }

        return [];
    }

    /// <summary>Whether the text of a desktop file carries <see cref="Marker"/>.</summary>
    public static bool IsGenerated(string text) =>
        text.Split('\n').Any(l => l.TrimEnd('\r').Equals(Marker + "=true", StringComparison.Ordinal));

    /// <summary>Whether the file text turns the entry off (<c>Hidden=true</c>, or the GNOME switch set to false).</summary>
    public static bool IsDisabled(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Equals("Hidden=true", StringComparison.Ordinal) || l.Equals("X-GNOME-Autostart-enabled=false", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Puts <paramref name="desktopId"/> in front of the handlers of a MIME type in the text of a <c>mimeapps.list</c>, keeping the ones listed
    /// before it, so that removing it restores them; no other line changes. With a null <paramref name="desktopId"/> it takes
    /// <paramref name="remove"/> out of the list, or the whole entry when that is null too.
    /// </summary>
    public static string EditMimeDefault(string text, string mime, string? desktopId, string? remove = null)
    {
        const string Section = "[Default Applications]";
        var lines = new List<string>(text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'));
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var start = lines.FindIndex(l => l.Trim().Equals(Section, StringComparison.Ordinal));
        var end = start < 0 ? -1 : lines.FindIndex(start + 1, l => l.TrimStart().StartsWith('['));
        if (end < 0)
        {
            end = lines.Count;
        }

        var at = start < 0 ? -1 : lines.FindIndex(start + 1, end - start - 1, l => IsEntry(l, mime));
        var listed = at < 0 ? [] : lines[at][(lines[at].IndexOf('=') + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (desktopId is null)
        {
            var kept = remove is null ? [] : listed.Where(id => id != remove).ToArray();
            if (at >= 0 && kept.Length == 0 && (remove is null || listed.Contains(remove)))
            {
                lines.RemoveAt(at);
            }
            else if (at >= 0 && kept.Length < listed.Length)
            {
                lines[at] = mime + "=" + string.Join(';', kept) + ";";
            }
        }
        else
        {
            var line = mime + "=" + string.Join(';', listed.Where(id => id != desktopId).Prepend(desktopId)) + ";";
            if (at >= 0)
            {
                lines[at] = line;
            }
            else if (start >= 0)
            {
                lines.Insert(end, line);
            }
            else
            {
                lines.Add(Section);
                lines.Add(line);
            }
        }

        return string.Join('\n', lines) + "\n";
    }

    private static bool IsEntry(string line, string mime)
    {
        var equals = line.IndexOf('=');
        return equals > 0 && line.AsSpan(0, equals).Trim().SequenceEqual(mime);
    }

    /// <summary>The first handler listed for a MIME type under <c>[Default Applications]</c>, or null.</summary>
    public static string? MimeDefault(string text, string mime)
    {
        var inSection = false;
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var l = raw.Trim();
            if (l.StartsWith('['))
            {
                inSection = l == "[Default Applications]";
            }
            else if (inSection && IsEntry(l, mime))
            {
                return l[(l.IndexOf('=') + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        return null;
    }
}
