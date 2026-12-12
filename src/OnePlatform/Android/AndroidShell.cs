using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// File pickers and notifications on Android: the Storage Access Framework intents (<c>ACTION_OPEN_DOCUMENT</c>,
/// <c>ACTION_CREATE_DOCUMENT</c>, <c>ACTION_OPEN_DOCUMENT_TREE</c>) and <c>NotificationManager</c>, both through the package's activity class
/// (developer.android.com, "Open files using Storage Access Framework" and "Notification runtime permission"). A document is read through
/// a file descriptor the activity opens with <c>ContentResolver.openFileDescriptor</c> and detaches, so the stream is a real, seekable file
/// stream with no copying through the VM.
/// </summary>
internal sealed class AndroidShell : MobileShellBackend
{
    private readonly AndroidActivityHost _host;

    public AndroidShell(AndroidActivityHost host)
    {
        _host = host;
        if (!host.HasFiles || !host.HasNotifications)
        {
            throw new MobileCapabilityException("The phone file pickers and notifications", "the package's activity class with the picker and notification hooks (build/android/OnePlatformActivity.dex of this version)");
        }
    }

    /// <summary>Starts delivering notification choices, including one that started the app.</summary>
    public void Start() => _host.SetNotificationHandler(RaiseAction);

    public override async Task<FileChooserResult> Pick(int mode, FileChooserOptions options, bool persist, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var spec = FilterSpec.From(options);
        var types = string.Join('\n', spec.MimeTypes.Select(m => "m:" + m).Concat(spec.Extensions.Select(e => "e:" + e)));
        var pending = _host.Pick(mode, types, mode == 0 && options.Multiple, mode == 1 ? options.CurrentName ?? "" : "", options.CurrentFolder ?? "", persist);
        string reply;
        try
        {
            reply = await pending.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _host.RunOnAppThread(() => _host.AbandonPick(pending));
            throw;
        }

        var records = PickerRecords.Parse(reply);
        return FileChooserResult.FromFiles(records.Count == 0, records.Select(r => Make(r)).ToArray());
    }

    // The grant letter the activity appends: p kept (the address reopens it), c the system's cap, u no lasting grants from this provider.
    internal PickedFile Wrap(PickerRecord r) => Make(r);

    private PickedFile Make(PickerRecord r) => new(this, r.Uri, r.Name, r.Length, r.MimeType, r.IsFolder)
    {
        PersistentAddress = r.Grant == 'p' ? r.Uri : null,
        PersistProblem = r.Grant switch { 'c' => PersistedAccessProblem.LimitReached, 'u' => PersistedAccessProblem.NotSupported, _ => null },
    };

    public override Task<PickedFile> Reopen(string address)
    {
        if (!_host.HasReopen)
        {
            throw new MobileCapabilityException("Reopening saved items", "the package's activity class with the reopen hooks (build/android/OnePlatformActivity.dex of this version)");
        }

        if (!address.StartsWith("content://", StringComparison.Ordinal) || address.Length > 8192)
        {
            throw new PersistedAccessException(address, PersistedAccessProblem.Invalid);
        }

        var reply = _host.Reopen(address);
        if (reply.StartsWith('!'))
        {
            var colon = reply.IndexOf(':');
            var kind = colon < 0 ? reply[1..] : reply[1..colon];
            var detail = colon < 0 ? null : reply[(colon + 1)..];
            throw new PersistedAccessException(address, kind switch
            {
                "revoked" => PersistedAccessProblem.Revoked,
                "gone" => PersistedAccessProblem.NotFound,
                _ => PersistedAccessProblem.Invalid,
            }, detail is { Length: > 300 } ? detail[..300] : detail);
        }

        var records = PickerRecords.Parse(reply);
        return records.Count == 0
            ? throw new PersistedAccessException(address, PersistedAccessProblem.NotFound)
            : Task.FromResult(Make(records[0]));
    }

    public override IReadOnlyList<PickedFile> ListPersisted() =>
        _host.HasReopen ? PickerRecords.Parse(_host.ListPersisted()).Select(r => Make(r)).ToArray() : throw new MobileCapabilityException("Listing saved items", "the package's activity class with the reopen hooks (build/android/OnePlatformActivity.dex of this version)");

