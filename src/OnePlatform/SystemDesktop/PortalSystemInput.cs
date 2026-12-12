using System.Linq;
using System.Threading.Tasks;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>
/// The XDG <c>org.freedesktop.portal.RemoteDesktop</c> portal: a session the user approves once in the desktop's dialog, after which
/// the program may send pointer and keyboard events to any window. Absolute pointer positions are expressed against a ScreenCast stream
/// (one per monitor), so the session also asks for the monitors' streams.
/// </summary>
internal sealed class PortalSystemInput : ISystemInputBackend
{
    private const string RemoteDesktop = "org.freedesktop.portal.RemoteDesktop";
    private const string ScreenCast = "org.freedesktop.portal.ScreenCast";
    private const uint DeviceKeyboard = 1, DevicePointer = 2;
    private const uint SourceMonitor = 1;
    private const int BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112, BtnSide = 0x113, BtnExtra = 0x114; // linux/input-event-codes.h
    private readonly DBusConnection _connection;
    private readonly bool _ownsConnection;
    private readonly string _session;
    private readonly (uint Node, ScreenRect Area)[] _streams;
    private readonly DBusValue _noOptions = DBusValue.FromEmptyOptions();

    private PortalSystemInput(DBusConnection connection, bool owns, string session, (uint, ScreenRect)[] streams)
    {
        _connection = connection;
        _ownsConnection = owns;
        _session = session;
        _streams = streams;
    }

    public SystemInputBackend Kind => SystemInputBackend.RemoteDesktopPortal;

