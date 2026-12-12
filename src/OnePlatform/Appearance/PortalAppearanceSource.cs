using System.Globalization;
using System.IO;
using System.Linq;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Linux: the XDG Desktop Portal's Settings interface (<c>org.freedesktop.portal.Settings</c>), whose <c>org.freedesktop.appearance</c>
/// namespace carries the colour scheme, accent colour, contrast and, on portals that have it, reduced motion; plus the namespaces the
/// GNOME and KDE settings are published in for animations and text size. Pointing devices come from the kernel's input device list.
/// </summary>
internal sealed class PortalAppearanceSource : IAppearanceSource
{
    public const string Interface = "org.freedesktop.portal.Settings";
    public const string AppearanceNamespace = "org.freedesktop.appearance";
    public const string GnomeNamespace = "org.gnome.desktop.interface";
    public const string KdeGeneralNamespace = "org.kde.kdeglobals.General";
    public const string KdeNamespace = "org.kde.kdeglobals.KDE";

    private static readonly string[] Namespaces = [AppearanceNamespace, GnomeNamespace, KdeGeneralNamespace, KdeNamespace];

    private readonly DBusConnection? _bus;
    private readonly Func<string?> _devices;
    private IDisposable? _subscription;
    private volatile AppearanceAvailability _availability;

    /// <summary>Connects to the session bus at <paramref name="busAddress"/> (null: the session's own). <paramref name="answerWithin"/> bounds how long a read waits for the portal (default: the portal probe bound, 5 s). A missing bus is not an error: the source then reports defaults and says why.</summary>
    public PortalAppearanceSource(string? busAddress = null, Func<string?>? devices = null, TimeSpan? answerWithin = null)
    {
        _devices = devices ?? ReadProcDevices;
        try
        {
            _bus = busAddress is null ? DBusConnection.ConnectSession() : DBusConnection.Connect(busAddress);
            if (answerWithin is { } bound)
            {
                _bus.PortalProbeTimeout = bound;
            }

            _availability = new(true, "xdg-desktop-portal", null);
        }
        catch (Exception e) when (e is DBusException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _availability = NotAvailable("there is no session bus (" + e.Message + ")");
        }
    }

    public AppearanceAvailability Availability => _availability;

    private static AppearanceAvailability NotAvailable(string why) => new(false, "xdg-desktop-portal",
        "The desktop's appearance settings are not available: " + why
        + ". Install xdg-desktop-portal with a backend for the desktop (for example xdg-desktop-portal-gtk or xdg-desktop-portal-kde); until then the app sees light colors, normal text and no motion preference.");

    public bool ReadsOffThread => true;

    public SystemAppearance ReadWithoutWaiting() => FromDevices(SystemAppearance.Default, _devices());

    public SystemAppearance Read()
    {
        var a = FromDevices(SystemAppearance.Default, _devices());
        if (_bus is null)
        {
            return a;
        }

        try
        {
            // A portal whose backend is dead answers only after the bus's 25 s default; the same bound as the other portal probes keeps it short.
            var reply = _bus.Call(DBusMessage.MethodCall(Portal.Service, Portal.Path, Interface, "ReadAll", DBusValue.FromStrings(Namespaces)), _bus.PortalProbeTimeout);
            if (reply.Body.Count != 1 || reply.Body[0].Signature != "a{sa{sv}}")
            {
                throw new DBusProtocolException("Settings.ReadAll answered '" + reply.BodySignature + "', expected 'a{sa{sv}}'.");
            }

            a = Apply(a, reply.Body[0]);
            _availability = new(true, "xdg-desktop-portal", null);
        }
        catch (TimeoutException)
        {
            _availability = NotAvailable("the settings portal did not answer within " + _bus.PortalProbeTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " seconds");
        }
        catch (DBusErrorException e)
        {
            _availability = NotAvailable("the portal answered " + e.ErrorName);
        }
        catch (DBusException e)
        {
            _availability = NotAvailable(e.Message);
        }

        return a;
    }

    public void Watch(Action changed)
    {
        if (_bus is null)
        {
            return;
        }

        try
        {
            _subscription = _bus.Subscribe(
                new DBusMatchRule { Interface = Interface, Member = "SettingChanged" },
                m =>
                {
                    // SettingChanged(s namespace, s key, v value): only the namespaces read above matter.
                    if (m.Body.Count >= 2 && m.Body[0].Signature == "s" && Array.IndexOf(Namespaces, m.Body[0].GetString()) >= 0)
                    {
                        changed();
                    }
                });
        }
        catch (DBusException e)
        {
            _availability = NotAvailable(e.Message);
        }
    }

    /// <summary>Applies a <c>ReadAll</c> reply (<c>a{sa{sv}}</c>) to a snapshot. A namespace or value of an unexpected type is skipped.</summary>
    internal static SystemAppearance Apply(SystemAppearance a, DBusValue readAll)
    {
        foreach (var ns in readAll.Items)
        {
            var parts = ns.Items;
            if (parts.Count != 2 || parts[0].Signature != "s" || parts[1].Signature != "a{sv}")
            {
                continue;
            }

            var space = parts[0].GetString();
            foreach (var (key, value) in parts[1].GetOptions())
            {
                a = ApplyOne(a, space, key, value);
            }
        }

        return a;
    }

