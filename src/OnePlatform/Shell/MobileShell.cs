using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>
/// A file, or a folder, the user chose on a phone. Android hands out <c>content://</c> documents and iOS security-scoped URLs; neither is
/// a path the app may open with <see cref="File"/>, so a picked item is read and written through the streams it gives. The access lasts
/// until <see cref="Dispose"/> (iOS) or, with <c>persist</c> on Android, until the grant is released.
/// </summary>
public sealed class PickedFile : IDisposable
{
    private readonly MobileShellBackend _backend;
    private bool _disposed;

    internal PickedFile(MobileShellBackend backend, string uri, string name, long? length, string? mimeType, bool isFolder, object? token = null)
    {
        _backend = backend;
        Uri = uri;
        Name = name;
        Length = length;
        MimeType = mimeType;
        IsFolder = isFolder;
        Token = token;
    }

    /// <summary>The document's address: <c>content://</c> on Android, <c>file://</c> on iOS. Opaque; use it to name the item, not to open it.</summary>
    public string Uri { get; }

    /// <summary>The display name the provider gave, such as <c>report.pdf</c>. Never contains a path separator.</summary>
    public string Name { get; }

    /// <summary>Size in bytes, or null when the provider does not say.</summary>
    public long? Length { get; }

    /// <summary>The MIME type the provider reports, or null when unknown.</summary>
    public string? MimeType { get; }

    /// <summary>True for a folder; <see cref="List"/> gives its entries.</summary>
    public bool IsFolder { get; }

    /// <summary>
    /// The address to save so <see cref="MobileShell.ReopenAsync"/> can open this item after a restart, or null when no lasting grant was
    /// asked for (<c>persist</c>) or none could be kept (<see cref="PersistProblem"/> says why). On Android it is the document's
    /// <c>content://</c> address; on iOS a security-scoped bookmark as text. Opaque and safe to store.
    /// </summary>
    public string? PersistentAddress { get; internal init; }

    /// <summary>Why a lasting grant that was asked for could not be kept (<see cref="PersistedAccessProblem.LimitReached"/> or <see cref="PersistedAccessProblem.NotSupported"/>), else null. The item is still readable until the app ends.</summary>
    public PersistedAccessProblem? PersistProblem { get; internal init; }

    internal object? Token { get; }

    // The same item with the outcome of asking for a lasting grant.
    internal PickedFile WithPersist(string? address, PersistedAccessProblem? problem) =>
        new(_backend, Uri, Name, Length, MimeType, IsFolder, Token) { PersistentAddress = address, PersistProblem = problem };

    /// <summary>The file-system path when the item has one (iOS, and Android documents on primary storage never do), else null.</summary>
    public string? Path => Uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && System.Uri.TryCreate(Uri, UriKind.Absolute, out var u) ? u.LocalPath : null;

    /// <summary>Opens the file for reading. The stream is seekable where the provider's file is.</summary>
    /// <returns>A stream the caller disposes.</returns>
    /// <exception cref="InvalidOperationException">The item is a folder.</exception>
    /// <exception cref="IOException">The provider refused or the file is gone; the message says why.</exception>
    /// <exception cref="ObjectDisposedException">The item was disposed.</exception>
    public Stream OpenRead() => Open(write: false, truncate: false);

    /// <summary>Opens the file for writing; a picked <em>save</em> target and any file the picker granted write access to.</summary>
    /// <param name="truncate">True replaces the content; false keeps it and positions at the start.</param>
    /// <returns>A stream the caller disposes.</returns>
    /// <exception cref="InvalidOperationException">The item is a folder.</exception>
    /// <exception cref="IOException">The provider refused (read-only grant) or the file is gone; the message says why.</exception>
    /// <exception cref="ObjectDisposedException">The item was disposed.</exception>
    public Stream OpenWrite(bool truncate = true) => Open(write: true, truncate);

    private Stream Open(bool write, bool truncate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return IsFolder ? throw new InvalidOperationException($"'{Name}' is a folder; use {nameof(List)}.") : _backend.Open(this, write, truncate);
    }

