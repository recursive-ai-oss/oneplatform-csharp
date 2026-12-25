using System.Linq;
namespace OnePlatform.Shell;

/// <summary>What to register as the handler of a URL scheme.</summary>
public sealed record UrlSchemeRegistration
{
    /// <summary>The scheme, without the colon (<c>myapp</c> for <c>myapp:open?id=1</c>): letters, digits, '+', '-' and '.', starting with a letter. Web, file and mail schemes are refused.</summary>
    public required string Scheme { get; init; }

    /// <summary>The application id, which names the entry (the desktop file on Linux).</summary>
    public required string AppId { get; init; }

    /// <summary>The name the system shows when it asks which app opens the link.</summary>
    public required string Name { get; init; }

    /// <summary>The program to run. The default is this process's own executable (the AppImage file when running from one).</summary>
    public string? Executable { get; init; }

    /// <summary>Arguments placed between the program and the link, for an app that picks what to do from its first arguments.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>
/// Registers an app as the handler of a URL scheme for the current user, and helps read the links it is started with. Links reach the app as
/// <see cref="PlatformEventKind.UrlOpened"/>: from the arguments of a cold start or of a later launch handed over by
/// <see cref="SingleInstance"/>/<see cref="LocalSingleInstance"/> (Linux, Windows; see <see cref="FromArguments"/> and
/// <see cref="PlatformApp.PostUrl"/>), or from the system directly on macOS (Apple Event), Android (intent) and iOS (<c>openURL</c>). An app
/// inside a package declares its schemes in the package instead (<c>MimeType=x-scheme-handler/</c> in the desktop entry, the manifest's protocol
/// extension, <c>CFBundleURLTypes</c>, an intent filter); see <see cref="UrlSchemeManifests"/>.
/// </summary>
public static class UrlSchemes
{
    private static readonly string[] Refused = ["http", "https", "file", "ftp", "mailto", "javascript", "data", "about", "blob", "ws", "wss"];

