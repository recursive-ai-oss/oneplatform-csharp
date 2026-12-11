# Speech synthesis

`OnePlatform.Speech.SpeechSynthesizer` puts each system's text-to-speech service behind one API shaped for the W3C Web Speech API's `speechSynthesis`: voices (name, language, default, local), a queue of utterances with rate, pitch, volume, voice and language, cancel, pause and resume, and per-utterance start, word-boundary, pause, resume and end or error events.

```csharp
using OnePlatform.Speech;

using var speech = SpeechSynthesizer.Create();            // SpeechUnavailableException when there is no service
foreach (var v in speech.Voices) Console.WriteLine($"{v.Name} {v.Language} default={v.IsDefault} local={v.IsLocal}");

var utterance = new SpeechUtterance("Hello, world") { Rate = 1.2, Language = "en-US" };
utterance.Started += () => Console.WriteLine("start");
utterance.Boundary += b => Console.WriteLine($"word at {b.CharIndex}, {b.CharLength} long");
utterance.Finished += e => Console.WriteLine($"end: {e}");            // SpeechError.None, Canceled, ...
var speaking = speech.Speak(utterance);                    // queued behind earlier ones
SpeechError how = await speaking.Completion;               // the same value as Finished
speech.Cancel();                                           // stops the current one, drops the queue (each finishes as Canceled)
```

Set the events on the `SpeechUtterance` before `Speak`, so none is missed. For every utterance: `Started`, any number of `Boundary`/`Paused`/`Resumed`, then `Finished` exactly once. One removed before it started only gets `Finished`.

## Mapping to the Web Speech API

| Web Speech | Here |
|---|---|
| `getVoices()` entries: `voiceURI`, `name`, `lang`, `default`, `localService` | `SpeechVoice`: `Id`, `Name`, `Language`, `IsDefault`, `IsLocal` |
| `voiceschanged` | `SpeechSynthesizer.VoicesChanged` (raised where the system reports it: Android when its engine is ready) |
| `speak`, `cancel`, `pause`, `resume`, `speaking`, `pending` | `Speak`, `Cancel`, `Pause`, `Resume`, `IsSpeaking`, `QueuedCount` |
| utterance `rate` 0.1 to 10, `pitch` 0 to 2, `volume` 0 to 1 | `SpeechUtterance.Rate`, `Pitch`, `Volume`, clamped to the same ranges |
| events `start`, `boundary` (`charIndex`, `charLength`), `pause`, `resume`, `end`, `error` | `Started`, `Boundary`, `Paused`, `Resumed`, `Finished(SpeechError)` |
| error codes (`canceled`, `interrupted`, `audio-busy`, `audio-hardware`, `network`, `synthesis-unavailable`, `synthesis-failed`, `language-unavailable`, `voice-unavailable`, `text-too-long`, `invalid-argument`, `not-allowed`) | `SpeechError` members of the same names |

`Finished` carries `SpeechError.None` for a spoken-to-the-end utterance, which the Web Speech API reports as `end`; any other value is an `error` event with that code (`Canceled` after `cancel()`). Boundaries are always word boundaries. `SpeechCapabilities` says what a system reports; settings it cannot honour are accepted and ignored.

## Systems

| System | Service | Voices | Word boundaries | Pause | Pitch |
|---|---|---|---|---|---|
| Windows | SAPI 5 `ISpVoice` through its COM vtables, on one worker thread | the voice tokens under `HKLM\SOFTWARE\Microsoft\Speech\Voices\Tokens` (the desktop voices) | `SPEI_WORD_BOUNDARY` | yes | no (SAPI sets pitch only through markup, which would shift the offsets it reports) |
| macOS, iOS | `AVSpeechSynthesizer` and its delegate, through the Objective-C runtime | `AVSpeechSynthesisVoice.speechVoices` | `willSpeakRangeOfSpeechString` | yes | yes |
| Linux | Speech Dispatcher over its SSIP socket (the protocol document, version 0.2), written from the spec | `LIST SYNTHESIS_VOICES` of the default output module | SSML index marks before each word (the module must support marks; eSpeak NG does, and an occasional mark may be skipped) | yes | yes |
| Android | `TextToSpeech` through the package activity's `opSpeech` | `getVoices()` | `onRangeStart` | no | yes |
| Browser | none: the page's own `speechSynthesis` applies | | | | |

