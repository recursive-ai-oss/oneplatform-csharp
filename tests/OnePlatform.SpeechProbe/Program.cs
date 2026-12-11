// Usage: SpeechProbe [--volume 0..1] [--text "words to say"] [--lang en-US]
// Steps: list the voices, speak a short text and print its events with times, speak a long text and cancel it once it has started,
// then speak two texts and cancel with one still queued. Pass --volume 0 where nothing may be heard.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using OnePlatform;
using OnePlatform.Speech;

var volume = 1.0;
var text = "Hello from the platform speech service. This is a short test.";
string? lang = null;
for (var i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--volume": volume = double.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
        case "--text": text = args[i + 1]; break;
        case "--lang": lang = args[i + 1]; break;
    }
}

// --headless-app: serve the waits through a headless PlatformApp's PumpEvents instead of the probe's own run loop, as an app with no window does.
PlatformApp? headless = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--headless-app")
    {
        headless = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Hook.Pump = ms => headless.PumpEvents(ms);
    }
}

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
    {
        failures++;
    }
}

SpeechSynthesizer synth;
try
{
    synth = SpeechSynthesizer.Create();
}
catch (SpeechUnavailableException e)
{
    Console.WriteLine("UNAVAILABLE " + e.Requirement);
    return 2;
}

// --idle <seconds>: with a synthesizer open and nothing speaking, pump as an idle app does and report the process's CPU time.
var idleAt = Array.IndexOf(args, "--idle");
if (idleAt >= 0 && idleAt + 1 < args.Length && int.TryParse(args[idleAt + 1], out var idleSeconds))
{
    var self = System.Diagnostics.Process.GetCurrentProcess();
    var start = self.TotalProcessorTime;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    while (clock.Elapsed.TotalSeconds < idleSeconds)
    {
        Hook.Pump(1000);
    }

    self.Refresh();
    Console.WriteLine($"idle: pid {self.Id}, {clock.Elapsed.TotalSeconds:F0} s wall, {(self.TotalProcessorTime - start).TotalMilliseconds:F0} ms CPU");
    synth.Dispose();
    return 0;
}

