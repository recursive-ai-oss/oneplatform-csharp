using System.Threading.Tasks;
using System.Collections.ObjectModel;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>What a drag-and-drop transfer does with what is dragged. A source says which it allows, a target answers with the one it would do.</summary>
[Flags]
public enum DragActions : byte
{
    /// <summary>Nothing: a target refuses, or a drag source reports that the drag was cancelled.</summary>
    None = 0,

    /// <summary>The target takes a copy.</summary>
    Copy = 1,

    /// <summary>The target takes the item and the source removes its own.</summary>
    Move = 2,

    /// <summary>The target makes a link or shortcut to the item.</summary>
    Link = 4,
}

/// <summary>Names of the data formats a drag carries. Formats are MIME types on every platform; each backend translates to and from the system's own names.</summary>
public static class DragFormats
{
    /// <summary>A list of URIs, one per line (RFC 2483). Files are <c>file:</c> URIs.</summary>
    public const string UriList = "text/uri-list";

    /// <summary>Plain Unicode text; transferred as UTF-8.</summary>
    public const string Text = "text/plain";

    /// <summary>An HTML fragment; transferred as UTF-8.</summary>
    public const string Html = "text/html";

    /// <summary>The most bytes one read returns; a source that sends more fails the read.</summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>The most URIs one list is read as; more are ignored.</summary>
    public const int MaxUris = 4096;
}

/// <summary>What an app puts in a drag it starts with <see cref="Window.StartDragAsync"/>, and what test hooks inject as a drag from another app.</summary>
public sealed class DragData
{
    private readonly Dictionary<string, byte[]> _custom = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Absolute paths of files or folders. Other targets see them as <c>file:</c> URIs (or as a file list where the system has one).</summary>
    public IList<string> Files { get; } = [];

    /// <summary>Links, such as <c>https://example.com/</c>.</summary>
    public IList<string> Urls { get; } = [];

    /// <summary>Plain text, or null for none.</summary>
    public string? Text { get; set; }

    /// <summary>An HTML fragment, or null for none.</summary>
    public string? Html { get; set; }

    /// <summary>Data in a format of the app's own (a MIME type such as <c>application/x-notes-item</c>). Only this app's windows and programs that know the format see it.</summary>
    public IReadOnlyDictionary<string, byte[]> Custom => new ReadOnlyDictionary<string, byte[]>(_custom);

    /// <summary>Adds data in a custom format.</summary>
    /// <param name="format">A MIME type, such as <c>application/x-notes-item</c>.</param>
    /// <param name="bytes">The data, at most <see cref="DragFormats.MaxBytes"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="format"/> is empty or has no <c>/</c>, or is one of the standard formats (set the property instead).</exception>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void Set(string format, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(bytes);
        if (format.IndexOf('/') <= 0 || format.Contains('\0') || format.Length > 256)
        {
            throw new ArgumentException("A format is a MIME type such as application/x-notes-item.", nameof(format));
        }

        if (IsStandard(format))
        {
            throw new ArgumentException($"{format} is set through Files, Urls, Text or Html.", nameof(format));
        }

        if (bytes.Length > DragFormats.MaxBytes)
        {
            throw new ArgumentException("The data is larger than DragFormats.MaxBytes.", nameof(bytes));
        }

