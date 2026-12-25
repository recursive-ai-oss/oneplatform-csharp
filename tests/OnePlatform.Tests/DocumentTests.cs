using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>Documents the system asks the app to open, the file types it registers, and the recent-documents list: what is read and written, without a desktop.</summary>
public sealed class DocumentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oneplatform-docs-" + Guid.NewGuid().ToString("N"));

    public DocumentTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private LinuxDirs Dirs => new(Path.Combine(_dir, "config"), Path.Combine(_dir, "data"));

    private string Make(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "hello");
        return p;
    }

    private static DocumentTypeRegistration Registration(string exe = "/opt/notes/notes") => new()
    {
        AppId = "org.example.Notes",
        Name = "Notes",
        Executable = exe,
        Types =
        [
            new DocumentType { Extension = ".md", MimeType = "text/markdown", Description = "Markdown note" },
            new DocumentType { Extension = ".mnote", MimeType = "application/x-example-note", DefinesMimeType = true },
        ],
    };

    [Fact]
    public void ArgumentsGivePathsAndFileUrisThatExistAndNothingElse()
    {
        var a = Make("a b.md");
        var b = Make("b.md");
        var docs = Documents.FromArguments(["--flag", a, new Uri(b).AbsoluteUri, new Uri(a).AbsoluteUri, Path.Combine(_dir, "missing.md"), "myapp:open", "https://example.org/x.md", "file://remote-host/etc/passwd", "a\u0001b"]);
        Assert.Equal([new Uri(a).AbsoluteUri, new Uri(b).AbsoluteUri], docs.Select(d => d.Uri));
        Assert.Equal(["a b.md", "b.md"], docs.Select(d => d.Name));
        Assert.Equal(a, docs[0].Path);
        using var s = new StreamReader(docs[0].OpenRead());
        Assert.Equal("hello", s.ReadToEnd());
    }

    [Fact]
    public void ALaunchDeliversAtMostTheLimit()
    {
        var f = Make("x.md");
        Assert.Single(Documents.FromArguments(Enumerable.Repeat(f, 1000)));
        var many = Enumerable.Range(0, Documents.MaxPerLaunch + 50).Select(i => Make("n" + i + ".md")).ToList();
        Assert.Equal(Documents.MaxPerLaunch, Documents.FromArguments(many).Count);
    }

    [Fact]
    public void PostedDocumentsArriveAsEventsAndBadOnesAreDropped()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var f = Make("one.md");
        Assert.True(app.PostDocument(f));
        Assert.False(app.PostDocument(Path.Combine(_dir, "none.md")));
        Assert.False(app.PostDocument(""));
        Assert.False(app.PostDocument("-" + f));
        app.PumpEvents();
        Assert.True(app.TryGetEvent(out var e));
        Assert.Equal(PlatformEventKind.DocumentOpened, e.Kind);
        Assert.Equal(f, e.Document!.Path);
        Assert.False(app.TryGetEvent(out _));
    }

    [Fact]
    public void ASecondLaunchHandedOverBecomesDocumentEventsOnlyWhenTheAppOpensDocuments()
    {
        var a = Make("a.md");
        var b = Make("b.md");
        var request = new ActivationRequest(ActivationKind.Open, [new Uri(a).AbsoluteUri, "myapp:link"], ["--x", b], null, new Dictionary<string, DBusValue>());

        using var plain = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false, UrlSchemes = ["myapp"] });
        Assert.Equal(2, plain.PostActivation(request));
        plain.PumpEvents();
        Assert.True(plain.TryGetEvent(out var first));
        Assert.Equal(PlatformEventKind.UrlOpened, first.Kind);

        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false, UrlSchemes = ["myapp"], OpenDocuments = true });
        // An app that opens documents also reads its own launch arguments, so it may start with documents of its own (a test host is
        // started with file paths); only what the hand-over adds is under test.
        app.PumpEvents();
        while (app.TryGetEvent(out _))
        {
        }

        Assert.Equal(3, app.PostActivation(request));
        app.PumpEvents();
        var seen = new List<string>();
        while (app.TryGetEvent(out var e))
        {
            seen.Add(e.Kind + ":" + (e.Document?.Path ?? e.Text));
        }

        Assert.Equal(["DocumentOpened:" + a, "DocumentOpened:" + b, "UrlOpened:myapp:link"], seen);
    }

    [Fact]
    public void LinuxRegistrationWritesTheEntryTheDefaultAndTheMimeDefinitionAndRemovesOnlyThose()
    {
        var dirs = Dirs;
        Directory.CreateDirectory(dirs.ConfigHome);
        File.WriteAllText(Path.Combine(dirs.ConfigHome, "mimeapps.list"), "[Default Applications]\ntext/html=firefox.desktop;\ntext/markdown=other.desktop;\n");
        var other = Path.Combine(dirs.DataHome, "applications", "other.desktop");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "[Desktop Entry]\nName=Other\n");

        DocumentTypes.RegisterLinux(dirs, Registration(), "/opt/notes/notes", runTools: false);

        var entry = File.ReadAllText(Path.Combine(dirs.DataHome, "applications", "org.example.Notes.documents.desktop"));
        Assert.Contains("Exec=/opt/notes/notes %U", entry, StringComparison.Ordinal);
        Assert.Contains("MimeType=text/markdown;application/x-example-note;", entry, StringComparison.Ordinal);
        Assert.Contains("X-OnePlatform-Generated=true", entry, StringComparison.Ordinal);
        var list = File.ReadAllText(Path.Combine(dirs.ConfigHome, "mimeapps.list"));
        Assert.Contains("text/markdown=org.example.Notes.documents.desktop;", list, StringComparison.Ordinal);
        Assert.Contains("text/html=firefox.desktop;", list, StringComparison.Ordinal);
        var xml = File.ReadAllText(Path.Combine(dirs.DataHome, "mime", "packages", "org.example.Notes.documents.xml"));
        Assert.Contains("<glob pattern=\"*.mnote\" />", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("text/markdown", xml, StringComparison.Ordinal);
        Assert.True(DocumentTypes.IsRegisteredLinux(dirs, "org.example.Notes"));

        DocumentTypes.UnregisterLinux(dirs, "org.example.Notes", runTools: false);
        Assert.False(DocumentTypes.IsRegisteredLinux(dirs, "org.example.Notes"));
        Assert.False(File.Exists(Path.Combine(dirs.DataHome, "applications", "org.example.Notes.documents.desktop")));
        Assert.False(File.Exists(Path.Combine(dirs.DataHome, "mime", "packages", "org.example.Notes.documents.xml")));
        list = File.ReadAllText(Path.Combine(dirs.ConfigHome, "mimeapps.list"));
        Assert.DoesNotContain("org.example.Notes", list, StringComparison.Ordinal);
        Assert.Contains("text/html=firefox.desktop;", list, StringComparison.Ordinal);
        Assert.True(File.Exists(other));
        DocumentTypes.UnregisterLinux(dirs, "org.example.Notes", runTools: false); // again: not an error
    }

    [Fact]
    public void RegisteringAgainWithFewerTypesDropsTheOldDefault()
    {
        var dirs = Dirs;
        DocumentTypes.RegisterLinux(dirs, Registration(), "/opt/notes/notes", runTools: false);
        var fewer = Registration() with { Types = [new DocumentType { Extension = ".md", MimeType = "text/markdown" }] };
        DocumentTypes.RegisterLinux(dirs, fewer, "/opt/notes/notes", runTools: false);
        var list = File.ReadAllText(Path.Combine(dirs.ConfigHome, "mimeapps.list"));
        Assert.DoesNotContain("x-example-note", list, StringComparison.Ordinal);
        Assert.Contains("text/markdown=org.example.Notes.documents.desktop;", list, StringComparison.Ordinal);
    }

    [Fact]
    public void ADesktopFileNotWrittenHereIsNeverRemoved()
    {
        var dirs = Dirs;
        var file = Path.Combine(dirs.DataHome, "applications", "org.example.Notes.documents.desktop");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "[Desktop Entry]\nName=Mine\nMimeType=text/markdown;\n");
        DocumentTypes.UnregisterLinux(dirs, "org.example.Notes", runTools: false);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void WindowsRegistrationKeepsAnExistingDefaultAndRemovesOnlyItsOwnKeys()
    {
        var reg = new FakeRegistry();
        reg.SetString(@"Software\Classes\.md", null, "Other.md");
        DocumentTypes.RegisterWindows(reg, Registration(), @"C:\notes\notes.exe");

        Assert.Equal("\"C:\\notes\\notes.exe\" \"%1\"", reg.GetString(@"Software\Classes\org.example.Notes.document\shell\open\command", null));
        Assert.Equal("Other.md", reg.GetString(@"Software\Classes\.md", null));
        Assert.Equal("", reg.GetString(@"Software\Classes\.md\OpenWithProgids", "org.example.Notes.document"));
        Assert.Equal("org.example.Notes.document", reg.GetString(@"Software\Classes\.mnote", null));
        Assert.True(DocumentTypes.IsRegisteredWindows(reg, "org.example.Notes"));

        DocumentTypes.UnregisterWindows(reg, "org.example.Notes");
        Assert.False(DocumentTypes.IsRegisteredWindows(reg, "org.example.Notes"));
        Assert.Equal("Other.md", reg.GetString(@"Software\Classes\.md", null));
        Assert.Null(reg.GetString(@"Software\Classes\.md\OpenWithProgids", "org.example.Notes.document"));
        Assert.True(string.IsNullOrEmpty(reg.GetString(@"Software\Classes\.mnote", null)));
        Assert.Null(reg.GetString(@"Software\Classes\org.example.Notes.document", null));
    }

    [Fact]
    public void ADefaultSetForEveryUserIsNotOverriddenAndNothingEmptyIsLeft()
    {
        var reg = new FakeRegistry();
        reg.SetMachine(@"Software\Classes\.md", null, "Other.md");
        DocumentTypes.RegisterWindows(reg, Registration(), @"C:\notes\notes.exe");

        Assert.Null(reg.GetString(@"Software\Classes\.md", null));
        Assert.Null(reg.GetString(@"Software\Classes\.md", "Content Type"));

        DocumentTypes.UnregisterWindows(reg, "org.example.Notes");
        Assert.False(reg.HasContent(@"Software\Classes\.md"));
        Assert.False(reg.HasContent(@"Software\Classes\.mnote"));
    }

    [Fact]
    public void AContentTypeAlreadyThereStays()
    {
        var reg = new FakeRegistry();
        reg.SetString(@"Software\Classes\.md", "Content Type", "text/x-mine");
        DocumentTypes.RegisterWindows(reg, Registration(), @"C:\notes\notes.exe");
        DocumentTypes.UnregisterWindows(reg, "org.example.Notes");

        Assert.Equal(@"Software\Classes\.md|Content Type|text/x-mine", reg.Dump(@"Software\Classes\.md"));
    }

    [Fact]
    public void AnExtensionMayBeGivenWithOrWithoutItsDot()
    {
        var r = Registration() with { Types = [new DocumentType { Extension = "md", MimeType = "text/markdown" }, new DocumentType { Extension = ".txt", MimeType = "text/plain" }] };
        Assert.Equal([".md", ".txt"], DocumentTypes.WithDots(r).Types.Select(t => t.Extension));
        // Past the extension check: the refusal names the MIME type, and nothing is registered.
        var ex = Assert.Throws<ArgumentException>(() => DocumentTypes.Register(r with { Types = [new DocumentType { Extension = "md", MimeType = "text" }] }));
        Assert.Contains("MIME", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => DocumentTypes.Register(r with { Types = [new DocumentType { Extension = "", MimeType = "text/plain" }] }));
    }

    [Fact]
    public void BadRegistrationsAreRefused()
    {
        Assert.Throws<ArgumentException>(() => DocumentTypes.Register(Registration() with { Types = [] }));
        Assert.Throws<ArgumentException>(() => DocumentTypes.Register(Registration() with { Types = [new DocumentType { Extension = "m d", MimeType = "text/plain" }] }));
        Assert.Throws<ArgumentException>(() => DocumentTypes.Register(Registration() with { Types = [new DocumentType { Extension = ".md", MimeType = "text" }] }));
        Assert.Throws<ArgumentException>(() => DocumentTypes.Register(Registration() with { AppId = "../x" }));
    }

    [Fact]
    public void TheWindowsLedgerKeepsEachFileOnceAndForgetsWhenDeleted()
    {
        var file = Path.Combine(_dir, "ledger", "x.txt");
        Assert.Empty(RecentLedger.Read(file));
        RecentLedger.Add(file, @"C:\Users\a\one.md");
        RecentLedger.Add(file, @"C:\Users\a\two.md");
        RecentLedger.Add(file, @"c:\users\a\ONE.md");
        var read = RecentLedger.Read(file);
        Assert.Equal(2, read.Count);
        Assert.Contains(@"C:\USERS\A\one.md", read);
        RecentLedger.Add(file, "bad\nline");
        Assert.Equal(2, RecentLedger.Read(file).Count);
        RecentLedger.Delete(file);
        Assert.Empty(RecentLedger.Read(file));
    }

    [Fact]
    public void RecentEntriesAreAddedOnceMovedToTheEndAndCapped()
    {
        var t0 = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var text = RecentXbel.Add("", "file:///a", "text/plain", "notes", "/opt/notes", t0, 3);
        text = RecentXbel.Add(text, "file:///b", null, "notes", "/opt/notes", t0.AddMinutes(1), 3);
        text = RecentXbel.Add(text, "file:///a", "text/plain", "notes", "/opt/notes", t0.AddMinutes(2), 3);
        Assert.Equal(["file:///b", "file:///a"], RecentXbel.Hrefs(text));
        Assert.Contains("count=\"2\"", text, StringComparison.Ordinal);
        Assert.Contains("<mime:mime-type type=\"text/plain\"", text, StringComparison.Ordinal);
        Assert.Contains("added=\"2026-12-11T10:00:00.000000Z\"", text, StringComparison.Ordinal);

        text = RecentXbel.Add(text, "file:///c", null, "notes", "/opt/notes", t0.AddMinutes(3), 3);
        text = RecentXbel.Add(text, "file:///d", null, "notes", "/opt/notes", t0.AddMinutes(4), 3);
        Assert.Equal(["file:///a", "file:///c", "file:///d"], RecentXbel.Hrefs(text));
    }

    [Fact]
    public void ClearingRemovesOnlyThisAppsMarkAndKeepsOtherProgramsEntries()
    {
        var t0 = DateTimeOffset.UtcNow;
        var text = RecentXbel.Add("", "file:///shared", null, "notes", "/opt/notes", t0, 500);
        text = RecentXbel.Add(text, "file:///shared", null, "viewer", "/opt/viewer", t0, 500);
        text = RecentXbel.Add(text, "file:///mine", null, "notes", "/opt/notes", t0, 500);
        var cleared = RecentXbel.Remove(text, "notes");
        Assert.Equal(["file:///shared"], RecentXbel.Hrefs(cleared));
        Assert.DoesNotContain("name=\"notes\"", cleared, StringComparison.Ordinal);
        Assert.Contains("name=\"viewer\"", cleared, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedOrHostileRecentFileIsRefusedNotTrusted()
    {
        var t0 = DateTimeOffset.UtcNow;
        Assert.ThrowsAny<System.Xml.XmlException>(() => RecentXbel.Add("<not-xbel/>", "file:///a", null, "n", "/n", t0, 5));
        Assert.ThrowsAny<System.Xml.XmlException>(() => RecentXbel.Add("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><xbel>&e;</xbel>", "file:///a", null, "n", "/n", t0, 5));
    }

    [Fact]
    public void RecentDocumentsOnAnUnsupportedSystemOrMissingFileAreTypedErrors()
    {
        Assert.Throws<ArgumentException>(() => RecentDocuments.Add(Path.Combine(_dir, "nope.md")));
        if (!RecentDocuments.IsSupported)
        {
            Assert.Throws<ShellUnavailableException>(() => RecentDocuments.Add(Make("x.md")));
        }
    }
}
