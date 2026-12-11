namespace OnePlatform.Speech;

internal static class AppleSpeechBackend
{
    public static ISpeechBackend Open() => throw new SpeechUnavailableException("not built yet");
}
