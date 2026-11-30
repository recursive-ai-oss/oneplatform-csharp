using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

/// <summary>
/// A just-enough EWMH window manager for tests: it maps windows, honours configure requests, and maximizes on the
/// <c>_NET_WM_STATE</c> request by writing the state property and filling the screen, restoring the old rectangle when the state is removed.
/// Xvfb has no window manager of its own, so without this the maximized state could not be tested.
/// </summary>
internal sealed unsafe partial class FakeWindowManager : IDisposable
{
    private const int MapRequest = 20, ConfigureRequest = 23, ClientMessage = 33;

    private readonly nint _display;
    private readonly nuint _root;
    private readonly nuint _state, _maxH, _maxV, _changeState, _activeWindow, _above;
    private readonly Thread _thread;
    private readonly Dictionary<nuint, (int X, int Y, uint W, uint H)> _saved = [];
    private volatile bool _stop;

    /// <summary>Every <c>_NET_ACTIVE_WINDOW</c> request the clients sent: the window, the source indication and the timestamp.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<(nuint Window, long Source, ulong Time)> ActiveRequests { get; } = new();

    public FakeWindowManager(string display)
    {
        var name = System.Text.Encoding.ASCII.GetBytes(display + "\0");
        fixed (byte* p = name)
        {
            _display = Xlib.OpenDisplay(p);
        }

        if (_display == 0)
        {
            throw new InvalidOperationException("The window manager could not open " + display);
        }

        _root = Xlib.RootWindow(_display, Xlib.DefaultScreen(_display));
        _state = Atom("_NET_WM_STATE");
        _maxH = Atom("_NET_WM_STATE_MAXIMIZED_HORZ");
        _maxV = Atom("_NET_WM_STATE_MAXIMIZED_VERT");
        _changeState = Atom("WM_CHANGE_STATE");
        _activeWindow = Atom("_NET_ACTIVE_WINDOW");
        _above = Atom("_NET_WM_STATE_ABOVE");

        // Only one client may select SubstructureRedirect on the root, which is what makes it the window manager.
        Xlib.SelectInput(_display, _root, (nint)(Xlib.SubstructureRedirectMask | Xlib.SubstructureNotifyMask));
        var check = Atom("_NET_SUPPORTING_WM_CHECK");
        var self = _root;
        Xlib.ChangeProperty(_display, _root, check, 33 /* XA_WINDOW */, 32, Xlib.PropModeReplace, (byte*)&self, 1);
        Xlib.Flush(_display);
        _thread = new Thread(Loop) { IsBackground = true, Name = "fake-wm" };
        _thread.Start();
    }

    [LibraryImport("libX11.so.6", EntryPoint = "XPending")]
    private static partial int Pending(nint display);

    [LibraryImport("libX11.so.6", EntryPoint = "XGetGeometry")]
    private static partial int GetGeometry(nint display, nuint drawable, nuint* root, int* x, int* y, uint* width, uint* height, uint* border, uint* depth);