        _custom[format] = bytes;
    }

    /// <summary>Whether there is nothing to drag.</summary>
    public bool IsEmpty => Files.Count == 0 && Urls.Count == 0 && string.IsNullOrEmpty(Text) && string.IsNullOrEmpty(Html) && _custom.Count == 0;

    internal static bool IsStandard(string format) =>
        format.Equals(DragFormats.UriList, StringComparison.OrdinalIgnoreCase) || format.Equals(DragFormats.Text, StringComparison.OrdinalIgnoreCase) ||
        format.Equals(DragFormats.Html, StringComparison.OrdinalIgnoreCase);

    internal void Validate()
    {
        if (IsEmpty)
        {
            throw new ArgumentException("There is nothing to drag.", "data");
        }

        foreach (var f in Files)
        {
            if (string.IsNullOrEmpty(f) || !Path.IsPathRooted(f) || f.Contains('\0'))
            {
                throw new ArgumentException($"A dragged file needs an absolute path: '{f}'.", "data");
            }
        }

        foreach (var u in Urls)
        {
            if (string.IsNullOrEmpty(u) || u.Contains('\r') || u.Contains('\n') || u.Contains('\0'))
            {
                throw new ArgumentException("A dragged URL is one line without control characters.", "data");
            }
        }
    }

    /// <summary>The MIME types this data is offered as, most useful first.</summary>
    internal List<string> Formats()
    {
        var list = new List<string>();
        if (Files.Count > 0 || Urls.Count > 0)
        {
            list.Add(DragFormats.UriList);
        }

        if (!string.IsNullOrEmpty(Html))
        {
            list.Add(DragFormats.Html);
        }

        if (!string.IsNullOrEmpty(Text) || Files.Count > 0 || Urls.Count > 0)
        {
            list.Add(DragFormats.Text);
        }

        list.AddRange(_custom.Keys);
        return list;
    }

    /// <summary>The bytes of one format, or null when the data has none.</summary>
    internal byte[]? Bytes(string format)
    {
        var mime = DragUri.BaseType(format);
        if (mime.Equals(DragFormats.UriList, StringComparison.OrdinalIgnoreCase))
        {
            return Files.Count == 0 && Urls.Count == 0 ? null : System.Text.Encoding.UTF8.GetBytes(DragUri.FormatList(Files, Urls));
        }

        if (mime.Equals(DragFormats.Html, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrEmpty(Html) ? null : System.Text.Encoding.UTF8.GetBytes(Html);
        }

        if (mime.Equals(DragFormats.Text, StringComparison.OrdinalIgnoreCase))
        {
            // Dragged files and links also offer themselves as text, so a text field takes the paths.
            var text = !string.IsNullOrEmpty(Text) ? Text : string.Join("\n", System.Linq.Enumerable.Concat(Files, Urls));
            return text.Length == 0 ? null : System.Text.Encoding.UTF8.GetBytes(text);
        }

        return _custom.TryGetValue(format, out var b) ? b : null;
    }
}

/// <summary>
/// A drag from another program (or another window of this one) that is over one of this app's windows. It arrives with
/// <see cref="PlatformEventKind.DragEnter"/> and stays the same object through <see cref="PlatformEventKind.DragOver"/> until
/// <see cref="PlatformEventKind.DragLeave"/> or <see cref="PlatformEventKind.Drop"/>. Use it on the thread that pumps events.
/// </summary>
public sealed class DragOffer
{
    private readonly DragOfferSource _source;
    private readonly string[] _formats;
    private DragActions _accepted;
    private int _reads;

    internal DragOffer(int windowId, IReadOnlyList<string> formats, DragActions allowed, DragOfferSource source)
    {
        WindowId = windowId;
        _formats = [.. formats];
        AllowedActions = allowed;
        _source = source;
        source.Offer = this;
    }

    /// <summary>The window the drag is over.</summary>
    public int WindowId { get; }

    /// <summary>
    /// The MIME types the source offers, such as <c>text/uri-list</c>, <c>text/plain</c> and <c>text/html</c>. On Wayland, X11 and the headless
    /// backend a source's own formats are listed and can be read; Windows, macOS and browsers list the standard ones only.
    /// </summary>
    public IReadOnlyList<string> Formats => _formats;

    /// <summary>What the source lets a target do. A drop with an action outside this is refused by the system.</summary>
    public DragActions AllowedActions { get; }

    /// <summary>The action the app last answered with through <see cref="Accept"/>; <see cref="DragActions.None"/> until it answers.</summary>
    public DragActions Accepted => _accepted;

    /// <summary>True once the user released the drag over the window (<see cref="PlatformEventKind.Drop"/>).</summary>
    public bool IsDropped { get; private set; }

    /// <summary>True once <see cref="Finish"/> was called or the drag ended without a drop.</summary>
    public bool IsEnded { get; private set; }

    /// <summary>The offer includes a URI list: <see cref="ReadFilesAsync"/> returns the <c>file:</c> entries and <see cref="ReadUrlsAsync"/> the others.</summary>
    public bool HasFiles => Has(DragFormats.UriList);

