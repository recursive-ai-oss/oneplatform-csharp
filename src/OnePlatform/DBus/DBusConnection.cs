using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.DBus;

/// <summary>Bus addresses (specification, "Server Addresses") and the user id SASL EXTERNAL authenticates with.</summary>
internal static partial class DBusNative
{
    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();

    public static string UserId() => GetUid().ToString(CultureInfo.InvariantCulture);

    /// <summary>Splits an address list into the unix socket paths it names; other transports are ignored.</summary>
    public static List<string> UnixEndpoints(string address)
    {
        var result = new List<string>();
        foreach (var entry in address.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || entry[..colon] != "unix")
            {
                continue;
            }

            string? path = null;
            string? abstractName = null;
            foreach (var kv in entry[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = kv.IndexOf('=', StringComparison.Ordinal);
                if (eq < 0)
                {
                    continue;
                }

                var value = Unescape(kv[(eq + 1)..]);
                switch (kv[..eq])
                {
                    case "path": path = value; break;
                    case "abstract": abstractName = value; break;
                }
            }

            if (path is not null)
            {
                result.Add(path);
            }
            else if (abstractName is not null)
            {
                result.Add("\0" + abstractName);
            }
        }

        return result;
    }

    private static string Unescape(string s)
    {
        if (!s.Contains('%', StringComparison.Ordinal))
        {
            return s;
        }

        var bytes = new List<byte>();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length + 0 && byte.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(s[i].ToString()));
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}

/// <summary>
/// A connection to a message bus. One thread blocks reading the socket (no polling); replies, signals and incoming calls are delivered
/// through <see cref="Dispatcher"/>, so an app can run its handlers on its UI thread. Sending is safe from any thread.
/// </summary>
public sealed class DBusConnection : IDisposable
{
    private const string BusName = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(25);

    private readonly Socket _socket;
    private readonly object _sendLock = new();
    private readonly object _lock = new();
    private readonly Dictionary<uint, Pending> _pending = new();
    private readonly List<Subscription> _subs = new();
    private readonly Dictionary<string, List<DBusInterfaceHandler>> _objects = new(StringComparer.Ordinal);
    private Thread? _reader;
    private uint _serial;
    private bool _closed;
    private volatile bool _disposed;

    private readonly Queue<SafeFileHandle> _receivedFds = new();

    private DBusConnection(Socket socket, bool unixFds, string address)
    {
        _socket = socket;
        SupportsUnixFds = unixFds;
        Address = address;
    }

    /// <summary>The bus address this connection was made to.</summary>
    public string Address { get; }

    /// <summary>
    /// True when the bus agreed to carry file descriptors (see <see cref="ConnectWithUnixFds"/>). Only then may a message hold
    /// <see cref="DBusMessage.UnixFds"/>, and received messages bring theirs.
    /// </summary>
    public bool SupportsUnixFds { get; }

    /// <summary>
    /// Where handlers run: signal handlers, incoming method calls and the completion of <see cref="CallAsync(DBusMessage, TimeSpan?, CancellationToken)"/> tasks are passed to this
    /// delegate, which should queue them on the app's thread. When null they run on the connection's reader thread. Set it before
    /// subscribing or exporting. Blocking <see cref="Call(DBusMessage, TimeSpan?)"/> never goes through it, so it is safe to call from the dispatcher's own thread.
    /// </summary>
    public Action<Action>? Dispatcher { get; set; }

    /// <summary>The unique name the bus assigned (e.g. <c>:1.42</c>).</summary>
    public string UniqueName { get; private set; } = "";

    /// <summary>
    /// The application id to declare to the desktop portal (<c>org.freedesktop.host.portal.Registry</c>) before the first portal call
    /// made through this connection by <c>FileChooserPortal</c>, <c>ScreenshotPortal</c>, <c>GlobalShortcutsSession</c> or
    /// <c>NotificationService</c>. Set it once, right after connecting, to a reverse-DNS id such as <c>com.example.App</c>; null (the
    /// default) leaves the portal to identify the app from how it was launched. See <see cref="PortalRegistration"/> for the outcome.
    /// </summary>
    /// <remarks>Thread-safe to set before the first portal call; changes after it have no effect.</remarks>
    public string? PortalAppId { get; set; }