    /// <summary>The entries directly inside a folder.</summary>
    /// <returns>Files and sub-folders, each readable under the folder's own grant.</returns>
    /// <exception cref="InvalidOperationException">The item is not a folder.</exception>
    /// <exception cref="IOException">The folder could not be read.</exception>
    /// <exception cref="ObjectDisposedException">The item was disposed.</exception>
    public IReadOnlyList<PickedFile> List()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return IsFolder ? _backend.List(this) : throw new InvalidOperationException($"'{Name}' is not a folder.");
    }

    /// <summary>Ends the access the picker granted (iOS security scope). Android grants live as long as the process unless persisted, so this only drops a persisted one when asked through <see cref="MobileShell.ForgetAsync(PickedFile)"/>.</summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _backend.Release(this);
        }
    }
}

/// <summary>What a file filter list comes to on a phone, where the picker takes types, not patterns.</summary>
internal sealed class FilterSpec
{
    private static readonly System.Buffers.SearchValues<char> PatternMeta = System.Buffers.SearchValues.Create("*?[]/\\");

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "gif", "heic", "heif", "webp", "tif", "tiff", "bmp", "avif", "mp4", "mov", "m4v", "3gp", "webm", "mkv",
    };

    /// <summary>Lower-case extensions without the dot.</summary>
    public required IReadOnlyList<string> Extensions { get; init; }

    /// <summary>MIME types and wildcards such as <c>image/*</c>.</summary>
    public required IReadOnlyList<string> MimeTypes { get; init; }

    /// <summary>True when nothing restricts the choice.</summary>
    public bool Any => Extensions.Count == 0 && MimeTypes.Count == 0;

    /// <summary>True when every entry is an image or a video, which iOS offers through its photo picker.</summary>
    public bool MediaOnly => !Any && Extensions.All(MediaExtensions.Contains) && MimeTypes.All(m => m.StartsWith("image/", StringComparison.Ordinal) || m.StartsWith("video/", StringComparison.Ordinal));

    /// <summary>
    /// Reads the chooser options' filters. The filter the options mark as current is the only one used when it is set, since a phone's
    /// picker has no filter menu. A pattern other than <c>*.ext</c> cannot be expressed as a type and is an error; <c>*</c> and <c>*.*</c>
    /// lift the restriction.
    /// </summary>
    /// <exception cref="ArgumentException">A pattern is not <c>*.ext</c>, <c>*.*</c> or <c>*</c>.</exception>
    public static FilterSpec From(FileChooserOptions options)
    {
        var filters = options.CurrentFilter is { } current ? [current] : options.Filters;
        var extensions = new List<string>();
        var mimes = new List<string>();
        foreach (var f in filters)
        {
            foreach (var glob in f.Globs)
            {
                if (glob is "*" or "*.*")
                {
                    return new FilterSpec { Extensions = [], MimeTypes = [] };
                }

                if (glob.Length < 3 || !glob.StartsWith("*.", StringComparison.Ordinal) || glob.AsSpan(2).IndexOfAny(PatternMeta) >= 0)
                {
                    throw new ArgumentException($"The pattern '{glob}' cannot be a phone file filter: use patterns of the form *.ext (or give MIME types).", nameof(options));
                }

                var ext = glob[2..].ToLowerInvariant();
                if (!extensions.Contains(ext))
                {
                    extensions.Add(ext);
                }
            }

            foreach (var mime in f.MimeTypes)
            {
                if (mime is "*/*")
                {
                    return new FilterSpec { Extensions = [], MimeTypes = [] };
                }

                if (mime.Contains('/') && !mimes.Contains(mime, StringComparer.OrdinalIgnoreCase))
                {
                    mimes.Add(mime.ToLowerInvariant());
                }
            }
        }

        return new FilterSpec { Extensions = extensions, MimeTypes = mimes };
    }
}

/// <summary>The platform half of <see cref="MobileShell"/>.</summary>
internal abstract class MobileShellBackend : IDisposable
{
    /// <summary>Raised on the app thread when a notification or one of its buttons was chosen: id, action name.</summary>
    public event Action<string, string>? ActionInvoked;

