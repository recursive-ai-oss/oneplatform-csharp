using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using OnePlatform.Cocoa;

namespace OnePlatform.Shell;

/// <summary>One kind of file an app opens.</summary>
public sealed record DocumentType
{
    /// <summary>The file name extension, such as <c>.md</c> or <c>md</c> (the dot is added when missing): letters and digits only, at most 16 characters.</summary>
    public required string Extension { get; init; }

    /// <summary>The MIME type, such as <c>text/markdown</c>. Linux selects the handler by it.</summary>
    public required string MimeType { get; init; }

    /// <summary>What the user sees for a file of this type (Windows file type name and Linux MIME comment), or null for the extension itself.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// True when the system does not know the MIME type: Linux then gets a shared MIME-info definition mapping <see cref="Extension"/> to it
    /// (<c>update-mime-database</c> is run when it exists). Leave false for types the system already has, such as <c>text/plain</c>.
    /// </summary>
    public bool DefinesMimeType { get; init; }
}

/// <summary>What to register as the handler of some file types.</summary>
public sealed record DocumentTypeRegistration
{
    /// <summary>The application id, which names the entries (the desktop file on Linux, the program id on Windows).</summary>
    public required string AppId { get; init; }

    /// <summary>The name the system shows in "Open with".</summary>
    public required string Name { get; init; }

    /// <summary>The types the app opens.</summary>
    public required IReadOnlyList<DocumentType> Types { get; init; }

    /// <summary>The program to run. The default is this process's own executable (the AppImage file when running from one).</summary>
    public string? Executable { get; init; }

