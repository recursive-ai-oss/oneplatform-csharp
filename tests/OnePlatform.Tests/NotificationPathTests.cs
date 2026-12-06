using OnePlatform;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>Which way a Windows notification is delivered, and the toast content built for it. Runs on every OS.</summary>
public class NotificationPathTests
{
    [Fact]
    public void PackagedWithButtonsGetsAToast() => Assert.Equal(NotificationPath.Toast, NotificationPaths.Choose(packaged: true, hasButtons: true));

    [Fact]
    public void UnpackagedWithButtonsGetsTheTypedError()
    {
        var e = Assert.Throws<ShellUnavailableException>(() => NotificationPaths.Choose(packaged: false, hasButtons: true));
        Assert.Equal("Notification buttons", e.Service);
    }

    [Fact]
    public void OffWindowsThereIsNoPackageIdentity()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows answers for the test host itself");
        Assert.False(WindowsDesktop.HasPackageIdentity);
        Assert.Throws<ShellUnavailableException>(() => NotificationPaths.Choose(WindowsDesktop.HasPackageIdentity, hasButtons: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutButtonsItIsABalloon(bool packaged) => Assert.Equal(NotificationPath.Balloon, NotificationPaths.Choose(packaged, hasButtons: false));

    [Fact]
    public void TheHandlerIdIsTheOneWinRTDerivesFromTheSignature() =>
        Assert.Equal(
            ParameterizedId("pinterface({9de1c534-6ae1-11e0-84e1-18a905bcc53f};rc(Windows.UI.Notifications.ToastNotification;{997e2675-059e-4e60-8b06-1760917c8b80});cinterface(IInspectable))"),
            WindowsToast.s_activatedHandler);

    [Fact]
    public void TheToastCarriesTitleBodyAndOneActionPerButton()
    {
        var xml = WindowsToast.BuildXml(new DesktopNotification
        {
            Id = "n",
            Title = "Fish & <chips>",
            Body = "He said \"hi\"",
            Buttons = [new NotificationButton("Accept", "accept"), new NotificationButton("Not now", "later")],
        });
        Assert.Contains("<text>Fish &amp; &lt;&gt;chips&gt;</text>".Replace("&lt;&gt;", "&lt;"), xml, StringComparison.Ordinal);
        Assert.Contains("<text>He said &quot;hi&quot;</text>", xml, StringComparison.Ordinal);
        Assert.Contains("<action content=\"Accept\" arguments=\"oneplatform-toast=n&amp;action=accept\" activationType=\"foreground\"/>", xml, StringComparison.Ordinal);
        Assert.Contains("<action content=\"Not now\" arguments=\"oneplatform-toast=n&amp;action=later\" activationType=\"foreground\"/>", xml, StringComparison.Ordinal);
        System.Xml.Linq.XDocument.Parse(xml); // well-formed
    }

    [Fact]
    public void AnActivationMapsBackToItsNotificationAndAction()
    {
        var xml = System.Xml.Linq.XDocument.Parse(WindowsToast.BuildXml(new DesktopNotification { Id = "a b&c", Title = "t", DefaultAction = "open", Buttons = [new NotificationButton("Go", "go/now")] }));
        var launch = xml.Root!.Attribute("launch")!.Value;
        var button = xml.Descendants("action").Single().Attribute("arguments")!.Value;
        Assert.True(WindowsDesktop.TryParseToastActivation(["--x", button], out var id, out var action));
        Assert.Equal(("a b&c", "go/now"), (id, action));
        Assert.True(WindowsDesktop.TryParseToastActivation([launch], out id, out action));
        Assert.Equal(("a b&c", "open"), (id, action));
        Assert.False(WindowsDesktop.TryParseToastActivation(["--x", "40"], out id, out action));
    }

    // The id WinRT gives a parameterized interface: a version 5 UUID over the signature in the namespace Microsoft documents for it.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5350", Justification = "Version 5 UUIDs are SHA-1 by definition; this names an interface, it protects nothing.")]
    private static Guid ParameterizedId(string signature)
    {
        var ns = new Guid("d57af411-737b-c042-abae-878b1e16adee").ToByteArray(); // the namespace is hashed in its in-memory (little-endian field) byte order
        var data = new byte[ns.Length + System.Text.Encoding.UTF8.GetByteCount(signature)];
        ns.CopyTo(data, 0);
        System.Text.Encoding.UTF8.GetBytes(signature, 0, signature.Length, data, ns.Length);
        var hash = System.Security.Cryptography.SHA1.HashData(data);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
