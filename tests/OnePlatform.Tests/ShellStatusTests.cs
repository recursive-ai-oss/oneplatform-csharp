using OnePlatform.Tests.DBus;
using OnePlatform.DBus;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>Taskbar status, autostart, URL schemes and the session end: what is written or sent, checked without a desktop.</summary>
public sealed class ShellStatusTests : IDisposable, IClassFixture<OnePlatform.Tests.DBus.PrivateBus>
{
    private readonly OnePlatform.Tests.DBus.PrivateBus _bus;

    public ShellStatusTests(OnePlatform.Tests.DBus.PrivateBus bus) => _bus = bus;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oneplatform-shell-" + Guid.NewGuid().ToString("N"));

    private LinuxDirs Dirs => new(Path.Combine(_dir, "config"), Path.Combine(_dir, "data"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void TheLauncherSignalCarriesCountAndProgressOnTheWire()
    {
        var body = LauncherEntry.BuildBody("org.example.Notes", new TaskbarStatus(3, TaskbarProgressState.Normal, 0.25));
        var signal = new DBusMessage(DBusMessageType.Signal)
        {
            Serial = 1,
            Path = LauncherEntry.PathFor("org.example.Notes"),
            Interface = LauncherEntry.Interface,
            Member = LauncherEntry.Member,
            Body = body,
        };
        var parsed = DBusMessage.Parse(signal.Serialize());
        Assert.Equal("com.canonical.Unity.LauncherEntry", parsed.Interface);
        Assert.Equal("Update", parsed.Member);
        Assert.Equal("sa{sv}", parsed.BodySignature);
        Assert.Equal("application://org.example.Notes.desktop", parsed.Body[0].GetString());
        var props = parsed.Body[1].GetOptions();
        Assert.Equal(3L, props["count"].GetInt64());
        Assert.True(props["count-visible"].GetBoolean());
        Assert.Equal(0.25, props["progress"].GetDouble());
        Assert.True(props["progress-visible"].GetBoolean());

        // The types of the LauncherEntry specification: int64 count, double progress, boolean flags.
        var wire = signal.Serialize();
        WireFormat.AssertEntry(wire, "count", "x");
        WireFormat.AssertEntry(wire, "count-visible", "b");
        WireFormat.AssertEntry(wire, "progress", "d");
        WireFormat.AssertEntry(wire, "progress-visible", "b");
    }

    [Fact]
    public void AClearedStatusHidesBothAndThePathIsStable()
    {
        var props = LauncherEntry.BuildBody("a.b", default)[1].GetOptions();
        Assert.False(props["count-visible"].GetBoolean());
        Assert.False(props["progress-visible"].GetBoolean());
        Assert.Equal(LauncherEntry.PathFor("a.b"), LauncherEntry.PathFor("a.b"));
        Assert.NotEqual(LauncherEntry.PathFor("a.b"), LauncherEntry.PathFor("a.c"));
        Assert.Matches("^/com/canonical/unity/launcherentry/[0-9]+$", LauncherEntry.PathFor("a.b"));
    }

    [Fact]
    public void AHeadlessWindowRecordsTheStatusAndChecksItsInput()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var w = app.CreateWindow();
        Assert.True(w.CanShowTaskbarStatus);
        w.SetTaskbarProgress(TaskbarProgressState.Error, 0.5);
        w.SetBadgeCount(4);
        Assert.Equal((TaskbarProgressState.Error, 0.5, 4), (w.TaskbarState, w.TaskbarFraction, w.BadgeCount));
        w.SetTaskbarProgress(TaskbarProgressState.Indeterminate, 0.9);
        Assert.Equal(0, w.TaskbarFraction);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.SetTaskbarProgress(TaskbarProgressState.Normal, 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => w.SetTaskbarProgress(TaskbarProgressState.Normal, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => w.SetBadgeCount(-1));
        w.SetBadgeCount(0);
        Assert.Equal(0, w.BadgeCount);
    }

    [Fact]
    public void AutostartWritesOnlyTheAppsOwnDesktopFile()
    {
        var o = new AutostartOptions { AppId = "org.example.Notes", Name = "Notes", Arguments = ["--minimized", "a b"] };
        Assert.Equal(AutostartState.Disabled, Autostart.QueryLinux(Dirs, o.AppId));
        Autostart.EnableLinux(Dirs, o, "/opt/Notes App/notes");
        var file = Path.Combine(Dirs.ConfigHome, "autostart", "org.example.Notes.desktop");
        var text = File.ReadAllText(file);
        Assert.Contains("[Desktop Entry]\nType=Application\nName=Notes\n", text, StringComparison.Ordinal);
        Assert.Contains("Exec=\"/opt/Notes App/notes\" \"--minimized\" \"a b\"\n", text, StringComparison.Ordinal);
        Assert.Contains("X-GNOME-Autostart-enabled=true", text, StringComparison.Ordinal);
        Assert.Equal(AutostartState.Enabled, Autostart.QueryLinux(Dirs, o.AppId));
        Assert.Single(Directory.GetFiles(Path.Combine(Dirs.ConfigHome, "autostart")));

        File.WriteAllText(file, text + "Hidden=true\n");
        Assert.Equal(AutostartState.Disabled, Autostart.QueryLinux(Dirs, o.AppId));

        Autostart.DisableLinux(Dirs, o.AppId);
        Assert.False(File.Exists(file));
        Autostart.DisableLinux(Dirs, o.AppId);
    }

    [Fact]
    public void ExecQuotingKeepsPercentAndDollarLiteral()
    {
        Assert.Equal("/a/b \"50%%\" \"\\\\$HOME\" %u", DesktopEntryText.Exec("/a/b", ["50%", "$HOME"], true));
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("")]
    [InlineData(".hidden")]
    [InlineData("a/b")]
    public void AnUnsafeIdIsRefused(string id) =>
        Assert.Throws<ArgumentException>(() => Autostart.Validate(id));

    [Fact]
    public void WindowsAutostartIsOneRunValueNamedForTheId()
    {
        var reg = new FakeRegistry();
        Autostart.EnableWindows(reg, new AutostartOptions { AppId = "Notes", Name = "Notes", Arguments = ["--min"] }, @"C:\Program Files\Notes\notes.exe");
        Assert.Equal("\"C:\\Program Files\\Notes\\notes.exe\" --min", reg.GetString(Autostart.RunKey, "Notes"));
        Assert.Equal(AutostartState.Enabled, Autostart.QueryWindows(reg, "Notes"));
        Assert.Equal(AutostartState.Disabled, Autostart.QueryWindows(reg, "Other"));
        Assert.Single(reg.Keys);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("C:\\dir with space\\", "\"C:\\dir with space\\\\\"")]
    [InlineData("", "\"\"")]
    public void WindowsQuotingFollowsTheCommandLineRules(string input, string expected) =>
        Assert.Equal(expected, Autostart.WindowsQuote(input));

    [Fact]
    public void ASchemeRegistersOnLinuxAndUnregistersOnlyItself()
    {
        var r = new UrlSchemeRegistration { Scheme = "OneplatformTest", AppId = "org.example.Notes", Name = "Notes" };
        Directory.CreateDirectory(Dirs.ConfigHome);
        File.WriteAllText(Path.Combine(Dirs.ConfigHome, "mimeapps.list"), "[Default Applications]\ntext/html=other.desktop;\n\n[Added Associations]\nfoo/bar=x.desktop;\n");
        UrlSchemes.RegisterLinux(Dirs, r, "/opt/notes");
        var id = "org.example.Notes.oneplatformtest-handler.desktop";
        var entry = File.ReadAllText(Path.Combine(Dirs.DataHome, "applications", id));
        Assert.Contains("MimeType=x-scheme-handler/oneplatformtest;", entry, StringComparison.Ordinal);
        Assert.Contains("Exec=/opt/notes %u", entry, StringComparison.Ordinal);
        var list = File.ReadAllText(Path.Combine(Dirs.ConfigHome, "mimeapps.list"));
        Assert.Contains("x-scheme-handler/oneplatformtest=" + id + ";", list, StringComparison.Ordinal);
        Assert.Contains("text/html=other.desktop;", list, StringComparison.Ordinal);
        Assert.True(UrlSchemes.IsRegisteredLinux(Dirs, "OneplatformTest", "org.example.Notes"));

        UrlSchemes.UnregisterLinux(Dirs, "OneplatformTest", "org.example.Notes");
        Assert.False(File.Exists(Path.Combine(Dirs.DataHome, "applications", id)));
        list = File.ReadAllText(Path.Combine(Dirs.ConfigHome, "mimeapps.list"));
        Assert.DoesNotContain("oneplatformtest", list, StringComparison.Ordinal);
        Assert.Contains("text/html=other.desktop;", list, StringComparison.Ordinal);
        Assert.Contains("foo/bar=x.desktop;", list, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherProgramsDefaultAndFileAreLeftAlone()
    {
        Directory.CreateDirectory(Dirs.ConfigHome);
        var apps = Path.Combine(Dirs.DataHome, "applications");
        Directory.CreateDirectory(apps);
        var id = UrlSchemes.DesktopFileId("org.example.Notes", "mine");
        File.WriteAllText(Path.Combine(apps, id), "[Desktop Entry]\nType=Application\nName=Hand made\n");
        File.WriteAllText(Path.Combine(Dirs.ConfigHome, "mimeapps.list"), "[Default Applications]\nx-scheme-handler/mine=someone.desktop;\n");
        UrlSchemes.UnregisterLinux(Dirs, "mine", "org.example.Notes");
        Assert.True(File.Exists(Path.Combine(apps, id)));
        Assert.Contains("someone.desktop", File.ReadAllText(Path.Combine(Dirs.ConfigHome, "mimeapps.list")), StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultTheUserHadComesBack()
    {
        Directory.CreateDirectory(Dirs.ConfigHome);
        var list = Path.Combine(Dirs.ConfigHome, "mimeapps.list");
        var before = "[Default Applications]\nx-scheme-handler/mine=old.desktop;other.desktop;\ntext/markdown=editor.desktop;\n";
        File.WriteAllText(list, before);
        var scheme = new UrlSchemeRegistration { Scheme = "mine", AppId = "org.example.Notes", Name = "Notes" };
        var types = new DocumentTypeRegistration { AppId = "org.example.Notes", Name = "Notes", Types = [new DocumentType { Extension = ".md", MimeType = "text/markdown" }] };

        // Twice: registering again must not forget what was there first.
        for (var i = 0; i < 2; i++)
        {
            UrlSchemes.RegisterLinux(Dirs, scheme, "/opt/notes");
            DocumentTypes.RegisterLinux(Dirs, types, "/opt/notes", runTools: false);
        }

        Assert.True(UrlSchemes.IsRegisteredLinux(Dirs, "mine", "org.example.Notes"));
        Assert.True(DocumentTypes.IsRegisteredLinux(Dirs, "org.example.Notes"));
        UrlSchemes.UnregisterLinux(Dirs, "mine", "org.example.Notes");
        DocumentTypes.UnregisterLinux(Dirs, "org.example.Notes", runTools: false);
        Assert.Equal(before, File.ReadAllText(list));
    }

    [Fact]
    public void ALinkedFileStaysALinkAndKeepsItsMode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(Dirs.ConfigHome);
        var real = Path.Combine(Dirs.ConfigHome, "dotfiles-mimeapps.list");
        var list = Path.Combine(Dirs.ConfigHome, "mimeapps.list");
        File.WriteAllText(real, "[Default Applications]\n");
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.CreateSymbolicLink(list, "dotfiles-mimeapps.list");

        UrlSchemes.RegisterLinux(Dirs, new UrlSchemeRegistration { Scheme = "mine", AppId = "org.example.Notes", Name = "Notes" }, "/opt/notes");

        Assert.Equal("dotfiles-mimeapps.list", new FileInfo(list).LinkTarget);
        Assert.Contains("x-scheme-handler/mine=", File.ReadAllText(real), StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(real));
    }

    [Fact]
    public void AnAutostartEntryTheUserMadeIsNeitherReplacedNorRemoved()
    {
        var o = new AutostartOptions { AppId = "org.example.Notes", Name = "Notes" };
        var file = Path.Combine(Dirs.ConfigHome, "autostart", "org.example.Notes.desktop");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var mine = "[Desktop Entry]\nType=Application\nExec=mine\n";
        File.WriteAllText(file, mine);

        Autostart.EnableLinux(Dirs, o, "/opt/notes");
        Autostart.DisableLinux(Dirs, o.AppId);
        Assert.Equal(mine, File.ReadAllText(file));
        Assert.Equal(AutostartState.Enabled, Autostart.QueryLinux(Dirs, o.AppId));

        File.WriteAllText(file, mine + "Hidden=true\n");
        Assert.Throws<ShellUnavailableException>(() => Autostart.EnableLinux(Dirs, o, "/opt/notes"));
        Assert.Equal(mine + "Hidden=true\n", File.ReadAllText(file));
    }

    [Fact]
    public void ALaunchAgentIsReplacedAndRemovedOnlyWhenTheLibraryWroteIt()
    {
        var file = Path.Combine(_dir, "agent.plist");
        var mine = MacLogin.LaunchAgentPlist("a.b", "/bin/mine", []).Replace("<!-- X-OnePlatform-Generated -->\n", "", StringComparison.Ordinal)
            .Replace("</dict>", "  <key>KeepAlive</key>\n  <true/>\n</dict>", StringComparison.Ordinal);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(file, mine);
        MacLogin.WriteAgent(file, "a.b", "/bin/notes", []);
        MacLogin.DeleteAgent(file, "a.b");
        Assert.Equal(mine, File.ReadAllText(file));

        // What 1.6.2 wrote had no marker.
        File.WriteAllText(file, MacLogin.LaunchAgentPlist("a.b", "/bin/notes", ["--min", "a<b"]).Replace("<!-- X-OnePlatform-Generated -->\n", "", StringComparison.Ordinal));
        MacLogin.DeleteAgent(file, "a.b");
        Assert.False(File.Exists(file));

        MacLogin.WriteAgent(file, "a.b", "/bin/notes", []);
        MacLogin.DeleteAgent(file, "a.b");
        Assert.False(File.Exists(file));
    }

    // Desktop Entry Specification, "The Exec key": a dollar sign in a quoted argument is written \\$ and a backslash as four of them.
    [Theory]
    [InlineData("a$b", "\"a\\\\$b\"")]
    [InlineData("a\"b", "\"a\\\\\"b\"")]
    [InlineData("a`b", "\"a\\\\`b\"")]
    [InlineData("a\\b", "\"a\\\\\\\\b\"")]
    public void ExecArgumentsAreEscapedForBothRounds(string argument, string written) =>
        Assert.EndsWith(" " + written, DesktopEntryText.Exec("/opt/notes", [argument], false), StringComparison.Ordinal);

    [Fact]
    public void APermissionErrorIsTheDocumentedException()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root", "needs a folder this user cannot write");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var o = new AutostartOptions { AppId = "org.example.Notes", Name = "Notes" };
        Autostart.EnableLinux(Dirs, o, "/opt/notes");
        var folder = Path.Combine(Dirs.ConfigHome, "autostart");
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Throws<ShellUnavailableException>(() => Autostart.DisableLinux(Dirs, o.AppId));
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    [Fact]
    public void AnEntryThatCannotBeReadIsTheDocumentedException()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root", "needs a file this user cannot read");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var o = new AutostartOptions { AppId = "org.example.Notes", Name = "Notes" };
        var entry = Path.Combine(Dirs.ConfigHome, "autostart", "org.example.Notes.desktop");
        var agent = Path.Combine(_dir, "agent.plist");
        Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
        foreach (var file in new[] { entry, agent })
        {
            File.WriteAllText(file, "theirs");
            File.SetUnixFileMode(file, UnixFileMode.None);
        }

        Assert.Throws<ShellUnavailableException>(() => Autostart.EnableLinux(Dirs, o, "/opt/notes"));
        Assert.Throws<ShellUnavailableException>(() => MacLogin.WriteAgent(agent, "a.b", "/bin/notes", []));
    }

    // As home-manager leaves it: mimeapps.list links to a file in a folder nobody can write.
    [Fact]
    public void AReadOnlyLinkTargetIsLeftAloneWithoutAnError()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root", "needs a folder this user cannot write");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var store = Path.Combine(_dir, "store");
        var target = Path.Combine(store, "mimeapps.list");
        var list = Path.Combine(Dirs.ConfigHome, "mimeapps.list");
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(Dirs.ConfigHome);
        var before = "[Default Applications]\ntext/markdown=editor.desktop;\n";
        File.WriteAllText(target, before);
        File.CreateSymbolicLink(list, target);
        var mode = File.GetUnixFileMode(store);
        File.SetUnixFileMode(store, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var scheme = new UrlSchemeRegistration { Scheme = "mine", AppId = "org.example.Notes", Name = "Notes" };
            var types = new DocumentTypeRegistration { AppId = "org.example.Notes", Name = "Notes", Types = [new DocumentType { Extension = ".md", MimeType = "text/markdown" }] };

            UrlSchemes.RegisterLinux(Dirs, scheme, "/opt/notes");
            DocumentTypes.RegisterLinux(Dirs, types, "/opt/notes", runTools: false);
            Assert.False(UrlSchemes.IsRegisteredLinux(Dirs, "mine", "org.example.Notes"));
            Assert.False(DocumentTypes.IsRegisteredLinux(Dirs, "org.example.Notes"));
            UrlSchemes.UnregisterLinux(Dirs, "mine", "org.example.Notes");
            DocumentTypes.UnregisterLinux(Dirs, "org.example.Notes", runTools: false);

            Assert.Equal(before, File.ReadAllText(target));
            Assert.Equal(target, new FileInfo(list).LinkTarget);

            // Unregistering while the list names the app is silent too.
            UrlSchemes.RegisterLinux(Dirs, scheme, "/opt/notes");
            DocumentTypes.RegisterLinux(Dirs, types, "/opt/notes", runTools: false);
            File.SetUnixFileMode(store, mode);
            var named = "[Default Applications]\nx-scheme-handler/mine=org.example.Notes.mine-handler.desktop;\ntext/markdown=org.example.Notes.documents.desktop;\n";
            File.WriteAllText(target, named);
            File.SetUnixFileMode(store, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.True(UrlSchemes.IsRegisteredLinux(Dirs, "mine", "org.example.Notes"));
            Assert.True(DocumentTypes.IsRegisteredLinux(Dirs, "org.example.Notes"));
            UrlSchemes.UnregisterLinux(Dirs, "mine", "org.example.Notes");
            DocumentTypes.UnregisterLinux(Dirs, "org.example.Notes", runTools: false);
            Assert.Equal(named, File.ReadAllText(target));

            // The link's own folder being read-only was an error before and still is.
            var config = File.GetUnixFileMode(Dirs.ConfigHome);
            File.SetUnixFileMode(Dirs.ConfigHome, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                Assert.Throws<ShellUnavailableException>(() => UrlSchemes.RegisterLinux(Dirs, scheme, "/opt/notes"));
            }
            finally
            {
                File.SetUnixFileMode(Dirs.ConfigHome, config);
            }
        }
        finally
        {
            File.SetUnixFileMode(store, mode);
        }
    }

    [Fact]
    public void MimeAppsEditsKeepEveryOtherLine()
    {
        var text = "# keep me\n[Added Associations]\na/b=c.desktop;\n";
        var set = DesktopEntryText.EditMimeDefault(text, "x-scheme-handler/z", "z.desktop");
        Assert.Equal(text + "[Default Applications]\nx-scheme-handler/z=z.desktop;\n", set);
        Assert.Equal("z.desktop", DesktopEntryText.MimeDefault(set, "x-scheme-handler/z"));
        Assert.Equal(set, DesktopEntryText.EditMimeDefault(set, "x-scheme-handler/z", null, "other.desktop"));
        Assert.Equal(text + "[Default Applications]\n", DesktopEntryText.EditMimeDefault(set, "x-scheme-handler/z", null));
    }

    [Fact]
    public void WindowsSchemeLayoutIsTheDocumentedProtocolKey()
    {
        var reg = new FakeRegistry();
        var r = new UrlSchemeRegistration { Scheme = "OnePlatformTest", AppId = "Notes", Name = "Notes" };
        UrlSchemes.RegisterWindows(reg, r, @"C:\n\notes.exe");
        var key = @"Software\Classes\oneplatformtest";
        Assert.Equal("URL:Notes", reg.GetString(key, null));
        Assert.Equal("", reg.GetString(key, "URL Protocol"));
        Assert.Equal("\"C:\\n\\notes.exe\" \"%1\"", reg.GetString(key + @"\shell\open\command", null));
        Assert.True(UrlSchemes.IsRegisteredWindows(reg, "OnePlatformTest", "Notes", @"C:\n\notes.exe"));
        // The installer that ships with the framework marks its keys with this same value name.
        Assert.Equal("Notes", reg.GetString(key, "OneAppId"));
        UrlSchemes.UnregisterWindows(reg, "OnePlatformTest", "Someone", @"C:\n\notes.exe");
        Assert.True(UrlSchemes.IsRegisteredWindows(reg, "OnePlatformTest", "Notes", @"C:\n\notes.exe"));
        UrlSchemes.UnregisterWindows(reg, "OnePlatformTest", "Notes", @"C:\n\notes.exe");
        Assert.Empty(reg.Keys);
    }

    [Fact]
    public void AKeyTheInstallerWroteIsRecognisedAndRemoved()
    {
        var reg = new FakeRegistry();
        var key = @"Software\Classes\oneplatformtest";
        reg.SetString(key, "OneAppId", "Notes");
        reg.SetString(key + @"\shell\open\command", null, "\"C:\\n\\notes.exe\" \"%1\"");
        Assert.True(UrlSchemes.IsRegisteredWindows(reg, "OnePlatformTest", "Notes", @"C:\n\notes.exe"));
        UrlSchemes.UnregisterWindows(reg, "OnePlatformTest", "Notes", @"C:\n\notes.exe");
        Assert.Empty(reg.Keys);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("file")]
    [InlineData("1abc")]
    [InlineData("a b")]
    [InlineData("")]
    public void ReservedAndMalformedSchemesAreRefused(string scheme) => Assert.False(UrlSchemes.IsValidScheme(scheme));

    [Fact]
    public void LinksAreTakenFromArgumentsAndTheRestIsLeft()
    {
        string[] args = ["--flag", "/tmp/file", "myapp:open?id=1", "MYAPP://x", "other:thing", "myapp:bad\u0001"];
        Assert.Equal(["myapp:open?id=1", "MYAPP://x"], UrlSchemes.FromArguments(args, "myapp"));
    }

    [Fact]
    public void PostedLinksArriveAsEventsAndBadOnesAreDropped()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.True(app.PostUrl("myapp:open?id=1"));
        Assert.False(app.PostUrl(""));
        Assert.False(app.PostUrl("no scheme"));
        Assert.False(app.PostUrl("myapp:" + new string('a', PlatformApp.MaxUrlLength)));
        Assert.False(app.PostUrl("myapp:\nx"));
        app.PumpEvents();
        Assert.True(app.TryGetEvent(out var e));
        Assert.Equal((PlatformEventKind.UrlOpened, "myapp:open?id=1"), (e.Kind, e.Text));
        Assert.False(app.TryGetEvent(out _));
    }

    [Fact]
    public void ALaterLaunchHandedOverBecomesUrlEvents()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false, UrlSchemes = ["myapp"] });
        var request = new ActivationRequest(ActivationKind.Activate, [], ["--x", "myapp:a", "myapp:b"], null, new Dictionary<string, DBusValue>());
        Assert.Equal(2, app.PostActivation(request));
        app.PumpEvents();
        var seen = new List<string>();
        while (app.TryGetEvent(out var e))
        {
            seen.Add(e.Text!);
        }

        Assert.Equal(["myapp:a", "myapp:b"], seen);
    }

