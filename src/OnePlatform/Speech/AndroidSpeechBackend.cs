namespace OnePlatform.Speech;

internal static class AndroidSpeechBackend
{
    public static ISpeechBackend Open() => throw new SpeechUnavailableException("not built yet");
}