    private nuint Atom(string name)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return Xlib.InternAtom(_display, p, 0);
        }
    }

    private void Loop()
    {
        Xlib.XEvent e;
        while (!_stop)
        {
            lock (_manual)
            {
                while (_manual.TryDequeue(out var m))
                {
                    SetAbove(m.Window, m.On);
                }
            }

            Xlib.Flush(_display);
            if (Pending(_display) == 0)
            {
                Thread.Sleep(2);
                continue;
            }

            Xlib.NextEvent(_display, &e);
            switch (e.Type)
            {
                case MapRequest:
                {
                    var window = Xlib.At<nuint>(&e, 40);
                    if (IsMaximized(window))
                    {
                        Maximize(window);
                    }

                    Xlib.MapWindow(_display, window);
                    break;
                }

                case ConfigureRequest:
                {
                    var window = Xlib.At<nuint>(&e, 40);
                    var mask = Xlib.At<nuint>(&e, 88);
                    int x = Xlib.At<int>(&e, 48), y = Xlib.At<int>(&e, 52);
                    uint w = (uint)Xlib.At<int>(&e, 56), h = (uint)Xlib.At<int>(&e, 60);
                    var move = (mask & 3) != 0;
                    var size = (mask & 12) != 0;
                    if (move && size)
                    {
                        Xlib.MoveResizeWindow(_display, window, x, y, w, h);
                    }
                    else if (move)
                    {
                        Xlib.MoveWindow(_display, window, x, y);
                    }
                    else if (size)
                    {
                        Xlib.ResizeWindow(_display, window, w, h);
                    }

                    break;
                }

                case ClientMessage when Xlib.At<nuint>(&e, 40) == _changeState:
                    // ICCCM 4.1.4: a client asks to be iconified with WM_CHANGE_STATE(IconicState); the manager unmaps the window.
                    if (Xlib.At<nint>(&e, 56) == 3)
                    {
                        Xlib.UnmapWindow(_display, Xlib.At<nuint>(&e, 32));
                    }

                    break;

                case ClientMessage when Xlib.At<nuint>(&e, 40) == _activeWindow:
                {
                    var window = Xlib.At<nuint>(&e, 32);
                    ActiveRequests.Enqueue((window, Xlib.At<nint>(&e, 56), Xlib.At<nuint>(&e, 64)));
                    Xlib.RaiseWindow(_display, window);
                    Xlib.SetInputFocus(_display, window, 2, 0);
                    break;
                }

                case ClientMessage when Xlib.At<nuint>(&e, 40) == _state:
                {
                    var window = Xlib.At<nuint>(&e, 32);
                    var action = Xlib.At<nint>(&e, 56);
                    if (Xlib.At<nuint>(&e, 64) == _above || Xlib.At<nuint>(&e, 72) == _above)
                    {
                        // EWMH: action 0 removes the state, 1 adds it, 2 toggles; the manager keeps the property current.
                        SetAbove(window, action == 2 ? !HasAbove(window) : action == 1);
                        break;
                    }

                    var asks = Xlib.At<nuint>(&e, 64) == _maxH || Xlib.At<nuint>(&e, 72) == _maxV;
                    if (asks && action == 1)
                    {
                        Maximize(window);
                    }
                    else if (asks && action == 0)
                    {
                        Unmaximize(window);
                    }

                    break;
                }
            }

            Xlib.Flush(_display);
        }
    }

    /// <summary>Every <c>_NET_WM_STATE_ABOVE</c> request seen, as the requested action.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<long> AboveRequests { get; } = new();

    /// <summary>Changes the state as the manager itself would (a window menu the person used), without any client asking.</summary>
    public void SetAboveFromManager(nuint window, bool on)
    {
        lock (_manual)
        {
            _manual.Enqueue((window, on));
        }
    }

    private readonly Queue<(nuint Window, bool On)> _manual = new();

    private bool HasAbove(nuint window)
    {
        nuint type, count, after;
        int format;
        byte* data;
        var found = false;
        if (Xlib.GetWindowProperty(_display, window, _state, 0, 32, 0, 4, &type, &format, &count, &after, &data) == 0 && data != null)
        {
            for (nuint i = 0; i < count; i++)
            {
                found |= ((nuint*)data)[i] == _above;
            }

            Xlib.Free(data);
        }

        return found;
    }

    private void SetAbove(nuint window, bool on)
    {
        AboveRequests.Enqueue(on ? 1 : 0);
        var atoms = new List<nuint>();
        nuint type, count, after;
        int format;
        byte* data;
        if (Xlib.GetWindowProperty(_display, window, _state, 0, 32, 0, 4, &type, &format, &count, &after, &data) == 0 && data != null)
        {
            for (nuint i = 0; i < count; i++)
            {
                if (((nuint*)data)[i] != _above)
                {
                    atoms.Add(((nuint*)data)[i]);
                }
            }

            Xlib.Free(data);
        }

        if (on)
        {
            atoms.Add(_above);
        }

        var array = atoms.ToArray();
        fixed (nuint* p = array)
        {
            Xlib.ChangeProperty(_display, window, _state, 4, 32, Xlib.PropModeReplace, (byte*)p, array.Length);
        }
    }

    private bool IsMaximized(nuint window)
    {
        nuint type, count, after;
        int format;
        byte* data;
        var found = false;
        if (Xlib.GetWindowProperty(_display, window, _state, 0, 32, 0, 4, &type, &format, &count, &after, &data) == 0 && data != null)
        {
            for (nuint i = 0; i < count; i++)
            {
                found |= ((nuint*)data)[i] == _maxH;
            }

            Xlib.Free(data);
        }

        return found;
    }

    private void Maximize(nuint window)
    {
        nuint root;
        int x, y;
        uint w, h, border, depth;
        if (GetGeometry(_display, window, &root, &x, &y, &w, &h, &border, &depth) != 0 && !_saved.ContainsKey(window))
        {
            _saved[window] = (x, y, w, h);
        }

        var atoms = stackalloc nuint[2] { _maxH, _maxV };
        Xlib.ChangeProperty(_display, window, _state, 4, 32, Xlib.PropModeReplace, (byte*)atoms, 2);
        Xlib.MoveResizeWindow(_display, window, 0, 0, (uint)Xlib.DisplayWidth(_display, 0), (uint)Xlib.DisplayHeight(_display, 0));
    }

    private void Unmaximize(nuint window)
    {
        Xlib.DeleteProperty(_display, window, _state);
        if (_saved.Remove(window, out var old))
        {
            Xlib.MoveResizeWindow(_display, window, old.X, old.Y, old.W, old.H);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
        // A real window manager's property goes away with its window; leaving it would make later tests on this server think one is running.
        Xlib.DeleteProperty(_display, _root, Atom("_NET_SUPPORTING_WM_CHECK"));
        Xlib.Flush(_display);
        Xlib.CloseDisplay(_display);
    }
}