    /// <summary>Applies one setting, as <c>ReadAll</c> and the <c>SettingChanged</c> signal give it (the value already unwrapped from its variant).</summary>
    internal static SystemAppearance ApplyOne(SystemAppearance a, string space, string key, DBusValue value)
    {
        try
        {
            switch (space, key)
            {
                // 0 no preference, 1 prefer dark, 2 prefer light (the portal's documented values).
                case (AppearanceNamespace, "color-scheme") when value.Signature == "u":
                    return a with { ColorScheme = value.GetUInt32() == 1 ? ColorScheme.Dark : ColorScheme.Light };
                // (ddd) red, green, blue in 0..1; anything outside means the user has no accent.
                case (AppearanceNamespace, "accent-color") when value.Signature == "(ddd)":
                    var c = value.Items;
                    var (r, g, b) = (c[0].GetDouble(), c[1].GetDouble(), c[2].GetDouble());
                    var valid = r is >= 0 and <= 1 && g is >= 0 and <= 1 && b is >= 0 and <= 1;
                    return a with { AccentColor = valid ? new SystemColor(Channel(r), Channel(g), Channel(b)) : null };
                // 0 no preference, 1 more contrast.
                case (AppearanceNamespace, "contrast") when value.Signature == "u":
                    return a with { Contrast = value.GetUInt32() == 1 ? ContrastPreference.More : ContrastPreference.NoPreference };
                // 0 no preference, 1 reduce.
                case (AppearanceNamespace, "reduced-motion") when value.Signature == "u":
                    return a with { ReducedMotion = value.GetUInt32() == 1 };
                case (GnomeNamespace, "enable-animations") when value.Signature == "b":
                    return a with { ReducedMotion = !value.GetBoolean() };
                case (GnomeNamespace, "text-scaling-factor") when value.Signature == "d":
                    return a with { TextScale = value.GetDouble() };
                // KDE records a custom font DPI when the user scales text; 96 is the unscaled value.
                case (KdeGeneralNamespace, "forceFontDPI") when value.Signature is "i" or "u":
                    long dpi = value.Signature == "i" ? value.GetInt32() : value.GetUInt32();
                    return dpi > 0 ? a with { TextScale = dpi / 96.0 } : a;
                // 0 turns animations off.
                case (KdeNamespace, "AnimationDurationFactor") when value.Signature == "d":
                    return a with { ReducedMotion = value.GetDouble() <= 0 };
            }
        }
        catch (DBusException)
        {
            // A value of the right type but the wrong shape: ignore it as the specification asks of unknown settings.
        }

        return a;
    }

    private static byte Channel(double v) => (byte)Math.Clamp((int)Math.Round(v * 255, MidpointRounding.AwayFromZero), 0, 255);

    private static string? ReadProcDevices()
    {
        try
        {
            return File.ReadAllText("/proc/bus/input/devices");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sets the pointer fields from the text of <c>/proc/bus/input/devices</c> (the kernel's list of input devices; its format is described
    /// in the kernel's input documentation). A touch screen is a device with the <c>INPUT_PROP_DIRECT</c> property, a mouse or touchpad
    /// one the kernel gives a <c>mouse</c> handler. Nothing found, or no list, keeps the desktop default of a mouse.
    /// </summary>
    internal static SystemAppearance FromDevices(SystemAppearance a, string? devices)
    {
        if (string.IsNullOrEmpty(devices) || devices.Length > 1 << 20)
        {
            return a;
        }

        bool touch = false, mouse = false;
        bool direct = false, mouseHandler = false;
        void EndBlock()
        {
            touch |= direct;
            mouse |= mouseHandler && !direct;
            direct = mouseHandler = false;
        }

        foreach (var raw in devices.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                EndBlock();
            }
            else if (line.StartsWith("H: Handlers=", StringComparison.Ordinal))
            {
                mouseHandler = line["H: Handlers=".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => w.StartsWith("mouse", StringComparison.Ordinal));
            }
            else if (line.StartsWith("B: PROP=", StringComparison.Ordinal))
            {
                // A hexadecimal bit mask; bit 1 is INPUT_PROP_DIRECT.
                direct = ulong.TryParse(line.AsSpan(8).Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var mask) && (mask & 2) != 0;
            }
        }

        EndBlock();
        if (!touch && !mouse)
        {
            return a;
        }

        var any = (mouse ? PointerPrecision.Fine : 0) | (touch ? PointerPrecision.Coarse : 0);
        var primary = mouse ? PointerPrecision.Fine : PointerPrecision.Coarse;
        return a with { PrimaryPointer = primary, AnyPointer = any, Hover = mouse, AnyHover = mouse };
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _bus?.Dispose();
    }
}
