using OnePlatform.Shell;

namespace OnePlatform.Tests;

// How the phone pickers read the desktop's filter model, and how the Android activity's picker answer is read.
public class MobileShellTests
{
    private static FileChooserOptions Options(params FileFilter[] filters) => new() { Filters = filters };

    private static FileFilter Filter(string[] globs, string[]? mimes = null) => new() { Name = "f", Globs = globs, MimeTypes = mimes ?? [] };

    [Fact]
    public void ExtensionsAndMimeTypesAreCollectedFromAllFilters()
    {
        var spec = FilterSpec.From(Options(Filter(["*.PNG", "*.jpg"], ["image/webp"]), Filter(["*.png"], ["application/pdf"])));
        Assert.Equal(["png", "jpg"], spec.Extensions);
        Assert.Equal(["image/webp", "application/pdf"], spec.MimeTypes);
        Assert.False(spec.Any);
    }

    [Fact]
    public void TheCurrentFilterAloneApplies()
    {
        var a = Filter(["*.txt"]);
        var b = Filter(["*.png"]);
        var spec = FilterSpec.From(new FileChooserOptions { Filters = [a, b], CurrentFilter = b });
        Assert.Equal(["png"], spec.Extensions);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.*")]
    public void AnyPatternLiftsTheRestriction(string glob)
    {
        Assert.True(FilterSpec.From(Options(Filter(["*.png", glob]))).Any);
    }

    [Fact]
    public void NoFiltersMeansAnyFile() => Assert.True(FilterSpec.From(new FileChooserOptions()).Any);

    [Theory]
    [InlineData("report*.pdf")]
    [InlineData("*.t?t")]
    [InlineData("a.txt")]
    [InlineData("*.")]
    [InlineData("*.a/b")]
    public void PatternsThatAreNotExtensionsAreRejected(string glob)
    {
        var e = Assert.Throws<ArgumentException>(() => FilterSpec.From(Options(Filter([glob]))));
        Assert.Contains(glob, e.Message);
    }

    [Fact]
    public void MediaOnlyNeedsEveryEntryToBeAnImageOrVideo()
    {
        Assert.True(FilterSpec.From(Options(Filter(["*.jpg", "*.mov"], ["image/*"]))).MediaOnly);
        Assert.False(FilterSpec.From(Options(Filter(["*.jpg", "*.pdf"]))).MediaOnly);
        Assert.False(FilterSpec.From(Options(Filter([], ["image/png", "application/pdf"]))).MediaOnly);
        Assert.False(FilterSpec.From(new FileChooserOptions()).MediaOnly);
    }

    [Theory]
    [InlineData("image/*", "public.image")]
    [InlineData("video/*", "public.movie")]
    [InlineData("application/pdf", null)]
    public void MimeWildcardsMapToUniformTypes(string mime, string? expected) => Assert.Equal(expected, IosMobileShell.WildcardIdentifier(mime));

    [Fact]
    public void RecordsAreParsed()
    {
        const string reply = "content://a/doc/1\u001fnote.txt\u001f12\u001ftext/plain\u001f0\u001econtent://a/doc/2\u001fPhotos\u001f-1\u001fvnd.android.document/directory\u001f1";
        var records = PickerRecords.Parse(reply);
        Assert.Equal(2, records.Count);
        Assert.Equal(new PickerRecord("content://a/doc/1", "note.txt", 12, "text/plain", false), records[0]);
        Assert.Null(records[1].Length);
        Assert.True(records[1].IsFolder);
    }

    [Fact]
    public void ACancelIsNoRecords() => Assert.Empty(PickerRecords.Parse(""));

    [Fact]
    public void AFailureIsTyped()
    {
        var e = Assert.Throws<ShellUnavailableException>(() => PickerRecords.Parse("!no activity found"));
        Assert.Contains("no activity found", e.Message);
    }

    [Fact]
    public void MalformedRecordsAreDropped()
    {
        var records = PickerRecords.Parse("+only\u001fthree\u001ffields\u001eok://x\u001fa\u001f5\u001f\u001f0\u001e\u001f\u001f\u001f\u001f");
        var one = Assert.Single(records);
        Assert.Equal("ok://x", one.Uri);
        Assert.Null(one.MimeType);
    }

    [Fact]
    public void ARunawayAnswerIsBounded()
    {
        var reply = string.Join('\u001e', Enumerable.Range(0, PickerRecords.MaxRecords + 50).Select(i => $"u://{i}\u001fn\u001f1\u001f\u001f0"));
        Assert.Equal(PickerRecords.MaxRecords, PickerRecords.Parse(reply).Count);
    }

    [Theory]
    [InlineData("a/b\\c.txt", "a_b_c.txt")]
    [InlineData("  x\ny  ", "x_y")]
    [InlineData("", "my%20file.pdf")]
    public void NamesAreCleaned(string name, string expected)
    {
        Assert.Equal(expected == "my%20file.pdf" ? "my file.pdf" : expected, PickerRecords.CleanName(name, "content://a/tree/x/document/my%20file.pdf"));
    }

    [Fact]
    public void ANameIsNeverEmptyOrLong()
    {
        Assert.Equal("file", PickerRecords.CleanName("", ""));
        Assert.Equal(PickerRecords.MaxNameLength, PickerRecords.CleanName(new string('a', 1000), "x").Length);
    }

    [Fact]
    public void ADesktopHasNoPhoneShell()
    {
        Assert.False(MobileShell.IsSupported);
        Assert.Throws<MobileCapabilityException>(() => MobileShell.Open());
    }

    [Theory]
    [InlineData("p", 'p')]
    [InlineData("c", 'c')]
    [InlineData("u", 'u')]
    [InlineData("", '\0')]
    public void TheGrantLetterRidesAsASixthField(string field, char expected)
    {
        var records = PickerRecords.Parse($"content://a/1\u001fa.txt\u001f5\u001ftext/plain\u001f0\u001f{field}");
        Assert.Equal(expected, Assert.Single(records).Grant);
    }

    [Fact]
    public void RecordsWithSevenFieldsAreDropped() =>
        Assert.Empty(PickerRecords.Parse("content://a/1\u001fa\u001f5\u001f\u001f0\u001fp\u001fx"));

    [Theory]
    [InlineData(PersistedAccessProblem.Revoked, "no longer holds access")]
    [InlineData(PersistedAccessProblem.NotFound, "gone")]
    [InlineData(PersistedAccessProblem.LimitReached, "limit")]
    [InlineData(PersistedAccessProblem.NotSupported, "does not offer")]
    [InlineData(PersistedAccessProblem.Invalid, "not a saved item address")]
    public void ThePersistedAccessErrorSaysWhy(PersistedAccessProblem problem, string words)
    {
        var e = new PersistedAccessException("content://a/1", problem, "from the provider");
        Assert.Equal(problem, e.Problem);
        Assert.Equal("content://a/1", e.Address);
        Assert.Contains(words, e.Message);
        Assert.EndsWith("(from the provider)", e.Message);
    }
}
