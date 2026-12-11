using System.Linq;
using System.Threading.Tasks;
using System.Globalization;
using OnePlatform.Shell;

namespace OnePlatform.Speech;

/// <summary>
/// No speech service can be reached: the platform has none, the speech daemon is not running (Linux), or the app's activity does not carry
/// the speech hooks (Android). <see cref="ShellUnavailableException.Requirement"/> says what to start or install.
/// </summary>
public sealed class SpeechUnavailableException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="requirement">What is missing and how to get it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="requirement"/> is null.</exception>
    public SpeechUnavailableException(string requirement)
        : base("Speech synthesis", requirement)
    {
    }

    /// <summary>Creates the exception with the failure behind it.</summary>
    /// <param name="requirement">What is missing and how to get it.</param>
    /// <param name="inner">The failure, such as the socket error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="requirement"/> is null.</exception>
    public SpeechUnavailableException(string requirement, Exception? inner)
        : base("Speech synthesis", requirement, inner)
    {
    }
}

/// <summary>Why an utterance ended without being spoken to its end. The names and meanings follow the W3C Web Speech API's <c>SpeechSynthesisErrorCode</c>.</summary>
public enum SpeechError
{
    /// <summary>The utterance was spoken to its end.</summary>
    None,

    /// <summary><see cref="SpeechSynthesizer.Cancel"/> removed it, after it started or while it waited.</summary>
    Canceled,

    /// <summary>Something spoke over it. Reserved for services that interrupt (a screen reader taking the voice).</summary>
    Interrupted,

    /// <summary>The audio output is in use by something that will not share it.</summary>
    AudioBusy,

    /// <summary>The audio output is missing or failed.</summary>
    AudioHardware,

    /// <summary>The voice needs a network service that could not be reached.</summary>
    Network,

    /// <summary>The synthesis engine is not available or crashed.</summary>
    SynthesisUnavailable,

    /// <summary>The engine failed on this text.</summary>
    SynthesisFailed,

    /// <summary>No voice speaks the language.</summary>
    LanguageUnavailable,

    /// <summary>The voice asked for is not installed.</summary>
    VoiceUnavailable,

    /// <summary>The text is longer than the service takes.</summary>
    TextTooLong,

    /// <summary>The service refused the request (a parameter out of its range).</summary>
    InvalidArgument,

    /// <summary>The system refused speech to this app.</summary>
    NotAllowed,
}

/// <summary>One installed voice, with the fields the Web Speech API's <c>SpeechSynthesisVoice</c> has.</summary>
/// <param name="Id">What the service calls the voice (an identifier or a name); stable while the voice is installed, and what a request names. Mapped to <c>voiceURI</c>.</param>
/// <param name="Name">A name to show a person.</param>
/// <param name="Language">The language as a BCP 47 tag such as <c>en-US</c>; the service's own spelling is normalised (<c>en_US</c> becomes <c>en-US</c>).</param>
/// <param name="IsDefault">True for the voice the system would use for the user's language.</param>
/// <param name="IsLocal">True when the voice synthesises on this machine, false when it needs a network service.</param>
public sealed record SpeechVoice(string Id, string Name, string Language, bool IsDefault, bool IsLocal);

/// <summary>What the speech service of this platform can do; unsupported settings are accepted and ignored.</summary>
/// <param name="Voices">Voices can be listed and chosen.</param>
/// <param name="WordBoundaries">The service reports the word being spoken (<see cref="SpeechUtterance.Boundary"/>).</param>
/// <param name="Pause">Speech can be paused and resumed.</param>
/// <param name="Pitch">The pitch setting changes the voice.</param>
/// <param name="Volume">The volume setting changes the loudness.</param>
public readonly record struct SpeechCapabilities(bool Voices, bool WordBoundaries, bool Pause, bool Pitch, bool Volume);

/// <summary>A request to speak, with the settings of the Web Speech API's <c>SpeechSynthesisUtterance</c>.</summary>
public sealed class SpeechUtterance
{
    /// <summary>Longest text a request carries, in UTF-16 units. The Web Speech API leaves the limit to the service; this keeps one request bounded.</summary>
    public const int MaxTextLength = 32767;

    private double _rate = 1;
    private double _pitch = 1;
    private double _volume = 1;

