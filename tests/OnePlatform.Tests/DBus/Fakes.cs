using OnePlatform.DBus;

namespace OnePlatform.Tests.DBus;

/// <summary>A handler whose methods and properties are delegates, for the fake services the tests talk to.</summary>
internal sealed class FakeInterface : DBusInterfaceHandler
{
    private readonly Func<DBusMessage, DBusValue[]?> _call;
    private readonly Dictionary<string, DBusValue> _props;

    public FakeInterface(string name, Func<DBusMessage, DBusValue[]?> call, Dictionary<string, DBusValue>? props = null) : base(name)
    {
        _call = call;
        _props = props ?? new Dictionary<string, DBusValue>();
    }

    public override DBusValue[]? HandleMethodCall(DBusMessage message) => _call(message);

    public override DBusValue? GetProperty(string name) => _props.GetValueOrDefault(name);

    public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() => _props;
}

/// <summary>
/// A stand-in for xdg-desktop-portal, written from the portal documentation. Each portal interface can be switched on or off, and
/// request-style methods answer through a <c>Response</c> signal on the request path, optionally before the method returns.
/// </summary>
internal sealed class FakePortal : IDisposable
{
    public const string Service = "org.freedesktop.portal.Desktop";
    public const string Path = "/org/freedesktop/portal/desktop";

    /// <summary>The name a portal backend takes on the bus (portal backend documentation); the frontend is only worth calling while one exists.</summary>
    public const string BackendName = "org.freedesktop.impl.portal.desktop.fake";

    private readonly DBusConnection _c;
    private readonly Dictionary<string, List<Func<DBusMessage, DBusValue[]?>>> _handlers = new();

    public FakePortal(DBusConnection connection, bool withBackend = true)
    {
        _c = connection;
        _c.RequestName(Service);
        if (withBackend)
        {
            _c.RequestName(BackendName);
        }
    }

    /// <summary>When true, requests are acknowledged but never answered (to test cancellation).</summary>
    public bool Hold { get; set; }

    /// <summary>Response code and results to send next.</summary>
    public uint ResponseCode { get; set; }

    public Dictionary<string, DBusValue> Results { get; set; } = new();

    public List<DBusMessage> Calls { get; } = new();

    public List<string> ClosedRequests { get; } = new();

    public ManualResetEventSlim Closed { get; } = new();

    public void Add(string iface, Func<DBusMessage, DBusValue[]?> call)
    {
        if (!_handlers.TryGetValue(iface, out var list))
        {
            _handlers[iface] = list = new List<Func<DBusMessage, DBusValue[]?>>();
            _c.Export(Path, new FakeInterface(iface, m =>
            {
                lock (Calls)
                {
                    Calls.Add(m);
                }

                return list.Select(h => h(m)).FirstOrDefault(r => r is not null);
            }, new Dictionary<string, DBusValue> { ["version"] = DBusValue.FromUInt32(1) }));
        }

        list.Add(call);
    }

    /// <summary>A request method: finds the handle_token in the options argument, answers, and returns the request handle.</summary>
    public void AddRequest(string iface, string method, Func<DBusMessage, Dictionary<string, DBusValue>> results)
    {
        Add(iface, m =>
        {
            if (m.Member != method)
            {
                return null;
            }

            var options = m.Body[^1].GetOptions();
            var token = options["handle_token"].GetString();
            var handle = Path + "/request/" + m.Sender![1..].Replace('.', '_') + "/" + token;
            _c.Export(handle, new FakeInterface("org.freedesktop.portal.Request", r =>
            {
                if (r.Member == "Close")
                {
                    ClosedRequests.Add(handle);
                    Closed.Set();
                    return Array.Empty<DBusValue>();
                }

                return null;
            }));
            if (!Hold)
            {
                var res = results(m);
                _c.EmitSignal(handle, "org.freedesktop.portal.Request", "Response", DBusValue.FromUInt32(ResponseCode),
                    DBusValue.FromOptions(ResponseCode == 0 ? res : new Dictionary<string, DBusValue>()));
            }

            return new[] { DBusValue.FromObjectPath(handle) };
        });
    }

    public void EmitSignal(string iface, string member, params DBusValue[] body) => _c.EmitSignal(Path, iface, member, body);

    public void Dispose() => _c.ReleaseName(Service);
}
