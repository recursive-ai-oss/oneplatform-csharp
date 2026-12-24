namespace OnePlatform.Tests;

/// <summary>
/// The wake pipe under the X11 and Wayland pumps: a wake skipped because one is already pending must still be seen by the drain that is
/// consuming that one. A lost wake shows as a poll that times out with work published.
/// </summary>
public sealed unsafe class WakePipeTests
{
    [Fact]
    public void AWakeThatRacesADrainIsNeverLost()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the wake pipe is Linux's");
        using var pipe = new WakePipe();
        const int Rounds = 200_000;
        var round = 0;
        var work = 0;
        var stop = false;
        // Spinning hand-offs: anything that blocks wakes the two threads too far apart to race.
        var worker = new Thread(() =>
        {
            for (var i = 1; i <= Rounds; i++)
            {
                while (Volatile.Read(ref round) < i)
                {
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }
                }

                Thread.SpinWait(i % 97);
                Volatile.Write(ref work, i); // no full fence of the caller's own
                pipe.Signal();
                while (Volatile.Read(ref round) == i && !Volatile.Read(ref stop))
                {
                }
            }
        })
        { IsBackground = true };
        worker.Start();

        var lost = 0;
        var fd = new Libc.PollFd { Fd = pipe.ReadFd, Events = Libc.POLLIN };
        for (var i = 1; i <= Rounds && lost == 0; i++)
        {
            pipe.Signal(); // a wake is pending, so the worker's takes the short path
            _ = Volatile.Read(ref work);
            Volatile.Write(ref round, i);
            Thread.SpinWait(i % 89);
            pipe.Drain();
            if (Volatile.Read(ref work) != i && Libc.Poll(&fd, 1, 500) == 0)
            {
                lost = i;
            }

            while (Volatile.Read(ref work) != i)
            {
            }

            pipe.Drain();
        }

        Volatile.Write(ref stop, true);
        worker.Join();
        Assert.True(lost == 0, $"a wake was lost in round {lost}");
    }
}