    /// <summary>Creates a request.</summary>
    /// <param name="text">What to say: plain text, up to <see cref="MaxTextLength"/> units. Not markup.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="text"/> is longer than <see cref="MaxTextLength"/>.</exception>
    public SpeechUtterance(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxTextLength)
        {
            throw new ArgumentException($"The text is longer than {MaxTextLength} units.", nameof(text));
        }

        Text = text;
    }

    /// <summary>What to say.</summary>
    public string Text { get; }

    /// <summary>The language as a BCP 47 tag, used to choose a voice when <see cref="Voice"/> is null. Null or empty: the user's language.</summary>
    public string? Language { get; init; }

    /// <summary>The voice, one of <see cref="SpeechSynthesizer.Voices"/>. Null: the service picks by <see cref="Language"/>.</summary>
    public SpeechVoice? Voice { get; init; }

    /// <summary>Speed as a multiple of the normal rate: 0.1 to 10, default 1. Out of range values are clamped.</summary>
    public double Rate
    {
        get => _rate;
        init => _rate = Clamp(value, 0.1, 10, 1);
    }

    /// <summary>Pitch as a multiple of the voice's normal pitch: 0 to 2, default 1. Out of range values are clamped.</summary>
    public double Pitch
    {
        get => _pitch;
        init => _pitch = Clamp(value, 0, 2, 1);
    }

    /// <summary>Loudness: 0 (silent) to 1 (full), default 1. Out of range values are clamped.</summary>
    public double Volume
    {
        get => _volume;
        init => _volume = Clamp(value, 0, 1, 1);
    }

    /// <summary>Raised when the voice starts to be heard.</summary>
    public event Action? Started;

    /// <summary>Raised as speech reaches each word, on services that report words (<see cref="SpeechCapabilities.WordBoundaries"/>).</summary>
    public event Action<SpeechBoundary>? Boundary;

    /// <summary>Raised when <see cref="SpeechSynthesizer.Pause"/> stopped this utterance.</summary>
    public event Action? Paused;

    /// <summary>Raised when <see cref="SpeechSynthesizer.Resume"/> continued this utterance.</summary>
    public event Action? Resumed;

    /// <summary>Raised once when the utterance is over: <see cref="SpeechError.None"/> when it was spoken to its end, otherwise why not.</summary>
    public event Action<SpeechError>? Finished;


    internal void FireStarted() => Call(Started);

    internal void FireBoundary(SpeechBoundary b)
    {
        try
        {
            Boundary?.Invoke(b);
        }
        catch (Exception)
        {
        }
    }

    internal void FirePaused() => Call(Paused);

    internal void FireResumed() => Call(Resumed);

    internal void FireFinished(SpeechError e)
    {
        try
        {
            Finished?.Invoke(e);
        }
        catch (Exception)
        {
        }
    }

    private static void Call(Action? handler)
    {
        try
        {
            handler?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    private static double Clamp(double v, double min, double max, double nan) => double.IsNaN(v) ? nan : Math.Min(max, Math.Max(min, v));
}

/// <summary>What <see cref="SpeechUtterance.Boundary"/> reports.</summary>
/// <param name="CharIndex">Index in <see cref="SpeechUtterance.Text"/>, in UTF-16 units, of the first unit of the word.</param>
/// <param name="CharLength">Length of the word in units; 0 when the service does not say (then the word runs to the next break).</param>
public readonly record struct SpeechBoundary(int CharIndex, int CharLength);

/// <summary>
/// One utterance on its way through the service, as <see cref="SpeechSynthesizer.Speak"/> returns it. The events are on <see cref="SpeechUtterance"/>, set before speaking so none is missed, and come in this order:
/// <see cref="SpeechUtterance.Started"/>, any number of <see cref="SpeechUtterance.Boundary"/>, <see cref="SpeechUtterance.Paused"/> and <see cref="SpeechUtterance.Resumed"/>, and <see cref="SpeechUtterance.Finished"/> exactly once.
/// An utterance removed before it started only gets <see cref="SpeechUtterance.Finished"/>.
/// </summary>
/// <remarks>
/// Threading: the utterance's events are raised on a thread of the platform's speech service, never while a lock of this library is held, so a handler may call
/// back into <see cref="SpeechSynthesizer"/>. A UI app posts the work to its UI thread. A handler that throws is ignored.
/// </remarks>
public sealed class SpeechSpeaking
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource<SpeechError> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;
    private bool _finished;
    private bool _paused;

    internal SpeechSpeaking(SpeechUtterance utterance, Action<SpeechSpeaking> onFinished)
    {
        Utterance = utterance;
        OnFinished = onFinished;
    }

    /// <summary>The request.</summary>
    public SpeechUtterance Utterance { get; }

    /// <summary>Completes when the utterance is over, with the same value <see cref="SpeechUtterance.Finished"/> carries. Never faults.</summary>
    public Task<SpeechError> Completion => _done.Task;

    /// <summary>True once <see cref="SpeechUtterance.Started"/> was raised.</summary>
    public bool HasStarted
    {
        get
        {
            lock (_gate)
            {
                return _started;
            }
        }
    }

    /// <summary>True until <see cref="SpeechUtterance.Finished"/> was raised.</summary>
    public bool IsPending
    {
        get
        {
            lock (_gate)
            {
                return !_finished;
            }
        }
    }

    internal Action<SpeechSpeaking> OnFinished { get; }

    // Backend hooks: each is idempotent and keeps the event order, so a backend that reports twice or out of order cannot confuse a caller.
    internal void RaiseStarted()
    {
        lock (_gate)
        {
            if (_started || _finished)
            {
                return;
            }

            _started = true;
        }

        Utterance.FireStarted();
    }

    internal void RaiseBoundary(int index, int length)
    {
        var text = Utterance.Text;
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            if (!_started)
            {
                _started = true;
                Utterance.FireStarted();
            }
        }

        if (index < 0 || index > text.Length || length < 0 || length > text.Length - index)
        {
            return; // a bound the service made up is dropped, not passed on
        }

        Utterance.FireBoundary(new SpeechBoundary(index, length));
    }

    internal void RaisePaused()
    {
        lock (_gate)
        {
            if (_finished || _paused)
            {
                return;
            }

            _paused = true;
        }

        Utterance.FirePaused();
    }

    internal void RaiseResumed()
    {
        lock (_gate)
        {
            if (_finished || !_paused)
            {
                return;
            }

            _paused = false;
        }

        Utterance.FireResumed();
    }

    internal void RaiseFinished(SpeechError error)
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
        }

        OnFinished(this);
        Utterance.FireFinished(error);
        _done.TrySetResult(error);
    }
}

