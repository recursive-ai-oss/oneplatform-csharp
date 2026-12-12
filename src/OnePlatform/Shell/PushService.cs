using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>The push network a device token belongs to; a sender needs it to pick the right service.</summary>
public enum PushProvider
{
    /// <summary>Apple Push Notification service (iOS). The token is the device token in lower-case hex.</summary>
    Apns,

    /// <summary>Firebase Cloud Messaging (Android, through Google Play services). The token is the registration token.</summary>
    Fcm,
}

/// <summary>A device's push address.</summary>
/// <param name="Value">The token text the sender is given: hex on iOS, the registration token on Android.</param>
/// <param name="Provider">Which push network it is for.</param>
public readonly record struct PushToken(string Value, PushProvider Provider);

/// <summary>Why <see cref="PushService"/> could not register.</summary>
public enum PushFailure
{
    /// <summary>Nothing on this device can take push: no Google Play services, or an iOS app signed without the push entitlement.</summary>
    NotAvailable,

    /// <summary>The app did not say what the system needs: no sender id on Android (<see cref="PushConfiguration.SenderId"/>).</summary>
    NotConfigured,

    /// <summary>The system answered with an error that may pass (no network, the push service busy); trying again later can work.</summary>
    Temporary,

    /// <summary>The system refused the registration; <see cref="PushException.Code"/> holds its own word for why.</summary>
    Rejected,
}

/// <summary>Thrown when a push registration fails. A refusal of the notification permission is a <see cref="NotificationPermissionException"/> instead.</summary>
public sealed class PushException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failure">The kind of failure.</param>
    /// <param name="detail">What happened and what to do, in a sentence.</param>
    /// <param name="code">The system's own code or message, or an empty string.</param>
    public PushException(PushFailure failure, string detail, string code = "")
        : base("Push notifications", detail)
    {
        Failure = failure;
        Code = code ?? "";
    }

    /// <summary>The kind of failure.</summary>
    public PushFailure Failure { get; }

    /// <summary>The system's own word for the failure (an Android registration error such as <c>INVALID_SENDER</c>, or an iOS error description); empty when there is none.</summary>
    public string Code { get; }
}

/// <summary>What the app tells the system so push can register. Values come from the app's own configuration; the library reads no file.</summary>
public sealed class PushConfiguration
{
    /// <summary>
    /// Android: the sender id, which for a Firebase project is its project number (the <c>project_number</c> in <c>google-services.json</c>).
    /// Digits only. Ignored on iOS, where the app's signing names the push environment.
    /// </summary>
    public string? SenderId { get; init; }

    /// <summary>
    /// Android with the <c>RecursiveAI.OnePlatform.Firebase</c> package: the Firebase application id (<c>mobilesdk_app_id</c> in
    /// <c>google-services.json</c>, like <c>1:123456789:android:abc123</c>). Without that package Android has no way to a current token and
    /// this is ignored. Ignored on iOS.
    /// </summary>
    public string? FirebaseApplicationId { get; init; }

    /// <summary>Android with the Firebase package: the project's API key (<c>current_key</c> in <c>google-services.json</c>). It identifies the project, it is not a secret. Ignored on iOS.</summary>
    public string? FirebaseApiKey { get; init; }

    /// <summary>Android with the Firebase package: the Firebase project id (<c>project_id</c> in <c>google-services.json</c>). Ignored on iOS.</summary>
    public string? FirebaseProjectId { get; init; }
}

/// <summary>A push message as the app sees it, the same shape for both networks.</summary>
public sealed class PushMessage
{
    /// <summary>The network's id for the message, when it gave one (<c>gcm.message_id</c> on iOS through Firebase, <c>google.message_id</c> on Android).</summary>
    public string? MessageId { get; init; }

    /// <summary>The notification title, or null for a message that carries none.</summary>
    public string? Title { get; init; }

    /// <summary>The notification body, or null.</summary>
    public string? Body { get; init; }

    /// <summary>The app's own key/value data. Values that were not text (numbers, objects) are their JSON text. Network bookkeeping keys are not here.</summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();

    /// <summary>The app badge number the message asks for (iOS), or null.</summary>
    public int? Badge { get; init; }

    /// <summary>The sound the message names (iOS), or null.</summary>
    public string? Sound { get; init; }

    /// <summary>Android's collapse key, or null.</summary>
    public string? CollapseKey { get; init; }

    /// <summary>True when the message carries no title and no body: data for the app, nothing to show.</summary>
    public bool IsSilent => Title is null && Body is null;

