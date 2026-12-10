using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>What <see cref="Autostart.Query"/> found.</summary>
public enum AutostartState : byte
{
    /// <summary>The app does not start at login.</summary>
    Disabled,

    /// <summary>The app starts when the user logs in.</summary>
    Enabled,

    /// <summary>macOS holds the login item until the user approves it in System Settings, Login Items.</summary>
    RequiresApproval,

    /// <summary>This system cannot tell (a sandbox without the background portal, or no per-user folder).</summary>
    Unknown,
}

/// <summary>What to start at login.</summary>
public sealed record AutostartOptions
{
    /// <summary>The application id (reverse-DNS on Linux). It names the entry on every system: the desktop file, the Run value and the launch agent label.</summary>
    public required string AppId { get; init; }

    /// <summary>The name shown in the system's list of login items.</summary>
    public required string Name { get; init; }

    /// <summary>The program to run. The default is this process's own executable (the AppImage file when running from one).</summary>
    public string? Executable { get; init; }

    /// <summary>Arguments after the program, for example <c>--minimized</c>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>
/// Starts the app when the user logs in, and turns that off again. Each system gets the entry it documents, written for the app's own id
/// only: an XDG autostart <c>.desktop</c> file in the user's config folder (the Background portal when sandboxed), a value in the per-user
/// <c>Run</c> key on Windows, and on macOS an <c>SMAppService</c> login item for an app bundle (a launch agent in
/// <c>~/Library/LaunchAgents</c> for a program outside a bundle). Android, iOS and the browser have no such thing.
/// </summary>
public static class Autostart
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Whether this system has a login-start mechanism the library can drive (not Android, iOS or the browser).</summary>
    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Starts the app at login. Calling it again replaces the entry.</summary>
    /// <param name="options">What to start.</param>
    /// <param name="cancellation">Cancels waiting for the Background portal's dialog.</param>
    /// <exception cref="ArgumentException">The id is empty or has characters that cannot name a file.</exception>
    /// <exception cref="ShellUnavailableException">This system cannot do it, or refused (the message says why).</exception>
    public static Task EnableAsync(AutostartOptions options, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate(options.AppId);
        var exe = ResolveExecutable(options);
        if (OperatingSystem.IsWindows())
        {
            EnableWindows(new WindowsRegistry(), options, exe);
            return Task.CompletedTask;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacLogin.Enable(options, exe);
            return Task.CompletedTask;
        }

        if (OperatingSystem.IsLinux())
        {
            return IsSandboxed() ? EnableBackgroundPortalAsync(options, exe, true, cancellation) : Task.Run(() => EnableLinux(LinuxDirs.FromEnvironment(), options, exe), cancellation);
        }

        throw Unsupported();
    }

    /// <summary>Stops the app starting at login. Removing an entry that is not there is not an error.</summary>
    /// <param name="appId">The id given to <see cref="EnableAsync"/>.</param>
    /// <param name="cancellation">Cancels waiting for the Background portal.</param>
    /// <exception cref="ArgumentException">The id is empty or has characters that cannot name a file.</exception>
    /// <exception cref="ShellUnavailableException">This system cannot do it, or refused.</exception>
    public static Task DisableAsync(string appId, CancellationToken cancellation = default)
    {
        Validate(appId);
        if (OperatingSystem.IsWindows())
        {
            _ = new WindowsRegistry().DeleteValue(RunKey, appId);
            return Task.CompletedTask;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacLogin.Disable(appId);
            return Task.CompletedTask;
        }

        if (OperatingSystem.IsLinux())
        {
            return IsSandboxed()
                ? EnableBackgroundPortalAsync(new AutostartOptions { AppId = appId, Name = appId }, Environment.ProcessPath ?? appId, false, cancellation)
                : Task.Run(() => DisableLinux(LinuxDirs.FromEnvironment(), appId), cancellation);
        }

        throw Unsupported();
    }

    /// <summary>Whether the app starts at login. Never throws for a system that cannot tell: it answers <see cref="AutostartState.Unknown"/>.</summary>
    /// <param name="appId">The id given to <see cref="EnableAsync"/>.</param>
    /// <exception cref="ArgumentException">The id is empty or has characters that cannot name a file.</exception>
    public static AutostartState Query(string appId)
    {
        Validate(appId);
        if (OperatingSystem.IsWindows())
        {
            return QueryWindows(new WindowsRegistry(), appId);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacLogin.Query(appId);
        }

        if (OperatingSystem.IsLinux())
        {
            return IsSandboxed() ? AutostartState.Unknown : QueryLinux(LinuxDirs.FromEnvironment(), appId);
        }

        return AutostartState.Unknown;
    }

    internal static void Validate(string appId)
    {
        ArgumentNullException.ThrowIfNull(appId);
        if (!LinuxDirs.IsSafeId(appId))
        {
            throw new ArgumentException("An application id is letters, digits, '.', '-' and '_' (it becomes a file name), and does not start with '.'.", nameof(appId));
        }
    }

    private static ShellUnavailableException Unsupported() =>
        new("Autostart", "this system has no login items (Android, iOS and the browser start apps only when the user opens them)");

    private static string ResolveExecutable(AutostartOptions o)
    {
        if (o.Executable is { Length: > 0 } given)
        {
            return given;
        }

        var image = Environment.GetEnvironmentVariable("APPIMAGE");
        return !string.IsNullOrEmpty(image) ? image : Environment.ProcessPath
            ?? throw new ShellUnavailableException("Autostart", "the program's own path is unknown (set AutostartOptions.Executable)");
    }