    public static async Task<PortalSystemInput> OpenAsync(SystemInputOptions options, CancellationToken ct)
    {
        var owns = options.Connection is null;
        DBusConnection connection;
        try
        {
            connection = options.Connection ?? DBusConnection.ConnectSession();
        }
        catch (Exception e) when (e is DBusException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("System-wide input", "there is no session bus to reach the desktop portal on (" + e.Message + ")");
        }

        string? session = null;
        try
        {
            await Portal.RequireAsync(connection, RemoteDesktop, ct: ct).ConfigureAwait(false);
            var (code, results) = await Portal.RequestAsync(connection, RemoteDesktop, "CreateSession", token => new[]
            {
                DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
                {
                    new("handle_token", Portal.Str(token)),
                    new("session_handle_token", Portal.Str("input" + token)),
                }),
            }, ct).ConfigureAwait(false);
            Portal.CheckResponse("RemoteDesktop.CreateSession", code);
            if (code != 0 || !results.TryGetValue("session_handle", out var handle))
            {
                throw Declined();
            }

            session = handle.GetString();
            await Step(connection, RemoteDesktop, "SelectDevices", session, new KeyValuePair<string, DBusValue>[]
            {
                new("types", DBusValue.FromUInt32(DeviceKeyboard | DevicePointer)),
                new("persist_mode", DBusValue.FromUInt32(0)),
            }, ct).ConfigureAwait(false);
            if (options.AbsolutePointer)
            {
                await Step(connection, ScreenCast, "SelectSources", session, new KeyValuePair<string, DBusValue>[]
                {
                    new("types", DBusValue.FromUInt32(SourceMonitor)),
                    new("multiple", DBusValue.FromBoolean(true)),
                    new("cursor_mode", DBusValue.FromUInt32(1)), // hidden: no video is read, only the geometry
                }, ct).ConfigureAwait(false);
            }

            var (startCode, started) = await Portal.RequestAsync(connection, RemoteDesktop, "Start", token => new[]
            {
                DBusValue.FromObjectPath(session),
                Portal.Str(options.ParentWindow),
                DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("handle_token", Portal.Str(token)) }),
            }, ct).ConfigureAwait(false);
            Portal.CheckResponse("RemoteDesktop.Start", startCode);
            if (startCode != 0)
            {
                throw Declined();
            }

            var granted = started.TryGetValue("devices", out var d) && d.Signature == "u" ? d.GetUInt32() : 0;
            if ((granted & (DeviceKeyboard | DevicePointer)) == 0)
            {
                throw Declined();
            }

            return new PortalSystemInput(connection, owns, session, ReadStreams(started));
        }
        catch (DBusServiceUnavailableException e)
        {
            Abandon(connection, owns, session);
            throw new ShellUnavailableException("System-wide input", "this desktop has no RemoteDesktop portal (xdg-desktop-portal with a backend for the desktop is needed): " + e.Message);
        }
        catch
        {
            Abandon(connection, owns, session);
            throw;
        }
    }

    private static OsPermissionException Declined() =>
        new("System-wide input", "Remote desktop access", "accept the desktop's remote-control request; the user dismissed it or the desktop does not allow it");

    private static async Task Step(DBusConnection c, string iface, string member, string session, KeyValuePair<string, DBusValue>[] extra, CancellationToken ct)
    {
        var (code, _) = await Portal.RequestAsync(c, iface, member, token => new[]
        {
            DBusValue.FromObjectPath(session),
            DBusValue.FromOptions(extra.Append(new("handle_token", Portal.Str(token)))),
        }, ct).ConfigureAwait(false);
        Portal.CheckResponse(iface + "." + member, code);
        if (code != 0)
        {
            throw Declined();
        }
    }

    /// <summary>Reads the <c>streams</c> result, <c>a(ua{sv})</c>: each monitor's node id with its <c>position</c> and <c>size</c> in the desktop's logical pixels. Malformed entries are skipped.</summary>
    internal static (uint Node, ScreenRect Area)[] ReadStreams(Dictionary<string, DBusValue> results)
    {
        var list = new List<(uint, ScreenRect)>();
        if (results.TryGetValue("streams", out var arr) && arr.Signature == "a(ua{sv})")
        {
            foreach (var item in arr.Items)
            {
                var props = item.Items[1].GetOptions();
                if (props.TryGetValue("position", out var p) && p.Signature == "(ii)" && props.TryGetValue("size", out var s) && s.Signature == "(ii)")
                {
                    list.Add((item.Items[0].GetUInt32(), new ScreenRect(p.Items[0].GetInt32(), p.Items[1].GetInt32(), s.Items[0].GetInt32(), s.Items[1].GetInt32())));
                }
            }
        }

        return list.ToArray();
    }

    private static void Abandon(DBusConnection c, bool owns, string? session)
    {
        if (session is not null)
        {
            Close(c, session);
        }

        if (owns)
        {
            c.Dispose();
        }
    }

    private static void Close(DBusConnection c, string session)
    {
        try
        {
            c.Send(new DBusMessage(DBusMessageType.MethodCall)
            {
                Destination = Portal.Service,
                Path = session,
                Interface = "org.freedesktop.portal.Session",
                Member = "Close",
                Flags = DBusMessageOptions.NoReplyExpected,
            });
        }
        catch (DBusException)
        {
        }
    }

    private void Notify(string member, params DBusValue[] args)
    {
        var body = new DBusValue[args.Length + 2];
        body[0] = DBusValue.FromObjectPath(_session);
        body[1] = _noOptions;
        args.CopyTo(body, 2);
        try
        {
            _connection.Call(Portal.Service, Portal.Path, RemoteDesktop, member, body);
        }
        catch (DBusErrorException e)
        {
            throw new ShellUnavailableException("System-wide input", $"the portal refused {member}: {e.ErrorText} ({e.ErrorName})");
        }
    }

    public void MoveTo(int x, int y)
    {
        foreach (var (node, area) in _streams)
        {
            if (x >= area.X && y >= area.Y && x < area.X + area.Width && y < area.Y + area.Height)
            {
                Notify("NotifyPointerMotionAbsolute", DBusValue.FromUInt32(node), DBusValue.FromDouble(x - area.X), DBusValue.FromDouble(y - area.Y));
                return;
            }
        }

        throw new ShellUnavailableException(
            "System-wide input",
            _streams.Length == 0
                ? "the portal gave no monitor to place the pointer on (open with AbsolutePointer, and share a monitor in the desktop's dialog); MoveBy still works"
                : $"({x}, {y}) is outside the monitors the portal gave");
    }

    public void MoveBy(int dx, int dy) => Notify("NotifyPointerMotion", DBusValue.FromDouble(dx), DBusValue.FromDouble(dy));

    public void Button(MouseButton button, bool down)
    {
        var code = button switch
        {
            MouseButton.Left => BtnLeft,
            MouseButton.Right => BtnRight,
            MouseButton.Middle => BtnMiddle,
            MouseButton.Back => BtnSide,
            _ => BtnExtra,
        };
        Notify("NotifyPointerButton", DBusValue.FromInt32(code), DBusValue.FromUInt32(down ? 1u : 0u));
    }

    public void Scroll(int dx, int dy)
    {
        // Axis 0 is vertical, 1 horizontal; steps are whole notches, positive down or right.
        if (dy != 0)
        {
            Notify("NotifyPointerAxisDiscrete", DBusValue.FromUInt32(0), DBusValue.FromInt32(dy));
        }

        if (dx != 0)
        {
            Notify("NotifyPointerAxisDiscrete", DBusValue.FromUInt32(1), DBusValue.FromInt32(dx));
        }
    }

    public void Key(Key key, bool down)
    {
        var code = KeyCodes.Evdev(key);
        if (code < 0)
        {
            throw new ArgumentException($"{key} has no evdev code.", nameof(key));
        }

        Notify("NotifyKeyboardKeycode", DBusValue.FromInt32(code), DBusValue.FromUInt32(down ? 1u : 0u));
    }

    public void Text(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            var keysym = cp switch
            {
                '\n' or '\r' => 0xFF0D,
                '\t' => 0xFF09,
                < 0x20 or 0x7F => throw new ArgumentException("Control characters are typed with Key, not TypeText.", nameof(text)),
                < 0x100 => cp,
                _ => 0x01000000 + cp,
            };
            Notify("NotifyKeyboardKeysym", DBusValue.FromInt32(keysym), DBusValue.FromUInt32(1));
            Notify("NotifyKeyboardKeysym", DBusValue.FromInt32(keysym), DBusValue.FromUInt32(0));
        }
    }

    public void Dispose()
    {
        Close(_connection, _session);
        if (_ownsConnection)
        {
            _connection.Dispose();
        }
    }
}
