using System.Linq;
using System.Text;

namespace OnePlatform.Shell;

/// <summary>Writes the launcher entry a desktop portal needs to recognise an application id (Desktop Entry Specification).</summary>
internal static class DesktopEntry
{
    /// <summary>Creates <c>applications/&lt;appId&gt;.desktop</c> in the user's data directory unless one exists in any data directory.</summary>
    /// <returns>True if a file was written.</returns>
    public static bool EnsureHidden(string appId, string name, string? dataHome = null, string? dataDirs = null)
    {
        if (!IsSafeId(appId))
        {
            throw new ArgumentException("An application id for a desktop entry is letters, digits, '.', '-' and '_' (it becomes a file name).", nameof(appId));
        }

        var home = dataHome ?? Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(home))
        {
            home = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        var dirs = new List<string> { home };
        var system = dataDirs ?? Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
        dirs.AddRange((string.IsNullOrEmpty(system) ? "/usr/local/share:/usr/share" : system).Split(':', StringSplitOptions.RemoveEmptyEntries));
        var file = appId + ".desktop";
        foreach (var d in dirs)
        {
            if (File.Exists(System.IO.Path.Combine(d, "applications", file)))
            {
                return false;
            }
        }

        // An AppImage's own path, not the temporary mount the process runs from.
        var exec = Environment.GetEnvironmentVariable("APPIMAGE");
        if (string.IsNullOrEmpty(exec))
        {
            exec = Environment.ProcessPath ?? appId;
        }

        var text = new StringBuilder()
            .Append("[Desktop Entry]\nType=Application\nName=").Append(OneLine(name)).Append('\n')
            .Append("Exec=\"").Append(exec.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal)).Append("\"\n")
            .Append("NoDisplay=true\nTerminal=false\nX-OnePlatform-Generated=true\n").ToString();
        var dir = System.IO.Path.Combine(home, "applications");
        Directory.CreateDirectory(dir);
        try
        {
            using var fs = new FileStream(System.IO.Path.Combine(dir, file), FileMode.CreateNew, FileAccess.Write);
            fs.Write(new UTF8Encoding(false).GetBytes(text));
        }
        catch (IOException) when (File.Exists(System.IO.Path.Combine(dir, file)))
        {
            return false;
        }

        return true;
    }

    private static string OneLine(string s) => s.Replace('\n', ' ').Replace('\r', ' ');

    private static bool IsSafeId(string id) =>
        id.Length is > 0 and <= 255 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') && !id.StartsWith('.');
}
