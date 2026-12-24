using System.Linq;
using System.Threading.Tasks;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OnePlatform.Speech;

/// <summary>One reply of a Speech Dispatcher server: the three-digit code and the text of each line after it.</summary>
internal sealed record SsipReply(int Code, IReadOnlyList<string> Lines)
{
    public bool Ok => Code is >= 100 and < 400;
}

/// <summary>
/// A connection to a Speech Dispatcher server, speaking SSIP (the Speech Synthesis Interface Protocol, version 0.2, in the Speech Dispatcher
/// documentation). Commands are synchronous: one at a time, each waiting for its reply. Event notifications (codes 700 to 705) arrive between
/// replies and are handed to <see cref="EventReceived"/> on the reader thread.
/// </summary>
internal sealed class SsipConnection : IDisposable
{
    private const int MaxLineBytes = 64 * 1024;
    private const int MaxReplyLines = 200_000;
    private static readonly TimeSpan s_replyTimeout = TimeSpan.FromSeconds(10);

    private readonly Socket _socket;
    private readonly object _sendGate = new();
    private readonly object _waitGate = new();
    private Waiter? _waiter;
    private int _closed;

    private sealed class Waiter
    {
        public Action<SsipReply>? OnReply;
        public SsipReply? Reply;
        public bool Done;

        public void Set()
        {
            lock (this)
            {
                Done = true;
                Monitor.PulseAll(this);
            }
        }

        public bool Wait(TimeSpan timeout)
        {
            lock (this)
            {
                var end = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
                while (!Done)
                {
                    var left = end - Environment.TickCount64;
                    if (left <= 0 || !Monitor.Wait(this, (int)left))
                    {
                        return Done;
                    }
                }

                return true;
            }
        }
    }

    private SsipConnection(Socket socket)
    {
        _socket = socket;
        new Thread(ReadLoop) { IsBackground = true, Name = "OnePlatform speech reader" }.Start();
    }

    /// <summary>Raised on the reader thread for each event notification: the code and the lines after it, with the last line's code stripped.</summary>
    public event Action<SsipReply>? EventReceived;

    /// <summary>Raised once, on the reader thread, when the server closes the connection or it fails.</summary>
    public event Action? Closed;

    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>The address Speech Dispatcher listens on for this user: <c>SPEECHD_ADDRESS</c> (<c>unix_socket:path</c> or <c>inet_socket:host:port</c>), else the socket in the runtime folder.</summary>
    public static string DefaultAddress()
    {
        var env = Environment.GetEnvironmentVariable("SPEECHD_ADDRESS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }

        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtime))
        {
            throw new SpeechUnavailableException("no speech daemon address: set SPEECHD_ADDRESS, or log in with a runtime directory so Speech Dispatcher's socket can be found");
        }