    [Fact]
    public void OnlyAShutdownThatIsStartingCountsAsTheSessionEnding()
    {
        DBusMessage Signal(bool on) => new(DBusMessageType.Signal) { Body = [DBusValue.FromBoolean(on)] };
        Assert.True(LogindWatcher.IsShuttingDown(Signal(true)));
        Assert.False(LogindWatcher.IsShuttingDown(Signal(false)));
        Assert.False(LogindWatcher.IsShuttingDown(new DBusMessage(DBusMessageType.Signal) { Body = [DBusValue.FromString("true")] }));
    }

    [Fact]
    public void ThePackageFragmentsNameTheScheme()
    {
        Assert.Equal("MimeType=x-scheme-handler/myapp;", UrlSchemeManifests.DesktopEntryMimeType("MyApp"));
        Assert.Contains("<uap:Protocol Name=\"myapp\">", UrlSchemeManifests.MsixProtocol("myapp", "A & B"), StringComparison.Ordinal);
        Assert.Contains("A &amp; B", UrlSchemeManifests.MsixProtocol("myapp", "A & B"), StringComparison.Ordinal);
        Assert.Contains("<string>myapp</string>", UrlSchemeManifests.InfoPlistUrlTypes("myapp", "org.example.Notes"), StringComparison.Ordinal);
        Assert.Contains("android:scheme=\"myapp\"", UrlSchemeManifests.AndroidIntentFilter("myapp"), StringComparison.Ordinal);
        Assert.Contains("windows.startupTask", UrlSchemeManifests.MsixStartupTask("t", "Notes", "notes.exe"), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => UrlSchemeManifests.AndroidIntentFilter("https"));
    }