    /// <summary>The offer includes a URI list; see <see cref="HasFiles"/>.</summary>
    public bool HasUrls => Has(DragFormats.UriList);

    /// <summary>The offer includes plain text.</summary>
    public bool HasText => Has(DragFormats.Text);

    /// <summary>The offer includes HTML.</summary>
    public bool HasHtml => Has(DragFormats.Html);

    /// <summary>Whether the offer has a format (compared without parameters such as <c>;charset=utf-8</c>).</summary>
    /// <param name="format">A MIME type.</param>
    /// <returns>True when the source offers it.</returns>
    public bool Has(string format)
    {
        ArgumentNullException.ThrowIfNull(format);
        foreach (var f in _formats)
        {
            if (DragUri.BaseType(f).Equals(format, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Answers the system: what the app would do if the user dropped here. Call it when handling <see cref="PlatformEventKind.DragEnter"/> and
    /// <see cref="PlatformEventKind.DragOver"/>; the answer decides the cursor the user sees (a plus for copy, a no-drop sign for none). Until
    /// the app answers the drag is refused, and an answer holds until the next one. Call on the app thread.
    /// </summary>
    /// <param name="action">One action, from <see cref="AllowedActions"/>, or <see cref="DragActions.None"/> to refuse.</param>
    /// <exception cref="ArgumentException"><paramref name="action"/> has more than one bit set, or one the source does not allow.</exception>
    public void Accept(DragActions action)
    {
        if (action != DragActions.None && (((byte)action & ((byte)action - 1)) != 0 || (action & AllowedActions) != action))
        {
            throw new ArgumentException("Answer with one action the source allows, or None.", nameof(action));
        }

        if (IsEnded || action == _accepted)
        {
            return;
        }

        _accepted = action;
        _source.Accepted(action);
    }

    /// <summary>Reads one format's bytes. On Wayland, X11 and macOS the source program fills them in, so the task completes later; read after <see cref="PlatformEventKind.Drop"/>.</summary>
    /// <param name="format">A MIME type from <see cref="Formats"/>.</param>
    /// <param name="cancel">Cancels the wait.</param>
    /// <returns>The data, at most <see cref="DragFormats.MaxBytes"/>.</returns>
    /// <exception cref="ArgumentException">The offer has no such format.</exception>
    /// <exception cref="IOException">The source did not deliver the data in time, closed the transfer early or sent more than the limit.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> was cancelled.</exception>
    public async Task<byte[]> ReadAsync(string format, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (!Has(format))
        {
            throw new ArgumentException($"The drag does not offer {format}.", nameof(format));
        }

        Interlocked.Increment(ref _reads);
        try
        {
            return await _source.Read(PickExact(format), cancel).ConfigureAwait(true);
        }
        finally
        {
            Interlocked.Decrement(ref _reads);
        }
    }

    /// <summary>Reads the <c>file:</c> entries of the URI list as absolute paths. Entries for another host or that are not valid are left out.</summary>
    /// <param name="cancel">Cancels the wait.</param>
    /// <returns>The paths, at most <see cref="DragFormats.MaxUris"/>; empty when the offer has none.</returns>
    /// <exception cref="IOException">See <see cref="ReadAsync"/>.</exception>
    public async Task<IReadOnlyList<string>> ReadFilesAsync(CancellationToken cancel = default)
    {
        if (!HasFiles)
        {
            return [];
        }

        var bytes = await ReadAsync(DragFormats.UriList, cancel).ConfigureAwait(true);
        return DragUri.ParseList(bytes).Files;
    }

    /// <summary>Reads the entries of the URI list that are not files, such as <c>https://</c> links.</summary>
    /// <param name="cancel">Cancels the wait.</param>
    /// <returns>The links; empty when the offer has none.</returns>
    /// <exception cref="IOException">See <see cref="ReadAsync"/>.</exception>
    public async Task<IReadOnlyList<string>> ReadUrlsAsync(CancellationToken cancel = default)
    {
        if (!HasUrls)
        {
            return [];
        }

        var bytes = await ReadAsync(DragFormats.UriList, cancel).ConfigureAwait(true);
        return DragUri.ParseList(bytes).Urls;
    }

    /// <summary>Reads the plain text.</summary>
    /// <param name="cancel">Cancels the wait.</param>
    /// <returns>The text, or null when the offer has none.</returns>
    /// <exception cref="IOException">See <see cref="ReadAsync"/>.</exception>
    public async Task<string?> ReadTextAsync(CancellationToken cancel = default) =>
        HasText ? DragUri.Utf8(await ReadAsync(DragFormats.Text, cancel).ConfigureAwait(true)) : null;

    /// <summary>Reads the HTML fragment.</summary>
    /// <param name="cancel">Cancels the wait.</param>
    /// <returns>The HTML, or null when the offer has none.</returns>
    /// <exception cref="IOException">See <see cref="ReadAsync"/>.</exception>
    public async Task<string?> ReadHtmlAsync(CancellationToken cancel = default) =>
        HasHtml ? DragUri.Utf8(await ReadAsync(DragFormats.Html, cancel).ConfigureAwait(true)) : null;

    /// <summary>
    /// Tells the source the drop is done with, and what was done. Call it after the data is read, from the handler of
    /// <see cref="PlatformEventKind.Drop"/> or later; a source that offered <see cref="DragActions.Move"/> deletes its original when told
    /// <see cref="DragActions.Move"/>. An offer that is never finished is finished with its accepted action when the window closes.
    /// Call on the app thread.
    /// </summary>
    /// <param name="performed">What the app did: <see cref="DragActions.None"/> when it took nothing.</param>
    public void Finish(DragActions performed)
    {
        if (IsEnded)
        {
            return;
        }

        IsEnded = true;
        _source.Finished(performed, IsDropped);
    }

    internal DragOfferSource Source => _source;

    internal void MarkDropped() => IsDropped = true;

    internal void End()
    {
        if (!IsEnded)
        {
            IsEnded = true;
            _source.Ended();
        }
    }

    // The exact string the source announced for a base type, so a backend asks for "text/plain;charset=utf-8" when that is what exists.
    private string PickExact(string format)
    {
        foreach (var f in _formats)
        {
            if (DragUri.BaseType(f).Equals(format, StringComparison.OrdinalIgnoreCase))
            {
                return f;
            }
        }

        return format;
    }
}

/// <summary>What a backend gives a <see cref="DragOffer"/>: where its bytes come from and how answers reach the system.</summary>
internal abstract class DragOfferSource
{
    public DragOffer Offer { get; set; } = null!;

    public abstract Task<byte[]> Read(string format, CancellationToken cancel);

    public virtual void Accepted(DragActions action)
    {
    }

    public virtual void Finished(DragActions performed, bool dropped)
    {
    }

    public virtual void Ended()
    {
    }
}

/// <summary>A drag whose data is already in memory: the headless backend, the test hooks and the browser, which has the data at drop.</summary>
internal sealed class MemoryDragSource(DragData data) : DragOfferSource
{
    public DragActions Answer { get; private set; }

    public DragActions Performed { get; private set; }

    public bool Done { get; private set; }

    public override Task<byte[]> Read(string format, CancellationToken cancel) =>
        cancel.IsCancellationRequested ? Task.FromCanceled<byte[]>(cancel) :
        data.Bytes(format) is { } b ? Task.FromResult(b) : Task.FromException<byte[]>(new IOException("The drag has no data in that format."));

    public override void Accepted(DragActions action) => Answer = action;

    public override void Finished(DragActions performed, bool dropped)
    {
        Performed = performed;
        Done = true;
    }
}

/// <summary>The platform has no drag-and-drop in the role the app asked for (target or source). Ask first with <see cref="Window.IsDragTargetSupported"/> or <see cref="Window.IsDragSourceSupported"/>.</summary>
public sealed class DragDropUnavailableException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="reason">Why drag and drop is missing here, in words for the developer.</param>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> is null.</exception>
    public DragDropUnavailableException(string reason)
        : base("Drag and drop", reason)
    {
    }
}