/// <summary>What one platform's speech service provides; <see cref="SpeechSynthesizer"/> adds the queue bookkeeping on top.</summary>
internal interface ISpeechBackend : IDisposable
{
    SpeechCapabilities Capabilities { get; }

    /// <summary>Raised when the list of voices may have changed.</summary>
    event Action? VoicesChanged;

    IReadOnlyList<SpeechVoice> GetVoices();

    /// <summary>Queues the utterance behind the ones already queued. Reports through the handle's Raise methods, on any thread.</summary>
    void Speak(SpeechSpeaking speaking);

    /// <summary>Stops the current utterance and drops the queued ones; every one of them gets <c>RaiseFinished(Canceled)</c>.</summary>
    void Cancel();

    void Pause();

    void Resume();
}

/// <summary>
/// The operating system's speech synthesis behind one API shaped for the W3C Web Speech API's <c>speechSynthesis</c>: a list of voices, a queue
/// of utterances with rate, pitch, volume, voice and language, <see cref="Cancel"/>, <see cref="Pause"/> and <see cref="Resume"/>, and the
/// start, boundary and end events of each utterance.
/// </summary>
/// <remarks>
/// <para>Windows speaks through SAPI 5 (<c>ISpVoice</c>), macOS and iOS through <c>AVSpeechSynthesizer</c>, Android through
/// <c>TextToSpeech</c>, and Linux through Speech Dispatcher over its SSIP socket. The browser has its own <c>speechSynthesis</c>, so
/// <see cref="Create"/> reports it unavailable there. See docs/speech.md for what each system reports.</para>
/// <para>Threading: every member may be called from any thread. On macOS and iOS the system delivers its events on the main run loop, so those
/// events arrive only while the app's loop runs. On Android calls are made on the app thread. Events are raised on the service's own thread.</para>
/// </remarks>
public sealed class SpeechSynthesizer : IDisposable
{
    private readonly ISpeechBackend _backend;
    private readonly object _gate = new();
    private readonly List<SpeechSpeaking> _pending = [];
    private int _disposed;