        return "unix_socket:" + Path.Combine(runtime, "speech-dispatcher", "speechd.sock");
    }

    /// <summary>Connects. No daemon is started: speech is reported unavailable when none answers.</summary>
    /// <exception cref="SpeechUnavailableException">The address is malformed or nothing accepts connections there.</exception>
    public static SsipConnection Connect(string address)
    {
        Socket socket;
        try
        {
            if (address.StartsWith("unix_socket:", StringComparison.Ordinal))
            {
                var path = address["unix_socket:".Length..];
                socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    socket.Connect(new UnixDomainSocketEndPoint(path));
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            else if (address.StartsWith("inet_socket:", StringComparison.Ordinal))
            {
                var rest = address["inet_socket:".Length..];
                var colon = rest.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(rest.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                {
                    throw new SpeechUnavailableException($"SPEECHD_ADDRESS {address} is not inet_socket:host:port");
                }

                socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    if (!socket.ConnectAsync(rest[..colon], port).Wait(TimeSpan.FromSeconds(3)) || !socket.Connected)
                    {
                        throw new SocketException((int)SocketError.TimedOut);
                    }
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            else
            {
                throw new SpeechUnavailableException($"SPEECHD_ADDRESS {address} is neither unix_socket:path nor inet_socket:host:port");
            }
        }
        catch (Exception e) when (e is SocketException or AggregateException or ArgumentException or IOException)
        {
            throw new SpeechUnavailableException($"Speech Dispatcher is not running at {address}; start it (speech-dispatcher --spawn) or install the speech-dispatcher package", e);
        }

        if (socket.AddressFamily != AddressFamily.Unix)
        {
            socket.NoDelay = true;
        }

        return new SsipConnection(socket);
    }

    /// <summary>Sends one command line and waits for its reply.</summary>
    /// <param name="line">The command without the line end.</param>
    /// <param name="onReply">Runs on the reader thread before it reads anything else, for state that the next event depends on.</param>
    public SsipReply Command(string line, Action<SsipReply>? onReply = null)
    {
        lock (_sendGate)
        {
            return CommandLocked(line, null, onReply);
        }
    }

    /// <summary>Runs several commands without another thread's command between them.</summary>
    public T Locked<T>(Func<LockedCommands, T> body)
    {
        lock (_sendGate)
        {
            return body(new LockedCommands(this));
        }
    }

    /// <summary>The commands of one <see cref="Locked{T}"/> section.</summary>
    internal readonly struct LockedCommands
    {
        private readonly SsipConnection _c;

        internal LockedCommands(SsipConnection c) => _c = c;

        public SsipReply Command(string line, Action<SsipReply>? onReply = null) => _c.CommandLocked(line, null, onReply);

        /// <summary>Sends SPEAK, then the data block, and returns the reply to the data.</summary>
        public SsipReply Speak(string[] bodyLines, Action<SsipReply>? onReply)
        {
            var first = _c.CommandLocked("SPEAK", null, null);
            if (!first.Ok)
            {
                return first;
            }

            var sb = new StringBuilder();
            foreach (var l in bodyLines)
            {
                // A line that starts with a dot gets one more, or it would end the data (SSIP, SPEAK).
                if (l.StartsWith('.'))
                {
                    sb.Append('.');
                }

                sb.Append(l).Append("\r\n");
            }

            sb.Append(".\r\n");
            return _c.CommandLocked(null, sb.ToString(), onReply);
        }
    }

    private SsipReply CommandLocked(string? line, string? raw, Action<SsipReply>? onReply)
    {
        if (!IsOpen)
        {
            throw new IOException("The speech connection is closed.");
        }

        var waiter = new Waiter { OnReply = onReply };
        lock (_waitGate)
        {
            _waiter = waiter;
        }

        var bytes = Encoding.UTF8.GetBytes(raw ?? (line + "\r\n"));
        try
        {
            var sent = 0;
            while (sent < bytes.Length)
            {
                sent += _socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
            }
        }
        catch (SocketException e)
        {
            Close();
            throw new IOException("The speech connection failed.", e);
        }

        if (!waiter.Wait(s_replyTimeout) || waiter.Reply is null)
        {
            if (!IsOpen)
            {
                throw new IOException("The speech connection closed before the reply.");
            }

            throw new TimeoutException("Speech Dispatcher did not answer in time.");
        }

        return waiter.Reply;
    }

    private void ReadLoop()
    {
        var buffer = new byte[8192];
        var line = new List<byte>(256);
        var lines = new List<string>();
        var code = 0;
        try
        {
            while (true)
            {
                var n = _socket.Receive(buffer);
                if (n == 0)
                {
                    break;
                }

                for (var i = 0; i < n; i++)
                {
                    var b = buffer[i];
                    if (b != (byte)'\n')
                    {
                        if (line.Count >= MaxLineBytes)
                        {
                            throw new IOException("A reply line is too long.");
                        }

                        line.Add(b);
                        continue;
                    }

                    var text = Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
                    line.Clear();
                    if (!TryParseLine(text, out var lineCode, out var isLast, out var rest))
                    {
                        continue; // not an SSIP line: dropped
                    }

                    if (lines.Count >= MaxReplyLines)
                    {
                        throw new IOException("A reply has too many lines.");
                    }

                    code = lineCode;
                    lines.Add(rest);
                    if (isLast)
                    {
                        var reply = new SsipReply(code, lines);
                        lines = [];
                        Deliver(reply);
                    }
                }
            }
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            Close();
            Closed?.Invoke();
        }
    }

    private static bool TryParseLine(string text, out int code, out bool isLast, out string rest)
    {
        code = 0;
        isLast = false;
        rest = "";
        if (text.Length < 4 || !char.IsAsciiDigit(text[0]) || !char.IsAsciiDigit(text[1]) || !char.IsAsciiDigit(text[2]))
        {
            return false;
        }

        if (text[3] is not ('-' or ' '))
        {
            return false;
        }

        code = (text[0] - '0') * 100 + (text[1] - '0') * 10 + (text[2] - '0');
        isLast = text[3] == ' ';
        rest = text[4..];
        return true;
    }

    private void Deliver(SsipReply reply)
    {
        if (reply.Code is >= 700 and < 800)
        {
            try
            {
                EventReceived?.Invoke(reply);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
            }

            return;
        }

        Waiter? waiter;
        lock (_waitGate)
        {
            waiter = _waiter;
            _waiter = null;
        }

        if (waiter is null)
        {
            return; // an unexpected reply
        }

        try
        {
            waiter.OnReply?.Invoke(reply);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
        }

        waiter.Reply = reply;
        waiter.Set();
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        Waiter? waiter;
        lock (_waitGate)
        {
            waiter = _waiter;
            _waiter = null;
        }

        waiter?.Set();
    }

    public void Dispose()
    {
        if (IsOpen)
        {
            try
            {
                lock (_sendGate)
                {
                    _socket.Send("QUIT\r\n"u8.ToArray());
                }
            }
            catch (Exception e) when (e is SocketException || e is ObjectDisposedException)
            {
            }
        }

        Close();
        _socket.Dispose();
    }
}

/// <summary>
/// Speech through Speech Dispatcher: the user's speech daemon, reached over its socket with SSIP, written from the protocol document. Word
/// boundaries come from SSML index marks placed before each word, so they depend on the output module supporting marks (eSpeak NG does).
/// </summary>
internal sealed class SpeechDispatcherBackend : ISpeechBackend
{
    private readonly SsipConnection _conn;
    private readonly object _lock = new();
    private readonly Dictionary<int, SpeechSpeaking> _byId = [];
    private IReadOnlyList<SpeechVoice>? _voices;

    private SpeechDispatcherBackend(SsipConnection conn)
    {
        _conn = conn;
        _conn.EventReceived += OnEvent;
        _conn.Closed += OnClosed;
    }

    public event Action? VoicesChanged
    {
        add { }
        remove { }
    }

    public SpeechCapabilities Capabilities => new(Voices: true, WordBoundaries: true, Pause: true, Pitch: true, Volume: true);

    public static SpeechDispatcherBackend Open(string? address)
    {
        var conn = SsipConnection.Connect(address ?? SsipConnection.DefaultAddress());
        try
        {
            var name = "SET SELF CLIENT_NAME " + Safe(Environment.UserName) + ":" + Safe(AppName()) + ":main";
            foreach (var cmd in new[] { name, "SET SELF PRIORITY MESSAGE", "SET SELF SSML_MODE on", "SET SELF NOTIFICATION ALL on" })
            {
                var r = conn.Command(cmd);
                if (!r.Ok && !cmd.Contains("CLIENT_NAME", StringComparison.Ordinal))
                {
                    throw new SpeechUnavailableException($"Speech Dispatcher refused {cmd}: {r.Code} {(r.Lines.Count > 0 ? r.Lines[^1] : "")}");
                }
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            conn.Dispose();
            throw new SpeechUnavailableException("Speech Dispatcher did not complete the handshake", e);
        }
        catch
        {
            conn.Dispose();
            throw;
        }

        return new SpeechDispatcherBackend(conn);
    }

    // Client names allow only letters, digits, dash and underscore in each part (SSIP, SET CLIENT_NAME).
    private static string Safe(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }

        return sb.Length == 0 ? "app" : sb.ToString();
    }

    private static string AppName() => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "app";

    public IReadOnlyList<SpeechVoice> GetVoices()
    {
        lock (_lock)
        {
            if (_voices is not null)
            {
                return _voices;
            }
        }

        var reply = _conn.Command("LIST SYNTHESIS_VOICES");
        var voices = new List<SpeechVoice>();
        if (reply.Ok)
        {
            // "name TAB language TAB variant" per line, and the last line is the status text.
            foreach (var line in reply.Lines.Take(reply.Lines.Count - 1))
            {
                var f = line.Split('\t');
                if (f.Length >= 2 && f[0].Length > 0)
                {
                    voices.Add(new SpeechVoice(f[0], f[0], SpeechText.Tag(f[1]), false, true));
                }
            }
        }

        var pick = SpeechText.Match(voices, SpeechText.UserLanguage());
        var list = voices.Select(v => v == pick ? v with { IsDefault = true } : v).ToList();
        lock (_lock)
        {
            return _voices = list;
        }
    }

    public void Speak(SpeechSpeaking speaking)
    {
        var u = speaking.Utterance;
        if (string.IsNullOrWhiteSpace(u.Text))
        {
            // Nothing to synthesise; the Web Speech API still reports start and end.
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                speaking.RaiseStarted();
                speaking.RaiseFinished(SpeechError.None);
            }, null);
            return;
        }

        if (!_conn.IsOpen)
        {
            throw new SpeechUnavailableException("the connection to Speech Dispatcher was closed; create a new SpeechSynthesizer once the daemon runs again");
        }

        var body = Ssml(u.Text);
        var language = u.Voice?.Language is { Length: > 0 } vl ? vl : (u.Language is { Length: > 0 } l ? SpeechText.Tag(l) : SpeechText.UserLanguage());
        SsipReply reply;
        try
        {
            reply = SpeakLocked(speaking, u, body, language);
        }
        catch (IOException e)
        {
            throw new SpeechUnavailableException("the connection to Speech Dispatcher failed", e);
        }

        if (!reply.Ok)
        {
            speaking.RaiseFinished(reply.Code switch
            {
                >= 500 and < 600 => SpeechError.InvalidArgument,
                _ => SpeechError.SynthesisFailed,
            });
        }
    }

    private SsipReply SpeakLocked(SpeechSpeaking speaking, SpeechUtterance u, string[] body, string language)
    {
        return _conn.Locked(c =>
        {
            // The settings of the connection apply to the messages queued after them, so each utterance sets all of them: one without a
            // voice must not inherit the previous one's. Language first, since choosing a language may change the voice.
            c.Command("SET SELF LANGUAGE " + language);
            if (u.Voice is { } v)
            {
                c.Command("SET SELF SYNTHESIS_VOICE " + OneLine(v.Id));
            }

            c.Command("SET SELF RATE " + Rate(u.Rate).ToString(CultureInfo.InvariantCulture));
            c.Command("SET SELF PITCH " + ((int)Math.Round((u.Pitch - 1) * 100)).ToString(CultureInfo.InvariantCulture));
            c.Command("SET SELF VOLUME " + ((int)Math.Round(u.Volume * 200 - 100)).ToString(CultureInfo.InvariantCulture));

            // The reply handler runs on the reader thread before it reads the BEGIN that follows, so the id is known by then.
            return c.Speak(body, r =>
            {
                if (r.Ok && r.Lines.Count >= 2 && int.TryParse(r.Lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                {
                    lock (_lock)
                    {
                        _byId[id] = speaking;
                    }
                }
            });
        });
    }

    // SSIP's rate runs -100 to 100 around the normal speed; the Web Speech rate is a multiple, 0.1 to 10.
    internal static int Rate(double rate) => rate >= 1
        ? (int)Math.Round((rate - 1) / 9 * 100)
        : (int)Math.Round(-(1 - rate) / 0.9 * 100);

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>The message as SSML lines: the text escaped, with an index mark named <c>b&lt;index&gt;_&lt;length&gt;</c> before each word.</summary>
    internal static string[] Ssml(string text)
    {
        const int MaxMarks = 4000;
        var sb = new StringBuilder("<speak>");
        var words = SpeechText.Words(text);
        var next = 0;
        var marks = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (marks < MaxMarks && next < words.Count && words[next].Start == i)
            {
                sb.Append("<mark name=\"b").Append(i.ToString(CultureInfo.InvariantCulture)).Append('_')
                    .Append(words[next].Length.ToString(CultureInfo.InvariantCulture)).Append("\"/>");
                next++;
                marks++;
            }

            var c = text[i];
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\r': break;
                case '\n': sb.Append('\n'); break;
                case '\t': sb.Append(' '); break;
                default: sb.Append(c < ' ' ? ' ' : c); break; // control characters are not valid XML
            }
        }

        sb.Append("</speak>");
        return sb.ToString().Split('\n');
    }

    private void OnEvent(SsipReply e)
    {
        // "NNN-msg_id", "NNN-client_id", then for an index mark "700-name", and the last line names the event.
        if (e.Lines.Count < 2 || !int.TryParse(e.Lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return;
        }

        SpeechSpeaking? s;
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out s))
            {
                return;
            }

            if (e.Code is 702 or 703)
            {
                _byId.Remove(id);
            }
        }

        switch (e.Code)
        {
            case 701:
                s.RaiseStarted();
                break;
            case 700:
                if (e.Lines.Count >= 3 && TryParseMark(e.Lines[2], out var index, out var length))
                {
                    s.RaiseBoundary(index, length);
                }

                break;
            case 702:
                s.RaiseFinished(SpeechError.None);
                break;
            case 703:
                s.RaiseFinished(SpeechError.Canceled);
                break;
            case 704:
                s.RaisePaused();
                break;
            case 705:
                s.RaiseResumed();
                break;
        }
    }

    internal static bool TryParseMark(string name, out int index, out int length)
    {
        index = length = 0;
        if (name.Length < 4 || name[0] != 'b')
        {
            return false;
        }

        var us = name.IndexOf('_');
        return us > 1
            && int.TryParse(name.AsSpan(1, us - 1), NumberStyles.None, CultureInfo.InvariantCulture, out index)
            && int.TryParse(name.AsSpan(us + 1), NumberStyles.None, CultureInfo.InvariantCulture, out length);
    }

    private void OnClosed()
    {
        SpeechSpeaking[] open;
        lock (_lock)
        {
            open = [.. _byId.Values];
            _byId.Clear();
        }

        foreach (var s in open)
        {
            s.RaiseFinished(SpeechError.SynthesisUnavailable);
        }
    }

    public void Cancel()
    {
        if (!_conn.IsOpen)
        {
            return;
        }

        _conn.Command("CANCEL SELF");
        SpeechSpeaking[] open;
        lock (_lock)
        {
            open = [.. _byId.Values];
            _byId.Clear();
        }

        foreach (var s in open)
        {
            s.RaiseFinished(SpeechError.Canceled);
        }
    }

    public void Pause()
    {
        if (_conn.IsOpen)
        {
            _conn.Command("PAUSE SELF");
        }
    }

    public void Resume()
    {
        if (_conn.IsOpen)
        {
            _conn.Command("RESUME SELF");
        }
    }

    public void Dispose() => _conn.Dispose();
}
