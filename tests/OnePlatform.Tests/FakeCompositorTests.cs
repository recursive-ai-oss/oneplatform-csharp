namespace OnePlatform.Tests;

/// <summary>Runs alone: it needs one particular descriptor number to stay free for a moment.</summary>
[CollectionDefinition(nameof(DescriptorNumbers), DisableParallelization = true)]
public sealed class DescriptorNumbers;

/// <summary>
/// The fake compositor shares one process, and so one descriptor table, with every other test. A number it closes a second time can by then
/// be another test's socket.
/// </summary>
[Collection(nameof(DescriptorNumbers))]
public sealed class FakeCompositorTests
{
    [Fact]
    public void DisposeDoesNotCloseTheListenerNumberAgain()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Wayland and these descriptor commands are Linux's");
        FakeCompositor server;
        try
        {
            server = new FakeCompositor(Path.Combine(Path.GetTempPath(), $"oneplatform-fake-{Environment.ProcessId}-{Guid.NewGuid():N}"));
        }
        catch (DllNotFoundException)
        {
            Assert.Skip("libwayland-server is not installed");
            return;
        }

        using var other = File.OpenHandle("/dev/null");
        var number = server.ListenerDescriptor;
        var taken = -1;

        // Stand in for another thread that is handed the number as soon as the display has closed it.
        server.DisplayDestroyed = () => taken = FakeCompositor.Fcntl((int)other.DangerousGetHandle(), 1030 /* F_DUPFD_CLOEXEC */, number);
        server.Dispose();

        Assert.Equal(number, taken);
        Assert.Equal("/dev/null", new FileInfo($"/proc/self/fd/{number}").LinkTarget);
        _ = Libc.Close(number);
    }
}
