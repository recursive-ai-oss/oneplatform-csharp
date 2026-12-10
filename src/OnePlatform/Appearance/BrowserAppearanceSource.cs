using System.Runtime.Versioning;

namespace OnePlatform;

/// <summary>
/// The browser: the page's own <c>matchMedia</c> answers for every preference and pointer feature, and each query's <c>change</c>
/// event tells of a change. Read through the platform script.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserAppearanceSource : IAppearanceSource
{
    private Action? _callback;

    public AppearanceAvailability Availability { get; } = new(true, "matchMedia", null);

    public SystemAppearance Read() => AppearanceText.Parse(PlatformJs.Appearance());

    public void Watch(Action changed)
    {
        _callback = changed;
        PlatformJs.WatchAppearance(changed);
    }

    public void Dispose()
    {
        if (_callback is not null)
        {
            PlatformJs.UnwatchAppearance();
            _callback = null;
        }
    }
}
