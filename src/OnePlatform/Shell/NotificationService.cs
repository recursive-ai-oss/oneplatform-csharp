using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>How urgent a notification is.</summary>
public enum NotificationPriority
{
    /// <summary>Low.</summary>
    Low,

    /// <summary>Normal.</summary>
    Normal,

    /// <summary>High.</summary>
    High,

    /// <summary>Urgent.</summary>
    Urgent,
}

/// <summary>An action button on a notification.</summary>
public sealed class NotificationButton
{
    /// <summary>Creates a button.</summary>
    public NotificationButton(string label, string action)
    {
        Label = label;
        Action = action;
    }

    /// <summary>Text on the button.</summary>
    public string Label { get; }

    /// <summary>The action name reported through <see cref="NotificationService.ActionInvoked"/>.</summary>
    public string Action { get; }
}

/// <summary>A desktop notification.</summary>
public sealed class DesktopNotification
{
    /// <summary>Your id for this notification; showing the same id again replaces it, and it names the notification when closing it.</summary>
    public required string Id { get; init; }

    /// <summary>Title line.</summary>
    public required string Title { get; init; }

    /// <summary>Body text; null or empty leaves it out, as the portal's <c>body</c> key is optional.</summary>
    public string? Body { get; init; } = "";

    /// <summary>Themed icon name (e.g. <c>dialog-information</c>).</summary>
    public string? IconName { get; init; }

    /// <summary>Priority.</summary>
    public NotificationPriority Priority { get; init; } = NotificationPriority.Normal;

    /// <summary>Action name reported when the notification itself is clicked.</summary>
    public string? DefaultAction { get; init; }

    /// <summary>Action buttons.</summary>
    public IReadOnlyList<NotificationButton> Buttons { get; init; } = Array.Empty<NotificationButton>();

    /// <summary>
    /// Whether the system shows the notification while this app is in front (macOS and iOS ask the app at that moment; the default is to show).
    /// False keeps it out of sight then. It is not a way to postpone a notification: one shown while the app is away appears either way.
    /// Linux and Windows show a notification whatever the app is doing, so they ignore this.
    /// </summary>
    public bool ShowWhileAppInFront { get; init; } = true;
}

/// <summary>Which service delivers the notifications.</summary>
public enum NotificationBackend
{
    /// <summary><c>org.freedesktop.portal.Notification</c>.</summary>
    Portal,

    /// <summary>The <c>org.freedesktop.Notifications</c> server, used when the portal is missing.</summary>
    FreedesktopNotifications,
}

/// <summary>
/// Shows desktop notifications through the Notification portal, or through the <c>org.freedesktop.Notifications</c> server when the
/// portal is not there. <see cref="Backend"/> says which one was chosen.
/// </summary>
public sealed class NotificationService : IDisposable
{
    private const string PortalIface = "org.freedesktop.portal.Notification";
    private const string FdoName = "org.freedesktop.Notifications";
    private const string FdoPath = "/org/freedesktop/Notifications";

    private readonly DBusConnection _connection;
    private readonly string _appName;
    private readonly Dictionary<string, uint> _fdoIds = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _subs = new();

    private NotificationService(DBusConnection connection, string appName, NotificationBackend backend)
    {
        _connection = connection;
        _appName = appName;
        Backend = backend;
    }

    /// <summary>The service in use.</summary>
    public NotificationBackend Backend { get; }

    /// <summary>Raised through the connection's dispatcher when a notification or one of its buttons is clicked: (notification id, action name).</summary>
    public event Action<string, string>? ActionInvoked;

    /// <summary>Picks the portal if it exports Notification, else the freedesktop server.</summary>
    /// <param name="connection">Session bus connection.</param>
    /// <param name="appName">Name shown by the fallback server.</param>
    /// <exception cref="PortalUnavailableException">Neither the portal nor the freedesktop server is on the bus.</exception>
    public static async Task<NotificationService> CreateAsync(DBusConnection connection, string appName)
    {
        ArgumentNullException.ThrowIfNull(connection);
        DBusServiceUnavailableException portalFailure;
        try
        {
            await Portal.RequireAsync(connection, PortalIface).ConfigureAwait(false);
            var p = new NotificationService(connection, appName, NotificationBackend.Portal);
            p._subs.Add(await connection.SubscribeAsync(
                new DBusMatchRule { Interface = PortalIface, Member = "ActionInvoked", Path = Portal.Path },
                m =>
                {
                    if (m.BodySignature == "ssav")
                    {
                        p.ActionInvoked?.Invoke(m.Body[0].GetString(), m.Body[1].GetString());
                    }
                }).ConfigureAwait(false));
            return p;
        }
        catch (DBusServiceUnavailableException e)
        {
            portalFailure = e;
        }

        var hasFdo = (await connection.CallAsync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner",
            DBusValue.FromString(FdoName)).ConfigureAwait(false)).Body[0].GetBoolean();
        if (!hasFdo)
        {
            throw new PortalUnavailableException("Notifications", FdoName, FdoName,
                "Run a notification server, or install xdg-desktop-portal with a backend such as xdg-desktop-portal-gtk or xdg-desktop-portal-kde (it provides org.freedesktop.portal.Notification)", portalFailure);
        }

