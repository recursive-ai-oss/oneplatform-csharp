using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

/// <summary>
/// <see cref="PlatformApp.Wake"/> from another thread ends a blocking <see cref="PlatformApp.PumpEvents"/> wait promptly on each
/// backend, wakes that arrive early are not lost, and a burst of wakes costs one early return, not a busy loop.
/// </summary>
public sealed class WakeTests : IClassFixture<XvfbFixture>, IClassFixture<NestedKwinFixture>
{
    // A woken wait has to come back within this; it is about 100 times what the wake itself takes, to survive a loaded machine.
    private static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(1000);

    private readonly XvfbFixture _xvfb;
    private readonly NestedKwinFixture _kwin;

    public WakeTests(XvfbFixture xvfb, NestedKwinFixture kwin)
    {
        _xvfb = xvfb;
        _kwin = kwin;
    }

    [Fact]
    public void HeadlessWakeEndsALongWait()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Check(app);
    }

    [Fact]
    public void AnIdleWaitUsesNoCpu()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads the Linux per-thread CPU clock");
        // The claim is about the waiting thread, so this reads that thread's own CPU clock: other threads (GC, finalizers, other
        // tests) cannot add to it. ONEPLATFORM_TEST_IDLE_SECONDS lengthens the run.
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_IDLE_SECONDS"), out var n) ? n : 3;
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var before = ThreadCpu.Now();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            app.PumpEvents(1000);
        }

        var used = ThreadCpu.Now() - before;
        Console.WriteLine($"[idle] {seconds} s of waiting used {used.TotalMilliseconds:F2} ms of this thread's CPU");
        // A polling loop would use tens of milliseconds a second; a sleeping one uses microseconds. 1 ms per second leaves room for a
        // loaded machine slowing the few instructions the loop does run.
        Assert.True(used < TimeSpan.FromMilliseconds(5 + seconds), $"idle wait used {used.TotalMilliseconds:F2} ms of thread CPU");
    }

    [Fact]
    public void X11WakeEndsALongWait()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        app.CreateWindow(new WindowOptions { Title = "wake", Width = 200, Height = 120 });
        Check(app);
    }

    [Fact]
    public void WaylandWakeEndsALongWait()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        using var app = _kwin.Connect();
        app.CreateWindow(new WindowOptions { Title = "wake", Width = 200, Height = 120 });
        Check(app);
    }

    private static void Check(PlatformApp app)
    {
        Settle(app);

        // 1. A wake from another thread ends a 10 s wait.
        var elapsed = TimedPump(app, 10_000, afterMilliseconds: 200);
        Assert.True(elapsed < TimeSpan.FromMilliseconds(200) + Bound, $"woken wait took {elapsed.TotalMilliseconds:F0} ms");
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(150), $"the wait ended before the wake: {elapsed.TotalMilliseconds:F0} ms");
        Console.WriteLine($"[wake] {app.Backend}: 10 s wait ended {elapsed.TotalMilliseconds - 200:F1} ms after the wake");

        // 2. A wake that came before the wait makes the next wait return at once.
        Settle(app);
        app.Wake();
        var early = TimedPump(app, 10_000, afterMilliseconds: -1);
        Assert.True(early < Bound, $"an early wake was lost: {early.TotalMilliseconds:F0} ms");

        // 3. Many concurrent wakes coalesce: the first wait returns, the next one waits out its timeout (nothing left over).
        Settle(app);
        var threads = new Thread[8];
        for (var i = 0; i < threads.Length; i++)
        {
            threads[i] = new Thread(() =>
            {
                for (var n = 0; n < 20_000; n++)
                {
                    app.Wake();
                }
            });
            threads[i].Start();
        }

        foreach (var t in threads)
        {
            t.Join();
        }

        var burst = TimedPump(app, 10_000, afterMilliseconds: -1);
        Assert.True(burst < Bound, $"burst wake lost: {burst.TotalMilliseconds:F0} ms");
        var quiet = TimedPump(app, 300, afterMilliseconds: -1);
        Assert.True(quiet >= TimeSpan.FromMilliseconds(250), $"leftover wakes caused an early return after {quiet.TotalMilliseconds:F0} ms");
        Console.WriteLine($"[wake] {app.Backend}: 160000 wakes from 8 threads: one early return in {burst.TotalMilliseconds:F1} ms, then a quiet {quiet.TotalMilliseconds:F0} ms wait");
    }

    // Drains whatever the window system had queued at start-up, so a following wait is a quiet one.
    private static void Settle(PlatformApp app)
    {
        for (var i = 0; i < 100; i++)
        {
            var sw = Stopwatch.StartNew();
            app.PumpEvents(60);
            while (app.TryGetEvent(out _))
            {
            }

            if (sw.ElapsedMilliseconds >= 55)
            {
                return;
            }
        }
    }

    private static TimeSpan TimedPump(PlatformApp app, int timeoutMilliseconds, int afterMilliseconds)
    {
        Thread? waker = null;
        if (afterMilliseconds >= 0)
        {
            waker = new Thread(() =>
            {
                Thread.Sleep(afterMilliseconds);
                app.Wake();
            });
            waker.Start();
        }

        var sw = Stopwatch.StartNew();
        app.PumpEvents(timeoutMilliseconds);
        var elapsed = sw.Elapsed;
        waker?.Join();
        return elapsed;
    }
}

internal static unsafe partial class ThreadCpu
{
    private const int ClockThreadCpuTimeId = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int ClockGetTime(int clock, TimeSpec* time);

    /// <summary>The calling thread's CPU time so far.</summary>
    public static TimeSpan Now()
    {
        TimeSpec t;
        if (ClockGetTime(ClockThreadCpuTimeId, &t) != 0)
        {
            throw new InvalidOperationException("clock_gettime failed");
        }

        return TimeSpan.FromTicks(t.Seconds * TimeSpan.TicksPerSecond + t.Nanoseconds / 100);
    }
}
