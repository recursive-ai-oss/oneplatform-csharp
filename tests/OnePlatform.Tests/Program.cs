using OnePlatform.Tests;

namespace OnePlatform.Tests;

/// <summary>The test app's entry point. xUnit's generated one would run tests off the main thread, which Cocoa cannot use.</summary>
internal static class Program
{
    public static int Main(string[] args) => MainThread.Host(args, Run);

    private static int Run(string[] args) =>
        args.Length > 1 && args[0] == "--dbus-child" ? DBus.SingleInstanceTests.ChildMain(args[1..]) :
        args.Length > 1 && args[0] == "--local-single-instance-child" ? Win32DesktopTests.SingleInstanceChild(args[1..]) :
        args.Any(a => a == "--server" || a == "--internal-msbuild-node")
            ? Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(args, SelfRegisteredExtensions.AddSelfRegisteredExtensions).GetAwaiter().GetResult()
            : Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args).GetAwaiter().GetResult();
}