    /// <summary>Whether the library can register a scheme on this system at run time (Linux and Windows; macOS and the mobile systems read it from the package).</summary>
    public static bool CanRegister => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    /// <summary>Whether <paramref name="scheme"/> is a legal scheme (RFC 3986) that is not one the library refuses to take over.</summary>
    public static bool IsValidScheme(string scheme) =>
        scheme.Length is > 0 and <= 32 && char.IsAsciiLetter(scheme[0]) && scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')
        && !Refused.Contains(scheme, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Makes the app the user's handler for the scheme. Only the app's own entries are written. Calling it again replaces them.
    /// <para>Windows: when another program holds the scheme (for this user or for every user), nothing is written or thrown, and
    /// <see cref="IsRegistered"/> returns false.</para>
    /// <para>Linux: a file that is a link into a read-only folder stays as it is, here and in <see cref="Unregister"/>, and nothing is thrown.</para>
    /// </summary>
    /// <param name="registration">The scheme and program.</param>
    /// <exception cref="ArgumentException">The scheme or the id is not valid.</exception>
    /// <exception cref="ShellUnavailableException">This system takes schemes from the package only, or the files could not be written.</exception>
    public static void Register(UrlSchemeRegistration registration)
    {
        Check(registration.Scheme, registration.AppId);
        var exe = Resolve(registration);
        if (OperatingSystem.IsLinux())
        {
            RegisterLinux(LinuxDirs.FromEnvironment(), registration, exe);
        }
        else if (OperatingSystem.IsWindows())
        {
            RegisterWindows(new WindowsRegistry(), registration, exe);
            WindowsNative.AssociationsChanged();
        }
        else
        {
            throw NotAtRunTime();
        }
    }

    /// <summary>Removes what <see cref="Register"/> wrote for this scheme and id, and nothing else. A scheme that was never registered is not an error.</summary>
    /// <param name="scheme">The scheme.</param>
    /// <param name="appId">The application id given at registration.</param>
    /// <exception cref="ArgumentException">The scheme or the id is not valid.</exception>
    /// <exception cref="ShellUnavailableException">This system takes schemes from the package only.</exception>
    public static void Unregister(string scheme, string appId)
    {
        Check(scheme, appId);
        if (OperatingSystem.IsLinux())
        {
            UnregisterLinux(LinuxDirs.FromEnvironment(), scheme, appId);
        }
        else if (OperatingSystem.IsWindows())
        {
            UnregisterWindows(new WindowsRegistry(), scheme, appId, Environment.ProcessPath ?? "");
            WindowsNative.AssociationsChanged();
        }
        else
        {
            throw NotAtRunTime();
        }
    }

    /// <summary>
    /// Whether this app (by id) is registered for the scheme for the current user. On Windows false while another program holds the scheme. A
    /// key written by 1.6.2 or earlier, or by the installer, counts when its command starts this program or another copy of it with the same
    /// file name, so links may still start that copy until <see cref="Register"/> is called again.
    /// </summary>
    /// <exception cref="ArgumentException">The scheme or the id is not valid.</exception>
    public static bool IsRegistered(string scheme, string appId)
    {
        Check(scheme, appId);
        return OperatingSystem.IsLinux() ? IsRegisteredLinux(LinuxDirs.FromEnvironment(), scheme, appId)
            : OperatingSystem.IsWindows() && IsRegisteredWindows(new WindowsRegistry(), scheme, appId, Environment.ProcessPath ?? "");
    }

    /// <summary>
    /// The links among a launch's arguments: those that start with one of the schemes and a colon. Others (flags, paths) are left out, and so
    /// is anything over 8192 characters or holding a control character.
    /// </summary>
    /// <param name="arguments">The command line without the program name, or <see cref="ActivationRequest.Arguments"/>.</param>
    /// <param name="schemes">The schemes the app handles, matched without regard to case.</param>
    public static IReadOnlyList<string> FromArguments(IEnumerable<string> arguments, params string[] schemes)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(schemes);
        var found = new List<string>();
        foreach (var a in arguments)
        {
            if (a is not null && IsLink(a, schemes))
            {
                found.Add(a);
            }
        }

        return found;
    }

    internal static bool IsLink(string s, IReadOnlyList<string> schemes)
    {
        if (s.Length is 0 or > PlatformApp.MaxUrlLength || s.Any(char.IsControl))
        {
            return false;
        }

        var colon = s.IndexOf(':');
        return colon > 0 && schemes.Any(x => x.Length == colon && string.Compare(s, 0, x, 0, colon, StringComparison.OrdinalIgnoreCase) == 0);
    }

    private static void Check(string scheme, string appId)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(appId);
        if (!IsValidScheme(scheme))
        {
            throw new ArgumentException("A URL scheme is letters, digits, '+', '-' and '.', starts with a letter, and is not http, https, file, ftp, mailto, javascript, data, about, blob, ws or wss.", nameof(scheme));
        }

        Autostart.Validate(appId);
    }

    private static string Resolve(UrlSchemeRegistration r)
    {
        if (r.Executable is { Length: > 0 } given)
        {
            return given;
        }

        var image = Environment.GetEnvironmentVariable("APPIMAGE");
        return !string.IsNullOrEmpty(image) ? image : Environment.ProcessPath
            ?? throw new ShellUnavailableException("URL schemes", "the program's own path is unknown (set UrlSchemeRegistration.Executable)");
    }

    private static ShellUnavailableException NotAtRunTime() =>
        new("URL schemes", "this system reads the schemes an app handles from its package (see UrlSchemeManifests), not from a run-time call");

    internal static string DesktopFileId(string appId, string scheme) => appId + "." + scheme.ToLowerInvariant() + "-handler.desktop";

    private static string MimeAppsPath(LinuxDirs dirs) => System.IO.Path.Combine(dirs.ConfigHome, "mimeapps.list");