    protected void RaiseAction(string id, string action) => ActionInvoked?.Invoke(id, action);

    /// <summary>Shows a picker. mode 0 open files, 1 save, 2 folder.</summary>
    public abstract Task<FileChooserResult> Pick(int mode, FileChooserOptions options, bool persist, CancellationToken cancellation);

    public abstract Stream Open(PickedFile file, bool write, bool truncate);

    public abstract IReadOnlyList<PickedFile> List(PickedFile folder);

    public virtual void Release(PickedFile file)
    {
    }

    public virtual void Forget(PickedFile file)
    {
    }

    /// <summary>Opens a saved address; throws <see cref="PersistedAccessException"/>.</summary>
    public virtual Task<PickedFile> Reopen(string address) =>
        throw new ShellUnavailableException("Reopening saved items", "a phone backend that supports it");

    /// <summary>Gives back the grant behind a saved address.</summary>
    public virtual void ForgetAddress(string address)
    {
    }

    /// <summary>The items the system holds a lasting grant for.</summary>
    public virtual IReadOnlyList<PickedFile> ListPersisted() => [];

    /// <summary>Takes a photo or a video with the system camera. Null when the user backed out.</summary>
    public virtual Task<PickedFile?> Capture(CaptureOptions options, CancellationToken cancellation) =>
        throw new ShellUnavailableException("Camera capture", "a phone backend that supports it");

    public abstract Task Show(DesktopNotification notification, CancellationToken cancellation);

    public abstract Task Close(string id);

    public virtual void Dispose()
    {
    }
}

/// <summary>
/// The system's file pickers and local notifications on Android and iOS, with the same shapes the desktop services use
/// (<see cref="FileChooserOptions"/>, <see cref="FileChooserResult"/>, <see cref="DesktopNotification"/>). Android uses the Storage Access
/// Framework and <c>NotificationManager</c>; iOS uses <c>UIDocumentPickerViewController</c>, <c>PHPickerViewController</c> and
/// <c>UNUserNotificationCenter</c>. Create it once with <see cref="Open"/> and call it from the app thread.
/// </summary>
/// <remarks>
/// <para>Filters: a phone's picker takes types, not patterns. <c>*.ext</c> patterns and MIME types are honoured (the union of the
/// current filter, or of all filters when none is current); other patterns throw <see cref="ArgumentException"/>. Filter names, the title,
/// <see cref="FileChooserOptions.AcceptLabel"/>, <see cref="FileChooserOptions.Modal"/> and parent windows have no place in the system
/// pickers and are ignored. <see cref="FileChooserOptions.CurrentFolder"/> is used as the starting point where the picker takes one (a
/// <c>content://</c> address on Android, a path on iOS). Opening a folder on iOS needs no filter, and a media-only filter on iOS uses the photo picker.</para>
/// <para>Notifications: <see cref="DesktopNotification.IconName"/> names nothing on a phone (the app's own icon is used). Priority picks the
/// Android channel; iOS has no priority, only an interruption level, which stays active. The app must declare the notification
/// permission (<c>POST_NOTIFICATIONS</c> on Android 13 and later) and the user must allow it: <see cref="ShowAsync"/> asks once through
/// <see cref="PlatformApp.RequestPermissionAsync"/>'s path and throws <see cref="NotificationPermissionException"/> when the answer is no.</para>
/// </remarks>
public sealed class MobileShell : IDisposable
{
    private readonly MobileShellBackend _backend;

    private MobileShell(MobileShellBackend backend)
    {
        _backend = backend;
        _backend.ActionInvoked += (id, action) => ActionInvoked?.Invoke(id, action);
    }

    /// <summary>True on Android and iOS.</summary>
    public static bool IsSupported => RunningOn.Phone;

    /// <summary>Raised on the app thread when the user chooses a notification (its <see cref="DesktopNotification.DefaultAction"/>) or one of its buttons: the notification id and the action name. A choice made while the app was not running arrives right after <see cref="Open"/>.</summary>
    public event Action<string, string>? ActionInvoked;