    public override void ForgetAddress(string address)
    {
        if (address.StartsWith("content://", StringComparison.Ordinal) && address.Length <= 8192)
        {
            _host.ForgetGrant(address);
        }
    }

    private sealed record CapturedItem(string Uri, bool Keep);

    public override async Task<PickedFile?> Capture(CaptureOptions options, CancellationToken cancellation)
    {
        if (!_host.HasCapture)
        {
            throw new MobileCapabilityException("Camera capture", "the package's activity class with the capture hooks (build/android/OnePlatformActivity.dex of this version)");
        }

        var seconds = options.MaxDuration is { } d ? (int)Math.Clamp(Math.Ceiling(d.TotalSeconds), 1, 24 * 3600) : 0;
        var pending = _host.Capture(options.Kind == CaptureKind.Video, seconds, options.FrontCamera, options.SaveToLibrary);
        string reply;
        try
        {
            reply = await pending.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _host.RunOnAppThread(() => _host.AbandonPick(pending));
            throw;
        }

        if (reply == "!denied")
        {
            throw new PermissionDeniedException(PermissionKind.Camera, PermissionStatus.Denied);
        }

        if (reply.StartsWith('!'))
        {
            throw new ShellUnavailableException("Camera capture", reply[1..]);
        }

        var records = PickerRecords.Parse(reply);
        if (records.Count == 0)
        {
            return null;
        }

        var r = records[0];
        return new PickedFile(this, r.Uri, r.Name, r.Length, r.MimeType, false, new CapturedItem(r.Uri, options.SaveToLibrary));
    }

    public override void Release(PickedFile file)
    {
        if (file.Token is CapturedItem { Keep: false } item)
        {
            _host.DeleteMedia(item.Uri);
        }
    }

    public override Stream Open(PickedFile file, bool write, bool truncate)
    {
        var mode = !write ? "r" : truncate ? "w" : "rw";
        var fd = _host.OpenDocument(file.Uri, mode, out var error);
        if (fd < 0)
        {
            throw new IOException($"Android could not open '{file.Name}': {error}");
        }

        return new FileStream(new SafeFileHandle(fd, ownsHandle: true), write ? FileAccess.ReadWrite : FileAccess.Read, 4096);
    }

    public override IReadOnlyList<PickedFile> List(PickedFile folder)
    {
        string reply;
        try
        {
            reply = _host.ListDocuments(folder.Uri);
            return PickerRecords.Parse(reply).Select(r => new PickedFile(this, r.Uri, r.Name, r.Length, r.MimeType, r.IsFolder)).ToArray();
        }
        catch (ShellUnavailableException e)
        {
            throw new IOException($"Android could not list '{folder.Name}': {e.Requirement}", e);
        }
    }

    public override void Forget(PickedFile file) => _host.ForgetGrant(file.Uri);

    public override async Task Show(DesktopNotification n, CancellationToken cancellation)
    {
        var status = _host.PermissionState(PermissionKind.Notifications);
        if (status == PermissionStatus.NotDetermined)
        {
            status = await _host.RequestPermission(PermissionKind.Notifications).WaitAsync(cancellation).ConfigureAwait(false);
        }

        if (status is PermissionStatus.Denied or PermissionStatus.Restricted)
        {
            throw new NotificationPermissionException(status);
        }

        var buttons = string.Join('\u001e', n.Buttons.Select(b => b.Label.Replace('\u001e', ' ').Replace('\u001f', ' ') + '\u001f' + b.Action));
        var priority = n.Priority switch { NotificationPriority.Low => 0, NotificationPriority.Normal => 1, NotificationPriority.High => 2, _ => 3 };
        var reply = _host.Notify(n.Id, n.Title ?? "", n.Body ?? "", n.DefaultAction ?? "", buttons, priority);
        if (reply.StartsWith('!'))
        {
            throw new ShellUnavailableException("Notifications", "Android refused the notification: " + reply[1..]);
        }
    }

    public override Task Close(string id)
    {
        _host.CancelNotification(id);
        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        _host.SetNotificationHandler(null);
        base.Dispose();
    }
}
