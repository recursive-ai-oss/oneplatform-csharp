using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using OnePlatform.Speech;

namespace OnePlatform.Tests;

/// <summary>
/// A stand-in Speech Dispatcher that speaks the SSIP of the protocol document: replies to commands, takes SPEAK data, assigns message ids and
/// sends event notifications (BEGIN, an INDEX_MARK per mark in the message, END), so the client is tested without a daemon or a sound device.
/// </summary>
internal sealed class FakeSpeechd : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "speechd-fake-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly List<string> _commands = [];
    private readonly List<string> _messages = [];
    private readonly object _lock = new();
    private Socket? _client;
    private int _nextId = 1;
    private readonly List<int> _held = [];

    public FakeSpeechd()
    {
        Directory.CreateDirectory(_folder);
        SocketPath = Path.Combine(_folder, "speechd.sock");
        _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        _listener.Listen(1);
        new Thread(Serve) { IsBackground = true }.Start();
    }

    public string SocketPath { get; }

    /// <summary>When true the server sends BEGIN and the marks but no END until <see cref="Finish"/>.</summary>
    public bool Hold { get; set; }

    public string[] Commands
    {
        get
        {
            lock (_lock)
            {
                return [.. _commands];
            }
        }
    }

    /// <summary>The SSML of each message received, as the server decoded the data block.</summary>
    public string[] Messages
    {
        get
        {
            lock (_lock)
            {
                return [.. _messages];
            }
        }
    }

    public string Voices { get; set; } = "English (Great Britain)\ten-GB\tnone\nGerman\tde\tnone\nFrench (France)\tfr-FR\tnone\n";

    /// <summary>Drops the connection, as a daemon that was stopped would.</summary>
    public void Crash() => _client?.Dispose();

    public void Finish()
    {
        List<int> take;
        lock (_lock)
        {
            take = [.. _held];
            _held.Clear();
        }

        foreach (var id in take)
        {
            Send($"702-{id}\r\n702-1\r\n702 END\r\n");
        }
    }

    private void Send(string s)
    {
        try
        {
            _client?.Send(Encoding.UTF8.GetBytes(s));
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
    }

    private void Serve()
    {
        try
        {
            _client = _listener.Accept();
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return;
        }

        var buf = new byte[4096];
        var pending = new StringBuilder();
        var inData = false;
        var data = new StringBuilder();
        try
        {
            while (true)
            {
                var n = _client.Receive(buf);
                if (n == 0)
                {
                    return;
                }

                pending.Append(Encoding.UTF8.GetString(buf, 0, n));
                int nl;
                while ((nl = pending.ToString().IndexOf("\r\n", StringComparison.Ordinal)) >= 0)
                {
                    var line = pending.ToString(0, nl);
                    pending.Remove(0, nl + 2);
                    if (inData)
                    {
                        if (line == ".")
                        {
                            inData = false;
                            Queue(data.ToString().TrimEnd('\n'));
                            data.Clear();
                        }
                        else
                        {
                            data.Append(line.StartsWith("..", StringComparison.Ordinal) ? line[1..] : line).Append('\n');
                        }

                        continue;
                    }

                    lock (_lock)
                    {
                        _commands.Add(line);
                    }

                    var upper = line.ToUpperInvariant();
                    if (upper == "SPEAK")
                    {
                        inData = true;
                        Send("230 OK RECEIVING DATA\r\n");
                    }
                    else if (upper == "LIST SYNTHESIS_VOICES")
                    {
                        var sb = new StringBuilder();
                        foreach (var v in Voices.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        {
                            sb.Append("249-").Append(v).Append("\r\n");
                        }

                        Send(sb + "249 OK VOICE LIST SENT\r\n");
                    }
                    else if (upper == "CANCEL SELF")
                    {
                        List<int> take;
                        lock (_lock)
                        {
                            take = [.. _held];
                            _held.Clear();
                        }

                        Send("210 OK CANCELED\r\n");
                        foreach (var id in take)
                        {
                            Send($"703-{id}\r\n703-1\r\n703 CANCELED\r\n");
                        }
                    }
                    else if (upper == "QUIT")
                    {
                        Send("231 HAPPY HACKING\r\n");
                        return;
                    }
                    else if (upper.StartsWith("SET SELF CLIENT_NAME", StringComparison.Ordinal) && !Regex.IsMatch(line, @"^SET SELF CLIENT_NAME [\w-]+:[\w-]+:[\w-]+$"))
                    {
                        Send("500 ERROR BAD CLIENT NAME\r\n");
                    }
                    else if (upper.StartsWith("SET ", StringComparison.Ordinal) || upper is "PAUSE SELF" or "RESUME SELF")
                    {
                        Send("209 OK\r\n");
                    }
                    else
                    {
                        Send("500 ERROR UNKNOWN COMMAND\r\n");
                    }
                }
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
    }

    private void Queue(string ssml)
    {
        int id;
        lock (_lock)
        {
            id = _nextId++;
            _messages.Add(ssml);
            if (Hold)
            {
                _held.Add(id);
            }
        }

        Send($"225-{id}\r\n225 OK MESSAGE QUEUED\r\n");
        var sb = new StringBuilder($"701-{id}\r\n701-1\r\n701 BEGIN\r\n");
        foreach (Match m in Regex.Matches(ssml, "<mark name=\"([^\"]*)\"/>"))
        {
            sb.Append($"700-{id}\r\n700-1\r\n700-{m.Groups[1].Value}\r\n700 INDEX_MARK\r\n");
        }

        if (!Hold)
        {
            sb.Append($"702-{id}\r\n702-1\r\n702 END\r\n");
        }

        Send(sb.ToString());
    }

    public void Dispose()
    {
        _client?.Dispose();
        _listener.Dispose();
        try
        {
            Directory.Delete(_folder, true);
        }
        catch (IOException)
        {
        }
    }
}

public sealed class SpeechTests
{
    private static SpeechSynthesizer Connect(FakeSpeechd server) =>
        SpeechSynthesizer.FromBackend(SpeechDispatcherBackend.Open("unix_socket:" + server.SocketPath));

    [Fact]
    public async Task EventsComeInOrderWithWordBoundaries()
    {
        using var server = new FakeSpeechd { Hold = true };
        using var speech = Connect(server);
        var events = new List<string>();
        var u = new SpeechUtterance("Hello big world");
        u.Started += () => events.Add("start");
        u.Boundary += b => events.Add($"word {b.CharIndex}+{b.CharLength}");
        u.Finished += e => events.Add("end " + e);
        var s = speech.Speak(u);
        await WaitFor(() => s.HasStarted);
        await WaitFor(() => events.Count(e => e.StartsWith("word", StringComparison.Ordinal)) == 3);
        server.Finish();
        Assert.Equal(SpeechError.None, await Done(s));
        Assert.Equal(["start", "word 0+5", "word 6+3", "word 10+5", "end None"], events.ToArray());
    }

    [Fact]
    public async Task CancelMidUtteranceFinishesAllAsCanceled()
    {
        using var server = new FakeSpeechd { Hold = true };
        using var speech = Connect(server);
        var first = speech.Speak(new SpeechUtterance("one two three"));
        var second = speech.Speak(new SpeechUtterance("queued behind"));
        await WaitFor(() => first.HasStarted);
        Assert.True(speech.IsSpeaking);
        speech.Cancel();
        Assert.Equal(SpeechError.Canceled, await Done(first));
        Assert.Equal(SpeechError.Canceled, await Done(second));
        Assert.False(speech.IsSpeaking);
        Assert.Equal(0, speech.QueuedCount);
        Assert.Contains("CANCEL SELF", server.Commands);
    }

    [Fact]
    public async Task SettingsAreMappedToSsipRanges()
    {
        using var server = new FakeSpeechd();
        using var speech = Connect(server);
        var voices = speech.Voices;
        var s = speech.Speak(new SpeechUtterance("hi") { Rate = 10, Pitch = 0, Volume = 0, Voice = voices.First(v => v.Language == "de") });
        await Done(s);
        var c = server.Commands;
        Assert.Contains("SET SELF RATE 100", c);
        Assert.Contains("SET SELF PITCH -100", c);
        Assert.Contains("SET SELF VOLUME -100", c);
        Assert.Contains("SET SELF SYNTHESIS_VOICE German", c);
        Assert.Contains("SET SELF LANGUAGE de", c);
        var s2 = speech.Speak(new SpeechUtterance("hi") { Rate = 0.1, Language = "fr_FR" });
        await Done(s2);
        Assert.Contains("SET SELF RATE -100", server.Commands);
        Assert.Contains("SET SELF LANGUAGE fr-FR", server.Commands);
        Assert.Contains("SET SELF PITCH 0", server.Commands);
        Assert.Contains("SET SELF VOLUME 100", server.Commands);
    }

    [Fact]
    public void VoicesAreListedWithTagsAndOneDefault()
    {
        using var server = new FakeSpeechd();
        using var speech = Connect(server);
        var voices = speech.Voices;
        Assert.Equal(["en-GB", "de", "fr-FR"], voices.Select(v => v.Language).ToArray());
        Assert.Equal(1, voices.Count(v => v.IsDefault));
        Assert.All(voices, v => Assert.True(v.IsLocal));
    }

    [Fact]
    public async Task TextIsEscapedAndDotLinesAreStuffed()
    {
        using var server = new FakeSpeechd();
        using var speech = Connect(server);
        await Done(speech.Speak(new SpeechUtterance("a < b & \"c\"\n.dot line\n</speak>")));
        var got = Assert.Single(server.Messages);
        Assert.StartsWith("<speak>", got, StringComparison.Ordinal);
        Assert.EndsWith("</speak>", got, StringComparison.Ordinal);
        Assert.Contains("&lt;", got, StringComparison.Ordinal);
        Assert.Contains("&amp;", got, StringComparison.Ordinal);
        Assert.Contains("&quot;", got, StringComparison.Ordinal);
        // The user's own closing tag became text, so the only real one is the last.
        Assert.Equal(got.Length - 8, got.IndexOf("</speak>", StringComparison.Ordinal));
        Assert.Contains("\n.<mark", got, StringComparison.Ordinal); // stuffed on the wire, unstuffed by the server
    }

    [Fact]
    public async Task EmptyTextStartsAndEnds()
    {
        using var server = new FakeSpeechd();
        using var speech = Connect(server);
        var s = speech.Speak(new SpeechUtterance(""));
        Assert.Equal(SpeechError.None, await Done(s));
        Assert.True(s.HasStarted);
    }

    [Fact]
    public async Task ADeadDaemonFinishesPendingUtterancesAsUnavailable()
    {
        using var server = new FakeSpeechd { Hold = true };
        using var speech = Connect(server);
        var s = speech.Speak(new SpeechUtterance("hello"));
        await WaitFor(() => s.HasStarted);
        server.Crash();
        Assert.Equal(SpeechError.SynthesisUnavailable, await Done(s));
        var later = speech.Speak(new SpeechUtterance("again"));
        Assert.Equal(SpeechError.SynthesisUnavailable, await Done(later));
    }

    [Fact]
    public void NoDaemonIsATypedUnavailable()
    {
        var path = Path.Combine(Path.GetTempPath(), "no-speechd-" + Guid.NewGuid().ToString("N")[..8], "speechd.sock");
        var e = Assert.Throws<SpeechUnavailableException>(() => SpeechDispatcherBackend.Open("unix_socket:" + path));
        Assert.Contains("not running", e.Requirement, StringComparison.Ordinal);
        Assert.Throws<SpeechUnavailableException>(() => SpeechDispatcherBackend.Open("bogus:1"));
        Assert.Throws<SpeechUnavailableException>(() => SpeechDispatcherBackend.Open("inet_socket:localhost:99999"));
    }

    [Fact]
    public async Task PauseAndResumeAreSent()
    {
        using var server = new FakeSpeechd { Hold = true };
        using var speech = Connect(server);
        var s = speech.Speak(new SpeechUtterance("long text here"));
        await WaitFor(() => s.HasStarted);
        speech.Pause();
        speech.Resume();
        Assert.Contains("PAUSE SELF", server.Commands);
        Assert.Contains("RESUME SELF", server.Commands);
        speech.Cancel();
        await Done(s);
    }

    [Theory]
    [InlineData(1.0, 0)]
    [InlineData(10.0, 100)]
    [InlineData(0.1, -100)]
    [InlineData(5.5, 50)]
    public void RateMapsToSsip(double rate, int expected) => Assert.Equal(expected, SpeechDispatcherBackend.Rate(rate));

    [Theory]
    [InlineData("b3_5", true, 3, 5)]
    [InlineData("b0_1", true, 0, 1)]
    [InlineData("b-1_2", false, 0, 0)]
    [InlineData("x3_5", false, 0, 0)]
    [InlineData("b3", false, 0, 0)]
    [InlineData("b99999999999_1", false, 0, 0)]
    public void MarkNamesAreParsedDefensively(string name, bool ok, int index, int length)
    {
        Assert.Equal(ok, SpeechDispatcherBackend.TryParseMark(name, out var i, out var l));
        if (ok)
        {
            Assert.Equal((index, length), (i, l));
        }
    }

    [Fact]
    public void AMarkOutsideTheTextIsDropped()
    {
        var s = new SpeechSpeaking(new SpeechUtterance("abc"), _ => { });
        var got = new List<SpeechBoundary>();
        s.Utterance.Boundary += got.Add;
        s.RaiseBoundary(2, 5);
        s.RaiseBoundary(-1, 1);
        s.RaiseBoundary(1, 2);
        Assert.Equal([new SpeechBoundary(1, 2)], got);
    }

    [Fact]
    public void UtteranceSettingsAreClamped()
    {
        var u = new SpeechUtterance("x") { Rate = 50, Pitch = -3, Volume = double.NaN };
        Assert.Equal((10.0, 0.0, 1.0), (u.Rate, u.Pitch, u.Volume));
        Assert.Throws<ArgumentException>(() => new SpeechUtterance(new string('a', SpeechUtterance.MaxTextLength + 1)));
    }

    [Fact]
    public void WordsFollowLettersAndApostrophes()
    {
        Assert.Equal([(0, 5), (6, 4)], SpeechText.Words("don't stop"));
        Assert.Equal([(1, 2)], SpeechText.Words("(ab)"));
    }

    private static Task<SpeechError> Done(SpeechSpeaking s) => s.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private static async Task WaitFor(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "condition not reached in time");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