    /// <summary>The message exactly as the operating system delivered it, as JSON text (the notification's <c>userInfo</c> on iOS, the broadcast's extras on Android).</summary>
    public string RawJson { get; init; } = "{}";
}

/// <summary>Reads what the operating system hands over for a push into a <see cref="PushMessage"/>. The text comes from the network, so it is bounded; a malformed one is dropped.</summary>
internal static class PushMapping
{
    internal const int MaxJsonLength = 128 * 1024;
    private const int MaxKeys = 256;
    private const int MaxKeyLength = 256;

    /// <summary>An iOS <c>userInfo</c> in JSON: <c>aps</c> with <c>alert</c>, <c>badge</c>, <c>sound</c>, and the app's own top-level keys.</summary>
    public static PushMessage? FromApns(string json)
    {
        if (!TryRoot(json, out var doc))
        {
            return null;
        }

        using (doc)
        {
            string? title = null, body = null, sound = null, id = null;
            int? badge = null;
            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            var count = 0;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (++count > MaxKeys)
                {
                    return null;
                }

                if (p.Name == "aps")
                {
                    if (p.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (var a in p.Value.EnumerateObject())
                    {
                        switch (a.Name)
                        {
                            case "alert" when a.Value.ValueKind == JsonValueKind.String:
                                body = a.Value.GetString();
                                break;
                            case "alert" when a.Value.ValueKind == JsonValueKind.Object:
                                foreach (var f in a.Value.EnumerateObject())
                                {
                                    if (f.Value.ValueKind == JsonValueKind.String)
                                    {
                                        if (f.Name == "title")
                                        {
                                            title = f.Value.GetString();
                                        }
                                        else if (f.Name == "body")
                                        {
                                            body = f.Value.GetString();
                                        }
                                    }
                                }

                                break;
                            case "badge" when a.Value.ValueKind == JsonValueKind.Number && a.Value.TryGetInt32(out var b):
                                badge = b;
                                break;
                            case "sound" when a.Value.ValueKind == JsonValueKind.String:
                                sound = a.Value.GetString();
                                break;
                            case "sound" when a.Value.ValueKind == JsonValueKind.Object && a.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String:
                                sound = n.GetString();
                                break;
                        }
                    }

                    continue;
                }

                if (p.Name == "gcm.message_id")
                {
                    id = Text(p.Value);
                    continue;
                }

                if (IsBookkeeping(p.Name) || p.Name.Length > MaxKeyLength)
                {
                    continue;
                }

                data[p.Name] = Text(p.Value);
            }

            return new PushMessage { MessageId = id, Title = title, Body = body, Badge = badge, Sound = sound, Data = data, RawJson = json };
        }
    }

