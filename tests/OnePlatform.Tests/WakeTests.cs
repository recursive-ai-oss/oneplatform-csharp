using System.Diagnostics;

namespace OnePlatform.Tests;

/// <summary>
/// A wake must never be lost: after a pump has consumed one wake, the next wake has to end the next pump's wait. The sequence that used to
/// fail on Cocoa (a wake coalesced into the previous one's flag) is: a thread wakes while a pump waits, that pump returns, the host
/// queues work and wakes again, and the next pump blocks for its whole timeout with the work waiting.
/// </summary>
public sealed class WakeTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public WakeTests(XvfbFixture xvfb) => _xvfb = xvfb;

    [Fact]
    public void HeadlessSecondWakeEndsTheNextPump() =>
        SecondWakeEndsTheNextPump(PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false }));

    [Fact]
    public void X11SecondWakeEndsTheNextPump()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        SecondWakeEndsTheNextPump(PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false }));
    }

    [Fact]
    public void ManyWakesFromOtherThreadsNeverLeaveAPumpAsleepWithWork() =>
        Stress(PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false }));

    [Fact]
    public void X11ManyWakesFromOtherThreadsNeverLeaveAPumpAsleepWithWork()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        Stress(PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false }));
    }

    internal static void SecondWakeEndsTheNextPump(PlatformApp app)
    {
        using (app)
        {
            // Settle anything the backend queued while starting.
            app.PumpEvents(0);
            using var woken = new ManualResetEventSlim();
            var first = Task.Run(() =>
            {
                Thread.Sleep(100);
                app.Wake();
                woken.Set();
            });
            app.PumpEvents(1500);
            first.Wait();
            Assert.True(woken.IsSet);

            app.Wake();
            var clock = Stopwatch.StartNew();
            app.PumpEvents(2000);
            Assert.True(clock.ElapsedMilliseconds < 700, $"the pump after the second wake waited {clock.ElapsedMilliseconds} ms");
        }
    }

    // The loop's shape: look at the work queue, pump while it is empty. A worker queues one item at a time and wakes. A wake that gets lost
    // leaves the pump asleep until its timeout; a busy machine only makes it late. So the timeout is long, and the limit, counted from the
    // moment Wake returned, is half of it.
    internal static void Stress(PlatformApp app)
    {
        using (app)
        {
            const int Items = 300;
            const int PumpMilliseconds = 10_000;
            var woken = new long[Items];
            var queued = 0;
            var seen = 0;
            var stop = false;
            // A thread of its own: a thread-pool task can wait a long time to start while other tests block the pool.
            var worker = new Thread(() =>
            {
                for (var i = 0; i < Items; i++)
                {
                    while (Volatile.Read(ref seen) < i)
                    {
                        if (Volatile.Read(ref stop))
                        {
                            return;
                        }

                        Thread.Yield();
                    }

                    Thread.SpinWait(i * 37 % 4000);
                    Volatile.Write(ref queued, i + 1);
                    app.Wake();
                    Volatile.Write(ref woken[i], Stopwatch.GetTimestamp());
                }
            })
            { IsBackground = true };
            worker.Start();
            var longest = TimeSpan.Zero;
            while (seen < Items && longest.TotalMilliseconds < PumpMilliseconds / 2)
            {
                if (Volatile.Read(ref queued) > seen)
                {
                    Volatile.Write(ref seen, Volatile.Read(ref queued));
                    continue;
                }

                app.PumpEvents(PumpMilliseconds);
                var end = Stopwatch.GetTimestamp();
                var now = Volatile.Read(ref queued);
                if (now > seen && Volatile.Read(ref woken[now - 1]) is var at and not 0)
                {
                    var late = Stopwatch.GetElapsedTime(at, end);
                    longest = late > longest ? late : longest;
                }
            }

            Volatile.Write(ref stop, true);
            worker.Join();
            Assert.True(longest.TotalMilliseconds < PumpMilliseconds / 2, $"a pump went on sleeping {longest.TotalMilliseconds:F0} ms after Wake");
        }
    }
}

/// <summary>The same checks on the Cocoa backend, which AppKit allows only on the process's main thread.</summary>
[Collection("cocoa")]
public sealed class CocoaWakeTests
{
    private static PlatformApp Start() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });

    [Fact]
    public void SecondWakeEndsTheNextPump()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && Cocoa.ObjC.IsSupported, "needs macOS on Apple silicon");
        MainThread.Run(() => WakeTests.SecondWakeEndsTheNextPump(Start()));
    }

    [Fact]
    public void ManyWakesFromOtherThreadsNeverLeaveAPumpAsleepWithWork()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && Cocoa.ObjC.IsSupported, "needs macOS on Apple silicon");
        MainThread.Run(() => WakeTests.Stress(Start()));
    }
}
