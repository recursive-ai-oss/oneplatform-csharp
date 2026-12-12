using System.Linq;

namespace OnePlatform.Shell;

/// <summary>
/// A document the system asked the app to open: a file chosen in the file manager, "Open with…", a second launch with a file argument, a
/// share or "Open in…" on a phone. It arrives as <see cref="PlatformEventKind.DocumentOpened"/>.
/// </summary>
/// <remarks>
/// On Linux, Windows and macOS the document is a file with a <see cref="Path"/>. On Android and iOS it is the same <see cref="PickedFile"/> the
/// file pickers return (<see cref="Picked"/>): read it through <see cref="OpenRead"/>, and on Android keep <see cref="PickedFile.PersistentAddress"/>
/// to reopen it later. Dispose it when done (this ends an iOS security scope).
/// </remarks>
public sealed class OpenedDocument : IDisposable
{
    private OpenedDocument(string uri, string name, string? path, PickedFile? picked)
    {
        Uri = uri;
        Name = name;
        Path = path;
        Picked = picked;
    }

    /// <summary>The document's address: a <c>file:</c> URI on the desktop and iOS, <c>content://</c> on Android.</summary>
    public string Uri { get; }

    /// <summary>The display name, such as <c>report.pdf</c>. Never contains a path separator.</summary>
    public string Name { get; }

    /// <summary>The full file-system path, or null when the system gave the app a document it cannot open by path (Android).</summary>
    public string? Path { get; }

    /// <summary>The phone picker's record for this document (size, MIME type, lasting address), or null on the desktop.</summary>
    public PickedFile? Picked { get; }

    /// <summary>The MIME type the system reported, or null when it did not say (the desktop never guesses).</summary>
    public string? MimeType => Picked?.MimeType;

    /// <summary>Opens the document for reading.</summary>
    /// <returns>A stream the caller disposes.</returns>
    /// <exception cref="IOException">The file is gone or not readable.</exception>
    /// <exception cref="UnauthorizedAccessException">The app may not read it.</exception>
    public Stream OpenRead() =>
        Picked is not null ? Picked.OpenRead() : File.OpenRead(Path ?? throw new InvalidOperationException("This document has no path and no picker record."));

    /// <summary>Ends the access the system granted for the document (an iOS security scope). Harmless on the desktop.</summary>
    public void Dispose() => Picked?.Dispose();

    /// <summary>Wraps a phone picker record.</summary>
    internal static OpenedDocument FromPicked(PickedFile file) => new(file.Uri, file.Name, file.Path, file);

    /// <summary>A local file from a path or a <c>file:</c> URI, or null when the text is neither, is too long, holds a control character, or names a remote host.</summary>
    internal static OpenedDocument? FromLocation(string text, bool mustExist)
    {
        if (string.IsNullOrEmpty(text) || text.Length > PlatformApp.MaxUrlLength || text.Any(char.IsControl))
        {
            return null;
        }

        string path;
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!System.Uri.TryCreate(text, UriKind.Absolute, out var u) || !u.IsFile || (!u.IsLoopback && u.Host.Length > 0 && !OperatingSystem.IsWindows()))
            {
                return null;
            }

            path = u.LocalPath;
        }
        else if (text[0] == '-' || text.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }
        else
        {
            // "C:\x" is a path on Windows although it looks like a scheme.
            try
            {
                path = System.IO.Path.GetFullPath(text);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        if (mustExist && !File.Exists(path))
        {
            return null;
        }

        var name = PickerRecords.CleanName(System.IO.Path.GetFileName(path), path);
        return new OpenedDocument(new Uri(path, UriKind.Absolute).AbsoluteUri, name, path, null);
    }
}

/// <summary>Reads the documents a launch carries.</summary>
public static class Documents
{
    /// <summary>The most documents one launch or hand-over delivers; the rest are dropped.</summary>
    public const int MaxPerLaunch = 256;

    /// <summary>
    /// The documents among a launch's arguments (<c>%F</c>/<c>%U</c> in a desktop entry, <c>"%1"</c> in a Windows association): existing files, given
    /// as paths or as <c>file:</c> URIs. Flags, links with other schemes and names that are not files are left out.
    /// </summary>
    /// <param name="arguments">The command line without the program name, or <see cref="ActivationRequest.Arguments"/>.</param>
    /// <returns>At most <see cref="MaxPerLaunch"/> documents, in order, without repeats.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is null.</exception>
    public static IReadOnlyList<OpenedDocument> FromArguments(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var found = new List<OpenedDocument>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in arguments)
        {
            if (found.Count >= MaxPerLaunch)
            {
                break;
            }

            if (a is not null && OpenedDocument.FromLocation(a, mustExist: true) is { } d && seen.Add(d.Uri))
            {
                found.Add(d);
            }
        }

        return found;
    }
}
