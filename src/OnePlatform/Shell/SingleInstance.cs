using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>What a second launch asked the running instance to do (Desktop Entry Specification, "D-Bus Activation").</summary>
public enum ActivationKind
{
    /// <summary><c>Activate</c>: bring the app forward.</summary>
    Activate,

    /// <summary><c>Open</c>: open the given URIs.</summary>
    Open,

    /// <summary><c>ActivateAction</c>: run a named desktop action.</summary>
    ActivateAction,
}

/// <summary>An activation delivered to the running instance.</summary>
public sealed class ActivationRequest
{
    internal ActivationRequest(ActivationKind kind, IReadOnlyList<string> uris, IReadOnlyList<string> arguments, string? action, IReadOnlyDictionary<string, DBusValue> platformData)
    {
        Kind = kind;
        Uris = uris;
        Arguments = arguments;
        Action = action;
        PlatformData = platformData;
    }

    /// <summary>Which method the second launch used.</summary>
    public ActivationKind Kind { get; }

    /// <summary>URIs for <see cref="ActivationKind.Open"/>.</summary>
    public IReadOnlyList<string> Uris { get; }

    /// <summary>The second launch's command-line arguments, as passed to <see cref="SingleInstance.Acquire(DBusConnection, string, IReadOnlyList{string}, Action{ActivationRequest})"/>.</summary>
    public IReadOnlyList<string> Arguments { get; }

    /// <summary>The action name for <see cref="ActivationKind.ActivateAction"/>.</summary>
    public string? Action { get; }

    /// <summary>The <c>platform_data</c> dictionary (may hold <c>activation-token</c> for focus requests).</summary>
    public IReadOnlyDictionary<string, DBusValue> PlatformData { get; }

    /// <summary>
    /// What lets the window system accept a focus request for this launch: the <c>activation-token</c> (Wayland, <c>xdg_activation_v1</c>) or else the
    /// <c>desktop-startup-id</c> (X11 startup notification) the second launch forwarded, or null when it had neither. Pass it to <see cref="Window.Activate"/>.
    /// </summary>
    public string? ActivationToken =>
        PlatformData.TryGetValue("activation-token", out var t) && t.Signature == "s" && t.GetString() is { Length: > 0 } token ? token
        : PlatformData.TryGetValue("desktop-startup-id", out var id) && id.Signature == "s" && id.GetString() is { Length: > 0 } startup ? startup
        : null;
}