    /// <summary>Connects to the system services of the running Android or iOS app.</summary>
    /// <returns>The service; dispose it to stop receiving notification choices.</returns>
    /// <exception cref="MobileCapabilityException">This is not a phone backend, or the Android activity lacks the shell hooks (use the package's <c>OnePlatformActivity.dex</c>).</exception>
    public static MobileShell Open()
    {
        MobileShellBackend backend;
        if (OperatingSystem.IsIOS())
        {
            backend = new IosMobileShell();
        }
        else if (RunningOn.Android && AndroidActivityHost.Current is { } host)
        {
            backend = new AndroidShell(host);
        }
        else
        {
            throw new MobileCapabilityException("The phone file pickers and notifications", "an Android or iOS app");
        }

        var shell = new MobileShell(backend);
        (backend as AndroidShell)?.Start();
        return shell;
    }

    /// <summary>Asks the user to pick one or more files.</summary>
    /// <param name="options">Filters and <see cref="FileChooserOptions.Multiple"/>; null picks any single file.</param>
    /// <param name="persist">Keep access across restarts where the system allows it: Android takes a persistable grant, iOS makes a security-scoped bookmark. <see cref="PickedFile.PersistentAddress"/> then reopens the item through <see cref="ReopenAsync"/>.</param>
    /// <param name="cancellation">Cancels the wait. The system sheet stays until the user closes it and its answer is dropped.</param>
    /// <returns>The picked files in <see cref="FileChooserResult.Files"/>; <see cref="FileChooserResult.Cancelled"/> when the user backed out.</returns>
    /// <exception cref="ArgumentException">A filter pattern is not <c>*.ext</c>.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ShellUnavailableException">The system could not show the picker.</exception>
    public Task<FileChooserResult> OpenFileAsync(FileChooserOptions? options = null, bool persist = false, CancellationToken cancellation = default) =>
        _backend.Pick(0, options ?? new FileChooserOptions(), persist, cancellation);

    /// <summary>Asks the user where to save a file. The file exists, empty, when the answer arrives; write it with <see cref="PickedFile.OpenWrite"/>.</summary>
    /// <param name="options">The suggested name is <see cref="FileChooserOptions.CurrentName"/>; the first MIME type or extension of the filters types the new file.</param>
    /// <param name="persist">Keep access across restarts where the system allows it (see <see cref="OpenFileAsync"/>).</param>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ShellUnavailableException">The system could not show the picker.</exception>
    public Task<FileChooserResult> SaveFileAsync(FileChooserOptions? options = null, bool persist = false, CancellationToken cancellation = default) =>
        _backend.Pick(1, options ?? new FileChooserOptions(), persist, cancellation);

    /// <summary>Asks the user to pick a folder; <see cref="PickedFile.List"/> reads it.</summary>
    /// <param name="options">The starting point only.</param>
    /// <param name="persist">Keep access across restarts where the system allows it (see <see cref="OpenFileAsync"/>).</param>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ShellUnavailableException">The system could not show the picker.</exception>
    public Task<FileChooserResult> OpenFolderAsync(FileChooserOptions? options = null, bool persist = false, CancellationToken cancellation = default) =>
        _backend.Pick(2, options ?? new FileChooserOptions(), persist, cancellation);

