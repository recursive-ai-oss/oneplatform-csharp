using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// The launcher count and progress that Linux shells show on an app's icon: the <c>Update</c> signal of
/// <c>com.canonical.Unity.LauncherEntry</c> (the "Unity Launcher API"), which KDE Plasma's task manager and several docks read.
/// </summary>
internal static class LauncherEntry
{
    public const string Interface = "com.canonical.Unity.LauncherEntry";
    public const string Member = "Update";
    private static readonly object Gate = new();
    private static DBusConnection? s_connection;

    /// <summary>Whether a session bus address is set, which is all that can be known without sending.</summary>
    public static bool IsReachable => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"));

    /// <summary>The object path the signal comes from: stable for an app id, and unique among apps.</summary>
    public static string PathFor(string appId)
    {
        // FNV-1a, so the path does not depend on the runtime's randomised string hash.
        uint h = 2166136261;
        foreach (var ch in appId)
        {
            h = (h ^ ch) * 16777619;
        }

        return "/com/canonical/unity/launcherentry/" + h.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The <c>app_uri</c> argument: the desktop file id the shell matches to a task or launcher.</summary>
    public static string UriFor(string appId) => "application://" + appId + ".desktop";

    /// <summary>The signal's body: <c>(s app_uri, a{sv} properties)</c> with count, progress and urgent.</summary>
    public static DBusValue[] BuildBody(string appId, TaskbarStatus s)
    {
        var shown = s.State != TaskbarProgressState.None;
        var props = new List<KeyValuePair<string, DBusValue>>
        {
            new("count", DBusValue.FromVariant(DBusValue.FromInt64(s.BadgeCount))),
            new("count-visible", DBusValue.FromVariant(DBusValue.FromBoolean(s.BadgeCount > 0))),
            new("progress", DBusValue.FromVariant(DBusValue.FromDouble(shown ? s.Fraction : 0))),
            new("progress-visible", DBusValue.FromVariant(DBusValue.FromBoolean(shown))),
        };
        return [DBusValue.FromString(UriFor(appId)), DBusValue.FromOptions(props)];
    }

    /// <summary>Sends the update for an app on the session bus.</summary>
    /// <exception cref="ShellUnavailableException">There is no session bus, or it refused the signal.</exception>
    public static void Send(string appId, TaskbarStatus status)
    {
        if (appId.Length == 0)
        {
            throw new ShellUnavailableException("Launcher entry", "the window has no application id (set WindowOptions.AppId)");
        }

        try
        {
            var c = Connection();
            c.EmitSignal(PathFor(appId), Interface, Member, BuildBody(appId, status));
        }
        catch (DBusException e)
        {
            throw new ShellUnavailableException("Launcher entry", "the session bus did not take the signal: " + e.Message, e);
        }
    }

    private static DBusConnection Connection()
    {
        lock (Gate)
        {
            if (s_connection is { } c)
            {
                return c;
            }

            if (!IsReachable)
            {
                throw new ShellUnavailableException("Launcher entry", "there is no session bus (DBUS_SESSION_BUS_ADDRESS is not set)");
            }

            c = DBusConnection.ConnectSession();
            c.Closed += _ =>
            {
                lock (Gate)
                {
                    s_connection = null;
                }
            };
            return s_connection = c;
        }
    }
}
