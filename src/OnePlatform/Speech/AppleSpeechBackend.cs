using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using OnePlatform.Cocoa;

namespace OnePlatform.Speech;

/// <summary>
/// <c>AVSpeechSynthesizer</c> (Apple's AVFoundation reference) on macOS and iOS, through the Objective-C runtime: voices from
/// <c>AVSpeechSynthesisVoice</c>, one <c>AVSpeechUtterance</c> per request, and a delegate class whose callbacks map to the utterance events.
/// The system queues utterances itself. Its delegate callbacks arrive on the main queue, so events flow while the app's main run loop runs.
/// </summary>
internal sealed unsafe class AppleSpeechBackend : ISpeechBackend
{
    private const string AvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";

    // The delegate class is shared by every synthesizer; the utterance object names the request, so one table serves all.
    private static readonly ConcurrentDictionary<nint, (AppleSpeechBackend Owner, SpeechSpeaking Speaking)> s_byUtterance = new();
    private static nint s_delegateClass;

    private readonly nint _synth;
    private readonly nint _delegate;
    private IReadOnlyList<SpeechVoice>? _voices;
    private int _disposed;

    private static int s_open;

    /// <summary>Whether any synthesizer is open.</summary>
    internal static bool IsOpen => Volatile.Read(ref s_open) > 0;

    /// <summary>
    /// Whether a synthesizer has an utterance speaking, paused or queued, so a loop with no window of its own must serve the main run
    /// loop for the delegate's events. An open synthesizer with nothing to say posts none, and the loop can sleep.
    /// </summary>
    internal static bool NeedsRunLoop => IsOpen && !s_byUtterance.IsEmpty;

    /// <summary>Runs the calling thread's run loop for up to <paramref name="seconds"/>, delivering the synthesizer's callbacks. Main thread.</summary>
    internal static void RunMainLoop(double seconds)
    {
        if (NativeLibrary.TryLoad("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", out var cf)
            && NativeLibrary.TryGetExport(cf, "kCFRunLoopDefaultMode", out var modeSymbol)
            && NativeLibrary.TryGetExport(cf, "CFRunLoopRunInMode", out var run))
        {
            ((delegate* unmanaged<nint, double, byte, int>)run)(*(nint*)modeSymbol, seconds, 0);
        }
    }

