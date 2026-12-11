namespace OnePlatform.Speech;

internal static class WindowsSpeechBackend
{
    public static ISpeechBackend Open() => throw new SpeechUnavailableException("not built yet");
}
