using System.Collections.Concurrent;
using OnePlatform.DBus;

namespace OnePlatform.Tests.DBus;

public sealed class ConnectionTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public ConnectionTests(PrivateBus bus)
    {
        _bus = bus;
    }

    /// <summary>A handler built from a delegate, for exporting small test objects.</summary>
    internal sealed class Echo : DBusInterfaceHandler
    {
        public Echo(string iface) : base(iface)
        {
        }

        public string Name { get; set; } = "initial";

        public override string IntrospectionXml => "<interface name=\"" + InterfaceName + "\"><method name=\"Echo\"/><property name=\"Name\" type=\"s\" access=\"readwrite\"/></interface>";

        public override DBusValue[]? HandleMethodCall(DBusMessage message) => message.Member switch
        {
            "Echo" => message.Body.ToArray(),
            "Fail" => throw new DBusErrorException("org.example.Error.Nope", "refused"),
            "Crash" => throw new InvalidOperationException("boom"),
            _ => null,
        };

        public override DBusValue? GetProperty(string name) => name == "Name" ? DBusValue.FromString(Name) : null;

        public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() => new Dictionary<string, DBusValue> { ["Name"] = DBusValue.FromString(Name) };

        public override bool SetProperty(string name, DBusValue value)
        {
            if (name != "Name")
            {
                return false;
            }

            Name = value.GetString();
            return true;
        }
    }

    [Fact]
    public void AuthenticatesAndGetsAUniqueName()
    {
        using var c = _bus.Connect();
        Assert.StartsWith(":1.", c.UniqueName);
        Assert.True(c.NameHasOwner("org.freedesktop.DBus"));
    }

    [Fact]
    public void ConnectingToNothingIsATypedFailure()
    {
        var path = Path.Combine(Path.GetTempPath(), "oneplatform-no-bus-" + Guid.NewGuid().ToString("N"));
        var e = Assert.Throws<DBusException>(() => DBusConnection.Connect("unix:path=" + path));
        Assert.Contains("Could not connect to the bus", e.Message);
        Assert.Throws<DBusException>(() => DBusConnection.Connect("tcp:host=localhost,port=1"));
    }

    [Fact]
    public void AddressesAreParsed()
    {
        Assert.Equal(new[] { "/run/user/1/bus", "\0name" }, DBusNative.UnixEndpoints("unix:path=/run/user/1/bus,guid=abc;unix:abstract=name;tcp:host=x"));
        Assert.Equal(new[] { "/a b" }, DBusNative.UnixEndpoints("unix:path=/a%20b"));
    }

    [Fact]
    public void ACallReturnsAndAnErrorThrows()
    {
        using var server = _bus.Connect();
        using var client = _bus.Connect();
        server.Export("/echo", new Echo("org.example.Echo"));
        var reply = client.Call(server.UniqueName, "/echo", "org.example.Echo", "Echo", DBusValue.FromString("hi"), DBusValue.FromInt32(5));
        Assert.Equal("si", reply.BodySignature);
        Assert.Equal("hi", reply.Body[0].GetString());

        var e = Assert.Throws<DBusErrorException>(() => client.Call(server.UniqueName, "/echo", "org.example.Echo", "Fail"));
        Assert.Equal("org.example.Error.Nope", e.ErrorName);
        Assert.Equal("refused", e.ErrorText);

        Assert.Equal("org.freedesktop.DBus.Error.UnknownMethod",
            Assert.Throws<DBusErrorException>(() => client.Call(server.UniqueName, "/echo", "org.example.Echo", "Missing")).ErrorName);
        Assert.Equal("org.freedesktop.DBus.Error.UnknownObject",
            Assert.Throws<DBusErrorException>(() => client.Call(server.UniqueName, "/nothing", "org.example.Echo", "Echo")).ErrorName);
        Assert.Equal("org.freedesktop.DBus.Error.ServiceUnknown",
            Assert.Throws<DBusErrorException>(() => client.Call("org.example.Absent", "/", "org.example.Echo", "Echo")).ErrorName);

        var failures = new ConcurrentQueue<Exception>();
        server.HandlerFailed += failures.Enqueue;
        Assert.Equal("org.freedesktop.DBus.Error.Failed",
            Assert.Throws<DBusErrorException>(() => client.Call(server.UniqueName, "/echo", "org.example.Echo", "Crash")).ErrorName);
        Assert.Single(failures);
    }

    [Fact]
    public async Task AsyncCallsCompleteAndCancel()
    {
        using var server = _bus.Connect();
        using var client = _bus.Connect();
        server.Export("/echo", new Echo("org.example.Echo"));
        var r = await client.CallAsync(server.UniqueName, "/echo", "org.example.Echo", "Echo", DBusValue.FromUInt64(9));
        Assert.Equal(9ul, r.Body[0].GetUInt64());

        using var cts = new CancellationTokenSource();
        // Nobody answers a call to a method that never replies: org.freedesktop.DBus.Peer on an unexported but owned name times out via the token.
        var silent = _bus.Connect();
        var never = new TaskCompletionSource();
        silent.Export("/slow", new Blocking(never));
        var pending = client.CallAsync(DBusMessage.MethodCall(silent.UniqueName, "/slow", "org.example.Slow", "Wait"), cancellation: cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        never.SetResult();
    }

    private sealed class Blocking : DBusInterfaceHandler
    {
        private readonly TaskCompletionSource _gate;

        public Blocking(TaskCompletionSource gate) : base("org.example.Slow")
        {
            _gate = gate;
        }

        public override DBusValue[]? HandleMethodCall(DBusMessage message)
        {
            _gate.Task.Wait(TimeSpan.FromSeconds(10));
            return Array.Empty<DBusValue>();
        }
    }

    [Fact]
    public void SignalsReachMatchingSubscribersOnly()
    {
        using var emitter = _bus.Connect();
        using var listener = _bus.Connect();
        var got = new BlockingCollection<DBusMessage>();
        var other = new BlockingCollection<DBusMessage>();
        using var a = listener.Subscribe(new DBusMatchRule { Interface = "org.example.S", Member = "Ping", Path = "/e" }, got.Add);
        using var b = listener.Subscribe(new DBusMatchRule { Interface = "org.example.S", Member = "Other" }, other.Add);

        emitter.EmitSignal("/e", "org.example.S", "Other", DBusValue.FromString("no"));
        emitter.EmitSignal("/x", "org.example.S", "Ping", DBusValue.FromString("wrong path"));
        emitter.EmitSignal("/e", "org.example.S", "Ping", DBusValue.FromString("yes"), DBusValue.FromInt32(2));

        Assert.True(got.TryTake(out var m, 5000));
        Assert.Equal("yes", m!.Body[0].GetString());
        Assert.Equal(emitter.UniqueName, m.Sender);
        Assert.True(other.TryTake(out var o, 5000));
        Assert.Equal("no", o!.Body[0].GetString());
        Assert.Empty(got);

        // After unsubscribing nothing more arrives.
        a.Dispose();
        emitter.EmitSignal("/e", "org.example.S", "Ping");
        emitter.EmitSignal("/e", "org.example.S", "Other");
        Assert.True(other.TryTake(out _, 5000));
        Assert.Empty(got);
    }

    [Fact]
    public void MatchRulesRenderAndFilter()
    {
        var rule = new DBusMatchRule { Interface = "a.b", Member = "M'x", PathNamespace = "/p", Arg0 = "q" };
        Assert.Equal("type='signal',interface='a.b',member='M'\\''x',path_namespace='/p',arg0='q'", rule.ToString());
        var m = DBusMessage.Signal("/p/child", "a.b", "M'x", DBusValue.FromString("q"));
        Assert.True(rule.Matches(m));
        Assert.False(rule.Matches(DBusMessage.Signal("/pp", "a.b", "M'x", DBusValue.FromString("q"))));
        Assert.False(rule.Matches(DBusMessage.Signal("/p/c", "a.b", "M'x", DBusValue.FromString("r"))));
    }

    [Fact]
    public async Task HandlersRunThroughTheDispatcher()
    {
        var queue = new BlockingCollection<Action>();
        var loop = new Thread(() =>
        {
            foreach (var a in queue.GetConsumingEnumerable())
            {
                a();
            }
        }) { IsBackground = true };
        loop.Start();
        using var listener = _bus.Connect(queue.Add);
        using var emitter = _bus.Connect();
        var threads = new BlockingCollection<int>();
        using var sub = listener.Subscribe(new DBusMatchRule { Interface = "org.example.D" }, _ => threads.Add(Environment.CurrentManagedThreadId));
        emitter.EmitSignal("/", "org.example.D", "Hit");
        Assert.True(threads.TryTake(out var id, 5000));
        Assert.Equal(loop.ManagedThreadId, id);

        // An exported method is also served on the loop, and a blocking Call from the loop thread does not deadlock.
        var onLoop = new TaskCompletionSource<string>();
        queue.Add(() =>
        {
            try
            {
                onLoop.SetResult(listener.Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId").Body[0].GetString());
            }
            catch (Exception e)
            {
                onLoop.SetException(e);
            }
        });
        Assert.NotEmpty(await onLoop.Task);
        queue.CompleteAdding();
    }

    [Fact]
    public void PropertiesIntrospectAndPeerAreServed()
    {
        using var server = _bus.Connect();
        using var client = _bus.Connect();
        var echo = new Echo("org.example.Echo");
        server.Export("/obj/one", echo);
        var dest = server.UniqueName;
        const string Props = "org.freedesktop.DBus.Properties";

        Assert.Equal("initial", client.Call(dest, "/obj/one", Props, "Get", DBusValue.FromString("org.example.Echo"), DBusValue.FromString("Name")).Body[0].GetVariant().GetString());
        client.Call(dest, "/obj/one", Props, "Set", DBusValue.FromString("org.example.Echo"), DBusValue.FromString("Name"), DBusValue.FromVariant(DBusValue.FromString("changed")));
        Assert.Equal("changed", echo.Name);
        var all = client.Call(dest, "/obj/one", Props, "GetAll", DBusValue.FromString("org.example.Echo")).Body[0].GetOptions();
        Assert.Equal("changed", all["Name"].GetString());
        Assert.Equal("org.freedesktop.DBus.Error.UnknownProperty",
            Assert.Throws<DBusErrorException>(() => client.Call(dest, "/obj/one", Props, "Get", DBusValue.FromString("org.example.Echo"), DBusValue.FromString("Nope"))).ErrorName);
        Assert.Equal("org.freedesktop.DBus.Error.UnknownInterface",
            Assert.Throws<DBusErrorException>(() => client.Call(dest, "/obj/one", Props, "GetAll", DBusValue.FromString("org.example.Other"))).ErrorName);
        Assert.Equal("org.freedesktop.DBus.Error.PropertyReadOnly",
            Assert.Throws<DBusErrorException>(() => client.Call(dest, "/obj/one", Props, "Set", DBusValue.FromString("org.example.Echo"), DBusValue.FromString("Other"), DBusValue.FromVariant(DBusValue.FromInt32(1)))).ErrorName);

        var xml = client.Call(dest, "/obj/one", "org.freedesktop.DBus.Introspectable", "Introspect").Body[0].GetString();
        Assert.Contains("<interface name=\"org.example.Echo\">", xml);
        Assert.Contains("org.freedesktop.DBus.Properties", xml);
        var parent = client.Call(dest, "/obj", "org.freedesktop.DBus.Introspectable", "Introspect").Body[0].GetString();
        Assert.Contains("<node name=\"one\"/>", parent);
        var root = client.Call(dest, "/", "org.freedesktop.DBus.Introspectable", "Introspect").Body[0].GetString();
        Assert.Contains("<node name=\"obj\"/>", root);

        client.Call(dest, "/obj/one", "org.freedesktop.DBus.Peer", "Ping");
        Assert.NotEmpty(client.Call(dest, "/obj/one", "org.freedesktop.DBus.Peer", "GetMachineId").Body[0].GetString());

        // PropertiesChanged goes out as a signal.
        var changed = new BlockingCollection<DBusMessage>();
        using var sub = client.Subscribe(new DBusMatchRule { Interface = Props, Member = "PropertiesChanged", Path = "/obj/one" }, changed.Add);
        server.EmitPropertiesChanged("/obj/one", "org.example.Echo", new[] { KeyValuePair.Create("Name", DBusValue.FromString("n2")) });
        Assert.True(changed.TryTake(out var pc, 5000));
        Assert.Equal("sa{sv}as", pc!.BodySignature);
    }

    [Fact]
    public void NameOwnership()
    {
        using var a = _bus.Connect();
        using var b = _bus.Connect();
        Assert.Equal(DBusRequestNameResult.PrimaryOwner, a.RequestName("org.example.Owned"));
        Assert.Equal(DBusRequestNameResult.AlreadyOwner, a.RequestName("org.example.Owned"));
        Assert.Equal(DBusRequestNameResult.Exists, b.RequestName("org.example.Owned", DBusRequestNameOptions.DoNotQueue));
        Assert.Equal(DBusRequestNameResult.InQueue, b.RequestName("org.example.Owned", DBusRequestNameOptions.None));
        a.ReleaseName("org.example.Owned");
        Assert.True(b.NameHasOwner("org.example.Owned"));
    }

    [Fact]
    public void DisposingFromAHandlerDoesNotWaitForItsOwnThread()
    {
        using var emitter = _bus.Connect();
        var listener = _bus.Connect();
        var took = new BlockingCollection<TimeSpan>();
        listener.Subscribe(new DBusMatchRule { Interface = "org.example.Bye", Member = "Now" }, _ =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            listener.Dispose();
            took.Add(watch.Elapsed);
        });

        emitter.EmitSignal("/e", "org.example.Bye", "Now");

        Assert.True(took.TryTake(out var elapsed, 10000, TestContext.Current.CancellationToken));
        Assert.True(elapsed < TimeSpan.FromSeconds(1.5), elapsed.ToString());
    }

    [Fact]
    public void ClosingFailsPendingCallsAndRaisesClosed()
    {
        using var c = _bus.Connect();
        var closed = new ManualResetEventSlim();
        c.Closed += _ => closed.Set();
        c.Dispose();
        Assert.True(closed.Wait(5000));
        Assert.Throws<DBusException>(() => c.Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId"));
    }
}