    /// <summary>Arguments placed between the program and the file.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>
/// Registers an app as a handler of file types for the current user, so a double click or "Open with" starts it with the file (see
/// <see cref="PlatformOptions.OpenDocuments"/> and <see cref="PlatformEventKind.DocumentOpened"/>). Linux writes a desktop entry, and the
/// <c>mimeapps.list</c> default (Desktop Entry, Association and Shared MIME-info specifications); Windows writes a program id and the
/// extension's open-with list under <c>HKCU\Software\Classes</c>. macOS and the phones read their types from the package (Info.plist, the
/// manifest's intent filters), so registering there is a typed error. Only what the app wrote is ever changed or removed; on Windows a default
/// or content type that is set, for this user or for every user, stays, and on Linux removing the app brings the earlier default back. A Linux file that is a link into a read-only folder stays as it
/// is, without an error.
/// </summary>
public static class DocumentTypes
{
    /// <summary>Whether the library can register types at run time (Linux and Windows).</summary>
    public static bool CanRegister => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    /// <summary>Makes the app a handler of the types, and on Linux the user's default for each. Calling it again replaces what it wrote.</summary>
    /// <param name="registration">The types and program.</param>
    /// <exception cref="ArgumentException">An id, extension or MIME type is not valid, or no type is given.</exception>
    /// <exception cref="ShellUnavailableException">This system takes types from the package only, or the files could not be written.</exception>
    public static void Register(DocumentTypeRegistration registration)
    {
        registration = WithDots(registration);
        Check(registration);
        var exe = Resolve(registration);
        if (OperatingSystem.IsLinux())
        {
            RegisterLinux(LinuxDirs.FromEnvironment(), registration, exe, runTools: true);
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

    /// <summary>Removes what <see cref="Register"/> wrote for the id, and nothing else. An id that was never registered is not an error.</summary>
    /// <param name="appId">The application id given at registration.</param>
    /// <exception cref="ArgumentException">The id is not valid.</exception>
    /// <exception cref="ShellUnavailableException">This system takes types from the package only, or a file could not be removed.</exception>
    public static void Unregister(string appId)
    {
        ArgumentNullException.ThrowIfNull(appId);
        Autostart.Validate(appId);
        if (OperatingSystem.IsLinux())
        {
            var dirs = LinuxDirs.FromEnvironment();
            UnregisterLinux(dirs, appId, runTools: true);
            RunTool("update-desktop-database", System.IO.Path.Combine(dirs.DataHome, "applications"));
        }
        else if (OperatingSystem.IsWindows())
        {
            UnregisterWindows(new WindowsRegistry(), appId);
            WindowsNative.AssociationsChanged();
        }
        else
        {
            throw NotAtRunTime();
        }
    }

    /// <summary>Whether <see cref="Register"/> has written the app's entries for the current user.</summary>
    /// <exception cref="ArgumentException">The id is not valid.</exception>
    public static bool IsRegistered(string appId)
    {
        ArgumentNullException.ThrowIfNull(appId);
        Autostart.Validate(appId);
        return OperatingSystem.IsLinux() ? IsRegisteredLinux(LinuxDirs.FromEnvironment(), appId)
            : OperatingSystem.IsWindows() && IsRegisteredWindows(new WindowsRegistry(), appId);
    }

    // An extension may be given with or without its dot; the rest of the code works with the dot.
    internal static DocumentTypeRegistration WithDots(DocumentTypeRegistration r) =>
        r?.Types is { } types && types.Any(t => t is { Extension: { Length: > 0 } e } && e[0] != '.')
            ? r with { Types = [.. types.Select(t => t is { Extension: { Length: > 0 } e } && e[0] != '.' ? t with { Extension = "." + e } : t)] }
            : r!;

    private static void Check(DocumentTypeRegistration r)
    {
        ArgumentNullException.ThrowIfNull(r);
        Autostart.Validate(r.AppId);
        if (r.Types is null || r.Types.Count == 0)
        {
            throw new ArgumentException("At least one document type is needed.", nameof(r));
        }

        foreach (var t in r.Types)
        {
            if (t.Extension is not { Length: > 1 and <= 17 } e || e[0] != '.' || !e.Skip(1).All(char.IsAsciiLetterOrDigit))
            {
                throw new ArgumentException("A file extension is a dot and up to 16 letters or digits, such as \".md\".", nameof(r));
            }

            if (!IsMime(t.MimeType))
            {
                throw new ArgumentException("A MIME type is 'type/subtype' of letters, digits and '.', '+', '-', '_'.", nameof(r));
            }
        }
    }

    internal static bool IsMime(string? m)
    {
        if (m is null or { Length: 0 or > 127 })
        {
            return false;
        }

        var slash = m.IndexOf('/');
        return slash > 0 && slash < m.Length - 1 && m.IndexOf('/', slash + 1) < 0 && m.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-' or '_');
    }

    private static string Resolve(DocumentTypeRegistration r)
    {
        if (r.Executable is { Length: > 0 } given)
        {
            return given;
        }

        var image = Environment.GetEnvironmentVariable("APPIMAGE");
        return !string.IsNullOrEmpty(image) ? image : Environment.ProcessPath
            ?? throw new ShellUnavailableException("Document types", "the program's own path is unknown (set DocumentTypeRegistration.Executable)");
    }

    private static ShellUnavailableException NotAtRunTime() =>
        new("Document types", "this system reads the file types an app handles from its package (Info.plist document types, the manifest's intent filters), not from a run-time call");

    // ---- Linux ----

    internal static string DesktopFileId(string appId) => appId + ".documents.desktop";

    private static string MimeAppsPath(LinuxDirs dirs) => System.IO.Path.Combine(dirs.ConfigHome, "mimeapps.list");

    private static string MimePackagePath(LinuxDirs dirs, string appId) => System.IO.Path.Combine(dirs.DataHome, "mime", "packages", appId + ".documents.xml");

    internal static void RegisterLinux(LinuxDirs dirs, DocumentTypeRegistration r, string exe, bool runTools)
    {
        UnregisterLinux(dirs, r.AppId, runTools: false); // the types may have changed since the last call
        var id = DesktopFileId(r.AppId);
        var mimes = r.Types.Select(t => t.MimeType.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        try
        {
            LinuxDirs.WriteUnlessReadOnlyLink(System.IO.Path.Combine(dirs.DataHome, "applications", id), DesktopEntryText.DocumentHandler(r.Name, DesktopEntryText.Exec(exe, r.Arguments, "%U"), mimes));
            var defined = r.Types.Where(t => t.DefinesMimeType).ToArray();
            if (defined.Length > 0)
            {
                LinuxDirs.WriteUnlessReadOnlyLink(MimePackagePath(dirs, r.AppId), MimePackageXml(defined));
                if (runTools)
                {
                    RunTool("update-mime-database", System.IO.Path.Combine(dirs.DataHome, "mime"));
                }
            }

            var list = MimeAppsPath(dirs);
            var text = File.Exists(list) ? File.ReadAllText(list) : "";
            foreach (var m in mimes)
            {
                text = DesktopEntryText.EditMimeDefault(text, m, id);
            }

            LinuxDirs.WriteUnlessReadOnlyLink(list, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("Document types", "could not write the registration: " + e.Message, e);
        }

        if (runTools)
        {
            RunTool("update-desktop-database", System.IO.Path.Combine(dirs.DataHome, "applications"));
        }
    }

    internal static void UnregisterLinux(LinuxDirs dirs, string appId, bool runTools)
    {
        var id = DesktopFileId(appId);
        var file = System.IO.Path.Combine(dirs.DataHome, "applications", id);
        try
        {
            if (File.Exists(file) && DesktopEntryText.IsGenerated(File.ReadAllText(file)))
            {
                var mimes = DesktopEntryText.MimeTypesOf(File.ReadAllText(file));
                if (!LinuxDirs.IsReadOnlyLink(file))
                {
                    File.Delete(file);
                }

                var list = MimeAppsPath(dirs);
                if (File.Exists(list))
                {
                    var text = File.ReadAllText(list);
                    var edited = mimes.Aggregate(text, (t, m) => DesktopEntryText.EditMimeDefault(t, m, null, id));
                    if (edited != text)
                    {
                        LinuxDirs.WriteUnlessReadOnlyLink(list, edited);
                    }
                }
            }

            var package = MimePackagePath(dirs, appId);
            if (File.Exists(package) && !LinuxDirs.IsReadOnlyLink(package) && File.ReadAllText(package).Contains(DesktopEntryText.Marker, StringComparison.Ordinal))
            {
                File.Delete(package);
                if (runTools)
                {
                    RunTool("update-mime-database", System.IO.Path.Combine(dirs.DataHome, "mime"));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("Document types", "could not remove the registration: " + e.Message, e);
        }
    }

    internal static bool IsRegisteredLinux(LinuxDirs dirs, string appId)
    {
        var id = DesktopFileId(appId);
        var file = System.IO.Path.Combine(dirs.DataHome, "applications", id);
        var list = MimeAppsPath(dirs);
        try
        {
            if (!File.Exists(file) || !File.Exists(list))
            {
                return false;
            }

            var mimes = DesktopEntryText.MimeTypesOf(File.ReadAllText(file));
            var listText = File.ReadAllText(list);
            return mimes.Count > 0 && mimes.All(m => DesktopEntryText.MimeDefault(listText, m) == id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string MimePackageXml(IEnumerable<DocumentType> types)
    {
        XNamespace ns = "http://www.freedesktop.org/standards/shared-mime-info";
        var root = new XElement(ns + "mime-info");
        foreach (var group in types.GroupBy(t => t.MimeType.ToLowerInvariant()))
        {
            var type = new XElement(ns + "mime-type", new XAttribute("type", group.Key));
            if (group.First().Description is { Length: > 0 } d)
            {
                type.Add(new XElement(ns + "comment", d));
            }

            foreach (var t in group)
            {
                type.Add(new XElement(ns + "glob", new XAttribute("pattern", "*" + t.Extension.ToLowerInvariant())));
            }

            root.Add(type);
        }

        return new XDocument(new XComment(" " + DesktopEntryText.Marker + ": written by an app for its own file types "), root).ToString(SaveOptions.None).Insert(0, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n") + "\n";
    }

    // Refreshes the caches the file manager reads. A system without the tool simply keeps no cache, so a missing tool is not an error.
    private static void RunTool(string tool, string folder)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.ArgumentList.Add(folder);
            using var p = System.Diagnostics.Process.Start(info);
            if (p is not null && !p.WaitForExit(10_000))
            {
                p.Kill();
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Not installed.
        }
    }

    // ---- Windows ----

    internal const string AppMarker = "OneAppId";
    private const string Extensions = "OneAppExtensions";

    // The content types Register set, as .ext=type pairs; empty when it set none. Keys written before 1.6.3 have no such value.
    private const string ContentTypes = "OnePlatformContentTypes";

    internal static string ProgId(string appId) => appId + ".document";

    internal static void RegisterWindows(IRegistryStore registry, DocumentTypeRegistration r, string exe)
    {
        UnregisterWindows(registry, r.AppId);
        var prog = @"Software\Classes\" + ProgId(r.AppId);
        registry.SetString(prog, null, r.Name);
        registry.SetString(prog, AppMarker, r.AppId);
        registry.SetString(prog, Extensions, string.Join(';', r.Types.Select(t => t.Extension.ToLowerInvariant()).Distinct(StringComparer.Ordinal)));
        registry.SetString(prog + @"\DefaultIcon", null, "\"" + exe + "\",0");
        registry.SetString(prog + @"\shell\open\command", null, "\"" + exe + "\" " + string.Concat(r.Arguments.Select(a => Autostart.WindowsQuote(a) + " ")) + "\"%1\"");
        var contentTypes = new List<string>();
        registry.SetString(prog, ContentTypes, "");
        foreach (var t in r.Types)
        {
            var ext = @"Software\Classes\" + t.Extension.ToLowerInvariant();
            // The open-with list always names the app; the default is taken only where nobody has one (a user's own choice, or another app, stays).
            registry.SetString(ext + @"\OpenWithProgids", ProgId(r.AppId), "");
            // What is set for every user counts too: a per-user value would take its place.
            if (string.IsNullOrEmpty(registry.GetString(ext, null)) && string.IsNullOrEmpty(registry.GetMachineString(ext, null)))
            {
                registry.SetString(ext, null, ProgId(r.AppId));
                if (string.IsNullOrEmpty(registry.GetString(ext, "Content Type")) && string.IsNullOrEmpty(registry.GetMachineString(ext, "Content Type")))
                {
                    registry.SetString(ext, "Content Type", t.MimeType.ToLowerInvariant());
                    contentTypes.Add(t.Extension.ToLowerInvariant() + "=" + t.MimeType.ToLowerInvariant());
                    registry.SetString(prog, ContentTypes, string.Join(';', contentTypes));
                }
            }
        }
    }

    internal static void UnregisterWindows(IRegistryStore registry, string appId)
    {
        var prog = @"Software\Classes\" + ProgId(appId);
        if (registry.GetString(prog, AppMarker) != appId)
        {
            return;
        }

        foreach (var e in (registry.GetString(prog, Extensions) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var ext = @"Software\Classes\" + e;
            _ = registry.DeleteValue(ext + @"\OpenWithProgids", ProgId(appId));
            var set = registry.GetString(prog, ContentTypes);
            var ours = registry.GetString(ext, null) == ProgId(appId);
            if (set is null ? ours : set.Split(';').Contains(e.ToLowerInvariant() + "=" + registry.GetString(ext, "Content Type")))
            {
                _ = registry.DeleteValue(ext, "Content Type");
            }

            if (ours)
            {
                // Removed, not emptied: an empty per-user value would hide what is set for every user.
                _ = registry.DeleteValue(ext, "");
            }

            registry.DeleteKeyIfEmpty(ext + @"\OpenWithProgids");
            registry.DeleteKeyIfEmpty(ext);
        }

        _ = registry.DeleteTree(prog);
    }

    internal static bool IsRegisteredWindows(IRegistryStore registry, string appId) =>
        registry.GetString(@"Software\Classes\" + ProgId(appId), AppMarker) == appId
        && registry.GetString(@"Software\Classes\" + ProgId(appId) + @"\shell\open\command", null) is { Length: > 0 };
}

/// <summary>
/// The user's list of recently opened documents, which the system's file dialogs and launchers show: <c>recently-used.xbel</c> on Linux
/// (Desktop Bookmark Specification), the shell's recent items on Windows, the Open Recent menu's document list on macOS. Phones keep no such
/// list for apps, so they get a typed error.
/// </summary>
public static class RecentDocuments
{
    /// <summary>The most entries kept in the Linux list, as other programs that write it cap it.</summary>
    public const int MaxLinuxEntries = 500;

    /// <summary>Whether the system keeps a recent-documents list apps can add to (Linux, Windows, macOS).</summary>
    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Adds a file to the list, or moves it to the front when it is there. On Windows the shell finishes the entry in the background, so it can be lost when the program exits within moments of the call.</summary>
    /// <param name="path">An existing file's path.</param>
    /// <param name="mimeType">The file's MIME type for Linux's list, or null to leave it out.</param>
    /// <param name="appName">The program name Linux records next to the entry; the default is the process's name.</param>
    /// <exception cref="ArgumentException">The path is empty or does not name a file.</exception>
    /// <exception cref="ShellUnavailableException">This system keeps no such list, or it could not be written.</exception>
    public static void Add(string path, string? mimeType = null, string? appName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new ArgumentException("The recent-documents list takes existing files.", nameof(path));
        }

        if (OperatingSystem.IsLinux())
        {
            var file = XbelPath(LinuxDirs.FromEnvironment());
            Update(file, text => RecentXbel.Add(text, new Uri(full).AbsoluteUri, mimeType, appName ?? DefaultAppName(), Environment.ProcessPath ?? "app", DateTimeOffset.UtcNow, MaxLinuxEntries));
        }
        else if (OperatingSystem.IsWindows())
        {
            WindowsNative.AddRecent(full);
        }
        else if (OperatingSystem.IsMacOS())
        {
            MacRecent.Add(full);
        }
        else
        {
            throw NotAvailable();
        }
    }

    /// <summary>Removes what this app added. On Linux other programs' entries stay and only this app's name is taken off shared ones; Windows removes the app's own jump-list destinations and the Recent-folder shortcuts for the files this app added (it keeps a small list of them per program under the user's local application data, because the shell does not say who made a shortcut), never other programs' shortcuts; macOS clears the Open Recent list, which belongs to the app.</summary>
    /// <param name="appName">The program name used with <see cref="Add"/>; the default is the process's name.</param>
    /// <exception cref="ShellUnavailableException">This system keeps no such list, or it could not be written.</exception>
    public static void Clear(string? appName = null)
    {
        if (OperatingSystem.IsLinux())
        {
            var file = XbelPath(LinuxDirs.FromEnvironment());
            if (File.Exists(file))
            {
                Update(file, text => RecentXbel.Remove(text, appName ?? DefaultAppName()));
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            WindowsNative.ClearRecent();
        }
        else if (OperatingSystem.IsMacOS())
        {
            MacRecent.Clear();
        }
        else
        {
            throw NotAvailable();
        }
    }

    private static ShellUnavailableException NotAvailable() => new("Recent documents", "a desktop system (Linux, Windows or macOS); phones keep no per-app list");

    private static string DefaultAppName() => System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath) is { Length: > 0 } n ? n : "app";

    internal static string XbelPath(LinuxDirs dirs) => System.IO.Path.Combine(dirs.DataHome, "recently-used.xbel");

    private static void Update(string file, Func<string, string> edit)
    {
        try
        {
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            LinuxDirs.WriteAtomic(file, edit(text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            throw new ShellUnavailableException("Recent documents", "a readable, writable recently-used.xbel: " + e.Message, e);
        }
    }
}

/// <summary>Reads and edits the text of <c>recently-used.xbel</c>, keeping what other programs wrote.</summary>
internal static class RecentXbel
{
    private static readonly XNamespace Bookmark = "http://www.freedesktop.org/standards/desktop-bookmarks";
    private static readonly XNamespace Mime = "http://www.freedesktop.org/standards/shared-mime-info";

    private static XDocument Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new XDocument(new XElement("xbel", new XAttribute("version", "1.0"), new XAttribute(XNamespace.Xmlns + "bookmark", Bookmark.NamespaceName), new XAttribute(XNamespace.Xmlns + "mime", Mime.NamespaceName)));
        }

        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 * 1024 };
        using var reader = System.Xml.XmlReader.Create(new StringReader(text), settings);
        var doc = XDocument.Load(reader);
        return doc.Root is { Name.LocalName: "xbel" } ? doc : throw new System.Xml.XmlException("not an xbel file");
    }

    private static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static string Write(XDocument doc)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append(doc.Root!.ToString(SaveOptions.None)).Append('\n');
        return sb.ToString();
    }

    public static string Add(string text, string href, string? mimeType, string appName, string exec, DateTimeOffset now, int max)
    {
        var doc = Parse(text);
        var root = doc.Root!;
        var stamp = Stamp(now);
        var entry = root.Elements("bookmark").FirstOrDefault(b => (string?)b.Attribute("href") == href);
        if (entry is null)
        {
            entry = new XElement("bookmark", new XAttribute("href", href), new XAttribute("added", stamp), new XAttribute("modified", stamp), new XAttribute("visited", stamp));
        }
        else
        {
            entry.Remove();
            entry.SetAttributeValue("modified", stamp);
            entry.SetAttributeValue("visited", stamp);
        }

        var info = entry.Element("info") ?? new XElement("info");
        if (info.Parent is null)
        {
            entry.Add(info);
        }

        var metadata = info.Elements("metadata").FirstOrDefault(m => (string?)m.Attribute("owner") == "http://freedesktop.org");
        if (metadata is null)
        {
            metadata = new XElement("metadata", new XAttribute("owner", "http://freedesktop.org"));
            info.Add(metadata);
        }

        if (mimeType is { Length: > 0 } && metadata.Element(Mime + "mime-type") is null)
        {
            metadata.AddFirst(new XElement(Mime + "mime-type", new XAttribute("type", mimeType)));
        }

        var apps = metadata.Element(Bookmark + "applications");
        if (apps is null)
        {
            apps = new XElement(Bookmark + "applications");
            metadata.Add(apps);
        }

        var app = apps.Elements(Bookmark + "application").FirstOrDefault(a => (string?)a.Attribute("name") == appName);
        if (app is null)
        {
            app = new XElement(Bookmark + "application", new XAttribute("name", appName), new XAttribute("exec", "'" + exec.Replace("'", "'\\''", StringComparison.Ordinal) + " %u'"), new XAttribute("modified", stamp), new XAttribute("count", "1"));
            apps.Add(app);
        }
        else
        {
            app.SetAttributeValue("modified", stamp);
            app.SetAttributeValue("count", (int.TryParse((string?)app.Attribute("count"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Min(n, 1_000_000) + 1 : 1).ToString(CultureInfo.InvariantCulture));
        }

        // Newest last, as other writers do; the oldest go when the list is full.
        root.Add(entry);
        var all = root.Elements("bookmark").ToList();
        foreach (var old in all.Take(Math.Max(0, all.Count - max)))
        {
            old.Remove();
        }

        return Write(doc);
    }

    public static string Remove(string text, string appName)
    {
        var doc = Parse(text);
        foreach (var b in doc.Root!.Elements("bookmark").ToList())
        {
            var apps = b.Descendants(Bookmark + "applications").FirstOrDefault();
            if (apps is null)
            {
                continue;
            }

            foreach (var a in apps.Elements(Bookmark + "application").Where(a => (string?)a.Attribute("name") == appName).ToList())
            {
                a.Remove();
            }

            if (!apps.Elements().Any())
            {
                b.Remove();
            }
        }

        return Write(doc);
    }

    /// <summary>The <c>href</c> of each entry, oldest first.</summary>
    public static IReadOnlyList<string> Hrefs(string text) => [.. Parse(text).Root!.Elements("bookmark").Select(b => (string?)b.Attribute("href") ?? "")];
}

/// <summary>The few shell calls the document features use on Windows.</summary>
internal static unsafe partial class WindowsNative
{
    private const uint ShardPathW = 3;
    private const uint ShcneAssocChanged = 0x08000000;

    [LibraryImport("shell32.dll", EntryPoint = "SHAddToRecentDocs", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHAddToRecentDocsPath(uint flags, string path);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);

    public static void AddRecent(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        try
        {
            RecentLedger.Add(RecentLedger.DefaultFile(), path);
        }
        catch (ShellUnavailableException)
        {
            // Without the note Clear cannot find the shortcut later, but the entry itself is still wanted.
        }

        SHAddToRecentDocsPath(ShardPathW, path);
    }

    // Deletes the Recent-folder shortcuts that point at files this app added. A shortcut that cannot be read is left alone.
    private static void RemoveOwnShortcuts()
    {
        var file = RecentLedger.DefaultFile();
        var ours = RecentLedger.Read(file);
        if (ours.Count == 0)
        {
            return;
        }

        var recent = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (recent.Length > 0 && Directory.Exists(recent))
        {
            var names = new HashSet<string>(ours.Select(p => System.IO.Path.GetFileName(p)), StringComparer.OrdinalIgnoreCase);
            foreach (var lnk in Directory.EnumerateFiles(recent, "*.lnk"))
            {
                var stem = System.IO.Path.GetFileNameWithoutExtension(lnk);
                // The shell names the shortcut after the file and may add " (2)" when two files share a name.
                if (!names.Any(n => stem.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (ReadShortcutTarget(lnk) is { } target && ours.Contains(target))
                {
                    try
                    {
                        File.Delete(lnk);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Held open for a moment by the shell: it stays, and the next Clear tries again because the note is kept.
                        return;
                    }
                }
            }
        }

        RecentLedger.Delete(file);
    }

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidPersistFile = new("0000010B-0000-0000-C000-000000000046");

    // IShellLinkW::GetPath after IPersistFile::Load: the file a shortcut points at, or null when it cannot be read.
    private static string? ReadShortcutTarget(string lnk)
    {
        if (ShellNative.CoCreateInstance(ClsidShellLink, 0, 1, IidShellLinkW, out var link) < 0 || link == 0)
        {
            return null;
        }

        nint persist = 0;
        try
        {
            var iid = IidPersistFile;
            if (((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)link)[0])(link, &iid, &persist) < 0 || persist == 0)
            {
                return null;
            }

            fixed (char* name = lnk)
            {
                // IPersistFile::Load(path, STGM_READ).
                if (((delegate* unmanaged<nint, char*, uint, int>)(*(nint**)persist)[5])(persist, name, 0) < 0)
                {
                    return null;
                }
            }

            var buffer = stackalloc char[1024];
            // IShellLinkW::GetPath(buffer, length, no find data, SLGP_RAWPATH).
            return ((delegate* unmanaged<nint, char*, int, nint, uint, int>)(*(nint**)link)[3])(link, buffer, 1024, 0, 4) == 0 ? new string(buffer) : null;
        }
        finally
        {
            if (persist != 0)
            {
                _ = ((delegate* unmanaged<nint, uint>)(*(nint**)persist)[2])(persist);
            }

            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)link)[2])(link);
        }
    }

    // The app's own recent and frequent destinations (IApplicationDestinations::RemoveAllDestinations), keyed by the process's AppUserModelID.
    // SHAddToRecentDocs with no item would clear the whole user's list, which is not the app's to clear.
    private static readonly Guid ClsidApplicationDestinations = new("86C14003-4D6B-4EF3-A7B4-0506663B2E68");
    private static readonly Guid IidApplicationDestinations = new("12337D35-94C6-48A0-BCE7-6A9C69D4D600");

    public static void ClearRecent()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        _ = ShellNative.CoInitializeEx(0, 2);
        RemoveOwnShortcuts();
        var hr = ShellNative.CoCreateInstance(ClsidApplicationDestinations, 0, 1, IidApplicationDestinations, out var raw);
        if (hr < 0 || raw == 0)
        {
            throw new ShellUnavailableException("Recent documents", $"the shell's application destinations list (HRESULT 0x{hr:X8})");
        }

        try
        {
            // IUnknown: QueryInterface, AddRef, Release; IApplicationDestinations: SetAppID (3), RemoveDestination (4), RemoveAllDestinations (5).
            var vtable = *(nint**)raw;
            hr = ((delegate* unmanaged<nint, int>)vtable[5])(raw);
            if (hr < 0)
            {
                throw new ShellUnavailableException("Recent documents", $"RemoveAllDestinations to succeed (HRESULT 0x{hr:X8})");
            }
        }
        finally
        {
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)raw)[2])(raw);
        }
    }

    public static void AssociationsChanged()
    {
        if (OperatingSystem.IsWindows())
        {
            SHChangeNotify(ShcneAssocChanged, 0, 0, 0);
        }
    }
}

/// <summary>
/// Which files this program added to the shell's recent list, kept in a small text file (one full path per line) so a later run can take
/// exactly those shortcuts out again. The shell does not record who made a shortcut.
/// </summary>
internal static class RecentLedger
{
    private const int MaxEntries = 1000;

    /// <summary>The note for the running program: under the user's local application data, named for the program's path.</summary>
    public static string DefaultFile()
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes((Environment.ProcessPath ?? "app").ToUpperInvariant())))[..16];
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OnePlatform", "recent", key + ".txt");
    }

    public static IReadOnlySet<string> Read(string file)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(file))
            {
                foreach (var line in File.ReadLines(file).Take(MaxEntries))
                {
                    if (line.Length is > 0 and < 32768)
                    {
                        _ = set.Add(line);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An unreadable note is an empty one.
        }

        return set;
    }

    public static void Add(string file, string path)
    {
        if (path.Contains('\n', StringComparison.Ordinal) || path.Contains('\r', StringComparison.Ordinal))
        {
            return;
        }

        var all = Read(file).ToList();
        all.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        all.Add(path);
        LinuxDirs.WriteAtomic(file, string.Join('\n', all.Skip(Math.Max(0, all.Count - MaxEntries))) + "\n");
    }

    public static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next Clear.
        }
    }
}

/// <summary>macOS: NSDocumentController's recent-document list.</summary>
internal static class MacRecent
{
    public static void Add(string path)
    {
        ObjC.LoadFrameworks();
        using var pool = new Pool();
        var url = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NSString(path));
        var controller = ObjC.Send(ObjC.Class("NSDocumentController"), "sharedDocumentController");
        Msg.Void(controller, ObjC.Sel("noteNewRecentDocumentURL:"), url);
    }

    public static void Clear()
    {
        ObjC.LoadFrameworks();
        using var pool = new Pool();
        var controller = ObjC.Send(ObjC.Class("NSDocumentController"), "sharedDocumentController");
        Msg.Void(controller, ObjC.Sel("clearRecentDocuments:"), (nint)0);
    }
}
