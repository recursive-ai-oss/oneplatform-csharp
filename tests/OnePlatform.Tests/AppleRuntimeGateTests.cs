using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

// The app-bundle check needs the Objective-C runtime, which every Apple system has whatever its processor.
public class AppleRuntimeGateTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void RuntimeIsThereOnMacAndIos(bool mac, bool ios, bool expected) =>
        Assert.Equal(expected, ObjC.IsRuntimeAvailableOn(mac, ios));

    [Fact]
    public void CocoaBackendGateImpliesRuntime() => Assert.True(!ObjC.IsSupported || ObjC.IsRuntimeAvailable);

    [Fact]
    public void NoBundleOffApple()
    {
        Assert.SkipWhen(ObjC.IsRuntimeAvailable, "Apple system");
        Assert.False(AppBundle.IsApp());
    }
}
