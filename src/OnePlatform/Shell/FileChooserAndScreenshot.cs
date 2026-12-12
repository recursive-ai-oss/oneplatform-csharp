using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>A file type filter for the chooser: a label and glob patterns and/or MIME types.</summary>
public sealed class FileFilter
{
    /// <summary>Label shown in the dialog.</summary>
    public required string Name { get; init; }

    /// <summary>Glob patterns such as <c>*.png</c>.</summary>
    public IReadOnlyList<string> Globs { get; init; } = Array.Empty<string>();

    /// <summary>MIME types such as <c>image/png</c>.</summary>
    public IReadOnlyList<string> MimeTypes { get; init; } = Array.Empty<string>();

    internal DBusValue ToValue() =>
        DBusValue.FromStruct(DBusValue.FromString(Name), DBusValue.FromArray("(us)",
            Globs.Select(g => DBusValue.FromStruct(DBusValue.FromUInt32(0), DBusValue.FromString(g)))
                .Concat(MimeTypes.Select(m => DBusValue.FromStruct(DBusValue.FromUInt32(1), DBusValue.FromString(m))))));
}

/// <summary>Options for a file chooser dialog.</summary>
public sealed class FileChooserOptions
{
    /// <summary>Dialog title; a default is used when null.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Parent window identifier in the portal format (<c>x11:&lt;hex xid&gt;</c>, <c>wayland:&lt;handle&gt;</c>, <c>win32:&lt;hex handle&gt;</c>) or
    /// empty. When it is empty and <see cref="Window"/> is set, the window's own identifier is used.
    /// </summary>
    public string? ParentWindow
    {
        get => _parentWindow;
        init => _parentWindow = value;
    }

    private string? _parentWindow = "";

    /// <summary>
    /// The window the dialog belongs to: it stays above it and, with <see cref="Modal"/>, blocks it. Its identifier comes from
    /// <see cref="OnePlatform.Window.GetPortalParent"/> (the exported toplevel on Wayland, the window id on X11, the handle on Windows), so a caller
    /// need not build the name. Set it and call the dialog from the thread that runs the window's events.
    /// </summary>
    public Window? Window { get; init; }

    /// <summary>Fills <see cref="ParentWindow"/> from <see cref="Window"/> when no name was given. Must run on the window's thread.</summary>
    internal void ResolveParent()
    {
        if (string.IsNullOrEmpty(_parentWindow) && Window is { } w)
        {
            _parentWindow = w.GetPortalParent();
        }
    }

    /// <summary>Whether the dialog blocks its parent.</summary>
    public bool Modal { get; init; } = true;

    /// <summary>Allow selecting several files (open only).</summary>
    public bool Multiple { get; init; }

    /// <summary>Text of the accept button.</summary>
    public string? AcceptLabel { get; init; }

    /// <summary>Selectable filters.</summary>
    public IReadOnlyList<FileFilter> Filters { get; init; } = Array.Empty<FileFilter>();

    /// <summary>The filter selected at first; should be one of <see cref="Filters"/>.</summary>
    public FileFilter? CurrentFilter { get; init; }

    /// <summary>Folder the dialog starts in (a local path).</summary>
    public string? CurrentFolder { get; init; }

    /// <summary>Suggested file name (save only).</summary>
    public string? CurrentName { get; init; }
}

/// <summary>The outcome of a portal request that can be cancelled by the user.</summary>
public sealed class FileChooserResult
{
    internal FileChooserResult(bool cancelled, IReadOnlyList<string> uris)
    {
        Cancelled = cancelled;
        Uris = uris;
    }

    private FileChooserResult(bool cancelled, IReadOnlyList<PickedFile> files, bool _)
    {
        Cancelled = cancelled;
        Files = files;
        Uris = files.Select(f => f.Uri).ToArray();
    }

    internal static FileChooserResult FromFiles(bool cancelled, IReadOnlyList<PickedFile> files) => new(cancelled, files, true);

    /// <summary>True if the user dismissed the dialog.</summary>
    public bool Cancelled { get; }

    /// <summary>Chosen locations as <c>file://</c> URIs.</summary>
    public IReadOnlyList<string> Uris { get; }

    /// <summary>The chosen locations as local paths. Only <c>file://</c> locations have one: a phone's <c>content://</c> documents are left out; read them through <see cref="Files"/>.</summary>
    public IReadOnlyList<string> Paths => Uris.Where(u => u.StartsWith("file:", StringComparison.OrdinalIgnoreCase)).Select(u => new Uri(u).LocalPath).ToArray();

    /// <summary>The chosen items with a name, size, type and streams. Filled by <see cref="MobileShell"/> on Android and iOS; empty from the desktop choosers.</summary>
    public IReadOnlyList<PickedFile> Files { get; } = Array.Empty<PickedFile>();
}

/// <summary>Client for <c>org.freedesktop.portal.FileChooser</c>.</summary>
public sealed class FileChooserPortal
{
    private const string Iface = "org.freedesktop.portal.FileChooser";
    private readonly DBusConnection _connection;