    private SpeechSynthesizer(ISpeechBackend backend)
    {
        _backend = backend;
        _backend.VoicesChanged += OnVoicesChanged;
    }

    /// <summary>Raised, on a thread of the speech service, when the set of voices may have changed. Read <see cref="Voices"/> again.</summary>
    public event Action? VoicesChanged;

    /// <summary>What this platform's service can do.</summary>
    public SpeechCapabilities Capabilities => _backend.Capabilities;

    /// <summary>Whether a service can be reached now. False means <see cref="Create"/> throws <see cref="SpeechUnavailableException"/>.</summary>
    /// <remarks>Opens and closes a connection to find out, so ask once and keep the synthesizer.</remarks>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                using var s = Create();
                return true;
            }
            catch (SpeechUnavailableException)
            {
                return false;
            }
        }
    }

    /// <summary>The installed voices, with the one for the user's language marked <see cref="SpeechVoice.IsDefault"/>. Empty when the service has none.</summary>
    /// <exception cref="ObjectDisposedException">The synthesizer was disposed.</exception>
    public IReadOnlyList<SpeechVoice> Voices
    {
        get
        {
            ThrowIfDisposed();
            return _backend.GetVoices();
        }
    }

    /// <summary>True while an utterance has started and not finished.</summary>
    public bool IsSpeaking
    {
        get
        {
            lock (_gate)
            {
                return _pending.Exists(p => p.HasStarted);
            }
        }
    }

    /// <summary>The number of utterances queued behind the one being spoken, not counting it.</summary>
    public int QueuedCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count(p => !p.HasStarted);
            }
        }
    }

    /// <summary>Connects to this platform's speech service.</summary>
    /// <returns>The synthesizer. Dispose it when done; that stops any speech it started.</returns>
    /// <exception cref="SpeechUnavailableException">The platform has no speech service, or it cannot be reached (on Linux, no Speech Dispatcher answers on its socket).</exception>
    public static SpeechSynthesizer Create() => new(Open());

    /// <summary>Wraps a backend the caller made, for tests.</summary>
    internal static SpeechSynthesizer FromBackend(ISpeechBackend backend) => new(backend);

    private static ISpeechBackend Open()
    {
        if (OperatingSystem.IsBrowser())
        {
            throw new SpeechUnavailableException("the browser has its own speechSynthesis, which the page uses directly");
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsSpeechBackend.Open();
        }

        if (OperatingSystem.IsMacOS())
        {
            return AppleSpeechBackend.Open();
        }

        if (OperatingSystem.IsIOS())
        {
            return AppleSpeechBackend.Open();
        }

        if (OperatingSystem.IsAndroid())
        {
            return AndroidSpeechBackend.Open();
        }

        return SpeechDispatcherBackend.Open(null);
    }

    /// <summary>Queues an utterance behind the ones already queued.</summary>
    /// <param name="utterance">The request.</param>
    /// <returns>The handle that reports its events.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="utterance"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The synthesizer was disposed.</exception>
    public SpeechSpeaking Speak(SpeechUtterance utterance)
    {
        ArgumentNullException.ThrowIfNull(utterance);
        ThrowIfDisposed();
        var speaking = new SpeechSpeaking(utterance, Forget);
        lock (_gate)
        {
            _pending.Add(speaking);
        }

        try
        {
            _backend.Speak(speaking);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The utterance never reached the service: it ends with an error instead of hanging in the queue.
            speaking.RaiseFinished(e is SpeechUnavailableException ? SpeechError.SynthesisUnavailable : SpeechError.SynthesisFailed);
        }

        return speaking;
    }

    /// <summary>Stops the utterance being spoken and removes the queued ones. Each of them finishes with <see cref="SpeechError.Canceled"/>. Does nothing when the queue is empty.</summary>
    /// <exception cref="ObjectDisposedException">The synthesizer was disposed.</exception>
    public void Cancel()
    {
        ThrowIfDisposed();
        SpeechSpeaking[] open;
        lock (_gate)
        {
            open = [.. _pending];
        }

        if (open.Length == 0)
        {
            return;
        }

        _backend.Cancel();

        // A service that reports its own cancellation has done this already; the ones it forgot are finished here.
        foreach (var s in open)
        {
            s.RaiseFinished(SpeechError.Canceled);
        }
    }

    /// <summary>Pauses the utterance being spoken; the queue is kept. Does nothing when the service cannot pause (see <see cref="Capabilities"/>).</summary>
    /// <exception cref="ObjectDisposedException">The synthesizer was disposed.</exception>
    public void Pause()
    {
        ThrowIfDisposed();
        if (_backend.Capabilities.Pause)
        {
            _backend.Pause();
        }
    }

    /// <summary>Continues after <see cref="Pause"/>.</summary>
    /// <exception cref="ObjectDisposedException">The synthesizer was disposed.</exception>
    public void Resume()
    {
        ThrowIfDisposed();
        if (_backend.Capabilities.Pause)
        {
            _backend.Resume();
        }
    }

    /// <summary>Stops any speech this synthesizer started and closes the connection. Pending utterances finish as <see cref="SpeechError.Canceled"/>.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SpeechSpeaking[] open;
        lock (_gate)
        {
            open = [.. _pending];
        }

        _backend.VoicesChanged -= OnVoicesChanged;
        try
        {
            _backend.Cancel();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
        }

        _backend.Dispose();
        foreach (var s in open)
        {
            s.RaiseFinished(SpeechError.Canceled);
        }
    }

    private void OnVoicesChanged()
    {
        try
        {
            VoicesChanged?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    private void Forget(SpeechSpeaking s)
    {
        lock (_gate)
        {
            _pending.Remove(s);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}

/// <summary>Shared helpers of the backends.</summary>
internal static class SpeechText
{
    /// <summary>Writes a line to standard error when <c>ONEPLATFORM_SPEECH_TRACE</c> is set, so a service's refusal can be seen.</summary>
    public static void Trace(string message)
    {
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_SPEECH_TRACE") is { Length: > 0 })
        {
            Console.Error.WriteLine("speech: " + message);
        }
    }

    /// <summary>"en_US.UTF-8" and "en_US" become "en-US"; an empty or <c>C</c> tag stays empty.</summary>
    public static string Tag(string tag)
    {
        var cut = tag.IndexOfAny(['.', '@']);
        if (cut >= 0)
        {
            tag = tag[..cut];
        }

        tag = tag.Replace('_', '-').Trim();
        return tag is "C" or "POSIX" ? "" : tag;
    }

    /// <summary>The user's language as a tag from the locale environment or the culture; <c>en-US</c> as the last resort.</summary>
    public static string UserLanguage()
    {
        foreach (var name in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(v) && Tag(v) is { Length: > 0 } t)
            {
                return t;
            }
        }

        var culture = CultureInfo.CurrentUICulture.Name;
        return culture.Length > 0 ? culture : "en-US";
    }

    /// <summary>The voice to use for a language: an exact tag, else any voice of the same primary language, else the default voice.</summary>
    public static SpeechVoice? Match(IReadOnlyList<SpeechVoice> voices, string? language)
    {
        if (voices.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(language))
        {
            var tag = Tag(language);
            var exact = voices.FirstOrDefault(v => v.Language.Equals(tag, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var primary = tag.Split('-')[0];
            var same = voices.FirstOrDefault(v => v.Language.Split('-')[0].Equals(primary, StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                return same;
            }
        }

        return voices.FirstOrDefault(v => v.IsDefault) ?? voices[0];
    }

    /// <summary>The words of a text as (index, length) in UTF-16 units: runs of letters, digits and marks, joined across an apostrophe between letters.</summary>
    public static List<(int Start, int Length)> Words(string text)
    {
        var words = new List<(int, int)>();
        var i = 0;
        while (i < text.Length)
        {
            if (!IsWordChar(text[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < text.Length && (IsWordChar(text[i]) || (IsApostrophe(text[i]) && i > start && i + 1 < text.Length && IsWordChar(text[i + 1]))))
            {
                i++;
            }

            words.Add((start, i - start));
        }

        return words;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || char.IsSurrogate(c)
        || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static bool IsApostrophe(char c) => c is '\'' or '\u2019';
}
