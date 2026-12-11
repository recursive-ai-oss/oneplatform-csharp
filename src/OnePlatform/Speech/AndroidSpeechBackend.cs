using System.Globalization;
using System.Linq;

namespace OnePlatform.Speech;

/// <summary>
/// Android's <c>TextToSpeech</c> (developer.android.com, <c>android.speech.tts</c>), driven through the package's activity class
/// (<c>opSpeech</c> in <c>OnePlatformActivity</c>), which owns the engine and reports each utterance's progress
/// (<c>UtteranceProgressListener</c>: start, range start for words, done, stop and error). The engine starts the first time speech is
/// used, so voices are empty until it is ready, and <see cref="VoicesChanged"/> is raised then. Called on the app thread; events arrive on it.
/// </summary>
internal sealed class AndroidSpeechBackend : ISpeechBackend
{
    private static int s_nextId;

    private readonly AndroidActivityHost _host;
    private readonly Dictionary<string, SpeechSpeaking> _byId = [];
    private IReadOnlyList<SpeechVoice>? _voices;
    private bool _disposed;

    private AndroidSpeechBackend(AndroidActivityHost host)
    {
        _host = host;
        _host.SpeechEvent += OnEvent;
    }

    public event Action? VoicesChanged;

    // The engine has no pause. Pitch and volume are per request (setPitch, KEY_PARAM_VOLUME).
    public SpeechCapabilities Capabilities => new(Voices: true, WordBoundaries: true, Pause: false, Pitch: true, Volume: true);

    public static AndroidSpeechBackend Open()
    {
        var host = AndroidActivityHost.Current ?? throw new SpeechUnavailableException("speech needs the package's activity (OnePlatformActivity)");
        if (!host.HasSpeech)
        {
            throw new SpeechUnavailableException("the app's activity has no speech hook; use the package's OnePlatformActivity.dex (and list the TTS_SERVICE query in the manifest on Android 11 and later)");
        }

        var reply = host.SpeechCommand("init");
        if (reply.StartsWith('!'))
        {
            throw new SpeechUnavailableException(reply[1..]);
        }

        return new AndroidSpeechBackend(host);
    }

    public IReadOnlyList<SpeechVoice> GetVoices()
    {
        if (_voices is not null)
        {
            return _voices;
        }

        var reply = _host.SpeechCommand("voices");
        if (reply.StartsWith('!'))
        {
            return []; // the engine is still starting, or failed; VoicesChanged says when to ask again
        }

        var list = new List<SpeechVoice>();
        foreach (var line in reply.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(5000))
        {
            var f = line.Split('\t');
            if (f.Length >= 4)
            {
                list.Add(new SpeechVoice(f[0], f[0], SpeechText.Tag(f[1]), f[3] == "1", f[2] == "1"));
            }
        }

        return _voices = list;
    }

    public void Speak(SpeechSpeaking speaking)
    {
        var u = speaking.Utterance;
        var id = "op" + Interlocked.Increment(ref s_nextId).ToString(CultureInfo.InvariantCulture);
        var language = u.Voice is null && u.Language is { Length: > 0 } l ? SpeechText.Tag(l) : "";
        var f = new[]
        {
            "speak", id, language, u.Voice?.Id ?? "",
            u.Rate.ToString("R", CultureInfo.InvariantCulture), u.Pitch.ToString("R", CultureInfo.InvariantCulture), u.Volume.ToString("R", CultureInfo.InvariantCulture),
            u.Text.Replace('\t', ' '),
        };
        _byId[id] = speaking;
        var reply = _host.SpeechCommand(string.Join('\t', f));
        if (reply.StartsWith('!'))
        {
            _byId.Remove(id);
            speaking.RaiseFinished(reply switch
            {
                "!toolong" => SpeechError.TextTooLong,
                "!novoice" => SpeechError.VoiceUnavailable,
                "!nolang" => SpeechError.LanguageUnavailable,
                _ => SpeechError.SynthesisFailed,
            });
        }
    }

    private void OnEvent(string line)
    {
        var f = line.Split('\t');
        if (f[0] == "ready")
        {
            _voices = null;
            VoicesChanged?.Invoke();
            return;
        }

        if (f.Length < 2 || !_byId.TryGetValue(f[1], out var s))
        {
            return;
        }

        switch (f[0])
        {
            case "start":
                s.RaiseStarted();
                break;
            case "range" when f.Length >= 4
                && int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                && int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var end)
                && end >= start:
                s.RaiseBoundary(start, end - start);
                break;
            case "done":
                _byId.Remove(f[1]);
                s.RaiseFinished(SpeechError.None);
                break;
            case "stop":
                _byId.Remove(f[1]);
                s.RaiseFinished(SpeechError.Canceled);
                break;
            case "error":
                _byId.Remove(f[1]);
                s.RaiseFinished(f.Length >= 3 && int.TryParse(f[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? FromEngineError(code) : SpeechError.SynthesisFailed);
                break;
        }
    }

    // TextToSpeech.ERROR_* constants.
    internal static SpeechError FromEngineError(int code) => code switch
    {
        -3 => SpeechError.SynthesisFailed,
        -4 => SpeechError.SynthesisUnavailable,
        -5 => SpeechError.AudioHardware,
        -6 or -7 => SpeechError.Network,
        -8 => SpeechError.InvalidArgument,
        -9 => SpeechError.VoiceUnavailable,
        _ => SpeechError.SynthesisFailed,
    };

    public void Cancel()
    {
        if (_disposed)
        {
            return;
        }

        _host.SpeechCommand("stop");
        var all = _byId.Values.ToArray();
        _byId.Clear();
        foreach (var s in all)
        {
            s.RaiseFinished(SpeechError.Canceled);
        }
    }

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.SpeechEvent -= OnEvent;
        _host.SpeechCommand("stop");
    }
}