    [Fact]
    public void ALaunchAgentPlistEscapesItsText()
    {
        var plist = MacLogin.LaunchAgentPlist("org.example.Notes", "/Apps/A & B/notes", ["--x"]);
        Assert.Contains("<string>/Apps/A &amp; B/notes</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>RunAtLoad</key>\n  <true/>", plist, StringComparison.Ordinal);
        System.Xml.Linq.XDocument.Parse(plist.Replace("<!DOCTYPE", "<!-- ").Replace("\">\n<plist", "\" -->\n<plist"));
    }

    [Fact]
    public void TheBadgeOverlayIsARedDiscWithTheNumberInWhite()
    {
        var one = WindowsTaskbar.RenderBadge(1);
        var many = WindowsTaskbar.RenderBadge(12);
        Assert.Equal(16 * 16 * 4, one.Length);
        // Corner clear, centre of the disc red (BGRA), and some white digit pixels.
        Assert.Equal(0, one[3]);
        Assert.Equal((0x35, 0x39, 0xE5), (one[((3 * 16) + 3) * 4], one[(((3 * 16) + 3) * 4) + 1], one[(((3 * 16) + 3) * 4) + 2]));
        Assert.Contains(Enumerable.Range(0, 256).Select(p => one[p * 4]), b => b == 0xFF);
        Assert.NotEqual(one, many);
        Assert.Equal(many, WindowsTaskbar.RenderBadge(99));
    }