        var s = new NotificationService(connection, appName, NotificationBackend.FreedesktopNotifications);
        s._subs.Add(await connection.SubscribeAsync(new DBusMatchRule { Interface = FdoName, Member = "ActionInvoked", Path = FdoPath }, m =>
        {
            if (m.BodySignature == "us")
            {
                var id = m.Body[0].GetUInt32();
                string? key = null;
                lock (s._fdoIds)
                {
                    key = s._fdoIds.FirstOrDefault(kv => kv.Value == id).Key;
                }

                if (key is not null)
                {
                    s.ActionInvoked?.Invoke(key, m.Body[1].GetString());
                }
            }
        }).ConfigureAwait(false));
        s._subs.Add(await connection.SubscribeAsync(new DBusMatchRule { Interface = FdoName, Member = "NotificationClosed", Path = FdoPath }, m =>
        {
            if (m.BodySignature == "uu")
            {
                var id = m.Body[0].GetUInt32();
                lock (s._fdoIds)
                {
                    foreach (var k in s._fdoIds.Where(kv => kv.Value == id).Select(kv => kv.Key).ToArray())
                    {
                        s._fdoIds.Remove(k);
                    }
                }
            }
        }).ConfigureAwait(false));
        return s;
    }

    /// <summary>Shows (or replaces) a notification.</summary>
    /// <exception cref="DBusErrorException">The service rejected it.</exception>
    public async Task ShowAsync(DesktopNotification n)
    {
        ArgumentNullException.ThrowIfNull(n);
        if (Backend == NotificationBackend.Portal)
        {
            var d = new List<KeyValuePair<string, DBusValue>>
            {
                new("priority", Portal.Str(n.Priority.ToString().ToLowerInvariant())),
            };
            if (n.Title is not null)
            {
                d.Add(new("title", Portal.Str(n.Title)));
            }

            if (!string.IsNullOrEmpty(n.Body))
            {
                d.Add(new("body", Portal.Str(n.Body)));
            }

            if (n.IconName is not null)
            {
                d.Add(new("icon", DBusValue.FromStruct(Portal.Str("themed"), DBusValue.FromVariant(DBusValue.FromStrings(new[] { n.IconName })))));
            }

            if (n.DefaultAction is not null)
            {
                d.Add(new("default-action", Portal.Str(n.DefaultAction)));
            }

            if (n.Buttons.Count > 0)
            {
                d.Add(new("buttons", DBusValue.FromArray("a{sv}", n.Buttons.Select(b => DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
                {
                    new("label", Portal.Str(b.Label)),
                    new("action", Portal.Str(b.Action)),
                })))));
            }

            await _connection.CallAsync(DBusMessage.MethodCall(Portal.Service, Portal.Path, PortalIface, "AddNotification", Portal.Str(n.Id), DBusValue.FromOptions(d)), _connection.PortalHandleTimeout).ConfigureAwait(false);
            return;
        }

        var actions = new List<string>();
        if (n.DefaultAction is not null)
        {
            actions.Add(n.DefaultAction);
            actions.Add("");
        }

        foreach (var b in n.Buttons)
        {
            actions.Add(b.Action);
            actions.Add(b.Label);
        }

        uint replaces;
        lock (_fdoIds)
        {
            _fdoIds.TryGetValue(n.Id, out replaces);
        }

        var reply = await _connection.CallAsync(FdoName, FdoPath, FdoName, "Notify",
            Portal.Str(_appName), DBusValue.FromUInt32(replaces), Portal.Str(n.IconName ?? ""), Portal.Str(n.Title ?? ""), Portal.Str(n.Body ?? ""),
            DBusValue.FromStrings(actions),
            DBusValue.FromOptions(new[] { new KeyValuePair<string, DBusValue>("urgency", DBusValue.FromByte(n.Priority switch { NotificationPriority.Low => 0, NotificationPriority.Normal => 1, _ => 2 })) }),
            DBusValue.FromInt32(-1)).ConfigureAwait(false);
        lock (_fdoIds)
        {
            _fdoIds[n.Id] = reply.Body[0].GetUInt32();
        }
    }

    /// <summary>Withdraws a notification by the id it was shown with.</summary>
    public async Task CloseAsync(string id)
    {
        if (Backend == NotificationBackend.Portal)
        {
            await _connection.CallAsync(DBusMessage.MethodCall(Portal.Service, Portal.Path, PortalIface, "RemoveNotification", Portal.Str(id)), _connection.PortalHandleTimeout).ConfigureAwait(false);
            return;
        }

        uint n;
        lock (_fdoIds)
        {
            if (!_fdoIds.TryGetValue(id, out n))
            {
                return;
            }
        }

        await _connection.CallAsync(FdoName, FdoPath, FdoName, "CloseNotification", DBusValue.FromUInt32(n)).ConfigureAwait(false);
    }

    /// <summary>Stops listening for actions.</summary>
    public void Dispose()
    {
        foreach (var s in _subs)
        {
            s.Dispose();
        }

        _subs.Clear();
    }
}