using (synth)
{
    Console.WriteLine($"capabilities: {synth.Capabilities}");
    var voices = synth.Voices;
    Console.WriteLine($"voices: {voices.Count}");
    foreach (var v in voices.Take(8))
    {
        Console.WriteLine($"  {(v.IsDefault ? "*" : " ")} {v.Name} [{v.Language}] local={v.IsLocal} id={v.Id}");
    }

    Check(voices.Count > 0, "at least one voice");

    // 1. events of one utterance
    var clock = Stopwatch.StartNew();
    var log = new List<string>();
    var words = new List<(int, int)>();
    var u = new SpeechUtterance(text) { Volume = volume, Language = lang };
    u.Started += () => { lock (log) { log.Add("start"); } Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms start"); };
    u.Boundary += b => { lock (log) { log.Add("boundary"); words.Add((b.CharIndex, b.CharLength)); } Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms boundary {b.CharIndex}+{b.CharLength} \"{Slice(text, b)}\""); };
    u.Finished += e => { lock (log) { log.Add("end " + e); } Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms finished {e}"); };
    var s = synth.Speak(u);
    var result = Wait(s.Completion, 40);
    Check(result == SpeechError.None, $"utterance spoken to its end ({result})");
    lock (log)
    {
        Check(log.Count > 0 && log[0] == "start", "start is the first event");
        Check(log[^1] == "end None", "end is the last event");
        Check(log.Count(x => x == "start") == 1 && log.Count(x => x.StartsWith("end", StringComparison.Ordinal)) == 1, "start and end once each");
    }

    Console.WriteLine(synth.Capabilities.WordBoundaries ? $"boundaries seen: {words.Count}" : "(this service reports no word boundaries)");
    if (synth.Capabilities.WordBoundaries)
    {
        Check(words.Count > 0, "word boundaries reported");
        Check(words.All(w => w.Item1 >= 0 && w.Item1 + w.Item2 <= text.Length), "boundaries lie inside the text");
        Check(words.Zip(words.Skip(1)).All(p => p.Second.Item1 >= p.First.Item1), "boundaries move forward");
    }

    // 2. cancel in the middle of an utterance
    var longText = string.Join(' ', Enumerable.Repeat("This sentence goes on and on so that there is time to stop it.", 20));
    var long1 = new SpeechUtterance(longText) { Volume = volume, Language = lang };
    var started = new ManualResetEventSlim();
    long1.Started += started.Set;
    var s1 = synth.Speak(long1);
    Check(PumpUntil(started, 20), "long utterance started");
    Pump(300);
    var t0 = Stopwatch.StartNew();
    synth.Cancel();
    var r1 = Wait(s1.Completion, 10);
    Check(r1 == SpeechError.Canceled, $"cancel mid-utterance finishes it as Canceled ({r1}) in {t0.ElapsedMilliseconds} ms");
    Check(!synth.IsSpeaking && synth.QueuedCount == 0, "nothing speaking or queued after cancel");

    // 3. cancel with one queued behind
    var a = synth.Speak(new SpeechUtterance(longText) { Volume = volume, Language = lang });
    var b2 = synth.Speak(new SpeechUtterance("This one never gets its turn.") { Volume = volume, Language = lang });
    Pump(500);
    synth.Cancel();
    var ra = Wait(a.Completion, 10);
    var rb = Wait(b2.Completion, 10);
    Check(ra == SpeechError.Canceled && rb == SpeechError.Canceled, $"cancel finishes the running and the queued one as Canceled ({ra}, {rb})");

    // 4. still usable after cancel
    var again = synth.Speak(new SpeechUtterance("Again.") { Volume = volume, Language = lang });
    var ar = Wait(again.Completion, 20);
    Check(ar == SpeechError.None, $"a new utterance after cancel is spoken ({ar})");

    // 5. pause and resume
    if (synth.Capabilities.Pause)
    {
        var pl = new SpeechUtterance(longText) { Volume = volume, Language = lang };
        var paused = new ManualResetEventSlim();
        var resumed = new ManualResetEventSlim();
        var pstart = new ManualResetEventSlim();
        pl.Started += pstart.Set;
        pl.Paused += paused.Set;
        pl.Resumed += resumed.Set;
        var ps = synth.Speak(pl);
        Check(PumpUntil(pstart, 20), "utterance to pause started");
        Pump(300);
        synth.Pause();
        Check(PumpUntil(paused, 10), "paused event after Pause");
        synth.Resume();
        Check(PumpUntil(resumed, 10), "resumed event after Resume");
        synth.Cancel();
        Wait(ps.Completion, 10);
    }
}

Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

static string Slice(string text, SpeechBoundary b) => b.CharIndex + b.CharLength <= text.Length ? text.Substring(b.CharIndex, b.CharLength) : "?";

static SpeechError Wait(Task<SpeechError> task, int seconds)
{
    var end = Environment.TickCount64 + seconds * 1000L;
    while (!task.IsCompleted && Environment.TickCount64 < end)
    {
        Pump(20);
    }

    return task.IsCompleted ? task.Result : (SpeechError)(-1);
}

static bool PumpUntil(ManualResetEventSlim e, int seconds)
{
    var end = Environment.TickCount64 + seconds * 1000L;
    while (!e.IsSet && Environment.TickCount64 < end)
    {
        Pump(20);
    }

    return e.IsSet;
}

// macOS and iOS deliver the synthesizer's callbacks on the main queue, which is only served while the main run loop runs.
static void Pump(int ms) => Hook.Pump(ms);

internal static unsafe class Hook
{
    // Replaced by --headless-app; the default runs the main run loop on macOS, which is what delivers the synthesizer's callbacks there.
    public static Action<int> Pump = Default;

    private static void Default(int ms)
    {
        if (OperatingSystem.IsMacOS())
        {
            var lib = NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
            var mode = *(nint*)NativeLibrary.GetExport(lib, "kCFRunLoopDefaultMode");
            ((delegate* unmanaged<nint, double, byte, int>)NativeLibrary.GetExport(lib, "CFRunLoopRunInMode"))(mode, ms / 1000.0, 0);
        }
        else
        {
            Thread.Sleep(ms);
        }
    }
}
