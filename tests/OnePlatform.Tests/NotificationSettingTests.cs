using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>How each value Windows reports for an app's notification setting becomes the typed result. Runs on every OS.</summary>
public class NotificationSettingTests
{
    [Fact]
    public void EnabledIsNotAFailure() => Assert.Null(NotificationsDisabledException.FromValue(0));

    [Theory]
    [InlineData(1, WindowsNotificationSetting.DisabledForApplication)]
    [InlineData(2, WindowsNotificationSetting.DisabledForUser)]
    [InlineData(3, WindowsNotificationSetting.DisabledByGroupPolicy)]
    [InlineData(4, WindowsNotificationSetting.DisabledByManifest)]
    public void EachDisabledSettingNamesItself(int raw, WindowsNotificationSetting expected)
    {
        var e = NotificationsDisabledException.FromValue(raw);
        Assert.NotNull(e);
        Assert.Equal(expected, e.Setting);
        Assert.Equal("Notifications", e.Service);
        Assert.Contains(expected.ToString(), e.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<ShellUnavailableException>(e);
    }

    [Fact]
    public void AnUnknownValueStillFails()
    {
        var e = NotificationsDisabledException.FromValue(99);
        Assert.NotNull(e);
        Assert.Equal((WindowsNotificationSetting)99, e.Setting);
        Assert.Contains("99", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAPackageThereIsNothingToAsk()
    {
        // Windows reports no setting for a process without a package identity (and other systems have no notifier at all).
        if (OperatingSystem.IsWindows() && ToastSettingProbe.Read() is not null)
        {
            return; // the test host is itself packaged
        }

        Assert.Null(ToastSettingProbe.Read());
    }
}