- **Windows.** Rate maps to SAPI's -10 to 10 steps (one step in `log 3` units, so a web rate of 3 is SAPI's fastest). SAPI's rate and volume belong to the voice object, so the backend feeds SAPI one utterance at a time and sets them before each. A machine with no audio output (a server, a build VM) has no default sound device and `Speak` fails with `SpeechError.AudioHardware`; set `ONEPLATFORM_SPEECH_NULL_OUTPUT=1` to synthesise into memory instead, so events and timing still happen and nothing plays. OneCore-only voices are not listed: SAPI cannot use them.
- **macOS and iOS.** Rate is `0.5 + 0.5 * log10(rate)` (web 0.1 to 10 maps to AVFoundation's 0 to 1, 1 to its default 0.5); pitch is clamped to 0.5 to 2. The system calls the delegate on the main queue, so events are raised while the app's main run loop runs (the window backends and the headless backend's `PumpEvents` serve it; a program with no `PlatformApp` runs the loop itself); call the synthesizer from the main thread. `VoicesChanged` is not raised.
- **Linux.** The daemon is the user's own: the address is `SPEECHD_ADDRESS` (`unix_socket:path` or `inet_socket:host:port`), else `$XDG_RUNTIME_DIR/speech-dispatcher/speechd.sock`. No daemon is started; with none listening `Create` throws `SpeechUnavailableException` naming the address. Utterances are sent at priority `message`, which queues in order. Rate maps linearly to SSIP's -100 to 100 (1 is 0, 10 is 100, 0.1 is -100), pitch to `(pitch - 1) * 100`, volume to `volume * 200 - 100`. A dropped connection finishes every pending utterance with `SynthesisUnavailable`. The voice list is the default module's; a long list (eSpeak NG has thousands of variants) is read whole.
- **Android.** The engine starts the first time speech is used, so `Voices` is empty until `VoicesChanged`. Pause is not offered. Utterances longer than `TextToSpeech.getMaxSpeechInputLength()` finish as `TextTooLong`. On Android 11 and later the app's manifest needs `<queries><intent><action android:name="android.intent.action.TTS_SERVICE"/></intent></queries>` to see the installed engines. The activity must be the package's `OnePlatformActivity` (rebuild a private copy of the dex from `build/android/OnePlatformActivity.java` if the app ships its own).

## Threading and limits

`Create`, `Speak`, `Cancel`, `Pause`, `Resume` and `Voices` may be called from any thread on Windows and Linux; on macOS, iOS and Android call them on the app's main/app thread. Events are raised on the service's thread (Windows and Linux) or the main/app thread (Apple, Android), never while a lock of this library is held; a handler that throws is ignored. Text is limited to `SpeechUtterance.MaxTextLength` (32767 units). Everything the Speech Dispatcher daemon sends is parsed with bounds: lines up to 64 KB, replies up to 200000 lines, mark names and event ids as plain integers; anything else is dropped.

## Trying it

`tests/OnePlatform.MobileProbe --speech` runs the same checks inside a phone app (always on Android) and reports `probe: speech` lines. `tests/OnePlatform.SpeechProbe` (`--headless-app` to wait through a headless `PlatformApp`) lists the voices, speaks, checks the event order, cancels mid-utterance and with one queued, and pauses and resumes: `dotnet run --project tests/OnePlatform.SpeechProbe -- --volume 0` (volume 0 plays nothing on macOS and Windows). On Linux `tests/OnePlatform.SpeechProbe/speechd-probe.sh` starts a private daemon on its own socket with ALSA's null device as the output, so nothing is heard and the user's session is untouched. `ONEPLATFORM_SPEECH_TRACE=1` prints the service's refusals to standard error.