    [Fact]
    public void WindowsPrivacySwitchesAnswerPermissionStatus()
    {
        var reg = new FakeRegistry();
        Assert.Equal(PermissionStatus.Granted, DesktopPermissions.WindowsStatus(reg, PermissionKind.Camera));
        reg.SetString(DesktopPermissions.ConsentStore + "webcam", "Value", "Deny");
        Assert.Equal(PermissionStatus.Denied, DesktopPermissions.WindowsStatus(reg, PermissionKind.Camera));
        Assert.Equal(PermissionStatus.Granted, DesktopPermissions.WindowsStatus(reg, PermissionKind.Microphone));
        Assert.Equal(PermissionStatus.Granted, DesktopPermissions.WindowsStatus(reg, PermissionKind.Notifications));
    }

    [Fact]
    public async Task AHeadlessAppReportsGrantedAndRejectsAnUnknownKind()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.Equal(PermissionStatus.Granted, await app.GetPermissionStatusAsync(PermissionKind.Microphone, TestContext.Current.CancellationToken));
        Assert.Equal(PermissionStatus.Granted, await app.RequestPermissionAsync(PermissionKind.Location, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => GC.KeepAlive(app.GetPermissionStatusAsync((PermissionKind)99, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void ATransparentWindowIsRecordedAndOthersAreNot()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.True(app.CreateWindow(new WindowOptions { Transparent = true, Decorations = DecorationPreference.None }).IsTransparent);
        Assert.False(app.CreateWindow().IsTransparent);
    }

    [Fact]
    public void SessionEndingIsAnAppLifecycleEvent()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        app.PostFromAnyThread(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.SessionEnding });
        app.PumpEvents();
        Assert.True(app.TryGetEvent(out var e));
        Assert.Equal(AppLifecycleState.SessionEnding, e.Lifecycle);
    }

    [Fact]
    public void LogindsShutdownSignalReachesTheAppAsSessionEnding()
    {
        Assert.SkipWhen(_bus.Address is null, "dbus-daemon is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        using var watch = LogindWatcher.StartAt(app, _bus.Address!);
        using var logind = DBusConnection.Connect(_bus.Address!);
        logind.RequestName("org.freedesktop.login1");

        var seen = false;
        for (var i = 0; i < 100 && !seen; i++)
        {
            // The watcher connects in the background; the signal is repeated until its subscription is in place.
            logind.EmitSignal("/org/freedesktop/login1", "org.freedesktop.login1.Manager", "PrepareForShutdown", DBusValue.FromBoolean(false));
            logind.EmitSignal("/org/freedesktop/login1", "org.freedesktop.login1.Manager", "PrepareForShutdown", DBusValue.FromBoolean(true));
            app.PumpEvents(50);
            while (app.TryGetEvent(out var e))
            {
                seen |= e is { Kind: PlatformEventKind.AppLifecycle, Lifecycle: AppLifecycleState.SessionEnding };
            }
        }

        Assert.True(seen);
    }
}
