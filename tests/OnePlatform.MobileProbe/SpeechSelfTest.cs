using System.Diagnostics;
using OnePlatform.Speech;

namespace OnePlatform.MobileProbe;

/// <summary>
/// Speaks through the system's engine at volume 0 and reports, as <c>probe: speech</c> lines, the voices, the event order of one utterance,
/// a cancel in the middle of one, a cancel with one queued behind, and pause and resume. The synthesizer must be driven from the loop's
/// thread on Android and iOS, so the test is a sequence that <see cref="Step"/> advances once per turn of the probe's loop.
/// </summary>
internal sealed class SpeechSelfTest
{
    private const string Text = "Hello from the platform speech service. This is a short test.";
    private readonly IEnumerator<bool> _steps;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _failures;

    public SpeechSelfTest() => _steps = Run().GetEnumerator();

    /// <summary>True once the sequence has finished.</summary>
    public bool Done { get; private set; }

    /// <summary>Advances the sequence; call on the loop's thread.</summary>
    public void Step()
    {
        if (Done)
        {
            return;
        }

        try
        {
            if (!_steps.MoveNext())
            {
                Done = true;
                Console.WriteLine(_failures == 0 ? "probe: speech ALL OK" : $"probe: speech FAILED {_failures}");
            }
        }
        catch (Exception e)
        {
            Done = true;
            Console.WriteLine("probe: speech FAILED " + e.GetType().Name + ": " + e.Message);
        }
    }

    private void Check(bool ok, string what)
    {
        Console.WriteLine("probe: speech " + (ok ? "PASS " : "FAIL ") + what);
        if (!ok)
        {
            _failures++;
        }
    }

    private IEnumerable<bool> Until(Func<bool> condition, int seconds)
    {
        var end = _clock.ElapsedMilliseconds + (seconds * 1000L);
        while (!condition() && _clock.ElapsedMilliseconds < end)
        {
            yield return true;
        }
    }