    /// <summary>Creates a client on a session bus connection.</summary>
    public FileChooserPortal(DBusConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <summary>Asks the user to pick one or more files.</summary>
    /// <exception cref="PortalUnavailableException">The portal or its FileChooser interface is missing (see <see cref="IsAvailableAsync"/>).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; the dialog is closed.</exception>
    public Task<FileChooserResult> OpenFileAsync(FileChooserOptions options, CancellationToken cancellation = default) =>
        RunAsync("OpenFile", options, false, false, cancellation);

    /// <summary>Asks the user to pick a folder.</summary>
    /// <exception cref="PortalUnavailableException">The portal or its FileChooser interface is missing (see <see cref="IsAvailableAsync"/>).</exception>
    public Task<FileChooserResult> OpenFolderAsync(FileChooserOptions options, CancellationToken cancellation = default) =>
        RunAsync("OpenFile", options, true, false, cancellation);

    /// <summary>Asks the user where to save a file.</summary>
    /// <exception cref="PortalUnavailableException">The portal or its FileChooser interface is missing (see <see cref="IsAvailableAsync"/>).</exception>
    public Task<FileChooserResult> SaveFileAsync(FileChooserOptions options, CancellationToken cancellation = default) =>
        RunAsync("SaveFile", options, false, true, cancellation);

    /// <summary>Whether the session bus has <c>org.freedesktop.portal.FileChooser</c> (a portal backend such as xdg-desktop-portal-gtk or -kde provides it). Ask before offering a file dialog.</summary>
    /// <returns>True if the chooser can be shown; false if it is missing or the bus cannot be asked.</returns>
    public Task<bool> IsAvailableAsync() => Portal.IsAvailableAsync(_connection, Iface);

    private Task<FileChooserResult> RunAsync(string method, FileChooserOptions o, bool directory, bool save, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(o);
        o.ResolveParent();
        return Portal.GuardAsync("File chooser", () => RunCoreAsync(method, o, directory, save, ct));
    }

    private async Task<FileChooserResult> RunCoreAsync(string method, FileChooserOptions o, bool directory, bool save, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(o);
        await Portal.RequireAsync(_connection, Iface, ct: ct).ConfigureAwait(false);
        var (code, results) = await Portal.RequestAsync(_connection, Iface, method, token =>
        {
            var opts = new List<KeyValuePair<string, DBusValue>> { new("handle_token", Portal.Str(token)), new("modal", DBusValue.FromBoolean(o.Modal)) };
            if (o.AcceptLabel is not null)
            {
                opts.Add(new("accept_label", Portal.Str(o.AcceptLabel)));
            }

            if (!save)
            {
                opts.Add(new("multiple", DBusValue.FromBoolean(o.Multiple)));
                opts.Add(new("directory", DBusValue.FromBoolean(directory)));
            }

            if (o.Filters.Count > 0)
            {
                opts.Add(new("filters", DBusValue.FromArray("(sa(us))", o.Filters.Select(f => f.ToValue()))));
            }

            if (o.CurrentFilter is not null)
            {
                opts.Add(new("current_filter", o.CurrentFilter.ToValue()));
            }

            if (o.CurrentFolder is not null)
            {
                opts.Add(new("current_folder", NulTerminated(o.CurrentFolder)));
            }

            if (save && o.CurrentName is not null)
            {
                opts.Add(new("current_name", Portal.Str(o.CurrentName)));
            }

            return new[] { Portal.Str(o.ParentWindow), Portal.Str(o.Title ?? (save ? "Save" : directory ? "Select Folder" : "Open")), DBusValue.FromOptions(opts) };
        }, ct).ConfigureAwait(false);

        if (Portal.CheckResponse(method, code))
        {
            return new FileChooserResult(true, Array.Empty<string>());
        }

        var uris = results.TryGetValue("uris", out var u) && u.Signature == "as" ? u.GetStrings() : Array.Empty<string>();
        return new FileChooserResult(false, uris);
    }

    private static DBusValue NulTerminated(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s).Append((byte)0).ToArray();
        return DBusValue.FromBytes(bytes);
    }
}

/// <summary>Client for <c>org.freedesktop.portal.Screenshot</c>.</summary>
public sealed class ScreenshotPortal
{
    private const string Iface = "org.freedesktop.portal.Screenshot";
    private readonly DBusConnection _connection;

    /// <summary>Creates a client on a session bus connection.</summary>
    public ScreenshotPortal(DBusConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <summary>Takes a screenshot through the portal.</summary>
    /// <param name="interactive">Let the user choose the area and options instead of capturing at once.</param>
    /// <param name="parentWindow">Portal window identifier or empty.</param>
    /// <param name="cancellation">Cancels the request.</param>
    /// <returns>The <c>file://</c> URI of the image, or null if the user cancelled.</returns>
    /// <exception cref="PortalUnavailableException">The portal or its Screenshot interface is missing (see <see cref="IsAvailableAsync"/>).</exception>
    public Task<string?> TakeAsync(bool interactive = false, string parentWindow = "", CancellationToken cancellation = default) =>
        Portal.GuardAsync("Screenshot", () => TakeCoreAsync(interactive, parentWindow, cancellation));

    /// <summary>Whether the session bus has <c>org.freedesktop.portal.Screenshot</c>. Ask before offering a screenshot.</summary>
    /// <returns>True if the portal can be called; false if it is missing or the bus cannot be asked.</returns>
    public Task<bool> IsAvailableAsync() => Portal.IsAvailableAsync(_connection, Iface);

    private async Task<string?> TakeCoreAsync(bool interactive, string parentWindow, CancellationToken cancellation)
    {
        await Portal.RequireAsync(_connection, Iface, ct: cancellation).ConfigureAwait(false);
        var (code, results) = await Portal.RequestAsync(_connection, Iface, "Screenshot", token => new[]
        {
            Portal.Str(parentWindow),
            DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
            {
                new("handle_token", Portal.Str(token)),
                new("modal", DBusValue.FromBoolean(true)),
                new("interactive", DBusValue.FromBoolean(interactive)),
            }),
        }, cancellation).ConfigureAwait(false);
        if (Portal.CheckResponse("Screenshot", code))
        {
            return null;
        }

        return results.TryGetValue("uri", out var uri) && uri.Signature == "s"
            ? uri.GetString()
            : throw new DBusException("The Screenshot portal answered without a uri.");
    }
}
