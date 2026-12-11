namespace OnePlatform.Speech;

internal static class IosSpeechBackend
{
    public static ISpeechBackend Open() => throw new SpeechUnavailableException("not built yet");
}