/// <summary>
/// Makes one running copy of an app per session. The first launch owns the well-known bus name equal to the app id and exports the
/// <c>org.freedesktop.Application</c> interface; a later launch calls that interface on the first and reports it is not primary, so it
/// can exit.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string Interface = "org.freedesktop.Application";
    private const string ArgumentsKey = "oneplatform.arguments";

    private readonly DBusConnection? _connection;
    private readonly string? _path;
    private readonly string? _appId;

    private SingleInstance(bool primary, DBusConnection? connection, string? path, string? appId)
    {
        _appId = appId;
        IsPrimary = primary;
        _connection = connection;
        _path = path;
    }

    /// <summary>True in the first instance. False means the arguments were handed to the running instance and this process should exit.</summary>
    public bool IsPrimary { get; }

    /// <summary>The object path for an app id: dots become slashes, dashes underscores (Desktop Entry Specification).</summary>
    public static string ObjectPathFor(string appId) => "/" + appId.Replace('.', '/').Replace('-', '_');

    /// <summary>
    /// Claims <paramref name="appId"/> or hands <paramref name="arguments"/> to whoever holds it. Blocks briefly; call it at startup.
    /// <paramref name="onActivated"/> runs through the connection's dispatcher.
    /// </summary>
    /// <param name="connection">The session bus connection.</param>
    /// <param name="appId">Reverse-DNS application id, a valid bus name (e.g. <c>org.example.Notes</c>).</param>
    /// <param name="arguments">This launch's command-line arguments, forwarded when another instance is running.</param>
    /// <param name="onActivated">Called in the primary instance for each later launch.</param>
    /// <exception cref="ArgumentException"><paramref name="appId"/> is not a valid bus name.</exception>
    /// <exception cref="DBusException">The bus refused the request or the hand-off failed.</exception>
    public static SingleInstance Acquire(DBusConnection connection, string appId, IReadOnlyList<string> arguments, Action<ActivationRequest> onActivated) =>
        Acquire(connection, appId, arguments, onActivated, null);

    /// <summary>
    /// Like <see cref="Acquire(DBusConnection, string, IReadOnlyList{string}, Action{ActivationRequest})"/>, with the activation token or startup id to forward
    /// given by the caller. The default reads <c>XDG_ACTIVATION_TOKEN</c>, then <c>DESKTOP_STARTUP_ID</c>, which a launcher sets for the program it starts.
    /// </summary>
    /// <param name="connection">The session bus connection.</param>
    /// <param name="appId">Reverse-DNS application id, a valid bus name.</param>
    /// <param name="arguments">This launch's command-line arguments.</param>
    /// <param name="onActivated">Called in the primary instance for each later launch.</param>
    /// <param name="activationToken">The token to forward, or null to read it from the environment.</param>
    /// <exception cref="ArgumentException"><paramref name="appId"/> is not a valid bus name.</exception>
    /// <exception cref="DBusException">The bus refused the request or the hand-off failed.</exception>
    public static SingleInstance Acquire(DBusConnection connection, string appId, IReadOnlyList<string> arguments, Action<ActivationRequest> onActivated, string? activationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(onActivated);
        if (appId.Contains(':', StringComparison.Ordinal) || !IsBusName(appId))
        {
            throw new ArgumentException("'" + appId + "' is not a valid application id (a reverse-DNS bus name).", nameof(appId));
        }

        var path = ObjectPathFor(appId);
        // Export before taking the name so a call that arrives right after the name appears is never refused.
        connection.Export(path, new AppHandler(onActivated));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var r = connection.RequestName(appId, DBusRequestNameOptions.DoNotQueue);
            if (r is DBusRequestNameResult.PrimaryOwner or DBusRequestNameResult.AlreadyOwner)
            {
                return new SingleInstance(true, connection, path, appId);
            }

            connection.Unexport(path);
            try
            {
                Forward(connection, appId, path, arguments, activationToken);
                return new SingleInstance(false, null, null, null);
            }
            catch (DBusErrorException e) when (e.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner")
            {
                // The owner exited between our request and the call: try to become the owner ourselves.
                connection.Export(path, new AppHandler(onActivated));
            }
        }

        throw new DBusException("Could not become or reach the single instance of " + appId + ".");
    }

    /// <summary>Releases the name (primary instance) so another launch can take over.</summary>
    public void Dispose()
    {
        if (IsPrimary && _connection is not null && _path is not null)
        {
            _connection.Unexport(_path);
            try
            {
                _connection.ReleaseNameOnAnyThread(_appId!);
            }
            catch (DBusException)
            {
            }
        }
    }

    private static bool IsBusName(string s) => s.Length <= 255 && s.Split('.').Length >= 2 && s.Split('.').All(p => p.Length > 0 && !char.IsAsciiDigit(p[0]) && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));

    private static void Forward(DBusConnection c, string appId, string path, IReadOnlyList<string> arguments, string? activationToken)
    {
        var data = new List<KeyValuePair<string, DBusValue>> { new(ArgumentsKey, DBusValue.FromStrings(arguments)) };
        // Desktop Entry Specification, D-Bus activation: platform_data carries "activation-token" (Wayland) and "desktop-startup-id" (X11),
        // each taken from the launch environment. An explicit token is offered under both names; the receiver uses the one its window system knows.
        var token = activationToken ?? Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN");
        var startupId = activationToken ?? Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID");
        if (!string.IsNullOrEmpty(token))
        {
            data.Add(new("activation-token", DBusValue.FromString(token)));
        }

        if (!string.IsNullOrEmpty(startupId))
        {
            data.Add(new("desktop-startup-id", DBusValue.FromString(startupId)));
        }

        var uris = arguments.Where(a => a.Contains("://", StringComparison.Ordinal)).ToArray();
        if (uris.Length > 0)
        {
            c.Call(appId, path, Interface, "Open", DBusValue.FromStrings(uris), DBusValue.FromOptions(data));
        }
        else
        {
            c.Call(appId, path, Interface, "Activate", DBusValue.FromOptions(data));
        }
    }

    private sealed class AppHandler : DBusInterfaceHandler
    {
        private readonly Action<ActivationRequest> _onActivated;

        public AppHandler(Action<ActivationRequest> onActivated) : base(Interface)
        {
            _onActivated = onActivated;
        }

        public override string IntrospectionXml =>
            "<interface name=\"org.freedesktop.Application\">"
            + "<method name=\"Activate\"><arg type=\"a{sv}\" name=\"platform_data\" direction=\"in\"/></method>"
            + "<method name=\"Open\"><arg type=\"as\" name=\"uris\" direction=\"in\"/><arg type=\"a{sv}\" name=\"platform_data\" direction=\"in\"/></method>"
            + "<method name=\"ActivateAction\"><arg type=\"s\" name=\"action_name\" direction=\"in\"/><arg type=\"av\" name=\"parameter\" direction=\"in\"/><arg type=\"a{sv}\" name=\"platform_data\" direction=\"in\"/></method>"
            + "</interface>";

        public override DBusValue[]? HandleMethodCall(DBusMessage message)
        {
            var b = message.Body;
            switch (message.Member)
            {
                case "Activate" when message.BodySignature == "a{sv}":
                    Raise(ActivationKind.Activate, Array.Empty<string>(), null, b[0]);
                    return Array.Empty<DBusValue>();
                case "Open" when message.BodySignature == "asa{sv}":
                    Raise(ActivationKind.Open, b[0].GetStrings(), null, b[1]);
                    return Array.Empty<DBusValue>();
                case "ActivateAction" when message.BodySignature == "sava{sv}":
                    Raise(ActivationKind.ActivateAction, Array.Empty<string>(), b[0].GetString(), b[2]);
                    return Array.Empty<DBusValue>();
                case "Activate" or "Open" or "ActivateAction":
                    throw new DBusErrorException("org.freedesktop.DBus.Error.InvalidArgs", "Unexpected arguments '" + message.BodySignature + "'.");
                default:
                    return null;
            }
        }

        private void Raise(ActivationKind kind, IReadOnlyList<string> uris, string? action, DBusValue platformData)
        {
            var data = platformData.GetOptions();
            IReadOnlyList<string> args = data.TryGetValue(ArgumentsKey, out var a) && a.Signature == "as" ? a.GetStrings() : Array.Empty<string>();
            _onActivated(new ActivationRequest(kind, uris, args, action, data));
        }
    }
}
