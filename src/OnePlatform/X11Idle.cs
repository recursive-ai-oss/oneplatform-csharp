using System.Runtime.InteropServices;

namespace OnePlatform;

// Idle time on X11 from the MIT-SCREEN-SAVER extension (XScreenSaverQueryInfo). The query runs on a connection of its own, used from one
// thread at a time under a lock, so it never meets the window loop's connection.
internal sealed unsafe partial class X11IdleSource : LinuxIdleSource
{
    private const string LibXss = "libXss.so.1";

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenSaverInfo
    {
        public nuint Window;
        public int State;
        public int Kind;
        public nuint TilOrSince;
        public nuint Idle;
        public nuint EventMask;
    }

    [LibraryImport(LibXss, EntryPoint = "XScreenSaverQueryExtension")]
    private static partial int QueryExtension(nint display, int* eventBase, int* errorBase);

    [LibraryImport(LibXss, EntryPoint = "XScreenSaverQueryInfo")]
    private static partial int QueryInfo(nint display, nuint drawable, ScreenSaverInfo* info);

    private readonly object _gate = new();
    private nint _display;
    private nuint _root;
    private bool _checked, _available;
    private Timer? _timer;
    private Action<bool>? _changed;
    private TimeSpan _threshold;
    private bool _idle;

    public override bool Available
    {
        get
        {
            lock (_gate)
            {
                Open();
                return _available;
            }
        }
    }

    // Opens the query connection once; any failure (no library, no extension, no display) leaves the source unavailable.
    private void Open()
    {
        if (_checked)
        {
            return;
        }

        _checked = true;
        try
        {
            using var connections = Xlib.Connections.EnterScope();
            _display = Xlib.OpenDisplay(null);
            if (_display == 0)
            {
                return;
            }

            int ev, err;
            if (QueryExtension(_display, &ev, &err) == 0)
            {
                return;
            }

            _root = Xlib.RootWindow(_display, 0);
            _available = true;
        }
        catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
        {
            _available = false;
        }
    }

    public override TimeSpan? IdleTime
    {
        get
        {
            lock (_gate)
            {
                return Query();
            }
        }
    }

    // Milliseconds since the last input, from the extension. Callers hold the lock.
    private TimeSpan? Query()
    {
        Open();
        if (!_available)
        {
            return null;
        }

        ScreenSaverInfo info = default;
        return QueryInfo(_display, _root, &info) == 0 ? null : TimeSpan.FromMilliseconds(info.Idle);
    }

    public override void Watch(TimeSpan? threshold, Action<bool> changed)
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _idle = false;
            if (threshold is not { } t || !Available)
            {
                return;
            }

            _threshold = t;
            _changed = changed;
            // The extension reports no event for crossing a threshold, so a poll once a second stands in; it runs only while idle detection is on.
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void Poll()
    {
        Action<bool>? changed;
        bool idle;
        lock (_gate)
        {
            if (_timer is null || Query() is not { } time)
            {
                return;
            }

            idle = time >= _threshold;
            if (idle == _idle)
            {
                return;
            }

            _idle = idle;
            changed = _changed;
        }

        changed?.Invoke(idle);
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            if (_display != 0)
            {
                Xlib.CloseDisplay(_display);
                _display = 0;
            }
        }
    }
}
