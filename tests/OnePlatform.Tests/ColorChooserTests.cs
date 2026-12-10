using System.Runtime.InteropServices;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

public sealed partial class ColorChooserTests
{
    [Fact]
    public async Task SystemsWithoutAChooserSayWhichAndWhy()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "checks the Linux answer");
        Assert.False(ColorChooser.IsAvailable);
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => ColorChooser.PickAsync(new ColorChooserOptions()));
        Assert.Contains("Linux", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ColorRefsRoundTrip()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        var c = new ColorRgba(10, 20, 30);
        Assert.Equal(0x001E140Au, WindowsColorDialog.ToColorRef(c));
        Assert.Equal(c, WindowsColorDialog.FromColorRef(0x001E140Au));
    }

    [Theory]
    [InlineData(1u, false)] // IDOK
    [InlineData(2u, true)] // IDCANCEL
    public async Task TheWindowsDialogOpensOnTheInitialColorAndAnswersOkOrCancel(uint button, bool cancelled)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        var initial = new ColorRgba(10, 20, 30);
        var pick = ColorChooser.PickAsync(new ColorChooserOptions { Initial = initial });

        // The dialog is a standard dialog window titled "Color".
        nint dialog = 0;
        var end = Environment.TickCount64 + 10_000;
        while (dialog == 0 && Environment.TickCount64 < end)
        {
            dialog = FindWindow("#32770", "Color");
            if (dialog == 0)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        Assert.NotEqual(0, dialog);

        // For a person looking at the screen: ONEPLATFORM_TEST_HOLD_MS keeps the dialog up before it is answered.
        if (int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_HOLD_MS"), out var hold) && hold > 0)
        {
            await Task.Delay(hold, TestContext.Current.CancellationToken);
        }

        Assert.True(PostMessage(dialog, 0x0111 /* WM_COMMAND */, button, 0) != 0);
        var result = await pick.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(cancelled, result.Cancelled);
        Assert.Equal(initial, result.Color);
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string className, string title);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    private static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);
}