    private IEnumerable<bool> Run()
    {
        SpeechSynthesizer synth;
        try
        {
            synth = SpeechSynthesizer.Create();
        }
        catch (SpeechUnavailableException e)
        {
            Console.WriteLine("probe: speech UNAVAILABLE " + e.Requirement);
            _failures++;
            yield break;
        }

        using (synth)
        {
            Console.WriteLine($"probe: speech capabilities {synth.Capabilities}");

            // Android's engine starts on first use, so its voices arrive after a short wait.
            foreach (var w in Until(() => synth.Voices.Count > 0, 30))
            {
                yield return w;
            }

            var voices = synth.Voices;
            Console.WriteLine($"probe: speech voices {voices.Count}");
            foreach (var v in voices.Take(5))
            {
                Console.WriteLine($"probe: speech voice {(v.IsDefault ? "*" : " ")} {v.Name} [{v.Language}] local={v.IsLocal}");
            }

            Check(voices.Count > 0, "at least one voice");

            // 1. the events of one utterance
            var log = new List<string>();
            var words = new List<(int Index, int Length)>();
            var u = new SpeechUtterance(Text) { Volume = 0 };
            u.Started += () => { log.Add("start"); Console.WriteLine($"probe: speech {_clock.ElapsedMilliseconds} ms start"); };
            u.Boundary += b => { log.Add("boundary"); words.Add((b.CharIndex, b.CharLength)); Console.WriteLine($"probe: speech {_clock.ElapsedMilliseconds} ms boundary {b.CharIndex}+{b.CharLength}"); };
            u.Finished += e => { log.Add("end " + e); Console.WriteLine($"probe: speech {_clock.ElapsedMilliseconds} ms finished {e}"); };
            var s = synth.Speak(u);
            foreach (var w in Until(() => s.Completion.IsCompleted, 60))
            {
                yield return w;
            }

            Check(s.Completion.IsCompleted && s.Completion.Result == SpeechError.None, "utterance spoken to its end");
            Check(log.Count > 0 && log[0] == "start" && log[^1] == "end None", "start first, end last");
            Check(log.Count(x => x == "start") == 1 && log.Count(x => x.StartsWith("end", StringComparison.Ordinal)) == 1, "start and end once each");
            if (synth.Capabilities.WordBoundaries)
            {
                Check(words.Count > 0, $"word boundaries reported ({words.Count})");
                Check(words.All(x => x.Index >= 0 && x.Index + x.Length <= Text.Length), "boundaries lie inside the text");
                Check(words.Zip(words.Skip(1)).All(p => p.Second.Index >= p.First.Index), "boundaries move forward");
            }

            // 2. cancel in the middle of an utterance
            var longText = string.Join(' ', Enumerable.Repeat("This sentence goes on and on so that there is time to stop it.", 20));
            var started = false;
            var long1 = new SpeechUtterance(longText) { Volume = 0 };
            long1.Started += () => started = true;
            var s1 = synth.Speak(long1);
            foreach (var w in Until(() => started, 30))
            {
                yield return w;
            }

            Check(started, "long utterance started");
            var settle = _clock.ElapsedMilliseconds + 300;
            while (_clock.ElapsedMilliseconds < settle)
            {
                yield return true;
            }

            var cancelAt = _clock.ElapsedMilliseconds;
            synth.Cancel();
            foreach (var w in Until(() => s1.Completion.IsCompleted, 10))
            {
                yield return w;
            }

            Check(s1.Completion.IsCompleted && s1.Completion.Result == SpeechError.Canceled, $"cancel mid-utterance finishes it as Canceled in {_clock.ElapsedMilliseconds - cancelAt} ms");
            Check(!synth.IsSpeaking && synth.QueuedCount == 0, "nothing speaking or queued after cancel");

            // 3. cancel with one queued behind
            var a = synth.Speak(new SpeechUtterance(longText) { Volume = 0 });
            var b2 = synth.Speak(new SpeechUtterance("This one never gets its turn.") { Volume = 0 });
            settle = _clock.ElapsedMilliseconds + 500;
            while (_clock.ElapsedMilliseconds < settle)
            {
                yield return true;
            }

            synth.Cancel();
            foreach (var w in Until(() => a.Completion.IsCompleted && b2.Completion.IsCompleted, 10))
            {
                yield return w;
            }

            Check(a.Completion.IsCompleted && b2.Completion.IsCompleted && a.Completion.Result == SpeechError.Canceled && b2.Completion.Result == SpeechError.Canceled, "cancel finishes the running and the queued one as Canceled");

            // 4. still usable after a cancel
            var again = synth.Speak(new SpeechUtterance("Again.") { Volume = 0 });
            foreach (var w in Until(() => again.Completion.IsCompleted, 30))
            {
                yield return w;
            }

            Check(again.Completion.IsCompleted && again.Completion.Result == SpeechError.None, "a new utterance after cancel is spoken");

            // 5. pause and resume
            if (synth.Capabilities.Pause)
            {
                bool pstarted = false, paused = false, resumed = false;
                var pl = new SpeechUtterance(longText) { Volume = 0 };
                pl.Started += () => pstarted = true;
                pl.Paused += () => paused = true;
                pl.Resumed += () => resumed = true;
                var ps = synth.Speak(pl);
                foreach (var w in Until(() => pstarted, 30))
                {
                    yield return w;
                }

                Check(pstarted, "utterance to pause started");
                synth.Pause();
                foreach (var w in Until(() => paused, 10))
                {
                    yield return w;
                }

                Check(paused, "paused event after Pause");
                synth.Resume();
                foreach (var w in Until(() => resumed, 10))
                {
                    yield return w;
                }

                Check(resumed, "resumed event after Resume");
                synth.Cancel();
                foreach (var w in Until(() => ps.Completion.IsCompleted, 10))
                {
                    yield return w;
                }
            }
            else
            {
                Console.WriteLine("probe: speech (pause not offered by this service)");
            }
        }
    }
}
