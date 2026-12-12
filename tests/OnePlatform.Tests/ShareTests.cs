using System.Text;

namespace OnePlatform.Tests;

public class ShareTests
{
    private static PlatformApp NewApp() =>
        PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

    [Fact]
    public void ARequestKeepsItsTextAndTitleShapeAndGainsAnAddressAndFiles()
    {
        var plain = new ShareRequest("hello", "title");
        Assert.Null(plain.Url);
        Assert.Null(plain.Files);
        var file = ShareFile.FromBytes("a.txt", "text/plain", new byte[] { 1, 2, 3 });
        var full = plain with { Url = "https://example.com/", Files = [file] };
        Assert.Equal("hello", full.Text);
        Assert.Single(full.Files!);
    }

    [Fact]
    public void AFileNameLosesItsFolderAndAnyCharacterAFileSystemRefuses()
    {
        Assert.Equal("c.png", ShareFile.FromBytes("../a/b\\c.png", "image/png", default).Name);
        Assert.Equal("a_b.txt", ShareFile.FromBytes("a:b.txt", "text/plain", default).Name);
        Assert.Throws<ArgumentException>(() => ShareFile.FromBytes("..", "text/plain", default));
        Assert.Throws<ArgumentException>(() => ShareFile.FromBytes(" ", "text/plain", default));
        Assert.Throws<ArgumentException>(() => ShareFile.FromBytes("a", "plain", default));
        Assert.Throws<ArgumentException>(() => ShareFile.FromBytes("a", "text/plain; charset=utf-8", default));
        Assert.Throws<ArgumentException>(() => ShareFile.FromPath("", "text/plain"));
    }

    [Fact]
    public void AFileFromDiskReadsWhenTheShareStartsAndIsCappedInSize()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "abc");
            var file = ShareFile.FromPath(path, "text/plain", "note.txt");
            Assert.Equal("note.txt", file.Name);
            Assert.Equal("abc", Encoding.UTF8.GetString(file.ReadAll()));
        }
        finally
        {
            File.Delete(path);
        }

        Assert.Throws<IOException>(() => ShareFile.FromPath(path, "text/plain").ReadAll());
    }

    [Fact]
    public async Task ShareAsyncChecksTheRequestAndAnswersNotAvailableWhereThereIsNoShareUi()
    {
        using var app = NewApp();
        Assert.Throws<ArgumentException>(() => { _ = app.ShareAsync(new ShareRequest(""), null, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentException>(() => { _ = app.ShareAsync(new ShareRequest("x") with { Url = "not a url" }, null, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentException>(() => { _ = app.ShareAsync(new ShareRequest("x") with { Url = "file:///etc/passwd" }, null, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentException>(() => { _ = app.ShareAsync(new ShareRequest("") with { Files = [] }, null, TestContext.Current.CancellationToken); });
        var result = await app.ShareAsync(new ShareRequest("hello") with { Url = "https://example.com/" }, null, TestContext.Current.CancellationToken);
        Assert.Equal(ShareStatus.NotAvailable, result.Status);
        Assert.False(string.IsNullOrEmpty(result.Reason));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await app.ShareAsync(new ShareRequest("x"), null, new CancellationToken(true)));
    }

    [Fact]
    public void TheOldTextOnlyCallStillWorksTheSameWay()
    {
        using var app = NewApp();
        Assert.Throws<ArgumentException>(() => app.Share(new ShareRequest("")));
        Assert.Throws<MobileCapabilityException>(() => app.Share(new ShareRequest("hello", "title")));
    }
}
