using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>A shortcut an app asks the desktop to bind globally.</summary>
public sealed class GlobalShortcut
{
    /// <summary>Stable id reported when the shortcut fires.</summary>
    public required string Id { get; init; }

    /// <summary>What the shortcut does, shown to the user in the desktop's shortcut settings.</summary>
    public required string Description { get; init; }

    /// <summary>Suggested key combination in the portal's syntax (e.g. <c>CTRL+ALT+r</c>); the user may choose another.</summary>
    public string? PreferredTrigger { get; init; }

    /// <summary>For shortcuts returned by <see cref="GlobalShortcutsSession.BindAsync"/>: the combination the user ended up with, as text.</summary>
    public string? TriggerDescription { get; init; }
}

/// <summary>
/// A session with <c>org.freedesktop.portal.GlobalShortcuts</c>: bind shortcuts, then receive <see cref="Activated"/> and
/// <see cref="Deactivated"/> when the user presses and releases them anywhere on the desktop.
/// </summary>
public sealed class GlobalShortcutsSession : IDisposable
{
    private const string Iface = "org.freedesktop.portal.GlobalShortcuts";
    private readonly DBusConnection _connection;
    private readonly List<IDisposable> _subs = new();

    private GlobalShortcutsSession(DBusConnection connection, string handle)
    {
        _connection = connection;
        Handle = handle;
    }

    /// <summary>The session object path.</summary>
    public string Handle { get; }

    /// <summary>A bound shortcut was pressed: (shortcut id, timestamp in ms). Raised through the connection's dispatcher.</summary>
    public event Action<string, ulong>? Activated;

    /// <summary>A bound shortcut was released: (shortcut id, timestamp in ms).</summary>
    public event Action<string, ulong>? Deactivated;

    /// <summary>Opens a session.</summary>
    /// <exception cref="PortalUnavailableException">The portal or its GlobalShortcuts interface is missing (see <see cref="IsAvailableAsync"/>).</exception>
    /// <exception cref="DBusException">The portal refused to create the session.</exception>
    public static Task<GlobalShortcutsSession> CreateAsync(DBusConnection connection, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Portal.GuardAsync("Global shortcuts", () => CreateCoreAsync(connection, cancellation));
    }

    /// <summary>Whether the session bus has <c>org.freedesktop.portal.GlobalShortcuts</c>. Ask before offering global hotkeys.</summary>
    /// <param name="connection">Session bus connection.</param>
    /// <returns>True if the portal can be called; false if it is missing or the bus cannot be asked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is null.</exception>
    public static Task<bool> IsAvailableAsync(DBusConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Portal.IsAvailableAsync(connection, Iface);
    }

    private static async Task<GlobalShortcutsSession> CreateCoreAsync(DBusConnection connection, CancellationToken cancellation)
    {
        await Portal.RequireAsync(connection, Iface, ct: cancellation).ConfigureAwait(false);
        var (code, results) = await Portal.RequestAsync(connection, Iface, "CreateSession", token => new[]
        {
            DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
            {
                new("handle_token", Portal.Str(token)),
                new("session_handle_token", Portal.Str("session" + token)),
            }),
        }, cancellation).ConfigureAwait(false);
        Portal.CheckResponse("GlobalShortcuts.CreateSession", code);
        if (code != 0 || !results.TryGetValue("session_handle", out var h))
        {
            throw new DBusException("The GlobalShortcuts portal did not create a session.");
        }

        var session = new GlobalShortcutsSession(connection, h.GetString());
        session._subs.Add(await connection.SubscribeAsync(new DBusMatchRule { Interface = Iface, Member = "Activated" },
            m => session.OnSignal(m, true)).ConfigureAwait(false));
        session._subs.Add(await connection.SubscribeAsync(new DBusMatchRule { Interface = Iface, Member = "Deactivated" },
            m => session.OnSignal(m, false)).ConfigureAwait(false));
        return session;
    }

    /// <summary>Registers shortcuts; the portal may show a dialog. Returns what is bound, with the triggers the user chose.</summary>
    /// <param name="shortcuts">Shortcuts to bind.</param>
    /// <param name="parentWindow">Portal window identifier or empty.</param>
    /// <param name="cancellation">Cancels the request (closing any dialog).</param>
    public async Task<IReadOnlyList<GlobalShortcut>> BindAsync(IEnumerable<GlobalShortcut> shortcuts, string parentWindow = "", CancellationToken cancellation = default)
    {
        var list = shortcuts.ToArray();
        var (code, results) = await Portal.RequestAsync(_connection, Iface, "BindShortcuts", token => new[]
        {
            DBusValue.FromObjectPath(Handle),
            DBusValue.FromArray("(sa{sv})", list.Select(s => DBusValue.FromStruct(
                Portal.Str(s.Id),
                DBusValue.FromOptions(new[]
                {
                    new KeyValuePair<string, DBusValue>("description", Portal.Str(s.Description)),
                }.Concat(s.PreferredTrigger is null
                    ? Array.Empty<KeyValuePair<string, DBusValue>>()
                    : new[] { new KeyValuePair<string, DBusValue>("preferred_trigger", Portal.Str(s.PreferredTrigger)) }))))),
            Portal.Str(parentWindow),
            DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("handle_token", Portal.Str(token)) }),
        }, cancellation).ConfigureAwait(false);
        if (Portal.CheckResponse("GlobalShortcuts.BindShortcuts", code))
        {
            return Array.Empty<GlobalShortcut>();
        }

        var bound = new List<GlobalShortcut>();
        if (results.TryGetValue("shortcuts", out var arr) && arr.Signature == "a(sa{sv})")
        {
            foreach (var item in arr.Items)
            {
                var props = item.Items[1].GetOptions();
                bound.Add(new GlobalShortcut
                {
                    Id = item.Items[0].GetString(),
                    Description = props.TryGetValue("description", out var d) ? d.GetString() : "",
                    TriggerDescription = props.TryGetValue("trigger_description", out var t) ? t.GetString() : null,
                });
            }
        }

        return bound;
    }

    /// <summary>Closes the session; the portal unbinds the shortcuts.</summary>
    public void Dispose()
    {
        foreach (var s in _subs)
        {
            s.Dispose();
        }

        _subs.Clear();
        try
        {
            _connection.Send(new DBusMessage(DBusMessageType.MethodCall)
            {
                Destination = Portal.Service,
                Path = Handle,
                Interface = "org.freedesktop.portal.Session",
                Member = "Close",
                Flags = DBusMessageOptions.NoReplyExpected,
            });
        }
        catch (DBusException)
        {
        }
    }

    private void OnSignal(DBusMessage m, bool pressed)
    {
        if (m.BodySignature != "osta{sv}" || m.Body[0].GetString() != Handle)
        {
            return;
        }

        (pressed ? Activated : Deactivated)?.Invoke(m.Body[1].GetString(), m.Body[2].GetUInt64());
    }
}
