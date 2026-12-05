namespace OnePlatform.Tests;

/// <summary>
/// Dead keys and Compose sequences on a layout that has them (US international), as the X11 backend feeds them. The Compose table is
/// the locale's, read by libxkbcommon from the X locale directory; without one the tests have nothing to check and skip.
/// </summary>
public sealed class XkbComposeTests
{
    private const uint Apostrophe = 40 + 8, A = 30 + 8, C = 46 + 8, O = 24 + 8, RightMeta = 126 + 8;

    private static XkbKeyboard? Open(string? options = null)
    {
        // libxkbcommon is the Linux keyboard library; elsewhere there is no table to read.
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        var keyboard = XkbKeyboard.FromNames("us", "intl", options);
        if (keyboard.EnableCompose())
        {
            return keyboard;
        }

        keyboard.Dispose();
        return null;
    }

    // Compose(5): a dead key types nothing and the letter after it comes out accented; the keys are pressed and released in turn.
    private static string? Type(XkbKeyboard keyboard, uint code)
    {
        var text = keyboard.Compose(code, keyboard.TextFor(code));
        keyboard.UpdateKey(code, true);
        keyboard.UpdateKey(code, false);
        return text;
    }

    [Theory]
    [InlineData(A, "á")]
    [InlineData(C, "ć")] // the en_US.UTF-8 Compose table: acute on c is c with acute (pt_BR's table says ç)
    public void ADeadKeyAndALetterTypeTheAccentedLetter(uint letter, string expected)
    {
        using var keyboard = Open();
        Assert.SkipWhen(keyboard is null, "no Compose table for the locale");
        Assert.Null(Type(keyboard!, Apostrophe));
        Assert.Equal(expected, Type(keyboard!, letter));
        Assert.Equal("a", Type(keyboard!, A));
    }

    [Fact]
    public void AComposeKeySequenceTypesTheComposedCharacter()
    {
        using var keyboard = Open("compose:rwin");
        Assert.SkipWhen(keyboard is null, "no Compose table for the locale");
        Assert.Null(Type(keyboard!, RightMeta));
        Assert.Null(Type(keyboard!, O));
        Assert.Equal("©", Type(keyboard!, C));
    }
}
