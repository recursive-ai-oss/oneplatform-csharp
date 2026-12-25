using System.Runtime.Versioning;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>The registry calls that ownership rests on, against the real hive: a key of its own under HKCU, and reads of HKLM.</summary>
public class WindowsRegistryTests
{
    [Fact]
    public void ContentIsSeenAndOnlyAnEmptyKeyIsDeleted()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the Windows registry");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Check();
    }

    [SupportedOSPlatform("windows")]
    private static void Check()
    {
        var registry = new WindowsRegistry();
        var root = @"Software\OnePlatformTest-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.False(registry.HasContent(root));
            registry.SetString(root + @"\sub", "name", "value");
            Assert.True(registry.HasContent(root));

            // Neither a key with a subkey nor one with a value goes.
            registry.DeleteKeyIfEmpty(root);
            registry.DeleteKeyIfEmpty(root + @"\sub");
            Assert.Equal("value", registry.GetString(root + @"\sub", "name"));

            Assert.True(registry.DeleteValue(root + @"\sub", "name"));
            registry.DeleteKeyIfEmpty(root + @"\sub");
            Assert.False(registry.HasContent(root));
            registry.DeleteKeyIfEmpty(root);

            // Set for every user on any Windows.
            Assert.True(registry.HasMachineContent(@"Software\Classes\.exe"));
            Assert.False(string.IsNullOrEmpty(registry.GetMachineString(@"Software\Classes\.exe", null)));
            Assert.False(registry.HasMachineContent(root));
        }
        finally
        {
            _ = registry.DeleteTree(root);
        }
    }
}