    private AppleSpeechBackend()
    {
        using var pool = new Pool();
        _synth = Msg.Obj(Msg.Obj(ObjC.Class("AVSpeechSynthesizer"), ObjC.Sel("alloc")), ObjC.Sel("init"));
        _delegate = Msg.Obj(Msg.Obj(DelegateClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
        Msg.Void(_synth, ObjC.Sel("setDelegate:"), _delegate);
        Interlocked.Increment(ref s_open);
    }

    public event Action? VoicesChanged
    {
        add { }
        remove { }
    }

    public SpeechCapabilities Capabilities => new(Voices: true, WordBoundaries: true, Pause: true, Pitch: true, Volume: true);

    public static AppleSpeechBackend Open()
    {
        if (!NativeLibrary.TryLoad(AvFoundation, out _) || ObjC.Class("AVSpeechSynthesizer") == 0)
        {
            throw new SpeechUnavailableException("AVFoundation's speech synthesizer is not available on this system");
        }

        return new AppleSpeechBackend();
    }

    private static nint DelegateClass()
    {
        if (s_delegateClass == 0)
        {
            s_delegateClass = ObjC.DefineClass(
                "OnePlatformSpeechDelegate",
                "NSObject",
                [
                    ("speechSynthesizer:didStartSpeechUtterance:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidStart, "v@:@@"),
                    ("speechSynthesizer:didFinishSpeechUtterance:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidFinish, "v@:@@"),
                    ("speechSynthesizer:didPauseSpeechUtterance:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidPause, "v@:@@"),
                    ("speechSynthesizer:didContinueSpeechUtterance:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidContinue, "v@:@@"),
                    ("speechSynthesizer:didCancelSpeechUtterance:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidCancel, "v@:@@"),
                    ("speechSynthesizer:willSpeakRangeOfSpeechString:utterance:", (nint)(delegate* unmanaged<nint, nint, nint, NSRange, nint, void>)&WillSpeak, "v@:@{_NSRange=QQ}@"),
                ],
                "AVSpeechSynthesizerDelegate");
        }

        return s_delegateClass;
    }

    [UnmanagedCallersOnly]
    private static void DidStart(nint self, nint cmd, nint synth, nint utterance) => With(utterance, s => s.RaiseStarted());

    [UnmanagedCallersOnly]
    private static void DidFinish(nint self, nint cmd, nint synth, nint utterance) => Finish(utterance, SpeechError.None);

    [UnmanagedCallersOnly]
    private static void DidCancel(nint self, nint cmd, nint synth, nint utterance) => Finish(utterance, SpeechError.Canceled);

    [UnmanagedCallersOnly]
    private static void DidPause(nint self, nint cmd, nint synth, nint utterance) => With(utterance, s => s.RaisePaused());

    [UnmanagedCallersOnly]
    private static void DidContinue(nint self, nint cmd, nint synth, nint utterance) => With(utterance, s => s.RaiseResumed());

    [UnmanagedCallersOnly]
    private static void WillSpeak(nint self, nint cmd, nint synth, NSRange range, nint utterance)
    {
        // The range is a word of the utterance's string, in UTF-16 units. A value too big for an int is not ours to trust.
        if (range.Location > int.MaxValue || range.Length > int.MaxValue)
        {
            return;
        }

        var (index, length) = ((int)range.Location, (int)range.Length);
        With(utterance, s => s.RaiseBoundary(index, length));
    }

    private static void With(nint utterance, Action<SpeechSpeaking> act)
    {
        if (s_byUtterance.TryGetValue(utterance, out var e))
        {
            try
            {
                act(e.Speaking);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }

    private static void Finish(nint utterance, SpeechError error)
    {
        if (s_byUtterance.TryRemove(utterance, out var e))
        {
            try
            {
                e.Speaking.RaiseFinished(error);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
            finally
            {
                var u = utterance;
                ObjC.Release(ref u);
            }
        }
    }

    public IReadOnlyList<SpeechVoice> GetVoices()
    {
        if (_voices is not null)
        {
            return _voices;
        }

        using var pool = new Pool();
        var cls = ObjC.Class("AVSpeechSynthesisVoice");
        var array = ObjC.Send(cls, "speechVoices");
        var defaultId = "";
        var def = Msg.Obj(cls, ObjC.Sel("voiceWithLanguage:"), ObjC.Send(cls, "currentLanguageCode"));
        if (def != 0)
        {
            defaultId = ObjC.ToManaged(ObjC.Send(def, "identifier"));
        }

        var list = new List<SpeechVoice>();
        var count = array == 0 ? 0 : (int)Math.Min(Msg.Ret<nuint>(array, ObjC.Sel("count")), 5000);
        for (var i = 0; i < count; i++)
        {
            var v = Msg.Obj(array, ObjC.Sel("objectAtIndex:"), (nuint)i);
            var id = ObjC.ToManaged(ObjC.Send(v, "identifier"));
            list.Add(new SpeechVoice(id, ObjC.ToManaged(ObjC.Send(v, "name")), SpeechText.Tag(ObjC.ToManaged(ObjC.Send(v, "language"))), id == defaultId, true));
        }

        return _voices = list;
    }

    // AVSpeechUtterance's rate runs from 0 (slowest) to 1, with 0.5 as the default. The Web Speech rate is a multiple from 0.1 to 10; the two
    // ends meet if the rate is a decade scale around the default: 0.1 maps to 0, 1 to 0.5 and 10 to 1.
    internal static float Rate(double webRate) => (float)(0.5 + 0.5 * Math.Log10(Math.Clamp(webRate, 0.1, 10)));

    // pitchMultiplier allows 0.5 to 2.0.
    internal static float Pitch(double webPitch) => (float)Math.Clamp(webPitch, 0.5, 2.0);

    public void Speak(SpeechSpeaking speaking)
    {
        var u = speaking.Utterance;
        using var pool = new Pool();
        var utterance = Msg.Obj(Msg.Obj(ObjC.Class("AVSpeechUtterance"), ObjC.Sel("alloc")), ObjC.Sel("initWithString:"), ObjC.NSString(u.Text));
        if (utterance == 0)
        {
            throw new PlatformException("AVSpeechUtterance could not be created.");
        }

        Msg.Void(utterance, ObjC.Sel("setRate:"), Rate(u.Rate));
        Msg.Void(utterance, ObjC.Sel("setPitchMultiplier:"), Pitch(u.Pitch));
        Msg.Void(utterance, ObjC.Sel("setVolume:"), (float)u.Volume);

        var cls = ObjC.Class("AVSpeechSynthesisVoice");
        if (u.Voice is { } chosen)
        {
            var v = Msg.Obj(cls, ObjC.Sel("voiceWithIdentifier:"), ObjC.NSString(chosen.Id));
            if (v != 0)
            {
                Msg.Void(utterance, ObjC.Sel("setVoice:"), v);
            }
            else
            {
                ObjC.Release(ref utterance);
                speaking.RaiseFinished(SpeechError.VoiceUnavailable);
                return;
            }
        }
        else if (u.Language is { Length: > 0 } lang)
        {
            var v = Msg.Obj(cls, ObjC.Sel("voiceWithLanguage:"), ObjC.NSString(SpeechText.Tag(lang)));
            if (v != 0)
            {
                Msg.Void(utterance, ObjC.Sel("setVoice:"), v);
            }
        }

        // The table owns the utterance's reference until the delegate reports its end.
        s_byUtterance[utterance] = (this, speaking);
        Msg.Void(_synth, ObjC.Sel("speakUtterance:"), utterance);
    }

    public void Cancel()
    {
        using var pool = new Pool();
        // AVSpeechBoundaryImmediate is 0. The delegate hears didCancel for each utterance, which finishes them.
        Msg.Ret<byte, nint>(_synth, ObjC.Sel("stopSpeakingAtBoundary:"), 0);
        var mine = s_byUtterance.Where(p => ReferenceEquals(p.Value.Owner, this)).ToArray();
        foreach (var p in mine)
        {
            Finish(p.Key, SpeechError.Canceled);
        }
    }

    public void Pause()
    {
        using var pool = new Pool();
        Msg.Ret<byte, nint>(_synth, ObjC.Sel("pauseSpeakingAtBoundary:"), 0);
    }

    public void Resume()
    {
        using var pool = new Pool();
        Msg.Ret<byte>(_synth, ObjC.Sel("continueSpeaking"));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Decrement(ref s_open);
        using var pool = new Pool();
        Msg.Void(_synth, ObjC.Sel("setDelegate:"), 0);
        Cancel();
        // With no delegate nothing reports these utterances' ends; dropping them keeps a headless loop from serving the run loop for ever.
        foreach (var (utterance, entry) in s_byUtterance)
        {
            if (ReferenceEquals(entry.Owner, this) && s_byUtterance.TryRemove(utterance, out _))
            {
                var u = utterance;
                ObjC.Release(ref u);
            }
        }

        var d = _delegate;
        var s = _synth;
        ObjC.Release(ref d);
        ObjC.Release(ref s);
    }
}