    /// <summary>
    /// When true, and <see cref="PortalAppId"/> is set, a launcher entry for the id is written before registering if no
    /// <c>applications/&lt;id&gt;.desktop</c> exists in the user's or the system's data directories. The portal refuses an id it cannot
    /// match to such a file ("App info not found"), so a program started directly (an AppImage that was never installed, a build
    /// output) needs one. The entry is written to <c>$XDG_DATA_HOME/applications</c> (default <c>~/.local/share/applications</c>), is
    /// hidden from application menus (<c>NoDisplay=true</c>), names the running program in <c>Exec</c> and is never overwritten or
    /// removed. Default false: nothing is written to the user's files unless the app asks.
    /// </summary>
    public bool PortalCreateDesktopEntry { get; set; }

    /// <summary>The name written into the entry made by <see cref="PortalCreateDesktopEntry"/>, which a desktop may show when it asks the user about the app (the shortcut dialog, notification settings). Defaults to the app id.</summary>
    public string? PortalAppName { get; set; }

    /// <summary>What happened to the registration of <see cref="PortalAppId"/>; <see cref="PortalRegistrationState.NotRequested"/> until the first portal call.</summary>
    public PortalRegistrationResult PortalRegistration { get; internal set; } = new(PortalRegistrationState.NotRequested, "");

    internal Task? PortalRegistrationTask;

    /// <summary>Set when a portal call went unanswered; later portal calls on this connection fail at once until <see cref="PortalDeadUntil"/> (Environment.TickCount64).</summary>
    internal DBusServiceUnavailableException? PortalDead;

    internal long PortalDeadUntil;

    /// <summary>Bounds for the first portal exchange and for a request method's handle reply; tests shorten them.</summary>
    internal TimeSpan PortalProbeTimeout = TimeSpan.FromSeconds(5), PortalHandleTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Raised once, from the reader thread, when the connection ends. The argument is null after <see cref="Dispose"/>.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>Raised when a signal handler or exported method throws something other than <see cref="DBusErrorException"/>.</summary>
    public event Action<Exception>? HandlerFailed;

    /// <summary>Connects to the session bus named by <c>DBUS_SESSION_BUS_ADDRESS</c>.</summary>
    /// <exception cref="DBusException">The variable is unset or no listed address accepts the connection.</exception>
    public static DBusConnection ConnectSession(Action<Action>? dispatcher = null) => ConnectSession(dispatcher, false);

    /// <summary>Like <see cref="ConnectSession(Action{Action}?)"/>, negotiating file descriptor passing (specification, "Authentication Protocol", NEGOTIATE_UNIX_FD).</summary>
    /// <exception cref="DBusException">As for <see cref="ConnectSession(Action{Action}?)"/>, or the bus does not pass descriptors.</exception>
    public static DBusConnection ConnectSessionWithUnixFds(Action<Action>? dispatcher = null) => ConnectSession(dispatcher, true);

    private static DBusConnection ConnectSession(Action<Action>? dispatcher, bool unixFds)
    {
        var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrEmpty(address))
        {
            throw new DBusException("No session bus: DBUS_SESSION_BUS_ADDRESS is not set.");
        }

