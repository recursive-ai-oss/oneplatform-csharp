using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OnePlatform.Shell;

namespace OnePlatform.Speech;

/// <summary>
/// Windows' Speech API 5 (Microsoft Learn, "Microsoft Speech API (SAPI) 5.4": <c>ISpVoice</c>, <c>ISpObjectToken</c>), reached through the COM
/// vtables directly like the spell checker. SAPI speaks and reports events by itself, with the word being spoken, which the newer
/// <c>Windows.Media.SpeechSynthesis</c> does not: that API only produces an audio stream the app must play.
/// </summary>
/// <remarks>
/// Rate and volume belong to the voice object and not to a queued utterance, so this backend keeps its own queue and gives SAPI one utterance
/// at a time, setting voice, rate and volume before each. Everything runs on one worker thread in the multithreaded apartment; SAPI's
/// notifications arrive on an event handle the worker waits on.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsSpeechBackend : ISpeechBackend
{
    private const string TokensKey = @"SOFTWARE\Microsoft\Speech\Voices\Tokens";
    private const string VoicesKey = @"SOFTWARE\Microsoft\Speech\Voices";

    // SPEVENTENUM
    private const int StartInputStream = 1;
    private const int EndInputStream = 2;
    private const int WordBoundary = 5;

    // SPEAKFLAGS: SPF_ASYNC, SPF_PURGEBEFORESPEAK, SPF_IS_NOT_XML
    private const uint Async = 1;
    private const uint PurgeBeforeSpeak = 2;
    private const uint IsNotXml = 16;

    private static readonly Guid s_clsidVoice = new("96749377-3391-11D2-9EE3-00C04F797396");
    private static readonly Guid s_iidVoice = new("6C44DF74-72B9-4992-A1EC-EF996E0422D4");
    private static readonly Guid s_clsidMemoryStream = new("5FB7EF7D-DFF4-468A-B6B7-2FCBD188F994");
    private static readonly Guid s_iidUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid s_clsidToken = new("EF411752-3736-4CB4-9C8C-8EF4CCB58EFE");
    private static readonly Guid s_iidToken = new("14056589-E16C-11D2-BB90-00C04F8EE6C0");

    // ISpVoice's vtable: IUnknown (0-2), ISpNotifySource (3-9), ISpEventSource (10-12), then ISpVoice's own methods.
    private const int SlotSetNotifyWin32Event = 7;
    private const int SlotGetNotifyEventHandle = 9;
    private const int SlotSetInterest = 10;
    private const int SlotGetEvents = 11;
    private const int SlotSetOutput = 13;
    private const int SlotPause = 16;
    private const int SlotResume = 17;
    private const int SlotSetVoice = 18;
    private const int SlotSpeak = 20;
    private const int SlotSetRate = 28;
    private const int SlotSetVolume = 30;
    // ISpObjectToken: ISpDataKey (3-14), then SetId.
    private const int SlotTokenSetId = 15;

    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Queue<SpeechSpeaking> _queue = new();
    private readonly ManualResetEvent _ready = new(false);
    private Exception? _startFailure;
    private volatile bool _stop;
    private nint _voice;
    private SpeechSpeaking? _current;
    private bool _paused;
    private IReadOnlyList<SpeechVoice>? _voices;

    // The default constructor runs the worker; Open waits for it to say whether SAPI came up.
    private WindowsSpeechBackend()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "OnePlatform speech" };
        _thread.Start();
    }

    public event Action? VoicesChanged
    {
        add { }
        remove { }
    }

    // SAPI takes rate and volume but its pitch is only reachable through markup, which would shift the word offsets it reports.
    public SpeechCapabilities Capabilities => new(Voices: true, WordBoundaries: true, Pause: true, Pitch: false, Volume: true);

    public static WindowsSpeechBackend Open()
    {
        var backend = new WindowsSpeechBackend();
        backend._ready.WaitOne();
        if (backend._startFailure is { } failure)
        {
            backend.Dispose();
            throw new SpeechUnavailableException("Windows' speech service (SAPI) could not be started: " + failure.Message, failure);
        }

        return backend;
    }

    private static nint Slot(nint o, int index) => (*(nint**)o)[index];

    private void Loop()
    {
        WaitHandle? notify = null;
        try
        {
            _ = ShellNative.CoInitializeEx(0, 0x0 /* COINIT_MULTITHREADED */);
            var hr = ShellNative.CoCreateInstance(s_clsidVoice, 0, 0x1 /* CLSCTX_INPROC_SERVER */, s_iidVoice, out _voice);
            if (hr < 0 || _voice == 0)
            {
                throw new PlatformException($"CoCreateInstance(SpVoice) failed with 0x{hr:X8}.");
            }

            if (Environment.GetEnvironmentVariable("ONEPLATFORM_SPEECH_NULL_OUTPUT") is { Length: > 0 } and not "0")
            {
                UseMemoryOutput();
            }

            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(_voice, SlotSetNotifyWin32Event))(_voice), "SetNotifyWin32Event");
            var handle = ((delegate* unmanaged[Stdcall]<nint, nint>)Slot(_voice, SlotGetNotifyEventHandle))(_voice);
            if (handle == 0)
            {
                throw new PlatformException("SAPI gave no notification handle.");
            }

            notify = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(handle, false) };

            // Events to receive: input stream start and end, and word boundaries. SPFEI_FLAGCHECK is bits 30 and 33.
            var interest = (1UL << StartInputStream) | (1UL << EndInputStream) | (1UL << WordBoundary) | (1UL << 30) | (1UL << 33);
            Check(((delegate* unmanaged[Stdcall]<nint, ulong, ulong, int>)Slot(_voice, SlotSetInterest))(_voice, interest, interest), "SetInterest");
        }
        catch (Exception e) when (e is PlatformException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            _startFailure = e;
            _ready.Set();
            return;
        }

        _ready.Set();
        var handles = new[] { _wake, notify };
        while (!_stop)
        {
            WaitHandle.WaitAny(handles);
            while (_work.TryDequeue(out var job))
            {
                RunGuarded(job);
            }

            RunGuarded(DrainEvents);
        }

        Release(_voice);
        _voice = 0;
    }

    // A machine with no sound device (a server, a build VM) has no default audio output, and Speak then fails with SPERR_NOT_FOUND. With
    // ONEPLATFORM_SPEECH_NULL_OUTPUT set, the voice writes its audio to a memory stream (SpMemoryStream) that nobody plays: events and timing
    // of synthesis still happen, so a program can be tested there.
    private void UseMemoryOutput()
    {
        var hr = ShellNative.CoCreateInstance(s_clsidMemoryStream, 0, 0x1, s_iidUnknown, out var stream);
        if (hr < 0 || stream == 0)
        {
            throw new SapiException($"CoCreateInstance(SpMemoryStream) failed with 0x{hr:X8}.", hr);
        }

        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int>)Slot(_voice, SlotSetOutput))(_voice, stream, 1), "SetOutput");
        }
        finally
        {
            Release(stream);
        }
    }

    private static void RunGuarded(Action job)
    {
        try
        {
            job();
        }
        catch (Exception e) when (e is PlatformException or InvalidOperationException)
        {
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new SapiException($"SAPI {what} failed with 0x{hr:X8}.", hr);
        }
    }

    private static void Release(nint o)
    {
        if (o != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(o, 2))(o);
        }
    }

    private void Post(Action job)
    {
        if (_stop)
        {
            return;
        }

        _work.Enqueue(job);
        _wake.Set();
    }

    // SPEVENT on 64-bit Windows: 16 bits of event id and 16 of parameter type, the stream number, the audio offset, wParam, lParam.
    private struct SpEvent
    {
        public uint IdAndType;
        public uint StreamNumber;
        public ulong AudioOffset;
        public nuint WParam;
        public nint LParam;
    }

    private void DrainEvents()
    {
        while (_voice != 0)
        {
            SpEvent ev = default;
            uint fetched = 0;
            var hr = ((delegate* unmanaged[Stdcall]<nint, uint, SpEvent*, uint*, int>)Slot(_voice, SlotGetEvents))(_voice, 1, &ev, &fetched);
            if (hr < 0 || fetched == 0)
            {
                return;
            }

            var id = (int)(ev.IdAndType & 0xFFFF);
            var current = _current;
            switch (id)
            {
                case StartInputStream:
                    current?.RaiseStarted();
                    break;
                case WordBoundary:
                    // wParam is the length of the word, lParam its position in the text, both in characters of the text given to Speak.
                    if (current is not null && ev.LParam >= 0 && ev.LParam <= int.MaxValue && ev.WParam <= int.MaxValue)
                    {
                        current.RaiseBoundary((int)ev.LParam, (int)ev.WParam);
                    }

                    break;
                case EndInputStream:
                    _current = null;
                    current?.RaiseFinished(SpeechError.None);
                    StartNext();
                    break;
            }
        }
    }

    public IReadOnlyList<SpeechVoice> GetVoices()
    {
        if (_voices is { } cached)
        {
            return cached;
        }

        var list = new List<SpeechVoice>();
        using var tokens = Registry.LocalMachine.OpenSubKey(TokensKey);
        var defaultId = Registry.CurrentUser.OpenSubKey(VoicesKey)?.GetValue("DefaultTokenId") as string
            ?? Registry.LocalMachine.OpenSubKey(VoicesKey)?.GetValue("DefaultTokenId") as string;
        if (tokens is not null)
        {
            foreach (var name in tokens.GetSubKeyNames().Take(1000))
            {
                using var token = tokens.OpenSubKey(name);
                using var attributes = token?.OpenSubKey("Attributes");
                if (token is null || attributes is null)
                {
                    continue;
                }

                var id = @"HKEY_LOCAL_MACHINE\" + TokensKey + @"\" + name;
                var display = attributes.GetValue("Name") as string ?? token.GetValue("") as string ?? name;
                list.Add(new SpeechVoice(id, display, LanguageOf(attributes.GetValue("Language") as string), string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase), true));
            }
        }

        if (!list.Exists(v => v.IsDefault) && SpeechText.Match(list, SpeechText.UserLanguage()) is { } pick)
        {
            list = [.. list.Select(v => v == pick ? v with { IsDefault = true } : v)];
        }

        return _voices = list;
    }

    // The Language attribute is a list of hexadecimal Windows language ids ("409;9"); the first is the voice's own.
    internal static unsafe string LanguageOf(string? attribute)
    {
        if (string.IsNullOrEmpty(attribute))
        {
            return "";
        }

        var first = attribute.Split(';')[0];
        if (int.TryParse(first, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var lcid) && lcid is > 0 and < 0xFFFF)
        {
            // The culture tables are not available when the app runs with invariant globalization, so ask Windows itself.
            var name = stackalloc char[85]; // LOCALE_NAME_MAX_LENGTH
            var n = WindowsSpeechNative.LCIDToLocaleName((uint)lcid, name, 85, 0);
            if (n > 1)
            {
                return new string(name, 0, n - 1);
            }
        }

        return "";
    }

    public void Speak(SpeechSpeaking speaking)
    {
        Post(() =>
        {
            _queue.Enqueue(speaking);
            if (_current is null && !_paused)
            {
                StartNext();
            }
        });
    }

    private void StartNext()
    {
        while (_current is null && _queue.Count > 0)
        {
            var next = _queue.Dequeue();
            if (!next.IsPending)
            {
                continue;
            }

            var u = next.Utterance;
            if (string.IsNullOrEmpty(u.Text))
            {
                next.RaiseStarted();
                next.RaiseFinished(SpeechError.None);
                continue;
            }

            try
            {
                SetVoice(u);
                // SAPI's rate is -10 to 10, each step about 12% (a factor of 3 over the whole range); volume is 0 to 100.
                var rate = (int)Math.Round(10 * Math.Log(u.Rate) / Math.Log(3));
                Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(_voice, SlotSetRate))(_voice, Math.Clamp(rate, -10, 10)), "SetRate");
                Check(((delegate* unmanaged[Stdcall]<nint, ushort, int>)Slot(_voice, SlotSetVolume))(_voice, (ushort)Math.Round(u.Volume * 100)), "SetVolume");
                uint stream = 0;
                fixed (char* text = u.Text)
                {
                    Check(((delegate* unmanaged[Stdcall]<nint, char*, uint, uint*, int>)Slot(_voice, SlotSpeak))(_voice, text, Async | IsNotXml, &stream), "Speak");
                }

                _current = next;
            }
            catch (PlatformException e)
            {
                SpeechText.Trace("SAPI: " + e.Message);
                // SPERR_NOT_FOUND from Speak is the missing default audio output; 0x80045... codes for a device in use are the busy case.
                next.RaiseFinished(e is SapiException { HResult: unchecked((int)0x8004503A) } ? SpeechError.AudioHardware : SpeechError.SynthesisFailed);
            }
        }
    }

    private void SetVoice(SpeechUtterance u)
    {
        var chosen = u.Voice ?? SpeechText.Match(GetVoices(), u.Language is { Length: > 0 } l ? l : null);
        if (chosen is null)
        {
            return;
        }

        var hr = ShellNative.CoCreateInstance(s_clsidToken, 0, 0x1, s_iidToken, out var token);
        if (hr < 0 || token == 0)
        {
            throw new PlatformException($"CoCreateInstance(SpObjectToken) failed with 0x{hr:X8}.");
        }

        try
        {
            fixed (char* id = chosen.Id)
            {
                // A null category and the full token path; the last argument says do not create the token if it is missing.
                var set = ((delegate* unmanaged[Stdcall]<nint, char*, char*, int, int>)Slot(token, SlotTokenSetId))(token, null, id, 0);
                if (set < 0)
                {
                    throw new PlatformException($"The voice {chosen.Name} is not installed (0x{set:X8}).");
                }
            }

            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(_voice, SlotSetVoice))(_voice, token), "SetVoice");
        }
        finally
        {
            Release(token);
        }
    }

    public void Cancel()
    {
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            var all = _queue.ToArray();
            _queue.Clear();
            var current = _current;
            _current = null;
            _paused = false;
            if (_voice != 0)
            {
                // Speak with no text and the purge flag drops what SAPI holds (SpeechAPI documentation, SPF_PURGEBEFORESPEAK).
                ((delegate* unmanaged[Stdcall]<nint, char*, uint, uint*, int>)Slot(_voice, SlotSpeak))(_voice, null, PurgeBeforeSpeak, null);
                ((delegate* unmanaged[Stdcall]<nint, int>)Slot(_voice, SlotResume))(_voice);
            }

            current?.RaiseFinished(SpeechError.Canceled);
            foreach (var s in all)
            {
                s.RaiseFinished(SpeechError.Canceled);
            }

            done.Set();
        });
        done.Wait(TimeSpan.FromSeconds(5));
    }

    public void Pause() => Post(() =>
    {
        if (_voice != 0 && !_paused)
        {
            _paused = true;
            ((delegate* unmanaged[Stdcall]<nint, int>)Slot(_voice, SlotPause))(_voice);
            _current?.RaisePaused();
        }
    });

    public void Resume() => Post(() =>
    {
        if (_voice != 0 && _paused)
        {
            _paused = false;
            ((delegate* unmanaged[Stdcall]<nint, int>)Slot(_voice, SlotResume))(_voice);
            _current?.RaiseResumed();
            if (_current is null)
            {
                StartNext();
            }
        }
    });

    public void Dispose()
    {
        if (_stop)
        {
            return;
        }

        _stop = true;
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(5));
    }
}

[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsSpeechNative
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "LCIDToLocaleName")]
    internal static partial int LCIDToLocaleName(uint locale, char* name, int cch, uint flags);
}

/// <summary>A SAPI call that failed, with its HRESULT.</summary>
internal sealed class SapiException : PlatformException
{
    public SapiException(string message, int hresult)
        : base(message)
    {
        HResult = hresult;
    }
}
