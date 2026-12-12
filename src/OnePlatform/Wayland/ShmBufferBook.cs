namespace OnePlatform;

/// <summary>
/// Keeps track of the buffers a window shows from CPU pixels: which are free to draw into, which the compositor still holds, and which no
/// longer fit the window's size. It owns no memory itself; the buffers come from, and go back to, two callbacks, so the bookkeeping can be
/// tested without a compositor.
/// </summary>
/// <remarks>
/// The compositor reads an attached <c>wl_buffer</c> until it sends <c>release</c>, which for a window that draws only on change can be long
/// after the next picture was committed. Drawing into a buffer before then would show a torn picture, so a buffer is busy from attach to
/// release and is never handed out meanwhile. A window normally cycles through two or three buffers; one more is made only when all are busy.
/// Not thread-safe: used from the window's thread, where Wayland events are dispatched too.
/// </remarks>
internal sealed class ShmBufferBook<T>
    where T : class
{
    /// <summary>How many buffers are kept for reuse; extra ones made while all were busy are destroyed once released.</summary>
    public const int KeepCount = 3;

    private readonly Func<int, int, T> _create;
    private readonly Action<T> _destroy;
    private readonly List<Entry> _entries = [];

    /// <summary>Creates a book.</summary>
    /// <param name="create">Makes a buffer of a width and height in pixels.</param>
    /// <param name="destroy">Destroys a buffer that is no longer wanted and not held by the compositor.</param>
    public ShmBufferBook(Func<int, int, T> create, Action<T> destroy)
    {
        _create = create;
        _destroy = destroy;
    }

    /// <summary>How many buffers exist now, busy or not.</summary>
    public int Count => _entries.Count;

    /// <summary>How many of them the compositor holds.</summary>
    public int BusyCount
    {
        get
        {
            var n = 0;
            foreach (var e in _entries)
            {
                n += e.Busy ? 1 : 0;
            }

            return n;
        }
    }

    /// <summary>
    /// A buffer of exactly this size that nobody holds. Buffers of another size are dropped (those still held, as soon as they are
    /// released), so a resize does not leave old-size memory behind.
    /// </summary>
    public T Acquire(int width, int height)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (e.Width == width && e.Height == height)
            {
                continue;
            }

            e.Stale = true;
            if (!e.Busy)
            {
                _destroy(e.Buffer);
                _entries.RemoveAt(i);
            }
        }

        foreach (var e in _entries)
        {
            if (!e.Busy && !e.Stale)
            {
                return e.Buffer;
            }
        }

        var made = _create(width, height);
        _entries.Add(new Entry(made, width, height) { Behind = PixelRect.Full(width, height) });
        return made;
    }

    /// <summary>
    /// Plans the copy for a new picture drawn into <paramref name="buffer"/> (from <see cref="Acquire"/>) when only <paramref name="changed"/>
    /// differs from the previous picture. A buffer holds the picture it was last drawn with, which may be several pictures old, so it must
    /// also take what changed since: the book tracks, per buffer, the bounds of where it differs from the newest picture. Returns the area to
    /// copy into this buffer (its own lag joined with <paramref name="changed"/>); every other buffer's lag grows by <paramref name="changed"/>,
    /// and this one's is cleared. A new buffer starts out behind everywhere, so its first picture is whole.
    /// </summary>
    public PixelRect PlanCopy(T buffer, PixelRect changed)
    {
        var mine = Find(buffer);
        var area = mine.Behind.Union(changed);
        foreach (var e in _entries)
        {
            if (!ReferenceEquals(e, mine))
            {
                e.Behind = e.Behind.Union(changed);
            }
        }

        mine.Behind = default;
        return area;
    }

    /// <summary>Records that <paramref name="buffer"/> was attached and committed: the compositor may read it until it is released.</summary>
    public void Attached(T buffer) => Find(buffer).Busy = true;

    /// <summary>Records the compositor's <c>release</c>. A buffer that is stale or beyond <see cref="KeepCount"/> is destroyed now.</summary>
    public void Released(T buffer)
    {
        var i = IndexOf(buffer);
        if (i < 0)
        {
            return;
        }

        var e = _entries[i];
        e.Busy = false;
        if (e.Stale || _entries.Count > KeepCount)
        {
            _entries.RemoveAt(i);
            _destroy(e.Buffer);
        }
    }

    /// <summary>Whether the compositor holds <paramref name="buffer"/>.</summary>
    public bool IsBusy(T buffer) => Find(buffer).Busy;

    /// <summary>Destroys every buffer, as the window goes away (the compositor lets go of its buffers when the surface is destroyed).</summary>
    public void Clear()
    {
        foreach (var e in _entries)
        {
            _destroy(e.Buffer);
        }

        _entries.Clear();
    }

    private Entry Find(T buffer) => IndexOf(buffer) is var i and >= 0 ? _entries[i] : throw new ArgumentException("Not a buffer of this book.", nameof(buffer));

    private int IndexOf(T buffer)
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            if (ReferenceEquals(_entries[i].Buffer, buffer))
            {
                return i;
            }
        }

        return -1;
    }

    private sealed class Entry(T buffer, int width, int height)
    {
        public T Buffer { get; } = buffer;

        public int Width { get; } = width;

        public int Height { get; } = height;

        public bool Busy { get; set; }

        public bool Stale { get; set; }

        public PixelRect Behind { get; set; }
    }
}

