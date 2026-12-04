namespace OnePlatform.Tests;

public class IosKeyboardCoverTests
{
    private static double Cover(double kx, double ky, double kw, double kh, double vx, double vy, double vw, double vh) =>
        IosKeyboardCover.Height((kx, ky, kw, kh), (vx, vy, vw, vh));

    [Theory]
    // 11-inch iPad portrait (834x1194) and landscape (1194x834), docked keyboards.
    [InlineData(0, 1194 - 313, 834, 313, 0, 0, 834, 1194, 313)]
    [InlineData(0, 834 - 353, 1194, 353, 0, 0, 1194, 834, 353)]
    // Older iPad landscape (1024x768) with a 353 pt keyboard (the size seen on a real device).
    [InlineData(0, 768 - 353, 1024, 353, 0, 0, 1024, 768, 353)]
    // iPhone portrait (390x844) and landscape (844x390).
    [InlineData(0, 844 - 336, 390, 336, 0, 0, 390, 844, 336)]
    [InlineData(0, 390 - 200, 844, 200, 0, 0, 844, 390, 200)]
    // The shortcut bar a hardware-keyboard iPad shows.
    [InlineData(0, 768 - 55, 1024, 55, 0, 0, 1024, 768, 55)]
    public void ADockedKeyboardCoversItsHeightInEveryOrientation(double kx, double ky, double kw, double kh, double vx, double vy, double vw, double vh, double expected) =>
        Assert.Equal(expected, Cover(kx, ky, kw, kh, vx, vy, vw, vh));

    [Fact]
    public void AKeyboardThatHasHiddenIsBelowTheViewAndCoversNothing()
    {
        Assert.Equal(0, Cover(0, 768, 1024, 353, 0, 0, 1024, 768));
        Assert.Equal(0, Cover(0, 0, 0, 0, 0, 0, 1024, 768));
    }

    [Fact]
    public void AFloatingOrUndockedKeyboardHoversAboveTheBottomAndCoversNothing()
    {
        // iPad floating keyboard: a small panel in the middle of the screen.
        Assert.Equal(0, Cover(300, 250, 320, 260, 0, 0, 1024, 768));
        // Undocked and dragged to the bottom edge but not touching it by more than a point.
        Assert.Equal(0, Cover(300, 400, 320, 260, 0, 0, 1024, 768));
    }

    [Fact]
    public void ASplitKeyboardCoversTheStripItReportsAtTheBottom()
    {
        Assert.Equal(268, Cover(0, 768 - 268, 1024, 268, 0, 0, 1024, 768));
    }

    [Fact]
    public void OnlyThePartInsideTheViewCounts()
    {
        // A windowed app whose view ends 100 pt above the screen bottom, with the keyboard overlapping its lower 150 pt.
        Assert.Equal(150, Cover(0, 450, 1024, 353, 0, 0, 1024, 600));
        // A view beside the keyboard's width range is not covered.
        Assert.Equal(0, Cover(0, 400, 300, 353, 400, 0, 600, 768));
        // A keyboard ending exactly at the bottom, with rounding of a fraction of a point.
        Assert.Equal(352.6, Cover(0, 415.4, 1024, 353, 0, 0, 1024, 768), 6);
    }

    [Fact]
    public void BadNumbersCoverNothing()
    {
        Assert.Equal(0, Cover(double.NaN, 400, 1024, 353, 0, 0, 1024, 768));
        Assert.Equal(0, Cover(0, 400, 1024, 353, 0, 0, 0, 768));
        Assert.Equal(0, Cover(0, 400, 1024, double.PositiveInfinity, 0, 0, 1024, 768));
    }
}
