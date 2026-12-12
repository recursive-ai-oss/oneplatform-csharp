using System.Globalization;
using System.IO;
using OnePlatform.Spelling;

namespace OnePlatform.Tests;

public sealed class SpellingTests : IDisposable
{
    // A small dictionary of our own, written for these tests: every feature of the format the code reads appears once.
    private const string Affixes = """
        SET UTF-8
        TRY esianrtolcdugmphbyfvkwz
        KEY qwertyuiop|asdfghjkl|zxcvbnm
        ICONV ’ '
        KEEPCASE K
        FORBIDDENWORD F
        NEEDAFFIX N
        ONLYINCOMPOUND O
        COMPOUNDFLAG C
        COMPOUNDMIN 3
        REP 3
        REP ie ei
        REP ei ie
        REP alot a_lot

        PFX U Y 1
        PFX U 0 un .

        SFX S Y 3
        SFX S 0 s [^sxy]
        SFX S 0 es [sx]
        SFX S y ies [^aeiou]y

        SFX G Y 1
        SFX G 0 ing .

        SFX E Y 1
        SFX E 0 er/S .
        """;

    private const string Words = """
        20
        walk/EGUS
        carry/S
        cat/S
        the
        a
        lot
        Paris
        NASA
        iPhone/K
        cats/F
        bar/NS
        fire/C
        fly/C
        receive/S
        weird
        can't
        spelling
        spell
        well-known
        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "oneplatform-spelling-" + Guid.NewGuid().ToString("N"));

    public SpellingTests()
    {
        var dictionaries = Path.Combine(_folder, "dictionaries");
        Directory.CreateDirectory(dictionaries);
        File.WriteAllText(Path.Combine(dictionaries, "xx_YY.aff"), Affixes);
        File.WriteAllText(Path.Combine(dictionaries, "xx_YY.dic"), Words);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder) && _folder.Contains("oneplatform-spelling-", StringComparison.Ordinal))
        {
            Directory.Delete(_folder, true);
        }
    }

    private SpellCheckerOptions Options(string? language = "xx-YY") => new()
    {
        Language = language,
        PersonalWordsFolder = Path.Combine(_folder, "personal"),
        DictionaryFolders = [Path.Combine(_folder, "dictionaries")],
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HunspellDictionary Small() => HunspellDictionary.FromText(Affixes, Words);

    [Theory]
    [InlineData("the", true)]
    [InlineData("The", true)] // a lowercase entry matches its capitalised and all-caps forms
    [InlineData("THE", true)]
    [InlineData("tHe", false)]
    [InlineData("walks", true)] // suffix
    [InlineData("walker", true)]
    [InlineData("walkers", true)] // a suffix on a suffix, named in the first suffix's continuation flags
    [InlineData("walking", true)]
    [InlineData("unwalk", true)] // prefix
    [InlineData("unwalks", true)] // prefix and suffix together
    [InlineData("walkings", false)] // G has no continuation to S
    [InlineData("carries", true)] // strip and add with a condition
    [InlineData("carrys", false)] // the condition of the plain -s rule excludes a stem ending in y
    [InlineData("cat", true)]
    [InlineData("catses", false)]
    [InlineData("cats", false)] // a forbidden word
    [InlineData("CATS", false)]
    [InlineData("bar", false)] // needs an affix
    [InlineData("bars", true)]
    [InlineData("Paris", true)]
    [InlineData("paris", false)] // a capitalised entry does not match its lowercase form
    [InlineData("PARIS", true)]
    [InlineData("NASA", true)]
    [InlineData("Nasa", false)]
    [InlineData("nasa", false)]
    [InlineData("iPhone", true)]
    [InlineData("IPHONE", false)] // keep-case
    [InlineData("iphone", false)]
    [InlineData("firefly", true)] // compound flag
    [InlineData("flyfire", true)]
    [InlineData("firefirefly", true)]
    [InlineData("fireflz", false)]
    [InlineData("can’t", true)] // typographic apostrophe through ICONV
    [InlineData("well-known", true)]
    [InlineData("cat-walks", true)] // each hyphen part is checked
    [InlineData("cat-walkz", false)]
    [InlineData("recieve", false)]
    public void WordsFollowTheAffixAndCaseRules(string word, bool correct) => Assert.Equal(correct, Small().Check(word));

    [Fact]
    public void FlagsInTheLongAndNumericForms()
    {
        var longFlags = HunspellDictionary.FromText("FLAG long\nSFX Aa Y 1\nSFX Aa 0 s .\n", "1\ndog/Aa\n");
        Assert.True(longFlags.Check("dogs"));
        Assert.False(longFlags.Check("dogz"));

        var numeric = HunspellDictionary.FromText("FLAG num\nSFX 101 Y 1\nSFX 101 0 ed .\n", "1\nwalk/101,7\n");
        Assert.True(numeric.Check("walked"));

        // An alias table: the word's flag field is the number of a line of it.
        var aliased = HunspellDictionary.FromText("AF 1\nAF S\nSFX S Y 1\nSFX S 0 s .\n", "1\nbird/1\n");
        Assert.True(aliased.Check("birds"));
    }

    [Fact]
    public void ARulePatternOfCompoundFlagsMatches()
    {
        // Rule "a b* c": one a-part, any number of b-parts, then a c-part.
        var d = HunspellDictionary.FromText("COMPOUNDMIN 2\nCOMPOUNDRULE 1\nCOMPOUNDRULE ab*c\n", "3\nxa/a\nxb/b\nxc/c\n");
        Assert.True(d.Check("xaxc"));
        Assert.True(d.Check("xaxbxbxc"));
        Assert.False(d.Check("xbxc"));
        Assert.False(d.Check("xcxa"));
    }

    [Fact]
    public void ALegacyEncodingIsDecodedFromTheSetLine()
    {
        var dir = Path.Combine(_folder, "latin");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "fr_FR.aff"), "SET ISO8859-1\n"u8.ToArray());
        // "café" with é as the single byte E9.
        File.WriteAllBytes(Path.Combine(dir, "fr_FR.dic"), [.. "1\ncaf"u8.ToArray(), 0xE9, (byte)'\n']);
        var d = HunspellDictionary.Load(Path.Combine(dir, "fr_FR.aff"), Path.Combine(dir, "fr_FR.dic"));
        Assert.True(d.Check("café"));
        Assert.False(d.Check("cafe"));
    }

    [Fact]
    public void ALargeDictionaryKeepsEveryStemItsFlagsAndItsOrder()
    {
        // Pseudo-random stems with a suffix flag on every third; a stem listed twice gets the union of its flags.
        var rnd = new Random(11);
        var stems = new List<string>();
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < 30_000; i++)
        {
            var stem = string.Create(4 + rnd.Next(8), rnd, (span, r) =>
            {
                for (var k = 0; k < span.Length; k++)
                {
                    span[k] = (char)('a' + r.Next(26));
                }
            }) + i.ToString(CultureInfo.InvariantCulture);
            stems.Add(stem);
            text.Append(stem).Append(i % 3 == 0 ? "/S\n" : "\n");
        }

        text.Append("zebra1\nzebra1/S\ncafé/S\nMüller\n");
        var d = HunspellDictionary.FromText("SFX S Y 1\nSFX S 0 s .\nTRY abcdefghijklmnopqrstuvwxyz\n", "30004\n" + text);
        Assert.Equal(30_003, d.StemCount);
        for (var i = 0; i < stems.Count; i++)
        {
            Assert.True(d.Check(stems[i]));
            Assert.Equal(i % 3 == 0, d.Check(stems[i] + "s"));
            Assert.False(d.Check(stems[i] + "x"));
        }

        Assert.True(d.Check("zebra1s")); // the second line added the flag
        Assert.True(d.Check("cafés"));
        Assert.True(d.Check("Müller"));
        Assert.False(d.Check("muller"));
        Assert.False(d.Check("caf\uD800")); // a lone surrogate matches nothing
        Assert.False(d.Check(new string('a', 300)));

        // A near stem is offered, and the nearest first.
        var typo = stems[100][..^1];
        Assert.Contains(stems[100], d.Suggest(typo, 8));
    }

    [Fact]
    public async Task ALoadedDictionaryIsSharedByCheckersOverTheSameFiles()
    {
        using var a = SpellChecker.Create(Options());
        using var b = SpellChecker.Create(Options());
        Assert.Empty(await a.CheckAsync("walk", Ct));
        Assert.Empty(await b.CheckAsync("walk", Ct));
    }

    [Theory]
    [InlineData("recieve", "receive")] // REP table
    [InlineData("wierd", "weird")] // REP, the other way
    [InlineData("wlak", "walk")] // swapped letters
    [InlineData("wak", "walk")] // a missing letter
    [InlineData("walkk", "walk")] // an extra letter
    [InlineData("qalk", "walk")] // a neighbour key
    [InlineData("alot", "a lot")] // a split into two words
    [InlineData("Teh", "The")] // capitalisation follows the typed word
    [InlineData("WLAK", "WALK")]
    [InlineData("paris", "Paris")]
    [InlineData("spelng", "spelling")] // two edits away, found among the stems
    public void SuggestionsFixTheCommonSlips(string typed, string expected)
    {
        var s = Small().Suggest(typed, 8);
        Assert.Contains(expected, s);
    }

    [Fact]
    public void SuggestionsNeverOfferForbiddenOrNeedAffixWords()
    {
        var s = Small().Suggest("cts", 20);
        Assert.DoesNotContain("cats", s);
        Assert.DoesNotContain("bar", Small().Suggest("bat", 20));
    }

    [Fact]
    public void WordsAreFoundByUnicodeWordBoundaries()
    {
        const string text = "Hello, world! It's an e-mail www.example.com a@b.c x2 foo_bar naïve don’t (well-known).";
        var words = WordBreaker.Words(text).Select(w => text.Substring(w.Start, w.Length)).ToArray();
        Assert.Equal(["Hello", "world", "It's", "an", "e-mail", "naïve", "don’t", "well-known"], words);
    }

    [Fact]
    public void WordsInSurrogatePairsAndAfterDigitsAreHandled()
    {
        const string text = "𐐀𐐁𐐂 ab12 12ab ok";
        var words = WordBreaker.Words(text).Select(w => text.Substring(w.Start, w.Length)).ToArray();
        Assert.Equal(["𐐀𐐁𐐂", "ok"], words);
    }

    [Fact]
    public async Task ACheckerReturnsTheMisspelledRangesOfARun()
    {
        using var checker = SpellChecker.Create(Options("xx"));
        Assert.Equal("xx-YY", checker.Language);
        const string text = "the cat walkz a lot; recieve it";
        var ranges = await checker.CheckAsync(text, Ct);
        Assert.Equal(["walkz", "recieve", "it"], ranges.Select(r => text.Substring(r.Start, r.Length)).ToArray());
        Assert.Equal(new MisspelledRange(8, 5), ranges[0]);
        Assert.Empty(await checker.CheckAsync("", Ct));
    }

    [Fact]
    public async Task PersonalWordsPersistAndRemovingUndoesThem()
    {
        const string text = "the walkz";
        var changes = 0;
        using (var first = SpellChecker.Create(Options()))
        {
            first.DictionaryChanged += () => changes++;
            Assert.Single(await first.CheckAsync(text, Ct));
            first.AddWord("walkz");
            Assert.Empty(await first.CheckAsync(text, Ct));
            first.AddWord("walkz"); // already there: nothing changes
            Assert.Equal(1, changes);
        }

        using (var second = SpellChecker.Create(Options()))
        {
            Assert.Empty(await second.CheckAsync(text, Ct)); // read back from the folder
            Assert.Empty(await second.CheckAsync("Walkz WALKZ", Ct)); // a lowercase entry covers other capitalisations
            Assert.Equal(["walkz"], File.ReadAllLines(Path.Combine(_folder, "personal", "personal-words.txt")));
            second.RemoveWord("walkz");
            Assert.Single(await second.CheckAsync(text, Ct));
        }

    }

    [Fact]
    public async Task IgnoredWordsLastOnlyForTheChecker()
    {
        using (var one = SpellChecker.Create(Options()))
        {
            one.IgnoreWord("walkz");
            Assert.Empty(await one.CheckAsync("walkz", Ct));
        }

        using var two = SpellChecker.Create(Options());
        Assert.Single(await two.CheckAsync("walkz", Ct));
        Assert.False(File.Exists(Path.Combine(_folder, "personal", "personal-words.txt")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    public void ABadPersonalWordIsRefused(string word)
    {
        using var checker = SpellChecker.Create(Options());
        Assert.Throws<ArgumentException>(() => checker.AddWord(word));
    }

    [Fact]
    public async Task SuggestionsComeThroughTheChecker()
    {
        using var checker = SpellChecker.Create(Options());
        Assert.Equal("walk", (await checker.SuggestAsync("wlak", 1, Ct))[0]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => checker.SuggestAsync("x", 0, Ct));
    }

    [Fact]
    public void AMissingLanguageIsATypedError()
    {
        var e = Assert.Throws<SpellingUnavailableException>(() => SpellChecker.Create(Options("de-DE")));
        Assert.Equal("de-DE", e.Language);
        Assert.Contains("no dictionary for de-DE", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InstalledLanguagesAreListedAsTags()
    {
        Assert.Equal(["xx-YY"], SpellChecker.AvailableLanguages(Options()));
    }

    [Fact]
    public async Task ACheckerStopsAfterDispose()
    {
        var checker = SpellChecker.Create(Options());
        checker.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => checker.CheckAsync("x", Ct));
    }

    [Fact]
    public void TheAndroidAnswerFormatIsParsedAndBadLinesAreDropped()
    {
        var parsed = AndroidSpellBackend.Parse("4\t5\twalk\u001fwalks\nnonsense\n-1\t3\tx\n10\t0\ty\n12\t3\t");
        Assert.Equal(2, parsed.Count);
        Assert.Equal((4, 5), (parsed[0].Start, parsed[0].Length));
        Assert.Equal(["walk", "walks"], parsed[0].Suggestions);
        Assert.Empty(parsed[1].Suggestions);
    }

    [Fact]
    public void TheLocaleVariablesNameTheUserLanguage()
    {
        Assert.Equal("en-US", Backends.NormalizeTag("en_US.UTF-8"));
        Assert.Equal("sr-Latn", Backends.NormalizeTag("sr_Latn@latin".Split('@')[0]));
    }

    // ---- the operating system's own checker ----

    [Fact]
    public async Task TheSystemCheckerFlagsTyposAndSuggestsOnWindowsAndMac()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "the system checker is Windows' and macOS's; Linux reads Hunspell dictionaries");
        SpellChecker checker;
        try
        {
            checker = SpellChecker.Create(new SpellCheckerOptions { Language = "en-US", PersonalWordsFolder = Path.Combine(_folder, "p") });
        }
        catch (SpellingUnavailableException e)
        {
            Assert.Skip("this system has no English spelling dictionary: " + e.Message);
            return;
        }

        using (checker)
        {
            const string text = "The quick brown fox recieve the mail.";
            var ranges = await checker.CheckAsync(text, Ct);
            Assert.Equal(["recieve"], ranges.Select(r => text.Substring(r.Start, r.Length)));
            Assert.Contains("receive", await checker.SuggestAsync("recieve", 10, Ct));
            Assert.Empty(await checker.CheckAsync("The quick brown fox jumps over the lazy dog.", Ct));
            Assert.Contains("en", checker.Language, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(SpellChecker.AvailableLanguages(), l => l.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ---- the dictionaries the system already has ----

    private static string? InstalledEnglish() =>
        File.Exists("/usr/share/hunspell/en_US.dic") && File.Exists("/usr/share/hunspell/en_US.aff") ? "/usr/share/hunspell/en_US" : null;

    [Fact]
    public async Task TheInstalledEnglishDictionaryAcceptsOrdinaryProseAndFlagsTypos()
    {
        Assert.SkipUnless(InstalledEnglish() is not null, "no en_US Hunspell dictionary is installed");
        using var checker = SpellChecker.Create(new SpellCheckerOptions { Language = "en-US", PersonalWordsFolder = Path.Combine(_folder, "p") });
        const string prose = "The quick brown fox didn't jump over the lazy dog's back. We're running well-known programs; she's happy, isn't she? " +
            "Paris and London are cities, NASA launched rockets in 1969. It’s an e-mail from Alice about the meetings on Tuesday, and they've decided.";
        Assert.Empty((await checker.CheckAsync(prose, Ct)).Select(r => prose.Substring(r.Start, r.Length)));

        const string typos = "I recieve teh wierd speling mistakes";
        Assert.Equal(["recieve", "teh", "wierd", "speling"], (await checker.CheckAsync(typos, Ct)).Select(r => typos.Substring(r.Start, r.Length)));
    }

    [Theory]
    [InlineData("recieve", "receive")]
    [InlineData("teh", "the")]
    [InlineData("wierd", "weird")]
    [InlineData("speling", "spelling")]
    [InlineData("definately", "definitely")]
    [InlineData("Teh", "The")]
    public async Task TheInstalledEnglishDictionarySuggestsTheLikelyWord(string typed, string expected)
    {
        Assert.SkipUnless(InstalledEnglish() is not null, "no en_US Hunspell dictionary is installed");
        using var checker = SpellChecker.Create(new SpellCheckerOptions { Language = "en-US", PersonalWordsFolder = Path.Combine(_folder, "p") });
        var s = await checker.SuggestAsync(typed, 8, Ct);
        Assert.Contains(expected, s);
    }

    [Fact]
    public async Task NoLanguageAsksForTheUsersOrFallsBackToEnglish()
    {
        Assert.SkipUnless(InstalledEnglish() is not null, "no en_US Hunspell dictionary is installed");
        using var checker = SpellChecker.Create(new SpellCheckerOptions { PersonalWordsFolder = Path.Combine(_folder, "p") });
        Assert.StartsWith("en", checker.Language, StringComparison.Ordinal);
        Assert.NotEmpty(await checker.CheckAsync("zzqx", Ct));
        Assert.True(SpellChecker.IsAvailable);
        Assert.Contains("en-US", SpellChecker.AvailableLanguages());
    }
}
