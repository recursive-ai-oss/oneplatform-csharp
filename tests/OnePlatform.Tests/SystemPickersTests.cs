using OnePlatform.Shell;

namespace OnePlatform.Tests;

// How the form pickers shape what the system answers, the text the Android activity takes, and what desktops say.
public class SystemPickersTests
{
    private static DateTime At(int y, int mo, int d, int h = 0, int mi = 0, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Unspecified);

    [Fact]
    public void ADatePickKeepsTheInitialTimeOfDay()
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.Date, Initial = At(2026, 3, 1, 14, 30) };
        Assert.Equal(At(2026, 12, 5, 14, 30), PickerMath.Finish(o, At(2026, 12, 5)));
    }

    [Fact]
    public void ATimePickKeepsTheInitialDayAndRoundsToTheStep()
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.Time, Initial = At(2026, 3, 1, 9), StepSeconds = 900 };
        Assert.Equal(At(2026, 3, 1, 10, 15), PickerMath.Finish(o, At(2030, 1, 1, 10, 11)));
        Assert.Equal(At(2026, 3, 1, 10, 0), PickerMath.Finish(o, At(2030, 1, 1, 10, 7, 29)));
    }

    [Fact]
    public void TheEndOfTheDayStaysInTheDay()
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.DateTime, StepSeconds = 3600 };
        Assert.Equal(At(2026, 3, 2, 23, 59, 59), PickerMath.Finish(o, At(2026, 3, 2, 23, 40)));
    }

    [Fact]
    public void AMonthPickIsTheFirstOfTheMonth()
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.Month };
        Assert.Equal(At(2026, 2, 1), PickerMath.Finish(o, At(2026, 2, 17, 8)));
    }

    [Theory]
    [InlineData(2026, 12, 9, 2026, 12, 7)] // a Wednesday: the Monday before
    [InlineData(2026, 12, 7, 2026, 12, 7)] // the Monday itself
    [InlineData(2026, 12, 13, 2026, 12, 7)] // the Sunday ends the week that began on Monday
    [InlineData(2026, 1, 1, 2025, 12, 29)] // across the year
    public void AWeekPickIsTheMondayOfThatWeek(int y, int m, int d, int ey, int em, int ed)
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.Week };
        Assert.Equal(At(ey, em, ed), PickerMath.Finish(o, At(y, m, d, 15)));
    }

    [Fact]
    public void AnswersAreClampedToTheLimits()
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.Date, Initial = At(2026, 5, 10), Min = At(2026, 5, 1, 10), Max = At(2026, 5, 20, 10) };
        Assert.Equal(At(2026, 5, 20, 10), PickerMath.Finish(o, At(2026, 6, 1)));
        Assert.Equal(At(2026, 5, 1, 10), PickerMath.Finish(o, At(2026, 4, 1)));
    }

    [Fact]
    public void TheResultHasNoTimeZone()
    {
        var o = new DateTimePickerOptions { Kind = DateTimePickerKind.DateTime };
        Assert.Equal(DateTimeKind.Unspecified, PickerMath.Finish(o, DateTime.SpecifyKind(At(2026, 1, 1, 1), DateTimeKind.Utc)).Kind);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(60, 1)]
    [InlineData(300, 5)]
    [InlineData(420, 6)]
    [InlineData(900, 15)]
    [InlineData(1800, 30)]
    [InlineData(7200, 30)]
    public void TheMinuteIntervalIsADivisorOfAnHour(int seconds, int minutes) => Assert.Equal(minutes, PickerMath.MinuteInterval(seconds));

    [Fact]
    public void BadDateOptionsAreRefused()
    {
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(new DateTimePickerOptions { StepSeconds = 0 }));
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(new DateTimePickerOptions { Min = At(2026, 2, 1), Max = At(2026, 1, 1) }));
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(new DateTimePickerOptions { Kind = (DateTimePickerKind)99 }));
    }

    [Fact]
    public void StampsRoundTrip()
    {
        var d = At(2026, 12, 11, 7, 5, 9);
        Assert.Equal("2026-12-11 07:05:09", PickerMath.Format(d));
        Assert.True(PickerMath.TryParse("2026-12-11 07:05:09", out var back));
        Assert.Equal(d, back);
        Assert.False(PickerMath.TryParse("11/12/2026", out _));
        Assert.Equal("", PickerMath.Format((DateTime?)null));
    }

    private static OptionPickerOptions Options(bool multiple = false, params int[] selected) => new()
    {
        Items = [new("Apple"), new("Pear", Disabled: true), new("Leek", Group: "Vegetables"), new("Kale", Group: "Vegetables"), new("Plain")],
        Multiple = multiple,
        Selected = selected,
    };

    [Fact]
    public void OptionsAreCheckedBeforeTheyAreShown()
    {
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(Options(false, 9)));
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(Options(false, -1)));
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(Options(false, 0, 2)));
        PickerMath.Validate(Options(true, 0, 2));
        Assert.Throws<ArgumentException>(() => PickerMath.Validate(new OptionPickerOptions { Items = new PickerOption[SystemPickers.MaxOptions + 1] }));
    }

    [Fact]
    public void NeighbouringItemsOfAGroupShareASection()
    {
        var sections = PickerMath.Sections(Options().Items);
        Assert.Equal([null, "Vegetables", null], sections.Select(s => s.Title));
        Assert.Equal([[0, 1], [2, 3], [4]], sections.Select(s => s.Items.ToArray()));
    }

    [Fact]
    public void ItemsForTheActivityCarryGroupsFlagsAndSelection()
    {
        var text = PickerMath.EncodeItems(Options(true, 0, 3));
        var rows = text.Split('\u001e').Select(r => r.Split('\u001f')).ToArray();
        Assert.Equal(5, rows.Length);
        Assert.Equal(["Apple", "", "0", "1"], rows[0]);
        Assert.Equal(["Pear", "", "1", "0"], rows[1]);
        Assert.Equal(["Kale", "Vegetables", "0", "1"], rows[3]);
    }

    [Fact]
    public void SeparatorsInTextCannotSplitTheActivityRecords()
    {
        var o = new OptionPickerOptions { Items = [new("a\u001eb\u001fc", Group: "g\u001e")] };
        var rows = PickerMath.EncodeItems(o).Split('\u001e');
        Assert.Single(rows);
        Assert.Equal(4, rows[0].Split('\u001f').Length);
    }

    [Theory]
    [InlineData("ok:", new int[0])]
    [InlineData("ok:3", new[] { 3 })]
    [InlineData("ok:0,2,3", new[] { 0, 2, 3 })]
    public void AnswerIndexesAreRead(string reply, int[] expected) => Assert.Equal(expected, PickerMath.ParseIndexes(reply));

    [Theory]
    [InlineData("")]
    [InlineData("3")]
    [InlineData("ok:a")]
    [InlineData("ok:-1")]
    [InlineData("ok:1,,x")]
    [InlineData("ok:99999999999")]
    public void DamagedAnswersAreRejected(string reply) => Assert.Null(PickerMath.ParseIndexes(reply));

    [Fact]
    public void AnswersAreSortedUniqueAndEnabled()
    {
        var o = Options(true);
        Assert.Equal([0, 2, 4], PickerMath.CheckAnswer(o, [4, 0, 2, 0]));
        Assert.Throws<ShellUnavailableException>(() => PickerMath.CheckAnswer(o, [1]));
        Assert.Throws<ShellUnavailableException>(() => PickerMath.CheckAnswer(o, [5]));
        Assert.Throws<ShellUnavailableException>(() => PickerMath.CheckAnswer(Options(false), [0, 2]));
    }

    [Fact]
    public async Task DesktopsSayNotAvailable()
    {
        Assert.SkipWhen(SystemPickers.IsAvailable, "this is a phone");
        var date = await Assert.ThrowsAsync<ShellUnavailableException>(() => SystemPickers.PickDateTimeAsync(new DateTimePickerOptions(), TestContext.Current.CancellationToken));
        Assert.Contains("phone", date.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ShellUnavailableException>(() => SystemPickers.PickOptionAsync(["a", "b"], cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BadOptionsAreRefusedBeforeAnythingIsShown()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SystemPickers.PickOptionsAsync(Options(false, 0, 2), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => SystemPickers.PickDateTimeAsync(null!, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<OperationCanceledException>(() => SystemPickers.PickDateTimeAsync(new DateTimePickerOptions(), new CancellationToken(true)));
    }
}