    internal static void RegisterLinux(LinuxDirs dirs, UrlSchemeRegistration r, string exe)
    {
        var id = DesktopFileId(r.AppId, r.Scheme);
        try
        {
            LinuxDirs.WriteUnlessReadOnlyLink(System.IO.Path.Combine(dirs.DataHome, "applications", id), DesktopEntryText.SchemeHandler(r.Name, DesktopEntryText.Exec(exe, r.Arguments, true), r.Scheme.ToLowerInvariant()));
            var list = MimeAppsPath(dirs);
            var text = File.Exists(list) ? File.ReadAllText(list) : "";
            LinuxDirs.WriteUnlessReadOnlyLink(list, DesktopEntryText.EditMimeDefault(text, "x-scheme-handler/" + r.Scheme.ToLowerInvariant(), id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("URL schemes", "could not write the registration: " + e.Message, e);
        }
    }

    internal static void UnregisterLinux(LinuxDirs dirs, string scheme, string appId)
    {
        var id = DesktopFileId(appId, scheme);
        var file = System.IO.Path.Combine(dirs.DataHome, "applications", id);
        try
        {
            // Only a file this library wrote is removed, and a file it did not write keeps its place in the list too.
            if (File.Exists(file))
            {
                if (!DesktopEntryText.IsGenerated(File.ReadAllText(file)))
                {
                    return;
                }

                if (!LinuxDirs.IsReadOnlyLink(file))
                {
                    File.Delete(file);
                }
            }

            var list = MimeAppsPath(dirs);
            if (File.Exists(list))
            {
                var text = File.ReadAllText(list);
                var edited = DesktopEntryText.EditMimeDefault(text, "x-scheme-handler/" + scheme.ToLowerInvariant(), null, id);
                if (edited != text)
                {
                    LinuxDirs.WriteUnlessReadOnlyLink(list, edited);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("URL schemes", "could not remove the registration: " + e.Message, e);
        }
    }

    internal static bool IsRegisteredLinux(LinuxDirs dirs, string scheme, string appId)
    {
        var id = DesktopFileId(appId, scheme);
        var list = MimeAppsPath(dirs);
        try
        {
            return File.Exists(System.IO.Path.Combine(dirs.DataHome, "applications", id)) && File.Exists(list)
                && DesktopEntryText.MimeDefault(File.ReadAllText(list), "x-scheme-handler/" + scheme.ToLowerInvariant()) == id;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The value that says who wrote the key. The installer that ships with the app framework writes and checks the same name. The value alone
    // does not prove the key is ours: earlier versions also put it on another program's key, so the open command has to agree (Owns).
    internal const string SchemeMarker = "OneAppId";

    // The command Register wrote, so the key stays recognisably ours when the program has moved.
    internal const string SchemeCommand = "OnePlatformCommand";

    private const string OpenCommand = @"\shell\open\command";

    private static string ClassKey(string scheme) => @"Software\Classes\" + scheme.ToLowerInvariant();

    internal static void RegisterWindows(IRegistryStore registry, UrlSchemeRegistration r, string exe, Func<string, bool>? exists = null)
    {
        var key = ClassKey(r.Scheme);
        var command = "\"" + exe + "\" " + string.Concat(r.Arguments.Select(a => Autostart.WindowsQuote(a) + " ")) + "\"%1\"";
        // Nothing at all is written then. Listing the app under RegisteredApplications beside the holder is not neutral: Windows started
        // the newly listed program for the scheme without asking the user.
        if (HeldByAnother(registry, r.Scheme, r.AppId, exe, exists ?? File.Exists))
        {
            return;
        }

        registry.SetString(key, SchemeMarker, r.AppId);
        registry.SetString(key, SchemeCommand, command);
        registry.SetString(key, null, "URL:" + r.Name);
        registry.SetString(key, "URL Protocol", "");
        registry.SetString(key + @"\DefaultIcon", null, "\"" + exe + "\",0");
        registry.SetString(key + OpenCommand, null, command);
    }

    private static bool HeldByAnother(IRegistryStore registry, string scheme, string appId, string exe, Func<string, bool> exists)
    {
        var key = ClassKey(scheme);
        if (registry.HasContent(key))
        {
            return !Owns(registry, scheme, appId, exe, exists);
        }

        // A registration for every user: a per-user key of the same name would take its place for this one.
        return registry.HasMachineContent(key)
            && !(ProgramOf(registry.GetMachineString(key + OpenCommand, null)) is { } program && program.Equals(exe, StringComparison.OrdinalIgnoreCase));
    }

    // The key is ours when it carries our id, no COM handler has been put on it, and its command is ours: the one recorded at registration, or
    // one that starts this program. With another program of the same file name it is the app before it moved when that program no longer
    // exists, or when the key is as 1.6.2 and earlier wrote it (nothing recorded, the icon taken from the same program): the app installed
    // beside its old version. Anything else cannot be told apart from another program's registration, and stays.
    private static bool Owns(IRegistryStore registry, string scheme, string appId, string exe, Func<string, bool> exists)
    {
        var key = ClassKey(scheme);
        // Windows prefers DelegateExecute to the command beside it.
        if (registry.GetString(key, SchemeMarker) != appId || registry.GetString(key + OpenCommand, "DelegateExecute") is not null)
        {
            return false;
        }

        var command = registry.GetString(key + OpenCommand, null);
        if (command is null)
        {
            return true;
        }

        var recorded = registry.GetString(key, SchemeCommand);
        if (command == recorded)
        {
            return true;
        }

        if (ProgramOf(command) is not { } program)
        {
            return false;
        }

        if (program.Equals(exe, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return FileName(program).Equals(FileName(exe), StringComparison.OrdinalIgnoreCase)
            && (!exists(program)
                || recorded is null && registry.GetString(key + @"\DefaultIcon", null) == command[..(command.IndexOf('"', 1) + 1)] + ",0");
    }

    // The quoted program a command starts with; null for any other form, which is never one Register or the installer wrote.
    private static string? ProgramOf(string? command)
    {
        if (command is not ['"', ..] || command.IndexOf('"', 1) is not (> 1 and var end))
        {
            return null;
        }

        return Environment.ExpandEnvironmentVariables(command[1..end]);
    }

    private static string FileName(string windowsPath) => windowsPath[(windowsPath.LastIndexOfAny(['\\', '/']) + 1)..];

    internal static void UnregisterWindows(IRegistryStore registry, string scheme, string appId, string exe, Func<string, bool>? exists = null)
    {
        var key = ClassKey(scheme);
        if (Owns(registry, scheme, appId, exe, exists ?? File.Exists))
        {
            // Value by value: whatever else is in the key was not written here.
            var program = ProgramOf(registry.GetString(key + OpenCommand, null));
            if (ProgramOf(registry.GetString(key + @"\DefaultIcon", null)) == program)
            {
                _ = registry.DeleteValue(key + @"\DefaultIcon", "");
            }

            _ = registry.DeleteValue(key + OpenCommand, "");
            foreach (var name in new[] { "", "URL Protocol", SchemeMarker, SchemeCommand })
            {
                _ = registry.DeleteValue(key, name);
            }

            foreach (var sub in new[] { OpenCommand, @"\shell\open", @"\shell", @"\DefaultIcon", "" })
            {
                registry.DeleteKeyIfEmpty(key + sub);
            }
        }
    }

    internal static bool IsRegisteredWindows(IRegistryStore registry, string scheme, string appId, string exe, Func<string, bool>? exists = null)
    {
        return Owns(registry, scheme, appId, exe, exists ?? File.Exists) && registry.GetString(ClassKey(scheme) + OpenCommand, null) is { Length: > 0 };
    }
}
