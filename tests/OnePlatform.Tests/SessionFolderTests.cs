namespace OnePlatform.Tests;

/// <summary><see cref="SessionFolder"/> against mount tables written by the test: nothing is mounted and no session is started.</summary>
public sealed class SessionFolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("session-folder-").FullName;

    private string Make(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "run", "doc"));
        File.WriteAllText(Path.Combine(folder, "run", "doc", "file"), "keep");
        return folder;
    }

    private string Table(params string[] mountPoints)
    {
        var table = Path.Combine(_root, "mountinfo");
        File.WriteAllLines(table, mountPoints.Select(p => $"36 35 0:52 / {p.Replace(" ", "\\040")} rw - fuse.portal portal rw"));
        return table;
    }

    [Fact]
    public void AFolderWithAMountInsideIsNotDeleted()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "mount tables are Linux's");
        foreach (var (name, below) in new[] { ("a", "data/deep"), ("with space", "run/gvfs") })
        {
            var folder = Make(name);
            var e = Assert.Throws<InvalidOperationException>(() => SessionFolder.Delete(folder, Table(folder + "/" + below)));
            Assert.Contains("still mounted", e.Message);
            Assert.True(File.Exists(Path.Combine(folder, "run", "doc", "file")));
        }
    }

    [Fact]
    public void AFolderWithNothingMountedInsideIsDeleted()
    {
        var folder = Make("b");
        SessionFolder.Delete(folder, OperatingSystem.IsLinux() ? Table(folder + "-other/run/doc", "/tmp") : "");
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void ASymlinkedRuntimeFolderIsResolved()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "mount tables are Linux's");
        var folder = Path.Combine(_root, "c");
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.Combine(elsewhere, "doc"));
        Directory.CreateSymbolicLink(Path.Combine(folder, "run"), elsewhere);
        Assert.Throws<InvalidOperationException>(() => SessionFolder.Delete(folder, Table(elsewhere + "/doc")));
        Assert.True(Directory.Exists(folder));

        var link = Path.Combine(_root, "link");
        Directory.CreateSymbolicLink(link, folder);
        Assert.Throws<InvalidOperationException>(() => SessionFolder.Delete(link, Table()));
        Assert.True(Directory.Exists(folder));
    }

    // Only this class wrote here and nothing was mounted.
    public void Dispose() => Directory.Delete(_root, true);
}