/// <summary>One shared-memory <c>wl_buffer</c> of a window's pixels: a memfd mapped for writing, kept for the buffer's whole life.</summary>
internal sealed unsafe class ShmPixelBuffer
{
    private const uint Argb8888 = 0, Xrgb8888 = 1;
    private void* _map;
    private readonly nuint _size;

    private ShmPixelBuffer(WlObject buffer, void* map, nuint size, int width, int height)
    {
        Buffer = buffer;
        _map = map;
        _size = size;
        Width = width;
        Height = height;
    }

    /// <summary>The compositor's buffer object.</summary>
    public WlObject Buffer { get; }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>Row length in bytes; rows are not padded.</summary>
    public int Stride => Width * 4;

    /// <summary>Makes a buffer of <paramref name="width"/> × <paramref name="height"/> pixels, <c>wl_shm</c> format XRGB8888 (little endian: blue, green, red, unused), or ARGB8888 with premultiplied alpha when <paramref name="alpha"/> is set.</summary>
    /// <exception cref="PlatformException">The system would not give the shared memory.</exception>
    public static ShmPixelBuffer Create(WlObject shm, int width, int height, Action<ShmPixelBuffer> released, bool alpha = false)
    {
        var size = checked(width * height * 4);
        int fd;
        fixed (byte* n = "oneplatform-pixels\0"u8)
        {
            fd = Libc.MemfdCreate(n, 1 /* MFD_CLOEXEC */);
        }

        if (fd < 0)
        {
            throw new PlatformException("Could not allocate shared memory for the window's pixels.");
        }

        if (Libc.Ftruncate(fd, size) < 0)
        {
            _ = Libc.Close(fd);
            throw new PlatformException("Could not size shared memory for the window's pixels.");
        }

        var map = Libc.Mmap(null, (nuint)size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
        if (map == (void*)-1)
        {
            _ = Libc.Close(fd);
            throw new PlatformException("Could not map shared memory for the window's pixels.");
        }

        // The compositor maps the memory through its own copy of the descriptor; the pool object is not needed once the buffer exists.
        var pool = shm.Create(WlShm.Request.CreatePool, WlShmPool.Info, shm.Version, [0, (ulong)fd, (ulong)size]);
        var buffer = pool.Create(
            WlShmPool.Request.CreateBuffer, WlBuffer.Info, pool.Version, [0, 0, WlObject.Arg(width), WlObject.Arg(height), WlObject.Arg(width * 4), alpha ? Argb8888 : Xrgb8888]);
        pool.Destroy(WlShmPool.Request.Destroy);
        _ = Libc.Close(fd);

        var made = new ShmPixelBuffer(buffer, map, (nuint)size, width, height);
        buffer.Handler = (_, opcode, _) =>
        {
            if (opcode == WlBuffer.Event.Release)
            {
                released(made);
            }
        };
        return made;
    }

    /// <summary>The buffer's pixels, to write the next picture into. Valid until <see cref="Destroy"/>.</summary>
    public Span<byte> Pixels => new(_map, (int)_size);

    /// <summary>Tells the compositor the buffer is gone and unmaps it.</summary>
    public void Destroy()
    {
        if (_map == null)
        {
            return;
        }

        Buffer.Destroy(WlBuffer.Request.Destroy);
        _ = Libc.Munmap(_map, _size);
        _map = null;
    }
}
