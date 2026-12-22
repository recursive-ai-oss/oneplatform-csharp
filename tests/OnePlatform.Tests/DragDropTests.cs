using System.Text;

namespace OnePlatform.Tests;

/// <summary>Drag and drop: the shared offer and source logic on the headless backend, and the parsers for the formats drags carry.</summary>
public sealed class DragDropTests
{
    private static PlatformApp NewApp() =>
        PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

    private static List<PlatformEvent> Drain(PlatformApp app)
    {
        var events = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            events.Add(e);
        }

        return events;
    }

    // ---- RFC 2483 URI list ----

    [Fact]
    public void AUriListSkipsCommentsAndBlankLinesAndSplitsFilesFromLinks()
    {
        var text = "# a comment\r\nfile:///home/me/a%20b.txt\r\n\r\nhttps://example.com/x?y=1\nfile://localhost/tmp/%C3%A9.png\r\nfile://other-host/etc/passwd\r\n";
        var (files, urls) = DragUri.ParseList(Encoding.UTF8.GetBytes(text));
        Assert.Equal(["/home/me/a b.txt", "/tmp/é.png"], files);
        Assert.Equal(["https://example.com/x?y=1"], urls);
    }

    [Theory]
    [InlineData("file:///bad%zz")]
    [InlineData("file:///bad%4")]
    [InlineData("file:///bad%FF%FE")]
    [InlineData("file:///nul%00l")]
    public void AMalformedFileUriIsLeftOut(string line)
    {
        var (files, _) = DragUri.ParseList(Encoding.UTF8.GetBytes(line + "\r\n"));
        Assert.Empty(files);
    }

    [Fact]
    public void AUriListIsBoundedAndNeverThrows()
    {
        var many = string.Concat(Enumerable.Range(0, DragFormats.MaxUris + 50).Select(i => $"file:///f{i}\r\n"));
        Assert.Equal(DragFormats.MaxUris, DragUri.ParseList(Encoding.UTF8.GetBytes(many)).Files.Count);
        var junk = new byte[4096];
        new Random(7).NextBytes(junk);
        _ = DragUri.ParseList(junk);
    }

    [Fact]
    public void FilesRoundTripThroughTheUriListIncludingAwkwardNames()
    {
        string[] paths = ["/home/me/a b.txt", "/tmp/é#%?.png", "/x/日本語/ファイル"];
        var list = DragUri.FormatList(paths, ["https://example.com/"]);
        Assert.EndsWith("\r\n", list, StringComparison.Ordinal);
        var (files, urls) = DragUri.ParseList(Encoding.UTF8.GetBytes(list));
        Assert.Equal(paths, files);
        Assert.Equal(["https://example.com/"], urls);
    }

    [Fact]
    public void AWindowsDrivePathIsAFileUriWithALeadingSlash()
    {
        Assert.Equal("file:///C:/Users/me/a%20b.txt", DragUri.PathToFileUri(@"C:\Users\me\a b.txt"));
        Assert.Equal(OperatingSystem.IsWindows() ? @"C:\Users\me\a b.txt" : "C:/Users/me/a b.txt", DragUri.FileUriToPath("file:///C:/Users/me/a%20b.txt"));
    }

    // ---- Windows HDROP and HTML Format ----

    [Fact]
    public void AnHdropBlockHoldsTheListedPaths()
    {
        var block = DragUri.FormatHdrop([@"C:\a b\c.txt", @"D:\é.png"]);
        Assert.Equal([@"C:\a b\c.txt", @"D:\é.png"], DragUri.ParseHdrop(block));
    }

    [Fact]
    public void AnAnsiHdropBlockIsRead()
    {
        var header = new byte[20];
        BitConverter.TryWriteBytes(header.AsSpan(0, 4), 20u);
        var block = header.Concat(Encoding.UTF8.GetBytes("/a/b\0/c\0\0")).ToArray();
        Assert.Equal(["/a/b", "/c"], DragUri.ParseHdrop(block));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(19)]
    public void AShortHdropBlockGivesNothing(int length) => Assert.Empty(DragUri.ParseHdrop(new byte[length]));

    [Fact]
    public void AnHdropBlockWithABadOffsetOrNoTerminatorNeverReadsOutside()
    {
        var block = DragUri.FormatHdrop(["abc"]);
        BitConverter.TryWriteBytes(block.AsSpan(0, 4), 9999u);
        Assert.Empty(DragUri.ParseHdrop(block));
        var cut = DragUri.FormatHdrop(["abc", "def"]).AsSpan(0, 20 + 8 + 3).ToArray();
        Assert.Equal(["abc"], DragUri.ParseHdrop(cut));
    }

    [Fact]
    public void HtmlFormatGivesTheFragmentByByteOffsets()
    {
        var block = DragUri.FormatHtml("<b>héllo</b>");
        Assert.Equal("<b>héllo</b>", DragUri.ParseHtmlFormat(block));
        // Offsets pointing outside fall back to the document.
        var bad = Encoding.UTF8.GetBytes("Version:0.9\r\nStartFragment:0000009999\r\nEndFragment:0000000001\r\n<html><p>x</p></html>");
        Assert.Equal("<html><p>x</p></html>", DragUri.ParseHtmlFormat(bad));
    }

    // ---- DragData ----

    [Fact]
    public void DragDataOffersTheFormatsItHas()
    {
        var data = new DragData { Text = "t", Html = "<i>h</i>" };
        data.Files.Add("/tmp/a");
        data.Set("application/x-note", [1, 2]);
        Assert.Equal([DragFormats.UriList, DragFormats.Html, DragFormats.Text, "application/x-note"], data.Formats());
        Assert.Equal("t"u8.ToArray(), data.Bytes("text/plain;charset=utf-8"));
        Assert.Equal("file:///tmp/a\r\n"u8.ToArray(), data.Bytes(DragFormats.UriList));
    }

    [Fact]
    public void DragDataRejectsBadInput()
    {
        var data = new DragData();
        Assert.Throws<ArgumentException>(() => data.Set("nope", [1]));
        Assert.Throws<ArgumentException>(() => data.Set("text/plain", [1]));
        Assert.Throws<ArgumentException>(() => data.Validate());
        data.Files.Add("relative/path");
        Assert.Throws<ArgumentException>(() => data.Validate());
    }

    // ---- target role, headless ----

    [Fact]
    public async Task AnInjectedDragReachesTheAppAsEnterOverAndDropWithItsData()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.True(window.IsDragTargetSupported);
        Assert.False(window.TestHooks.DragEnter(new DragData { Text = "x" }, DragActions.Copy, 1, 1)); // not opted in
        window.AcceptDrops = true;
        Drain(app);

        var data = new DragData { Text = "hello" };
        data.Files.Add("/tmp/a.txt");
        Assert.True(window.TestHooks.DragEnter(data, DragActions.Copy | DragActions.Move, 10, 20, KeyModifiers.Control));
        var enter = Assert.Single(Drain(app));
        Assert.Equal(PlatformEventKind.DragEnter, enter.Kind);
        Assert.Equal((10f, 20f), (enter.X, enter.Y));
        var offer = enter.Drag!;
        Assert.True(offer.HasFiles && offer.HasText && !offer.HasHtml);
        Assert.Equal(DragActions.Copy | DragActions.Move, offer.AllowedActions);
        Assert.Equal(DragActions.None, offer.Accepted);

        offer.Accept(DragActions.Copy);
        Assert.Equal(DragActions.Copy, window.TestHooks.DragAnswer);
        Assert.Throws<ArgumentException>(() => offer.Accept(DragActions.Link));
        Assert.Throws<ArgumentException>(() => offer.Accept(DragActions.Copy | DragActions.Move));

        Assert.True(window.TestHooks.DragOver(30, 40));
        var over = Assert.Single(Drain(app));
        Assert.Equal((PlatformEventKind.DragOver, 30f), (over.Kind, over.X));
        Assert.Same(offer, over.Drag);

        Assert.True(window.TestHooks.Drop(31, 41));
        var drop = Assert.Single(Drain(app));
        Assert.Equal(PlatformEventKind.Drop, drop.Kind);
        Assert.True(offer.IsDropped);
        Assert.Equal(["/tmp/a.txt"], await offer.ReadFilesAsync(ct));
        Assert.Equal("hello", await offer.ReadTextAsync(ct));
        Assert.Null(await offer.ReadHtmlAsync(ct));
        await Assert.ThrowsAsync<ArgumentException>(() => offer.ReadAsync("image/png", ct));
        offer.Finish(DragActions.Copy);
        Assert.Equal(DragActions.Copy, window.TestHooks.DropResult);
        Assert.False(window.TestHooks.DragOver(1, 1)); // the drag is over
    }

    [Fact]
    public void LeavingAndClosingEndTheOffer()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        window.AcceptDrops = true;
        Assert.True(window.TestHooks.DragEnter(new DragData { Text = "x" }, DragActions.Copy, 1, 1));
        var offer = Drain(app).Single().Drag!;
        Assert.True(window.TestHooks.DragLeave());
        var leave = Assert.Single(Drain(app));
        Assert.Equal(PlatformEventKind.DragLeave, leave.Kind);
        Assert.True(offer.IsEnded && !offer.IsDropped);
        offer.Accept(DragActions.Copy); // after the end: ignored, no throw
        Assert.False(window.TestHooks.Drop(1, 1));

        Assert.True(window.TestHooks.DragEnter(new DragData { Text = "y" }, DragActions.Copy, 1, 1));
        var second = Drain(app).Single().Drag!;
        window.Close();
        Assert.True(second.IsEnded);
    }

    // ---- source role, headless ----

    [Fact]
    public async Task AStartedDragIsRecordedAndCompletesWithWhatTheTargetDid()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.True(window.IsDragSourceSupported);
        var data = new DragData { Text = "out" };
        var task = window.StartDragAsync(data, DragActions.Copy | DragActions.Move, TestContext.Current.CancellationToken);
        Assert.Same(data, window.TestHooks.StartedDrag);
        Assert.Equal(DragActions.Copy | DragActions.Move, window.TestHooks.StartedDragAllowed);
        Assert.Throws<InvalidOperationException>(() => { _ = window.StartDragAsync(data, DragActions.Copy, TestContext.Current.CancellationToken); });
        Assert.False(task.IsCompleted);
        Assert.True(window.TestHooks.CompleteDrag(DragActions.Move));
        Assert.Equal(DragActions.Move, await task);
        Assert.Null(window.TestHooks.StartedDrag);
        Assert.False(window.TestHooks.CompleteDrag(DragActions.Copy));
    }

    [Fact]
    public async Task ASourcesOwnFormatIsListedAndRead()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        window.AcceptDrops = true;
        Drain(app);
        var data = new DragData();
        data.Set("application/x-note", [1, 2]);
        Assert.True(window.TestHooks.DragEnter(data, DragActions.Copy, 1, 1));
        var offer = Drain(app).Single().Drag!;
        Assert.Equal(["application/x-note"], offer.Formats);
        offer.Accept(DragActions.Copy);
        Assert.True(window.TestHooks.Drop(1, 1));
        Assert.Equal([1, 2], await offer.ReadAsync("application/x-note", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ADragIsCancelledByItsTokenOrByClosingTheWindow()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        using var cts = new CancellationTokenSource();
        var task = window.StartDragAsync(new DragData { Text = "o" }, DragActions.Copy, cts.Token);
        cts.Cancel();
        Assert.Equal(DragActions.None, await task);

        var second = window.StartDragAsync(new DragData { Text = "o" }, DragActions.Copy, TestContext.Current.CancellationToken);
        window.Close();
        Assert.Equal(DragActions.None, await second);
    }

    [Fact]
    public void StartingADragChecksItsArguments()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.Throws<ArgumentException>(() => { _ = window.StartDragAsync(new DragData(), DragActions.Copy, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentException>(() => { _ = window.StartDragAsync(new DragData { Text = "x" }, DragActions.None, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentNullException>(() => { _ = window.StartDragAsync(null!, DragActions.Copy, TestContext.Current.CancellationToken); });
    }
}
