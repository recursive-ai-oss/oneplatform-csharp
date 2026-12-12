using System.Linq;
using System.Text;

namespace OnePlatform.Shell;

/// <summary>Builds the desktop entries and associations OnePlatform writes for autostart and URL schemes (Desktop Entry Specification, Shared MIME-info and Association specifications).</summary>
internal static class DesktopEntryText
{
    /// <summary>The key that marks a file as written here, so removing it never touches a file the user or a package made.</summary>
    public const string Marker = "X-OnePlatform-Generated";

    /// <summary>An <c>Exec</c> value: the program quoted, then the arguments, each quoted too (Desktop Entry Specification, "The Exec key").</summary>
    public static string Exec(string program, IEnumerable<string> arguments, bool urlField) =>
        Exec(program, arguments, urlField ? "%u" : null);

    /// <summary>An <c>Exec</c> value ending in a field code such as <c>%U</c>, or none.</summary>
    public static string Exec(string program, IEnumerable<string> arguments, string? fieldCode)
    {
        var sb = new StringBuilder(Quote(program));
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

    private static string Quote(string s) =>
        "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\"";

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
    /// Sets (or with a null <paramref name="desktopId"/> removes) the default handler of a MIME type in the text of a <c>mimeapps.list</c>,
    /// changing no other line. A removal only applies when the entry names <paramref name="onlyIfEquals"/>.
    /// </summary>
    public static string EditMimeDefault(string text, string mime, string? desktopId, string? onlyIfEquals = null)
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

        var at = start < 0 ? -1 : lines.FindIndex(start + 1, end - start - 1, l => l.StartsWith(mime + "=", StringComparison.Ordinal));
        if (desktopId is null)
        {
            if (at >= 0 && (onlyIfEquals is null || lines[at][(mime.Length + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == onlyIfEquals))
            {
                lines.RemoveAt(at);
            }
        }
        else if (at >= 0)
        {
            lines[at] = mime + "=" + desktopId + ";";
        }
        else if (start >= 0)
        {
            lines.Insert(end, mime + "=" + desktopId + ";");
        }
        else
        {
            lines.Add(Section);
            lines.Add(mime + "=" + desktopId + ";");
        }

        return string.Join('\n', lines) + "\n";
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
            else if (inSection && l.StartsWith(mime + "=", StringComparison.Ordinal))
            {
                return l[(mime.Length + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        return null;
    }
}
