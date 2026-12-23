namespace OnePlatform.Tests;

public sealed unsafe class SharedMemoryTests
{
    [Fact]
    public void AFailedSizingLeavesNothingOpen()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "memory files are Linux's");
        var name = "leak-" + Guid.NewGuid().ToString("N")[..12];
        var bytes = System.Text.Encoding.ASCII.GetBytes(name + "\0");
        int fd;
        fixed (byte* p = bytes)
        {
            // A negative length is one ftruncate refuses.
            fd = Libc.CreateSharedMemory(p, -1);
        }

        Assert.Equal(-1, fd);
        Assert.DoesNotContain(Directory.GetFiles("/proc/self/fd"), f => new FileInfo(f).LinkTarget?.Contains(name, StringComparison.Ordinal) == true);
    }
}
