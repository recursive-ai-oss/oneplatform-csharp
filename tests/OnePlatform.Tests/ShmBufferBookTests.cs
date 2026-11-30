namespace OnePlatform.Tests;

/// <summary>The bookkeeping behind CPU pixel presentation on Wayland: which buffers may be drawn into, which the compositor holds.</summary>
public sealed class ShmBufferBookTests
{
    private sealed class Fake(int id, int w, int h)
    {
        public int Id { get; } = id;
        public int W { get; } = w;
        public int H { get; } = h;
    }

    private sealed class Rig
    {
        public readonly List<Fake> Made = [];
        public readonly List<Fake> Destroyed = [];
        public readonly ShmBufferBook<Fake> Book;

        public Rig() => Book = new ShmBufferBook<Fake>(
            (w, h) =>
            {
                var f = new Fake(Made.Count, w, h);
                Made.Add(f);
                return f;
            },
            Destroyed.Add);
    }

    [Fact]
    public void ABufferTheCompositorHoldsIsNotHandedOutAgain()
    {
        var r = new Rig();
        var a = r.Book.Acquire(100, 50);
        r.Book.Attached(a);
        var b = r.Book.Acquire(100, 50);

        Assert.NotSame(a, b);
        Assert.True(r.Book.IsBusy(a));
        Assert.Equal(2, r.Made.Count);
    }

    [Fact]
    public void AReleasedBufferIsReusedSoSteadyDrawingMakesNoNewOnes()
    {
        var r = new Rig();
        var a = r.Book.Acquire(100, 50);
        r.Book.Attached(a);
        for (var i = 0; i < 50; i++)
        {
            var next = r.Book.Acquire(100, 50);
            r.Book.Attached(next);
            r.Book.Released(a); // the compositor lets go of the old one once the new one is shown
            a = next;
        }

        Assert.Equal(2, r.Made.Count);
        Assert.Empty(r.Destroyed);
        Assert.Equal(1, r.Book.BusyCount);
    }

    [Fact]
    public void APictureReplacedBeforeItWasCommittedReusesItsBuffer()
    {
        var r = new Rig();
        var a = r.Book.Acquire(64, 64);
        var b = r.Book.Acquire(64, 64);

        Assert.Same(a, b);
        Assert.Single(r.Made);
    }

    [Fact]
    public void AResizeDropsFreeBuffersAtOnceAndHeldOnesWhenReleased()
    {
        var r = new Rig();
        var a = r.Book.Acquire(100, 50);
        r.Book.Attached(a);
        var b = r.Book.Acquire(100, 50);
        r.Book.Attached(b);
        r.Book.Released(a);

        var c = r.Book.Acquire(200, 80);
        Assert.Equal((200, 80), (c.W, c.H));
        Assert.Contains(a, r.Destroyed); // free and stale: gone now
        Assert.DoesNotContain(b, r.Destroyed); // still read by the compositor

        r.Book.Released(b);
        Assert.Contains(b, r.Destroyed);
        Assert.Equal(1, r.Book.Count);
    }

    [Fact]
    public void AnExtraBufferMadeWhileAllWereBusyIsDestroyedOnceReleased()
    {
        var r = new Rig();
        var held = new List<Fake>();
        for (var i = 0; i < ShmBufferBook<Fake>.KeepCount + 1; i++)
        {
            var f = r.Book.Acquire(10, 10);
            r.Book.Attached(f);
            held.Add(f);
        }

        Assert.Equal(ShmBufferBook<Fake>.KeepCount + 1, r.Book.Count);
        r.Book.Released(held[0]);
        Assert.Single(r.Destroyed);
        Assert.Equal(ShmBufferBook<Fake>.KeepCount, r.Book.Count);
        r.Book.Released(held[1]);
        Assert.Single(r.Destroyed); // back at the kept count: the rest stay for reuse
    }

    [Fact]
    public void ClearDestroysEverythingAndALateReleaseIsIgnored()
    {
        var r = new Rig();
        var a = r.Book.Acquire(10, 10);
        r.Book.Attached(a);
        r.Book.Clear();
        r.Book.Released(a);

        Assert.Equal(0, r.Book.Count);
        Assert.Single(r.Destroyed);
    }
}
