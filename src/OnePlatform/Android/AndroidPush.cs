using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Push on Android: Google's Firebase Messaging client through the optional <c>RecursiveAI.OnePlatform.Firebase</c> package, or without it
/// Play services' plain registration intent and receive broadcast (which today answers DEPRECATED_ENDPOINT), carried by the package's
/// activity and <c>OnePlatformPushReceiver</c>.
/// </summary>
internal sealed class AndroidPush : PushBackend
{
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(60);

    private readonly AndroidActivityHost _host;
    private readonly PushConfiguration _configuration;
    private TaskCompletionSource<PushToken>? _registering;
    private TaskCompletionSource? _unregistering;
    private string? _lastToken;

    public AndroidPush(AndroidActivityHost host, PushConfiguration configuration)
    {
        _host = host;
        _configuration = configuration;
        if (!host.HasPush)
        {
            throw new MobileCapabilityException("Push notifications", "the package's activity class with the push hooks (build/android/OnePlatformActivity.dex of this version)");
        }
    }

    public override PushProvider Provider => PushProvider.Fcm;

    public void Start() => _host.SetPushHandler(OnEvent);

    private static bool ValidSender(string? sender) =>
        !string.IsNullOrEmpty(sender) && sender.Length <= 64 && sender.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');

    // The sender id, then the Firebase values the adapter package needs, each after U+001F (see OnePlatformPushReceiver.register).
    // A value that holds the separator would shift the fields, so it is treated as missing.
    internal static string RegisterSpec(PushConfiguration c)
    {
        static string Field(string? v) => v is null || v.Contains('\u001f') ? "" : v;
        return string.Join('\u001f', c.SenderId, Field(c.FirebaseApplicationId), Field(c.FirebaseApiKey), Field(c.FirebaseProjectId));
    }

    public override async Task<PushToken> Register(bool requestPermission, CancellationToken cancellation)
    {
        if (!ValidSender(_configuration.SenderId))
        {
            throw new PushException(PushFailure.NotConfigured, "give PushConfiguration.SenderId the Firebase project number (the project_number in google-services.json)");
        }

        if (requestPermission)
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
        }

        var tcs = new TaskCompletionSource<PushToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _registering = tcs;
        var reply = _host.PushRegister(RegisterSpec(_configuration));
        if (reply.StartsWith('!'))
        {
            _registering = null;
            throw new PushException(PushFailure.NotAvailable, reply[1..]);
        }

        try
        {
            return await tcs.Task.WaitAsync(RegisterTimeout, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw PushMapping.FromAndroidError("TIMEOUT");
        }
        finally
        {
            if (ReferenceEquals(_registering, tcs))
            {
                _registering = null;
            }
        }
    }

    public override async Task Unregister(CancellationToken cancellation)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _unregistering = tcs;
        var reply = _host.PushUnregister();
        if (reply.StartsWith('!'))
        {
            _unregistering = null;
            throw new PushException(PushFailure.NotAvailable, reply[1..]);
        }

        try
        {
            await tcs.Task.WaitAsync(RegisterTimeout, cancellation).ConfigureAwait(false);
            _lastToken = null;
        }
        catch (TimeoutException)
        {
            throw PushMapping.FromAndroidError("TIMEOUT");
        }
        finally
        {
            _unregistering = null;
        }
    }

    // Runs on the app thread.
    private void OnEvent(char kind, string a, string b)
    {
        switch (kind)
        {
            case 't':
                OnRegistration(a, b);
                break;
            case 'm' or 'o':
                if (PushMapping.FromFcmExtras(a) is { } message)
                {
                    if (kind == 'm')
                    {
                        ShowIfAsked(message);
                        RaiseReceived(message);
                    }
                    else
                    {
                        RaiseOpened(message);
                    }
                }
                else
                {
                    Console.Error.WriteLine("oneplatform: a push message was dropped: it is not a message the app can read");
                }

                break;
        }
    }

    // Play services shows nothing for a message that arrives while the app is in front; when the app asks, post it as a notification.
    private void ShowIfAsked(PushMessage message)
    {
        if (message.IsSilent || ForegroundChoice is not { } choose)
        {
            return;
        }

        bool show;
        try
        {
            show = choose(message);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("oneplatform: the foreground choice failed: " + e.Message);
            return;
        }

        if (show && _host.HasNotifications && _host.PermissionState(PermissionKind.Notifications) == PermissionStatus.Granted)
        {
            var id = message.MessageId ?? "push" + Environment.TickCount64.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = _host.Notify(id, message.Title ?? "", message.Body ?? "", "", "", 1);
        }
    }

    private void OnRegistration(string token, string error)
    {
        if (error.Length > 0)
        {
            _registering?.TrySetException(PushMapping.FromAndroidError(error));
            _unregistering?.TrySetException(PushMapping.FromAndroidError(error));
            return;
        }

        if (token.Length == 0)
        {
            // The answer to an unregister.
            _unregistering?.TrySetResult();
            return;
        }

        var value = new PushToken(token, PushProvider.Fcm);
        var changed = _lastToken != token;
        _lastToken = token;
        _registering?.TrySetResult(value);
        if (changed)
        {
            RaiseToken(value);
        }
    }

    public override void Dispose()
    {
        _host.SetPushHandler(null);
        base.Dispose();
    }
}
