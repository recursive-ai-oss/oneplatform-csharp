namespace OnePlatform;

/// <summary>
/// A self-pipe a blocked <c>poll</c> can watch beside the display connection, so another thread can end the wait. Writes coalesce:
/// while a wake is pending, further wakes cost one atomic exchange and no system call.
/// </summary>
internal sealed unsafe class WakePipe : IDisposable
{
    private readonly object _gate = new();
    private int _read = -1, _write = -1;
    private int _pending;

    public WakePipe()
    {
        var fds = stackalloc int[2];
        if (Libc.Pipe2(fds, Libc.O_NONBLOCK | Libc.O_CLOEXEC) != 0)
        {
            throw new PlatformException("Could not create the wake-up pipe.");
        }

        _read = fds[0];
        _write = fds[1];
    }

    /// <summary>The descriptor to poll for <see cref="Libc.POLLIN"/>.</summary>
    public int ReadFd => _read;

    /// <summary>Makes a poll on <see cref="ReadFd"/> return. Any thread.</summary>
    public void Signal()
    {
        if (Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_write >= 0)
            {
                byte b = 1;
                // A full pipe already means "woken"; a failed write is not an error.
                _ = Libc.Write(_write, &b, 1);
            }
        }
    }

    /// <summary>Clears the pending state. Call on the loop thread after waking, before reading the work the wake announced.</summary>
    public void Drain()
    {
        if (Volatile.Read(ref _pending) == 0)
        {
            return;
        }

        // Clear the flag first: a wake that arrives after this writes a new byte and the next wait returns, never a lost wake.
        Volatile.Write(ref _pending, 0);
        var buffer = stackalloc byte[64];
        while (Libc.Read(_read, buffer, 64) == 64)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_write >= 0)
            {
                _ = Libc.Close(_write);
                _write = -1;
            }

            if (_read >= 0)
            {
                _ = Libc.Close(_read);
                _read = -1;
            }
        }
    }
}