    /// <summary>
    /// Takes a photo or a short video with the system's camera screen and returns the file. A live preview inside the app is not offered. The
    /// camera screen belongs to the system (Android's camera app through <c>ACTION_IMAGE_CAPTURE</c> and <c>ACTION_VIDEO_CAPTURE</c>; iOS's
    /// <c>UIImagePickerController</c>), so the options are requests the camera app may ignore.
    /// </summary>
    /// <param name="options">Photo or video, length limit, camera side and where the file goes; null takes a photo.</param>
    /// <param name="cancellation">Cancels the wait. The camera screen stays until the user closes it and its answer is dropped.</param>
    /// <returns>The file (a JPEG or MP4/MOV, with name, size and type), or null when the user backed out. Dispose it when done: unless <see cref="CaptureOptions.SaveToLibrary"/> is set, that deletes the file.</returns>
    /// <exception cref="PermissionDeniedException">The user or a policy refused the camera (the Android manifest must declare <c>CAMERA</c> if the app asks for it; iOS needs <c>NSCameraUsageDescription</c>).</exception>
    /// <exception cref="ShellUnavailableException">There is no camera, no camera app, or the system version cannot do it (the message says which). The iOS simulator has no camera.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public Task<PickedFile?> CaptureAsync(CaptureOptions? options = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return _backend.Capture(options ?? new CaptureOptions(), cancellation);
    }

    /// <summary>Gives back a persisted Android grant (see the <c>persist</c> parameter). A no-op where there is none.</summary>
    /// <param name="file">An item from a picker.</param>
    /// <returns>A completed task.</returns>
    public Task ForgetAsync(PickedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        _backend.Forget(file);
        return Task.CompletedTask;
    }

    /// <summary>Gives back the lasting grant behind a saved address, as <see cref="ForgetAsync(PickedFile)"/> does for an item. Unknown, damaged or already-given-back addresses are a no-op.</summary>
    /// <param name="address">A <see cref="PickedFile.PersistentAddress"/>.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is null.</exception>
    public Task ForgetAsync(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        _backend.ForgetAddress(address);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens an item again from the address saved with <see cref="PickedFile.PersistentAddress"/>, in this run or after the app restarted.
    /// The item gives the same streams as when it was picked; dispose it when done (iOS ends the security scope then; the grant itself
    /// stays until <see cref="ForgetAsync(string)"/>).
    /// </summary>
    /// <param name="address">A <see cref="PickedFile.PersistentAddress"/>.</param>
    /// <returns>The item with its current name, size and type.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is null.</exception>
    /// <exception cref="PersistedAccessException">The grant is gone (<see cref="PersistedAccessProblem.Revoked"/>), the item is gone (<see cref="PersistedAccessProblem.NotFound"/>), or the address is not this platform's (<see cref="PersistedAccessProblem.Invalid"/>).</exception>
    public Task<PickedFile> ReopenAsync(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return _backend.Reopen(address);
    }

    /// <summary>
    /// Lists the items the system holds a lasting grant for, to find forgotten ones or stay under the cap. Android reports every grant of
    /// the app; iOS keeps no such list (a bookmark is only data the app stores), so it returns an empty list there.
    /// </summary>
    /// <returns>Items whose <see cref="PickedFile.PersistentAddress"/> is set. Dispose them when done.</returns>
    public Task<IReadOnlyList<PickedFile>> ListPersistedAsync() => Task.FromResult(_backend.ListPersisted());

    /// <summary>Shows or replaces a notification (the same <see cref="DesktopNotification.Id"/> replaces).</summary>
    /// <param name="notification">What to show: id, title, body, priority, default action and buttons.</param>
    /// <param name="cancellation">Cancels the wait for the permission prompt.</param>
    /// <returns>A task that completes when the system has accepted it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="notification"/> is null.</exception>
    /// <exception cref="NotificationPermissionException">The user has refused notifications, or a policy forbids them.</exception>
    /// <exception cref="ShellUnavailableException">The system rejected it.</exception>
    public Task ShowAsync(DesktopNotification notification, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return _backend.Show(notification, cancellation);
    }

    /// <summary>Withdraws a notification, delivered or pending, by its id.</summary>
    /// <param name="id">The id it was shown with.</param>
    /// <returns>A completed task.</returns>
    public Task CloseAsync(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _backend.Close(id);
    }

    /// <summary>Stops delivering notification choices.</summary>
    public void Dispose() => _backend.Dispose();
}

/// <summary>Thrown by <see cref="MobileShell.ShowAsync"/> when notifications are not allowed for the app.</summary>
public sealed class NotificationPermissionException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="status">What the system says: <see cref="PermissionStatus.Denied"/> or <see cref="PermissionStatus.Restricted"/>.</param>
    public NotificationPermissionException(PermissionStatus status)
        : base("Notifications", status == PermissionStatus.Restricted
            ? "a policy on this device forbids notifications for the app"
            : "the user has not allowed notifications for the app; only they can turn them on in the system settings")
    {
        Status = status;
    }

    /// <summary>The system's answer.</summary>
    public PermissionStatus Status { get; }
}