    internal static string AutostartFile(LinuxDirs dirs, string appId) => System.IO.Path.Combine(dirs.ConfigHome, "autostart", appId + ".desktop");

    internal static void EnableLinux(LinuxDirs dirs, AutostartOptions o, string exe)
    {
        var text = DesktopEntryText.Autostart(o.Name, DesktopEntryText.Exec(exe, o.Arguments, false));
        LinuxDirs.WriteAtomic(AutostartFile(dirs, o.AppId), text);
    }

    internal static void DisableLinux(LinuxDirs dirs, string appId)
    {
        var path = AutostartFile(dirs, appId);
        try
        {
            File.Delete(path);
        }
        catch (IOException e)
        {
            throw new ShellUnavailableException("Autostart", "the autostart entry could not be removed: " + e.Message, e);
        }
    }

    internal static AutostartState QueryLinux(LinuxDirs dirs, string appId)
    {
        var path = AutostartFile(dirs, appId);
        try
        {
            return File.Exists(path) && !DesktopEntryText.IsDisabled(File.ReadAllText(path)) ? AutostartState.Enabled : AutostartState.Disabled;
        }
        catch (IOException)
        {
            return AutostartState.Unknown;
        }
    }

    internal static void EnableWindows(IRegistryStore registry, AutostartOptions o, string exe)
    {
        var command = WindowsCommand(exe, o.Arguments);
        registry.SetString(RunKey, o.AppId, command);
    }

    internal static AutostartState QueryWindows(IRegistryStore registry, string appId) =>
        registry.GetString(RunKey, appId) is { Length: > 0 } ? AutostartState.Enabled : AutostartState.Disabled;

    /// <summary>A command line the shell can run: each part quoted when it needs it (the rules of <c>CommandLineToArgvW</c>).</summary>
    internal static string WindowsCommand(string exe, IEnumerable<string> arguments) =>
        string.Join(' ', new[] { "\"" + exe + "\"" }.Concat(arguments.Select(WindowsQuote)));

    internal static string WindowsQuote(string s)
    {
        if (s.Length > 0 && s.IndexOfAny([' ', '\t', '"']) < 0)
        {
            return s;
        }

        var sb = new System.Text.StringBuilder("\"");
        var slashes = 0;
        foreach (var ch in s)
        {
            if (ch == '\\')
            {
                slashes++;
                continue;
            }

            if (ch == '"')
            {
                sb.Append('\\', slashes * 2 + 1).Append('"');
            }
            else
            {
                sb.Append('\\', slashes).Append(ch);
            }

            slashes = 0;
        }

        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    /// <summary>A Flatpak or other sandbox: the autostart folder is not the host's, so the Background portal has to be asked.</summary>
    internal static bool IsSandboxed() => File.Exists("/.flatpak-info");

    // org.freedesktop.portal.Background.RequestBackground(parent_window, options{reason, autostart, commandline, dbus-activatable}).
    private static async Task EnableBackgroundPortalAsync(AutostartOptions o, string exe, bool autostart, CancellationToken ct)
    {
        try
        {
            using var c = DBusConnection.ConnectSession();
            var (code, _) = await Portal.RequestAsync(c, "org.freedesktop.portal.Background", "RequestBackground", token =>
            [
                Portal.Str(""),
                DBusValue.FromOptions(
                [
                    new("handle_token", DBusValue.FromVariant(DBusValue.FromString(token))),
                    new("reason", DBusValue.FromVariant(DBusValue.FromString("Start " + o.Name + " when you log in"))),
                    new("autostart", DBusValue.FromVariant(DBusValue.FromBoolean(autostart))),
                    new("commandline", DBusValue.FromVariant(DBusValue.FromStrings(new[] { exe }.Concat(o.Arguments)))),
                ]),
            ], ct).ConfigureAwait(false);
            if (code != 0)
            {
                throw new ShellUnavailableException("Autostart", "the user declined the Background portal's request");
            }
        }
        catch (DBusServiceUnavailableException e)
        {
            throw new ShellUnavailableException("Autostart", "the sandbox has no Background portal (install xdg-desktop-portal)", e);
        }
        catch (DBusException e)
        {
            throw new ShellUnavailableException("Autostart", "the Background portal failed: " + e.Message, e);
        }
    }
}

/// <summary>The per-user XDG folders, injectable so tests write to a scratch folder.</summary>
internal sealed record LinuxDirs(string ConfigHome, string DataHome)
{
    public static LinuxDirs FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return new LinuxDirs(
            string.IsNullOrEmpty(config) || !System.IO.Path.IsPathRooted(config) ? System.IO.Path.Combine(home, ".config") : config,
            string.IsNullOrEmpty(data) || !System.IO.Path.IsPathRooted(data) ? System.IO.Path.Combine(home, ".local", "share") : data);
    }

    public static bool IsSafeId(string id) =>
        id.Length is > 0 and <= 255 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') && !id.StartsWith('.');

    /// <summary>Writes a file by writing a neighbour and renaming it, so a reader never sees half of it.</summary>
    public static void WriteAtomic(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var temp = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(temp, text, new System.Text.UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("Per-user files", "could not write " + path + ": " + e.Message, e);
        }
    }
}
