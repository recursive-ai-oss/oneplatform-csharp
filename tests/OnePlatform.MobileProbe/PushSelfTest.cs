using OnePlatform.Shell;

namespace OnePlatform.MobileProbe;

/// <summary>
/// One run of push registration and delivery, reported as <c>probe: push</c> lines. <c>register [senderId [appId apiKey projectId]]</c> registers (asking for the
/// notification permission first) and prints the token or the typed failure; <c>listen</c> only listens. Either way the service stays
/// open and every token, message and chosen notification is printed, so a check script can send pushes and read what arrived.
/// </summary>
internal sealed class PushSelfTest
{
    private readonly string _mode;
    private readonly string? _sender;
    private readonly string[] _firebase;
    private PushService? _push;
    private Task? _task;

    public PushSelfTest(string mode, string? sender, string[]? firebase = null)
    {
        _mode = mode;
        _sender = sender;
        _firebase = firebase ?? [];
    }

    /// <summary>The run never ends by itself: the script stops the app.</summary>
    public bool Done { get; private set; }

    /// <summary>Starts on the first call; later calls only report a failure of the registration.</summary>
    public void Step()
    {
        if (Done)
        {
            return;
        }

        try
        {
            if (_task is null)
            {
                _push = PushService.Open(new PushConfiguration
                {
                    SenderId = _sender is "none" ? null : _sender,
                    FirebaseApplicationId = _firebase.Length > 0 ? _firebase[0] : null,
                    FirebaseApiKey = _firebase.Length > 1 ? _firebase[1] : null,
                    FirebaseProjectId = _firebase.Length > 2 ? _firebase[2] : null,
                });
                _push.TokenChanged += t => Console.WriteLine($"probe: push token-changed {t.Provider} {t.Value}");
                // The data key "fg" decides whether a message that arrives in front also shows as a notification: "0" hides it, anything else shows it.
                _push.ShowInForeground = m =>
                {
                    var show = !m.Data.TryGetValue("fg", out var fg) || fg != "0";
                    Console.WriteLine($"probe: push foreground-choice id={m.MessageId ?? "-"} show={show}");
                    return show;
                };
                _push.MessageReceived += m => Console.WriteLine("probe: push received " + Describe(m));
                _push.MessageOpened += m => Console.WriteLine("probe: push opened " + Describe(m));
                Console.WriteLine("probe: push opened-service " + _push.Provider);
                _task = _mode == "register" ? Register(_push) : Task.CompletedTask;
                return;
            }

            if (_task.IsFaulted)
            {
                _task.GetAwaiter().GetResult();
            }
        }
        catch (Exception e)
        {
            Done = true;
            Console.WriteLine($"probe: push FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private static string Describe(PushMessage m) =>
        $"id={m.MessageId ?? "-"} title={m.Title ?? "-"} body={m.Body ?? "-"} silent={m.IsSilent} badge={m.Badge?.ToString() ?? "-"} data={string.Join(',', m.Data.Select(p => p.Key + "=" + p.Value))}";

    private static async Task Register(PushService push)
    {
        try
        {
            var token = await push.RegisterAsync().ConfigureAwait(false);
            Console.WriteLine($"probe: push token {token.Provider} {token.Value}");
        }
        catch (NotificationPermissionException e)
        {
            Console.WriteLine($"probe: push permission {e.Status}");
        }
        catch (PushException e)
        {
            Console.WriteLine($"probe: push error {e.Failure} code={e.Code} {e.Message}");
        }
    }
}
