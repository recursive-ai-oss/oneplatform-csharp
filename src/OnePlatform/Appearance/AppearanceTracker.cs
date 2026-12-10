using System.Globalization;
using System.Threading;

namespace OnePlatform;

/// <summary>Where one operating system's appearance settings are read and how it says they changed.</summary>
internal interface IAppearanceSource : IDisposable
{
    /// <summary>What this source is and whether it follows the system.</summary>
    AppearanceAvailability Availability { get; }

    /// <summary>Reads the settings now. Called on the thread that pumps events.</summary>
    SystemAppearance Read();

    /// <summary>Starts watching for changes; <paramref name="changed"/> may be called from any thread, any number of times.</summary>
    void Watch(Action changed);
}

/// <summary>
/// Lets native code that learns of an appearance change in its own callback (a window message, a notification observer) tell every
/// tracker to read again. Cheap and safe from any thread.
/// </summary>
internal static class AppearanceHints
{
    /// <summary>Raised from the thread that noticed the change.</summary>
    public static event Action? Raised;

    public static void Raise() => Raised?.Invoke();
}

/// <summary>
/// Keeps the current <see cref="SystemAppearance"/> of one app. A source's change callback only sets a flag and wakes the loop; the
/// pump thread then re-reads, so the snapshot and the queued event are touched by one thread.
/// </summary>
internal sealed class AppearanceTracker : IDisposable
{
    private readonly IAppearanceSource _source;
    private readonly Action _wake;
    private int _dirty;
    private SystemAppearance? _override;
    private SystemAppearance _current = SystemAppearance.Default;

    public AppearanceTracker(IAppearanceSource source, Action wake)
    {
        _source = source;
        _wake = wake;
        _current = SafeRead();
        _source.Watch(Hint);
        AppearanceHints.Raised += Hint;
    }

    public SystemAppearance Current => _override ?? _current;

    public AppearanceAvailability Availability => _override is null ? _source.Availability : new(false, "override", null);

    /// <summary>Marks the settings as possibly changed and wakes the loop. Any thread.</summary>
    public void Hint()
    {
        Volatile.Write(ref _dirty, 1);
        _wake();
    }

    /// <summary>Replaces what the system says until called with null. Returns whether the visible value changed.</summary>
    public bool SetOverride(SystemAppearance? value)
    {
        var before = Current;
        _override = value;
        if (value is null)
        {
            _current = SafeRead();
        }

        return !Equals(before, Current);
    }

    /// <summary>Re-reads when a change was signalled; returns true when the snapshot differs from the previous one.</summary>
    public bool Drain()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0)
        {
            return false;
        }

        return Refresh();
    }

    /// <summary>Reads now, signalled or not.</summary>
    public bool Refresh()
    {
        var before = Current;
        _current = SafeRead();
        return !Equals(before, Current);
    }

    // A source that fails to read keeps the last good values: a flaky desktop service must not change the app's look.
    private SystemAppearance SafeRead()
    {
        try
        {
            return _source.Read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return _current;
        }
    }

    public void Dispose()
    {
        AppearanceHints.Raised -= Hint;
        _source.Dispose();
    }
}

/// <summary>
/// Settings that a platform helper reports as one line of <c>key=value</c> pairs separated by semicolons (the Android activity and the
/// browser script), parsed leniently: unknown keys and bad values are ignored, so an older helper never breaks a newer library.
/// </summary>
internal static class AppearanceText
{
    public const int MaxLength = 4096;

    public static SystemAppearance Parse(string? text)
    {
        var a = SystemAppearance.Default;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return a;
        }

        foreach (var pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var key = pair[..eq].Trim();
            var value = pair[(eq + 1)..].Trim();
            switch (key)
            {
                case "scheme":
                    a = a with { ColorScheme = value == "dark" ? ColorScheme.Dark : ColorScheme.Light };
                    break;
                case "motion":
                    a = a with { ReducedMotion = value == "reduce" || value == "1" };
                    break;
                case "transparency":
                    a = a with { ReducedTransparency = value == "reduce" || value == "1" };
                    break;
                case "contrast":
                    a = a with
                    {
                        Contrast = value switch
                        {
                            "more" => ContrastPreference.More,
                            "less" => ContrastPreference.Less,
                            "custom" => ContrastPreference.Custom,
                            _ => ContrastPreference.NoPreference,
                        },
                    };
                    break;
                case "forced":
                    a = a with { ForcedColors = value == "active" || value == "1" };
                    break;
                case "accent" when SystemColor.TryParse(value, out var accent):
                    a = a with { AccentColor = accent };
                    break;
                case "scale" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale):
                    a = a with { TextScale = scale };
                    break;
                case "pointer":
                    var primary = ParsePrecision(value);
                    a = a with { PrimaryPointer = primary.HasFlag(PointerPrecision.Fine) ? PointerPrecision.Fine : primary };
                    break;
                case "anypointer":
                    a = a with { AnyPointer = ParsePrecision(value) };
                    break;
                case "hover":
                    a = a with { Hover = value == "1" || value == "hover" };
                    break;
                case "anyhover":
                    a = a with { AnyHover = value == "1" || value == "hover" };
                    break;
            }
        }

        return a;
    }

    // "coarse", "fine", "none", or a comma list of them.
    private static PointerPrecision ParsePrecision(string value)
    {
        var result = PointerPrecision.None;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            result |= part switch
            {
                "coarse" => PointerPrecision.Coarse,
                "fine" => PointerPrecision.Fine,
                _ => PointerPrecision.None,
            };
        }

        return result;
    }
}

/// <summary>The source of a backend with no system to ask (headless): the defaults, until the app overrides them.</summary>
internal sealed class FixedAppearanceSource : IAppearanceSource
{
    public AppearanceAvailability Availability { get; } = new(false, "none",
        "This backend has no system settings to read, so the defaults apply. Use PlatformApp.OverrideAppearance to set values.");

    public SystemAppearance Read() => SystemAppearance.Default;

    public void Watch(Action changed)
    {
    }

    public void Dispose()
    {
    }
}