    /// <summary>An Android broadcast's extras in JSON (a flat object of strings, numbers and booleans).</summary>
    public static PushMessage? FromFcmExtras(string json)
    {
        if (!TryRoot(json, out var doc))
        {
            return null;
        }

        using (doc)
        {
            string? title = null, body = null, sound = null, id = null, collapse = null;
            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            var count = 0;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (++count > MaxKeys || p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    return null;
                }

                switch (p.Name)
                {
                    case "message_type" when Text(p.Value) != "gcm":
                        // Notices about the push service itself (messages deleted on the server, a send error), not a message for the app.
                        return null;
                    case "gcm.notification.title":
                        title = Text(p.Value);
                        continue;
                    case "gcm.notification.body":
                        body = Text(p.Value);
                        continue;
                    case "gcm.notification.sound" or "gcm.notification.sound2":
                        sound = Text(p.Value);
                        continue;
                    case "google.message_id":
                        id = Text(p.Value);
                        continue;
                    case "collapse_key":
                        collapse = Text(p.Value);
                        continue;
                }

                if (!IsBookkeeping(p.Name) && p.Name.Length <= MaxKeyLength)
                {
                    data[p.Name] = Text(p.Value);
                }
            }

            return new PushMessage { MessageId = id, Title = title, Body = body, Sound = sound, CollapseKey = collapse, Data = data, RawJson = json };
        }
    }

    private static bool IsBookkeeping(string key) =>
        key == "from" || key == "message_type" || key.StartsWith("google.", StringComparison.Ordinal) || key.StartsWith("gcm.", StringComparison.Ordinal);

    private static string Text(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.Null => "",
        _ => e.GetRawText(),
    };

    private static bool TryRoot(string json, out JsonDocument doc)
    {
        doc = null!;
        if (json.Length == 0 || json.Length > MaxJsonLength)
        {
            return false;
        }

        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return false;
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Maps the error word Google Play services returns to a registration failure (the words are the ones Android's cloud-to-device
    /// messaging documentation lists).
    /// </summary>
    public static PushException FromAndroidError(string code) => code switch
    {
        "SERVICE_NOT_AVAILABLE" or "TIMEOUT" => new PushException(PushFailure.Temporary, "Google's push service did not answer (no network, or it is busy); try again later", code),
        "DEPRECATED_ENDPOINT" => new PushException(PushFailure.NotAvailable, "Google Play services has retired the plain registration route on Android and answers DEPRECATED_ENDPOINT; add the RecursiveAI.OnePlatform.Firebase package to the app and set the PushConfiguration Firebase values (see the push section of docs/mobile.md)", code),
        "FIREBASE_NOT_CONFIGURED" => new PushException(PushFailure.NotConfigured, "the Firebase package is in the app but PushConfiguration lacks FirebaseApplicationId, FirebaseApiKey or FirebaseProjectId (the values in google-services.json)", code),
        "INVALID_SENDER" => new PushException(PushFailure.NotConfigured, "Google does not know the sender id; use the project number of the Firebase project (PushConfiguration.SenderId)", code),
        "ACCOUNT_MISSING" or "AUTHENTICATION_FAILED" or "PHONE_REGISTRATION_ERROR" => new PushException(PushFailure.NotAvailable, "this device cannot register for push: " + code + " (it needs a Google account signed in on a device with Google Play services)", code),
        _ => new PushException(PushFailure.Rejected, "the push service refused the registration: " + code, code),
    };
}

/// <summary>The platform half of <see cref="PushService"/>.</summary>
internal abstract class PushBackend : IDisposable
{
    public event Action<PushToken>? TokenChanged;

    public event Action<PushMessage>? Received;

    public event Action<PushMessage>? Opened;

    public abstract PushProvider Provider { get; }

    /// <summary>The app's answer to "show this message while the app is in front?"; null leaves the platform's default. Called on the app thread.</summary>
    public volatile Func<PushMessage, bool>? ForegroundChoice;

    protected void RaiseToken(PushToken token) => TokenChanged?.Invoke(token);

    protected void RaiseReceived(PushMessage message) => Received?.Invoke(message);

    protected void RaiseOpened(PushMessage message) => Opened?.Invoke(message);

    public abstract Task<PushToken> Register(bool requestPermission, CancellationToken cancellation);

    public abstract Task Unregister(CancellationToken cancellation);

    public virtual void Dispose()
    {
    }
}

/// <summary>
/// Push notifications on Android and iOS: register the device for a push address (<see cref="RegisterAsync"/>), hand the token to the
/// app's server, and receive what the server sends. Android goes through Google Play services (Firebase Cloud Messaging) without a
/// vendor library; iOS goes through <c>registerForRemoteNotifications</c> and the Apple Push Notification service. Create it once with
/// <see cref="Open"/> on the app thread; every event is raised on the app thread.
/// </summary>
/// <remarks>
/// <para>Foreground: a message that arrives while the app is in front is <see cref="MessageReceived"/>. The system shows nothing for it on
/// Android; on iOS the banner shows as for any notification unless <see cref="ShowInForeground"/> says otherwise. Away: a message with a title or body is shown by the system, and choosing
/// it raises <see cref="MessageOpened"/> (right after <see cref="Open"/> when that started the app). A data-only message is
/// <see cref="MessageReceived"/> when the app's process is alive. On Android one that arrives while the app is not running is kept and
/// delivered at the next start; on iOS the system starts the app for it only when the message asks for background delivery
/// (<c>content-available</c>) and the app has the remote-notification background mode.</para>
/// <para>What the app author sets up: Android needs the receiver declared in the manifest (<see cref="MobileHosting.AndroidPushReceiverClass"/>)
/// and a sender id; iOS needs the Push Notifications capability, which puts <c>aps-environment</c> in the signed entitlements
/// (<c>development</c> for debug builds, <c>production</c> for TestFlight and the App Store). Without them registration throws
/// <see cref="PushException"/> with the failure that says which.</para>
/// </remarks>
public sealed class PushService : IDisposable
{
    private readonly PushBackend _backend;

    internal PushService(PushBackend backend)
    {
        _backend = backend;
        _backend.TokenChanged += t =>
        {
            Token = t;
            TokenChanged?.Invoke(t);
        };
        _backend.Received += m => MessageReceived?.Invoke(m);
        _backend.Opened += m => MessageOpened?.Invoke(m);
    }

    /// <summary>True on Android and iOS.</summary>
    public static bool IsSupported => RunningOn.Phone;

    /// <summary>The network this device uses: <see cref="PushProvider.Apns"/> on iOS, <see cref="PushProvider.Fcm"/> on Android.</summary>
    public PushProvider Provider => _backend.Provider;

    /// <summary>The current token, or null before a registration succeeded or after <see cref="UnregisterAsync"/>.</summary>
    public PushToken? Token { get; private set; }

    /// <summary>Raised when the system gives a new token (a first one, or a refresh later). Send the new value to the app's server.</summary>
    public event Action<PushToken>? TokenChanged;

    /// <summary>Raised for a message that arrives while the app runs (see the class remarks for the cases).</summary>
    public event Action<PushMessage>? MessageReceived;

    /// <summary>Raised when the user chose a push notification, from the shade or notification list, including the one that started the app.</summary>
    public event Action<PushMessage>? MessageOpened;

    /// <summary>
    /// Chooses, for each message that arrives while the app is in front, whether the system shows it as a notification too: return true to
    /// show it, false to keep it to <see cref="MessageReceived"/>. Called on the app thread just before <see cref="MessageReceived"/>, only for
    /// messages with a title or body. Null (the default) leaves the platform's behaviour: iOS shows a banner, Android shows nothing.
    /// On Android a message shown this way is an ordinary notification of the app; choosing it brings the app up but does not raise
    /// <see cref="MessageOpened"/>. A message that arrives while the app is away is always shown by the system.
    /// </summary>
    public Func<PushMessage, bool>? ShowInForeground
    {
        get => _backend.ForegroundChoice;
        set => _backend.ForegroundChoice = value;
    }

    /// <summary>Connects to the push service of the running app.</summary>
    /// <param name="configuration">What Android needs to register (a sender id); iOS needs none. Null when the app only receives on iOS.</param>
    /// <returns>The service; dispose it to stop receiving.</returns>
    /// <exception cref="MobileCapabilityException">This is not a phone backend, or the Android activity lacks the push hooks (use the package's <c>OnePlatformActivity.dex</c> and declare the receiver).</exception>
    public static PushService Open(PushConfiguration? configuration = null)
    {
        PushBackend backend;
        if (OperatingSystem.IsIOS())
        {
            backend = new IosPush();
        }
        else if (RunningOn.Android && AndroidActivityHost.Current is { } host)
        {
            backend = new AndroidPush(host, configuration ?? new PushConfiguration());
        }
        else
        {
            throw new MobileCapabilityException("Push notifications", "an Android or iOS app");
        }

        var service = new PushService(backend);
        (backend as AndroidPush)?.Start();
        (backend as IosPush)?.Start();
        return service;
    }

    /// <summary>Registers the device and gives its token. Android answers when Google Play services does; iOS when the system hands the token to the app.</summary>
    /// <param name="requestPermission">True shows the system's notification prompt the first time (a notification with a title and body needs the user's yes). False registers without asking, which is enough for data-only messages.</param>
    /// <param name="cancellation">Cancels the wait; the registration itself may still complete and raise <see cref="TokenChanged"/>.</param>
    /// <returns>The token. It also raises <see cref="TokenChanged"/> when it differs from the last one.</returns>
    /// <exception cref="NotificationPermissionException">The user has refused notifications (only when <paramref name="requestPermission"/> is true).</exception>
    /// <exception cref="PushException">No push on this device, no sender id, or the system refused; see <see cref="PushException.Failure"/>.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<PushToken> RegisterAsync(bool requestPermission = true, CancellationToken cancellation = default)
    {
        var token = await _backend.Register(requestPermission, cancellation).ConfigureAwait(false);
        Token = token;
        return token;
    }

    /// <summary>Drops the registration: the token stops working and <see cref="Token"/> is null. A later <see cref="RegisterAsync"/> gives a new one.</summary>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <returns>A task that completes when the system has done it.</returns>
    /// <exception cref="PushException">The system refused.</exception>
    public async Task UnregisterAsync(CancellationToken cancellation = default)
    {
        await _backend.Unregister(cancellation).ConfigureAwait(false);
        Token = null;
    }

    /// <summary>Stops delivering events.</summary>
    public void Dispose() => _backend.Dispose();

    internal static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLower(CultureInfo.InvariantCulture);
}
