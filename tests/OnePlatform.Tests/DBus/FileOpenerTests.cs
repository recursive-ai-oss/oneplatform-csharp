using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

public sealed class FileOpenerTests : IClassFixture<PrivateBus>, IDisposable
{
    private readonly PrivateBus _bus;
    private readonly string _dir;

    public FileOpenerTests(PrivateBus bus)
    {
        _bus = bus;
        _dir = Path.Combine(Path.GetTempPath(), "oneplatform-open-" + Guid.NewGuid().ToString("N"), "a folder");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_dir)!, true);

    private string MakeFile(string name = "résumé #1.txt", string content = "hello")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class FileManager : IDisposable
    {
        private readonly DBusConnection _c;
        public readonly List<(string Member, string[] Uris)> Calls = new();

        public FileManager(DBusConnection c)
        {
            _c = c;
            c.RequestName("org.freedesktop.FileManager1");
            c.Export("/org/freedesktop/FileManager1", new FakeInterface("org.freedesktop.FileManager1", m =>
            {
                lock (Calls)
                {
                    Calls.Add((m.Member!, m.Body[0].GetStrings()));
                }

                return Array.Empty<DBusValue>();
            }));
        }

        public void Dispose() => _c.ReleaseName("org.freedesktop.FileManager1");
    }

    [Fact]
    public async Task RevealAsksTheFileManagerToSelectTheFile()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var fm = new FileManager(desk);
        var path = MakeFile();

        await new LinuxFileOpener(_bus.Address).RevealAsync(path, false, default);

        var call = Assert.Single(fm.Calls);
        Assert.Equal("ShowItems", call.Member);
        // A file URI, percent-encoded (RFC 8089 / RFC 3986): the space, the accent and the number sign are all escaped.
        Assert.Equal(new Uri(path).AbsoluteUri, Assert.Single(call.Uris));
        Assert.Contains("%20", call.Uris[0]);
        Assert.Contains("%23", call.Uris[0]);
        Assert.DoesNotContain(" ", call.Uris[0]);
    }

    [Fact]
    public async Task OpeningAFolderShowsItInTheFileManager()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var fm = new FileManager(desk);

        await new LinuxFileOpener(_bus.Address).OpenAsync(_dir, true, default);

        Assert.Equal("ShowFolders", Assert.Single(fm.Calls).Member);
    }

    [Fact]
    public async Task OpeningAFileHandsThePortalADescriptorOfIt()
    {
        _bus.RequireBus();
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk);
        string? seen = null;
        portal.AddRequest("org.freedesktop.portal.OpenURI", "OpenFile", m =>
        {
            Assert.Equal("h", m.Body[1].Signature);
            using var fd = m.UnixFds[(int)m.Body[1].GetUInt32()];
            using var stream = new FileStream(fd, FileAccess.Read);
            seen = new StreamReader(stream).ReadToEnd();
            return new();
        });
        var path = MakeFile(content: "file content 42");

        await new LinuxFileOpener(_bus.Address).OpenAsync(path, false, default);

        Assert.Equal("file content 42", seen);
    }

    [Fact]
    public async Task WithoutAFileManagerRevealFallsBackToThePortalsOpenDirectory()
    {
        _bus.RequireBus();
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk);
        var members = new List<string>();
        portal.AddRequest("org.freedesktop.portal.OpenURI", "OpenDirectory", m =>
        {
            members.Add(m.Member!);
            return new();
        });

        await new LinuxFileOpener(_bus.Address).RevealAsync(MakeFile(), false, default);

        Assert.Equal(new[] { "OpenDirectory" }, members);
    }

    [Fact]
    public async Task InASandboxThePortalIsTriedFirst()
    {
        _bus.RequireBus();
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk);
        using var fm = new FileManager(desk);
        var portalCalls = 0;
        portal.AddRequest("org.freedesktop.portal.OpenURI", "OpenDirectory", _ =>
        {
            portalCalls++;
            return new();
        });

        await new LinuxFileOpener(_bus.Address, sandboxed: true).RevealAsync(MakeFile(), false, default);

        Assert.Equal(1, portalCalls);
        Assert.Empty(fm.Calls);
    }

    [Fact]
    public async Task WhenNothingAnswersTheErrorNamesBothWays()
    {
        _bus.RequireBus();

        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => new LinuxFileOpener(_bus.Address).RevealAsync(MakeFile(), false, default));

        Assert.Equal("Opening files", e.Service);
        Assert.Contains("org.freedesktop.FileManager1", e.Message);
        Assert.Contains("xdg-desktop-portal", e.Message);
    }

    [Fact]
    public async Task APortalRequestThatEndsWithAnErrorIsTyped()
    {
        _bus.RequireBus();
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk) { ResponseCode = 2 };
        portal.AddRequest("org.freedesktop.portal.OpenURI", "OpenFile", _ => new());

        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => new LinuxFileOpener(_bus.Address).OpenAsync(MakeFile(), false, default));

        Assert.Contains("OpenFile", e.Message);
    }

    [Fact]
    public async Task ADismissedProgramChooserIsACancellation()
    {
        _bus.RequireBus();
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk) { ResponseCode = 1 };
        portal.AddRequest("org.freedesktop.portal.OpenURI", "OpenFile", _ => new());

        await Assert.ThrowsAsync<OperationCanceledException>(() => new LinuxFileOpener(_bus.Address).OpenAsync(MakeFile(), false, default));
    }

    [Fact]
    public async Task APortalThatNeverAnswersEndsWithATypedTimeout()
    {
        _bus.RequireBus();
        using var desk = _bus.ConnectWithUnixFds();
        using var portal = new FakePortal(desk) { Hold = true };
        portal.AddRequest("org.freedesktop.portal.OpenURI", "OpenFile", _ => new());
        var was = LinuxFileOpener.PortalAnswerTimeout;
        LinuxFileOpener.PortalAnswerTimeout = TimeSpan.FromMilliseconds(400);
        try
        {
            var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => new LinuxFileOpener(_bus.Address).OpenAsync(MakeFile(), false, default));
            Assert.Contains("no response", e.Requirement);
        }
        finally
        {
            LinuxFileOpener.PortalAnswerTimeout = was;
        }
    }

    [Fact]
    public async Task APathThatIsNotThereIsAFileNotFound()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => FileOpener.OpenAsync(Path.Combine(_dir, "missing.txt")));
        await Assert.ThrowsAsync<FileNotFoundException>(() => FileOpener.RevealAsync(Path.Combine(_dir, "missing.txt")));
        await Assert.ThrowsAsync<ArgumentException>(() => FileOpener.OpenAsync(""));
    }

    [Fact]
    public async Task AnUnsupportedPlatformSaysSo()
    {
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => new NoFileOpener().OpenAsync("/x", false, default));
        Assert.Equal("Opening files", e.Service);
    }
}
