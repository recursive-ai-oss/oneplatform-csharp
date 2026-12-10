namespace OnePlatform;

/// <summary>
/// Android: the platform activity reads the configuration (night mode, font scale), the animation scale, the contrast level, the accent
/// colour and the attached input devices, and answers as text (<c>opAppearance</c> in OnePlatformActivity.java). The configuration
/// change callback and a return to the foreground tell the app to read again (animation scale has no callback of its own).
/// </summary>
internal sealed class AndroidAppearanceSource : IAppearanceSource
{
    private readonly AndroidActivityHost _host;
    private volatile AppearanceAvailability _availability = new(true, "Android configuration", null);

    public AndroidAppearanceSource(AndroidActivityHost host)
    {
        _host = host;
    }

    public AppearanceAvailability Availability => _availability;

    public SystemAppearance Read()
    {
        var text = _host.ReadAppearance();
        if (text is null)
        {
            _availability = new(false, "Android configuration",
                "The app's activity does not report appearance settings. Use the package's OnePlatformActivity (MobileHosting.AndroidActivityClass, build/android/OnePlatformActivity.dex) as the app's activity.");
            return SystemAppearance.Default with { PrimaryPointer = PointerPrecision.Coarse, AnyPointer = PointerPrecision.Coarse, Hover = false, AnyHover = false };
        }

        _availability = new(true, "Android configuration", null);
        return AppearanceText.Parse(text);
    }

    public void Watch(Action changed)
    {
    }

    public void Dispose()
    {
    }
}