        return Connect(address, dispatcher, unixFds);
    }

    /// <summary>Connects to a bus address (<c>unix:path=…</c> or <c>unix:abstract=…</c>, possibly a ';' list), authenticates and says Hello.</summary>
    /// <exception cref="DBusException">No address could be reached, authentication was refused or Hello failed.</exception>
    public static DBusConnection Connect(string address, Action<Action>? dispatcher = null) => Connect(address, dispatcher, false);

    /// <summary>
    /// Like <see cref="Connect(string, Action{Action}?)"/>, negotiating file descriptor passing. A connection that does not need
    /// descriptors should not ask: a peer may then send some the program never reads.
    /// </summary>
    /// <exception cref="DBusException">As for <see cref="Connect(string, Action{Action}?)"/>, or the bus does not pass descriptors (always the case off Linux).</exception>
    public static DBusConnection ConnectWithUnixFds(string address, Action<Action>? dispatcher = null) => Connect(address, dispatcher, true);

    private static DBusConnection Connect(string address, Action<Action>? dispatcher, bool unixFds)
    {
        ArgumentNullException.ThrowIfNull(address);
        var endpoints = DBusNative.UnixEndpoints(address);
        if (endpoints.Count == 0)
        {
            throw new DBusException("Bus address '" + address + "' has no unix:path or unix:abstract transport.");
        }

        Exception? last = null;
        foreach (var ep in endpoints)
        {
            Socket? s = null;
            try
            {
                s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                s.Connect(new UnixDomainSocketEndPoint(ep));
                Authenticate(s, unixFds);
                var c = new DBusConnection(s, unixFds, address) { Dispatcher = dispatcher };
                c.Start();
                return c;
            }
            catch (Exception e) when (e is SocketException or IOException or DBusException)
            {
                s?.Dispose();
                last = e;
            }
        }

        throw new DBusException("Could not connect to the bus at '" + address + "': " + last!.Message, last);
    }

    /// <summary>Sends a call and waits for the reply body. Must not be called from the reader thread (that is, from a handler when <see cref="Dispatcher"/> is null).</summary>
    /// <exception cref="DBusErrorException">The peer replied with an error.</exception>
    /// <exception cref="TimeoutException">No reply within <paramref name="timeout"/> (default 25 s).</exception>
    /// <exception cref="DBusException">The connection is closed.</exception>
    public DBusMessage Call(DBusMessage call, TimeSpan? timeout = null)
    {
        if (Thread.CurrentThread == _reader)
        {
            throw new InvalidOperationException("Blocking Call from the reader thread would deadlock; set Dispatcher or use CallAsync.");
        }

        var p = new Pending { Event = new ManualResetEventSlim(false) };
        var serial = Send(call, p);
        if (!p.Event.Wait(timeout ?? DefaultTimeout))
        {
            Forget(serial);
            throw new TimeoutException("No reply to " + Describe(call) + ".");
        }

        p.Event.Dispose();
        return Unwrap(p);
    }

    /// <summary>Convenience for <see cref="Call(DBusMessage, TimeSpan?)"/> building the message.</summary>
    public DBusMessage Call(string? destination, string path, string? iface, string member, params DBusValue[] body) =>
        Call(DBusMessage.MethodCall(destination, path, iface, member, body));

    /// <summary>Sends a call; the task completes through <see cref="Dispatcher"/> with the reply.</summary>
    /// <exception cref="DBusErrorException">(from the task) The peer replied with an error.</exception>
    public Task<DBusMessage> CallAsync(DBusMessage call, TimeSpan? timeout = null, CancellationToken cancellation = default)
    {
        // With no dispatcher the reader thread completes the task; continuations must not run on it, or they would block the reader.
        var p = new Pending
        {
            Tcs = new TaskCompletionSource<DBusMessage>(Dispatcher is null ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None),
        };
        uint serial;
        try
        {
            serial = Send(call, p);
        }
        catch (Exception e)
        {
            return Task.FromException<DBusMessage>(e);
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        cts.CancelAfter(timeout ?? DefaultTimeout);
        cts.Token.Register(() =>
        {
            if (Forget(serial))
            {
                var e = cancellation.IsCancellationRequested ? (Exception)new OperationCanceledException(cancellation) : new TimeoutException("No reply to " + Describe(call) + ".");
                Dispatch(() => p.Tcs.TrySetException(e));
            }
        });
        p.Tcs.Task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        return p.Tcs.Task;
    }

    /// <summary>Convenience for <see cref="CallAsync(DBusMessage, TimeSpan?, CancellationToken)"/> building the message.</summary>
    public Task<DBusMessage> CallAsync(string? destination, string path, string? iface, string member, params DBusValue[] body) =>
        CallAsync(DBusMessage.MethodCall(destination, path, iface, member, body));

    /// <summary>Sends a message that expects no reply (a signal, or a call with <see cref="DBusMessageOptions.NoReplyExpected"/>).</summary>
    public void Send(DBusMessage message) => Send(message, null);

    /// <summary>Emits a signal from an object this connection exports.</summary>
    public void EmitSignal(string path, string iface, string member, params DBusValue[] body) =>
        Send(DBusMessage.Signal(path, iface, member, body), null);

    /// <summary>Subscribes to signals: tells the bus (and waits for it) and runs <paramref name="handler"/> through <see cref="Dispatcher"/> for each match. Dispose the result to unsubscribe.</summary>
    public IDisposable Subscribe(DBusMatchRule rule, Action<DBusMessage> handler)
    {
        var sub = AddSubscription(rule, handler);
        try
        {
            Call(BusName, BusPath, BusName, "AddMatch", DBusValue.FromString(rule.ToString()));
        }
        catch
        {
            sub.Dispose();
            throw;
        }

        return sub;
    }

    /// <summary>Like <see cref="Subscribe"/> but awaitable, for use before the dispatcher thread is free to block.</summary>
    public async Task<IDisposable> SubscribeAsync(DBusMatchRule rule, Action<DBusMessage> handler)
    {
        var sub = AddSubscription(rule, handler);
        try
        {
            await CallAsync(BusName, BusPath, BusName, "AddMatch", DBusValue.FromString(rule.ToString())).ConfigureAwait(false);
        }
        catch
        {
            sub.Dispose();
            throw;
        }

        return sub;
    }

    /// <summary>Asks the bus for a well-known name.</summary>
    public DBusRequestNameResult RequestName(string name, DBusRequestNameOptions flags = DBusRequestNameOptions.DoNotQueue)
    {
        var r = Call(BusName, BusPath, BusName, "RequestName", DBusValue.FromString(name), DBusValue.FromUInt32((uint)flags));
        return (DBusRequestNameResult)r.Body[0].GetUInt32();
    }

    /// <summary>Gives up a well-known name this connection owns.</summary>
    public void ReleaseName(string name) => Call(BusName, BusPath, BusName, "ReleaseName", DBusValue.FromString(name));

    // For disposal, which may run in a handler on the reader thread, where a call that waits for its answer cannot.
    internal void ReleaseNameOnAnyThread(string name)
    {
        if (Thread.CurrentThread != _reader)
        {
            ReleaseName(name);
            return;
        }

        var release = DBusMessage.MethodCall(BusName, BusPath, BusName, "ReleaseName", DBusValue.FromString(name));
        release.Flags |= DBusMessageOptions.NoReplyExpected;
        Send(release);
    }

    /// <summary>True if some connection currently owns the name.</summary>
    public bool NameHasOwner(string name) => Call(BusName, BusPath, BusName, "NameHasOwner", DBusValue.FromString(name)).Body[0].GetBoolean();

    /// <summary>Exports an interface of an object. Several interfaces can share one path. Incoming calls reach it through <see cref="Dispatcher"/>.</summary>
    /// <exception cref="DBusProtocolException">The path is invalid.</exception>
    public void Export(string path, DBusInterfaceHandler handler)
    {
        if (!DBusText.IsValidPath(path))
        {
            throw new DBusProtocolException("Invalid object path '" + path + "'.");
        }

        lock (_lock)
        {
            if (!_objects.TryGetValue(path, out var list))
            {
                _objects[path] = list = new List<DBusInterfaceHandler>();
            }

            list.RemoveAll(h => h.InterfaceName == handler.InterfaceName);
            list.Add(handler);
        }
    }

    /// <summary>Removes every interface exported at the path.</summary>
    public void Unexport(string path)
    {
        lock (_lock)
        {
            _objects.Remove(path);
        }
    }

    /// <summary>Emits <c>org.freedesktop.DBus.Properties.PropertiesChanged</c> for an exported object.</summary>
    public void EmitPropertiesChanged(string path, string iface, IEnumerable<KeyValuePair<string, DBusValue>> changed, IEnumerable<string>? invalidated = null) =>
        EmitSignal(path, "org.freedesktop.DBus.Properties", "PropertiesChanged", DBusValue.FromString(iface), DBusValue.FromProperties(changed),
            DBusValue.FromStrings(invalidated ?? System.Array.Empty<string>()));

    /// <summary>Closes the socket; pending calls fail and <see cref="Closed"/> is raised with null.</summary>
    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }
        }

        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
        }

        _socket.Dispose();
        // A handler with no Dispatcher runs on the reader thread itself, which ends when the handler returns: waiting for it there would only stall.
        if (Thread.CurrentThread != _reader)
        {
            _reader?.Join(2000);
        }

        Fail(null);
    }

    private static void Authenticate(Socket s, bool unixFds)
    {
        s.Send(Encoding.ASCII.GetBytes("\0AUTH EXTERNAL " + Convert.ToHexString(Encoding.ASCII.GetBytes(DBusNative.UserId())).ToLowerInvariant() + "\r\n"));
        var line = ReadLine(s);
        if (!line.StartsWith("OK", StringComparison.Ordinal))
        {
            throw new DBusException("The bus refused EXTERNAL authentication: " + line);
        }

        if (unixFds)
        {
            if (!OperatingSystem.IsLinux())
            {
                throw new DBusException("Passing file descriptors over D-Bus is implemented for Linux only.");
            }

            s.Send(Encoding.ASCII.GetBytes("NEGOTIATE_UNIX_FD\r\n"));
            var answer = ReadLine(s);
            if (!answer.StartsWith("AGREE_UNIX_FD", StringComparison.Ordinal))
            {
                throw new DBusException("The bus does not pass file descriptors: " + answer);
            }
        }

        s.Send(Encoding.ASCII.GetBytes("BEGIN\r\n"));
    }

    private static string ReadLine(Socket s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (sb.Length < 4096)
        {
            if (s.Receive(one) != 1)
            {
                throw new DBusException("The bus closed the connection during authentication.");
            }

            if (one[0] == '\n')
            {
                return sb.ToString().TrimEnd('\r');
            }

            sb.Append((char)one[0]);
        }

        throw new DBusException("Authentication reply too long.");
    }

    private void Start()
    {
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "D-Bus reader" };
        _reader.Start();
        var hello = Call(BusName, BusPath, BusName, "Hello");
        UniqueName = hello.Body[0].GetString();
    }

    private Subscription AddSubscription(DBusMatchRule rule, Action<DBusMessage> handler)
    {
        var sub = new Subscription(this, rule, handler);
        lock (_lock)
        {
            _subs.Add(sub);
        }

        return sub;
    }

    private void RemoveSubscription(Subscription sub)
    {
        lock (_lock)
        {
            if (!_subs.Remove(sub) || _closed)
            {
                return;
            }
        }

        try
        {
            Send(new DBusMessage(DBusMessageType.MethodCall)
            {
                Destination = BusName,
                Path = BusPath,
                Interface = BusName,
                Member = "RemoveMatch",
                Flags = DBusMessageOptions.NoReplyExpected,
                Body = new[] { DBusValue.FromString(sub.Rule.ToString()) },
            });
        }
        catch (DBusException)
        {
        }
    }

    private uint Send(DBusMessage m, Pending? pending)
    {
        lock (_sendLock)
        {
            lock (_lock)
            {
                if (_closed)
                {
                    throw new DBusException("The D-Bus connection is closed.");
                }

                m.Serial = ++_serial == 0 ? ++_serial : _serial;
                if (pending is not null)
                {
                    _pending[m.Serial] = pending;
                }
            }

            try
            {
                if (m.UnixFds.Count > 0 && !SupportsUnixFds)
                {
                    throw new DBusException("The message carries file descriptors but this connection was not made with ConnectWithUnixFds.");
                }

                if (m.UnixFds.Count > DBusMessage.MaxUnixFds)
                {
                    throw new DBusProtocolException("A message carries at most " + DBusMessage.MaxUnixFds + " file descriptors.");
                }

                m.CheckFdIndexes();
                var bytes = m.Serialize();
                var sent = 0;
                if (m.UnixFds.Count > 0)
                {
                    // The descriptors ride with the first byte of the message (specification, "Message Format").
                    sent = SendWithFds(bytes, m.UnixFds);
                }

                while (sent < bytes.Length)
                {
                    sent += _socket.Send(bytes.AsSpan(sent));
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                Forget(m.Serial);
                throw new DBusException("Sending on the D-Bus connection failed: " + e.Message, e);
            }
            catch
            {
                Forget(m.Serial);
                throw;
            }

            return m.Serial;
        }
    }

    /// <summary>For tests: runs on the sending thread once a message with descriptors is ready, just before the system call.</summary>
    internal Action? BeforeSendMsg { get; set; }

    /// <summary>For tests: the socket's descriptor number.</summary>
    internal int SocketNumber => (int)_socket.Handle;

    private unsafe int SendWithFds(byte[] bytes, IReadOnlyList<SafeFileHandle> fds)
    {
        // cmsg(3): header (len, level, type), then the int array, the whole padded to a size_t boundary.
        var dataLen = fds.Count * sizeof(int);
        var space = (nuint)(16 + ((dataLen + 7) & ~7));
        var control = stackalloc byte[(int)space];
        new Span<byte>(control, (int)space).Clear();
        var hdr = (nuint*)control;
        hdr[0] = (nuint)(16 + dataLen);
        ((int*)control)[2] = Libc.SOL_SOCKET;
        ((int*)control)[3] = Libc.SCM_RIGHTS;
        var added = new List<SafeFileHandle>();
        try
        {
            var data = (int*)(control + 16);
            for (var i = 0; i < fds.Count; i++)
            {
                var h = fds[i];
                var ok = false;
                h.DangerousAddRef(ref ok);
                ObjectDisposedException.ThrowIf(!ok, h);
                added.Add(h);
                data[i] = (int)h.DangerousGetHandle();
            }

            fixed (byte* p = bytes)
            {
                var iov = new Libc.IoVec { Base = p, Length = (nuint)bytes.Length };
                var msg = new Libc.MsgHdr { Iov = &iov, IovLength = 1, Control = control, ControlLength = space };
                BeforeSendMsg?.Invoke();
                nint n;
                do
                {
                    n = Libc.SendMsg(_socket.SafeHandle, &msg, Libc.MSG_NOSIGNAL);
                }
                while (n < 0 && Marshal.GetLastPInvokeError() == 4); // EINTR
                if (n < 0)
                {
                    throw new SocketException(Marshal.GetLastPInvokeError());
                }

                return (int)n;
            }
        }
        finally
        {
            foreach (var h in added)
            {
                h.DangerousRelease();
            }
        }
    }

    private bool Forget(uint serial)
    {
        lock (_lock)
        {
            return _pending.Remove(serial);
        }
    }

    private static string Describe(DBusMessage m) => (m.Interface ?? "") + "." + m.Member + " on " + m.Destination;

    private static DBusMessage Unwrap(Pending p)
    {
        if (p.Failure is not null)
        {
            throw p.Failure;
        }

        var r = p.Reply!;
        if (r.Type == DBusMessageType.Error)
        {
            throw new DBusErrorException(r.ErrorName!, r.Body.Count > 0 && r.Body[0].Signature == "s" ? r.Body[0].GetString() : "");
        }

        return r;
    }

    private void Dispatch(Action action)
    {
        var d = Dispatcher;
        if (d is null)
        {
            action();
        }
        else
        {
            d(action);
        }
    }

    private void ReadLoop()
    {
        var head = new byte[16];
        try
        {
            while (true)
            {
                ReadExactly(head, 0, 16);
                var total = DBusMessage.FrameLength(head);
                var buf = new byte[total];
                head.CopyTo(buf, 0);
                ReadExactly(buf, 16, total - 16);
                var parsed = DBusMessage.Parse(buf);
                AttachFds(parsed);
                Handle(parsed);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException or DBusProtocolException)
        {
            Fail(_disposed ? null : e);
        }
    }

    private void AttachFds(DBusMessage m)
    {
        if (m.UnixFdCount == 0)
        {
            return;
        }

        var list = new List<SafeFileHandle>();
        lock (_receivedFds)
        {
            while (list.Count < m.UnixFdCount && _receivedFds.TryDequeue(out var h))
            {
                list.Add(h);
            }
        }

        if (list.Count < m.UnixFdCount)
        {
            foreach (var h in list)
            {
                h.Dispose();
            }

            throw new DBusProtocolException("A message announced " + m.UnixFdCount + " file descriptors but " + list.Count + " arrived.");
        }

        m.UnixFds = list;
    }

    private unsafe int Receive(byte[] buf, int offset, int count)
    {
        if (!SupportsUnixFds)
        {
            return _socket.Receive(buf, offset, count, SocketFlags.None);
        }

        // Room for more than one message's worth of descriptors; whatever arrives is queued for the message that claims it.
        const int Capacity = 64;
        var space = (nuint)(16 + Capacity * sizeof(int));
        var control = stackalloc byte[(int)space];
        fixed (byte* p = &buf[offset])
        {
            var iov = new Libc.IoVec { Base = p, Length = (nuint)count };
            var msg = new Libc.MsgHdr { Iov = &iov, IovLength = 1, Control = control, ControlLength = space };
            nint n;
            do
            {
                n = Libc.RecvMsg(_socket.SafeHandle, &msg, Libc.MSG_CMSG_CLOEXEC);
            }
            while (n < 0 && Marshal.GetLastPInvokeError() == 4);
            if (n < 0)
            {
                throw new SocketException(Marshal.GetLastPInvokeError());
            }

            // Walk the control messages (cmsg(3)); only SCM_RIGHTS at SOL_SOCKET is taken, and every descriptor is owned at once so none leaks.
            var at = 0;
            while ((nuint)(at + 16) <= msg.ControlLength)
            {
                var len = *(nuint*)(control + at);
                if (len < 16 || (nuint)at + len > msg.ControlLength)
                {
                    break;
                }

                if (((int*)(control + at))[2] == Libc.SOL_SOCKET && ((int*)(control + at))[3] == Libc.SCM_RIGHTS)
                {
                    var ints = (int)((len - 16) / sizeof(int));
                    lock (_receivedFds)
                    {
                        for (var i = 0; i < ints; i++)
                        {
                            _receivedFds.Enqueue(new SafeFileHandle((nint)((int*)(control + at + 16))[i], true));
                        }
                    }
                }

                at += (int)((len + 7) & ~(nuint)7);
            }

            return (int)n;
        }
    }

    private void ReadExactly(byte[] buf, int offset, int count)
    {
        while (count > 0)
        {
            var n = Receive(buf, offset, count);
            if (n == 0)
            {
                throw new IOException("The bus closed the connection.");
            }

            offset += n;
            count -= n;
        }
    }

    private void Fail(Exception? why)
    {
        List<Pending> pending;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            pending = _pending.Values.ToList();
            _pending.Clear();
        }

        var failure = new DBusException(why is null ? "The D-Bus connection was closed." : "The D-Bus connection was lost: " + why.Message, why!);
        foreach (var p in pending)
        {
            Complete(p, null, failure);
        }

        lock (_receivedFds)
        {
            while (_receivedFds.TryDequeue(out var h))
            {
                h.Dispose();
            }
        }

        Closed?.Invoke(why);
    }

    private void Complete(Pending p, DBusMessage? reply, DBusException? failure)
    {
        p.Reply = reply;
        p.Failure = failure;
        if (p.Event is not null)
        {
            p.Event.Set();
        }

        if (p.Tcs is not null)
        {
            Dispatch(() =>
            {
                try
                {
                    p.Tcs.TrySetResult(Unwrap(p));
                }
                catch (Exception e)
                {
                    p.Tcs.TrySetException(e);
                }
            });
        }
    }

    private void Handle(DBusMessage m)
    {
        switch (m.Type)
        {
            case DBusMessageType.MethodReturn or DBusMessageType.Error:
                Pending? p;
                lock (_lock)
                {
                    _pending.Remove(m.ReplySerial, out p);
                }

                if (p is not null)
                {
                    Complete(p, m, null);
                }

                break;
            case DBusMessageType.Signal:
                Subscription[] subs;
                lock (_lock)
                {
                    subs = _subs.ToArray();
                }

                foreach (var s in subs)
                {
                    if (s.Rule.Matches(m))
                    {
                        Dispatch(() => Guard(() => s.Handler(m)));
                    }
                }

                break;
            case DBusMessageType.MethodCall:
                Dispatch(() => HandleCall(m));
                break;
        }
    }

    private void Guard(Action a)
    {
        try
        {
            a();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            HandlerFailed?.Invoke(e);
        }
    }

    private void Reply(DBusMessage call, DBusMessage reply)
    {
        if ((call.Flags & DBusMessageOptions.NoReplyExpected) != 0)
        {
            return;
        }

        try
        {
            Send(reply);
        }
        catch (DBusException e)
        {
            HandlerFailed?.Invoke(e);
        }
    }

    private void HandleCall(DBusMessage call)
    {
        try
        {
            var body = Route(call);
            var reply = DBusMessage.ReplyTo(call, body);
            reply.UnixFds = call.ReplyUnixFds;
            Reply(call, reply);
        }
        catch (DBusErrorException e)
        {
            Reply(call, DBusMessage.ErrorTo(call, e.ErrorName, e.ErrorText));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            HandlerFailed?.Invoke(e);
            Reply(call, DBusMessage.ErrorTo(call, "org.freedesktop.DBus.Error.Failed", e.Message));
        }
    }

    private DBusValue[] Route(DBusMessage call)
    {
        List<DBusInterfaceHandler>? handlers;
        lock (_lock)
        {
            _objects.TryGetValue(call.Path!, out handlers);
            handlers = handlers?.ToList();
        }

        var iface = call.Interface;
        switch (iface)
        {
            case "org.freedesktop.DBus.Peer":
                return call.Member switch
                {
                    "Ping" => System.Array.Empty<DBusValue>(),
                    "GetMachineId" => new[] { DBusValue.FromString(MachineId()) },
                    _ => throw Unknown(call),
                };
            case "org.freedesktop.DBus.Introspectable" when call.Member == "Introspect":
                if (handlers is null && !HasChildren(call.Path!))
                {
                    throw new DBusErrorException("org.freedesktop.DBus.Error.UnknownObject", "No object at " + call.Path);
                }

                return new[] { DBusValue.FromString(Introspect(call.Path!, handlers)) };
            case "org.freedesktop.DBus.Properties":
                return Properties(call, handlers);
        }

        if (handlers is null)
        {
            throw new DBusErrorException("org.freedesktop.DBus.Error.UnknownObject", "No object at " + call.Path);
        }

        foreach (var h in handlers)
        {
            if (iface is null || h.InterfaceName == iface)
            {
                var r = h.HandleMethodCall(call);
                if (r is not null)
                {
                    return r;
                }

                if (iface is not null)
                {
                    break;
                }
            }
        }

        throw handlers.Any(h => h.InterfaceName == iface) || iface is null ? Unknown(call)
            : new DBusErrorException("org.freedesktop.DBus.Error.UnknownInterface", "No interface " + iface + " at " + call.Path);
    }

    private static DBusErrorException Unknown(DBusMessage call) =>
        new("org.freedesktop.DBus.Error.UnknownMethod", "No method " + call.Member + " on " + (call.Interface ?? "any interface"));

    private static DBusValue[] Properties(DBusMessage call, List<DBusInterfaceHandler>? handlers)
    {
        if (handlers is null)
        {
            throw new DBusErrorException("org.freedesktop.DBus.Error.UnknownObject", "No object at " + call.Path);
        }

        string Arg(int i) => call.Body.Count > i && call.Body[i].Signature == "s" ? call.Body[i].GetString()
            : throw new DBusErrorException("org.freedesktop.DBus.Error.InvalidArgs", "Expected string argument " + i);

        var handler = handlers.FirstOrDefault(h => h.InterfaceName == Arg(0))
            ?? throw new DBusErrorException("org.freedesktop.DBus.Error.UnknownInterface", "No interface " + Arg(0));
        switch (call.Member)
        {
            case "Get":
                var v = handler.GetProperty(Arg(1)) ?? throw new DBusErrorException("org.freedesktop.DBus.Error.UnknownProperty", "No property " + Arg(1));
                return new[] { DBusValue.FromVariant(v) };
            case "GetAll":
                return new[] { DBusValue.FromProperties(handler.GetAllProperties()) };
            case "Set":
                if (call.Body.Count != 3 || call.Body[2].Signature != "v")
                {
                    throw new DBusErrorException("org.freedesktop.DBus.Error.InvalidArgs", "Set takes (ssv)");
                }

                return handler.SetProperty(Arg(1), call.Body[2].GetVariant())
                    ? System.Array.Empty<DBusValue>()
                    : throw new DBusErrorException("org.freedesktop.DBus.Error.PropertyReadOnly", "Cannot set " + Arg(1));
            default:
                throw Unknown(call);
        }
    }

    private bool HasChildren(string path)
    {
        lock (_lock)
        {
            return _objects.Keys.Any(k => IsChildOf(k, path));
        }
    }

    private static bool IsChildOf(string candidate, string parent) =>
        candidate != parent && candidate.StartsWith(parent == "/" ? "/" : parent + "/", StringComparison.Ordinal);

    private string Introspect(string path, List<DBusInterfaceHandler>? handlers)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE node PUBLIC \"-//freedesktop//DTD D-BUS Object Introspection 1.0//EN\" ")
            .Append("\"http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd\">\n<node>\n")
            .Append(" <interface name=\"org.freedesktop.DBus.Introspectable\"><method name=\"Introspect\"><arg name=\"xml_data\" type=\"s\" direction=\"out\"/></method></interface>\n")
            .Append(" <interface name=\"org.freedesktop.DBus.Peer\"><method name=\"Ping\"/><method name=\"GetMachineId\"><arg name=\"machine_uuid\" type=\"s\" direction=\"out\"/></method></interface>\n");
        if (handlers is not null)
        {
            sb.Append(" <interface name=\"org.freedesktop.DBus.Properties\"><method name=\"Get\"><arg type=\"s\" direction=\"in\"/><arg type=\"s\" direction=\"in\"/><arg type=\"v\" direction=\"out\"/></method>")
                .Append("<method name=\"GetAll\"><arg type=\"s\" direction=\"in\"/><arg type=\"a{sv}\" direction=\"out\"/></method>")
                .Append("<method name=\"Set\"><arg type=\"s\" direction=\"in\"/><arg type=\"s\" direction=\"in\"/><arg type=\"v\" direction=\"in\"/></method>")
                .Append("<signal name=\"PropertiesChanged\"><arg type=\"s\"/><arg type=\"a{sv}\"/><arg type=\"as\"/></signal></interface>\n");
            foreach (var h in handlers)
            {
                sb.Append(' ').Append(h.IntrospectionXml).Append('\n');
            }
        }

        string[] children;
        lock (_lock)
        {
            var prefix = path == "/" ? "/" : path + "/";
            children = _objects.Keys.Where(k => IsChildOf(k, path)).Select(k => k[prefix.Length..].Split('/')[0]).Distinct().Order(StringComparer.Ordinal).ToArray();
        }

        foreach (var c in children)
        {
            sb.Append(" <node name=\"").Append(c).Append("\"/>\n");
        }

        return sb.Append("</node>\n").ToString();
    }

    private static string MachineId()
    {
        foreach (var f in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            try
            {
                return File.ReadAllText(f).Trim();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return new string('0', 32);
    }

    private sealed class Pending
    {
        public ManualResetEventSlim? Event;
        public TaskCompletionSource<DBusMessage>? Tcs;
        public DBusMessage? Reply;
        public DBusException? Failure;
    }

    private sealed class Subscription : IDisposable
    {
        private readonly DBusConnection _owner;

        public Subscription(DBusConnection owner, DBusMatchRule rule, Action<DBusMessage> handler)
        {
            _owner = owner;
            Rule = rule;
            Handler = handler;
        }

        public DBusMatchRule Rule { get; }

        public Action<DBusMessage> Handler { get; }

        public void Dispose() => _owner.RemoveSubscription(this);
    }
}
