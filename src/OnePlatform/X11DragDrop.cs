using System.Text;
using System.Threading.Tasks;

namespace OnePlatform;

// Drag and drop on X11 through the XDND protocol, version 5 (freedesktop.org XDND specification): a window that accepts drops sets
// XdndAware and answers XdndEnter, XdndPosition, XdndLeave and XdndDrop with XdndStatus and XdndFinished; the data moves through the
// XdndSelection selection like any ICCCM selection. A drag the app starts owns XdndSelection, grabs the pointer, finds the XdndAware window
// under it and sends it the same messages.
internal sealed unsafe partial class X11Backend
{
    private const int XdndVersion = 5;
    private const int DndTimeoutMilliseconds = 10_000;

    private nuint _xdndAware, _xdndEnter, _xdndPosition, _xdndStatus, _xdndLeave, _xdndDrop, _xdndFinished, _xdndSelection, _xdndTypeList, _xdndActionList,
        _xdndActionCopy, _xdndActionMove, _xdndActionLink;
    private bool _xdndAtoms;
    private bool _pointerHeld;
    private DndIn? _dndIn;
    private DndOut? _dndOut;
    private readonly Dictionary<nuint, TaskCompletionSource<byte[]>> _dndReads = [];
    private int _dndReadCounter;
    private volatile bool _dndTimedOut;

    private void InternDndAtoms()
    {
        if (_xdndAtoms)
        {
            return;
        }

        _xdndAtoms = true;
        _xdndAware = Atom("XdndAware");
        _xdndEnter = Atom("XdndEnter");
        _xdndPosition = Atom("XdndPosition");
        _xdndStatus = Atom("XdndStatus");
        _xdndLeave = Atom("XdndLeave");
        _xdndDrop = Atom("XdndDrop");
        _xdndFinished = Atom("XdndFinished");
        _xdndSelection = Atom("XdndSelection");
        _xdndTypeList = Atom("XdndTypeList");
        _xdndActionList = Atom("XdndActionList");
        _xdndActionCopy = Atom("XdndActionCopy");
        _xdndActionMove = Atom("XdndActionMove");
        _xdndActionLink = Atom("XdndActionLink");
    }

    private DragActions ActionOf(nuint atom) =>
        atom == _xdndActionCopy ? DragActions.Copy : atom == _xdndActionMove ? DragActions.Move : atom == _xdndActionLink ? DragActions.Link : DragActions.None;

    private nuint AtomOf(DragActions action) =>
        action == DragActions.Copy ? _xdndActionCopy : action == DragActions.Move ? _xdndActionMove : action == DragActions.Link ? _xdndActionLink : 0;

    /// <summary>Marks a window as a drop target (XdndAware, XDND 5) or takes the mark away.</summary>
    internal void SetDropTarget(nuint window, bool accept)
    {
        InternDndAtoms();
        if (accept)
        {
            var version = (nint)XdndVersion;
            Xlib.ChangeProperty(_display, window, _xdndAware, 4, 32, Xlib.PropModeReplace, (byte*)&version, 1);
        }
        else
        {
            Xlib.DeleteProperty(_display, window, _xdndAware);
        }

        Xlib.Flush(_display);
    }

    // Sends an XDND client message: five 32-bit values, here as longs, as Xlib lays them out on 64-bit Linux.
    private void SendDnd(nuint to, nuint type, nuint from, nint d1, nint d2, nint d3, nint d4)
    {
        Xlib.XEvent ev = default;
        ev.Type = Xlib.ClientMessage;
        *(int*)((byte*)&ev + 16) = 1;
        *(nint*)((byte*)&ev + 24) = _display;
        *(nuint*)((byte*)&ev + 32) = to;
        *(nuint*)((byte*)&ev + 40) = type;
        *(int*)((byte*)&ev + 48) = 32;
        *(nint*)((byte*)&ev + 56) = (nint)from;
        *(nint*)((byte*)&ev + 64) = d1;
        *(nint*)((byte*)&ev + 72) = d2;
        *(nint*)((byte*)&ev + 80) = d3;
        *(nint*)((byte*)&ev + 88) = d4;
        Xlib.SendEvent(_display, to, 0, 0, &ev);
        Xlib.Flush(_display);
    }

    /// <summary>Returns true when the event belonged to drag and drop and nothing else should see it.</summary>
    private bool HandleDnd(Xlib.XEvent* e)
    {
        if (!_xdndAtoms)
        {
            return false;
        }

        switch (e->Type)
        {
            case Xlib.ClientMessage:
                var type = Xlib.At<nuint>(e, 40);
                if (type == _xdndEnter)
                {
                    OnDndEnter(e);
                }
                else if (type == _xdndPosition)
                {
                    OnDndPosition(e);
                }
                else if (type == _xdndLeave)
                {
                    OnDndLeave(e);
                }
                else if (type == _xdndDrop)
                {
                    OnDndDrop(e);
                }
                else if (type == _xdndStatus)
                {
                    OnDndStatus(e);
                }
                else if (type == _xdndFinished)
                {
                    OnDndFinished(e);
                }
                else
                {
                    return false;
                }

                return true;
            case Xlib.SelectionNotify when _dndReads.Count > 0 && _windows.ContainsKey(Xlib.At<nuint>(e, 32)) && Xlib.At<nuint>(e, 40) == _xdndSelection:
                OnDndSelectionNotify(e);
                return true;
            case Xlib.SelectionRequest when _dndOut is not null && Xlib.At<nuint>(e, 48) == _xdndSelection:
                AnswerDndRequest(e);
                return true;
            case Xlib.ButtonPress or Xlib.ButtonRelease when Xlib.At<uint>(e, 84) < 4:
                _pointerHeld = e->Type == Xlib.ButtonPress;
                return _dndOut is not null && OnDndOutButton(e);
            case Xlib.MotionNotify when _dndOut is not null:
                OnDndOutMotion(Xlib.At<int>(e, 72), Xlib.At<int>(e, 76), Xlib.At<nuint>(e, 56));
                return true;
            case Xlib.KeyPress when _dndOut is not null && XkbKeyboard.KeyFor(Xlib.At<uint>(e, 84)) == Key.Escape:
                EndDndOut(DragActions.None, sendLeave: true);
                return true;
            default:
                return false;
        }
    }

    // ---- the app accepts drops ----

    private sealed class DndIn
    {
        public required X11Window Window;
        public nuint Source;
        public int Version;
        public List<nuint> Types = [];
        public List<string> Names = [];
        public DragActions Allowed;
        public nuint Time;
        public int RootX, RootY;
        public bool Dropped, Entered;
        public DragActions Sent = DragActions.None;
        public bool SentOnce;
        public XdndSource? Offer;
        public DragOffer? Raised;
    }

    private void OnDndEnter(Xlib.XEvent* e)
    {
        EndDndIn(leave: true);
        if (!_windows.TryGetValue(Xlib.At<nuint>(e, 32), out var w) || !w.AcceptDrops)
        {
            return;
        }

        var source = (nuint)Xlib.At<nint>(e, 56);
        var flags = Xlib.At<nint>(e, 64);
        var version = (int)((flags >> 24) & 0xFF);
        if (version < 3 || version > 255)
        {
            return;
        }

        var types = new List<nuint>();
        if ((flags & 1) != 0)
        {
            types.AddRange(ReadAtomList(source, _xdndTypeList, 128));
        }
        else
        {
            for (var i = 0; i < 3; i++)
            {
                var t = (nuint)Xlib.At<nint>(e, 72 + (8 * i));
                if (t != 0)
                {
                    types.Add(t);
                }
            }
        }

        var names = new List<string>();
        var known = new List<nuint>();
        foreach (var t in types)
        {
            if (AtomName(t) is { } name && name.Contains('/'))
            {
                names.Add(name);
                known.Add(t);
            }
        }

        // The ICCCM text targets stand in for text/plain when a source offers no MIME name for it.
        foreach (var t in types)
        {
            if (AtomName(t) is "UTF8_STRING" && !System.Linq.Enumerable.Any(names, n => DragUri.BaseType(n) == DragFormats.Text))
            {
                names.Add("text/plain;charset=utf-8");
                known.Add(t);
            }
        }

        var allowed = DragActions.None;
        foreach (var a in ReadAtomList(source, _xdndActionList, 16))
        {
            allowed |= ActionOf(a);
        }

        if (allowed == DragActions.None)
        {
            allowed = DragActions.Copy | DragActions.Move | DragActions.Link;
        }

        var inbound = new DndIn { Window = w, Source = source, Version = Math.Min(version, XdndVersion), Types = known, Names = names, Allowed = allowed };
        _dndIn = inbound;
        inbound.Offer = new XdndSource(this, inbound);
        // XdndEnter carries no position: the enter event goes out with the first XdndPosition, which does.
        inbound.Raised = new DragOffer(w.Id, names, allowed, inbound.Offer);
    }

    private void OnDndPosition(Xlib.XEvent* e)
    {
        if (_dndIn is not { } d || (nuint)Xlib.At<nint>(e, 56) != d.Source || d.Dropped)
        {
            return;
        }

        var packed = Xlib.At<nint>(e, 72);
        d.RootX = (int)((packed >> 16) & 0xFFFF);
        d.RootY = (int)(packed & 0xFFFF);
        d.Time = (nuint)Xlib.At<nint>(e, 80);
        int x, y;
        nuint child;
        _ = Xlib.TranslateCoordinates(_display, _root, d.Window.Handle, d.RootX, d.RootY, &x, &y, &child);
        if (d.Entered)
        {
            d.Window.RaiseDragOver(x, y, KeyModifiers.None);
        }
        else
        {
            d.Entered = true;
            d.Window.RaiseDragEnter(d.Raised!, x, y, KeyModifiers.None);
        }

        // Answer now with what the app last said; a later Accept sends a fresh status for the same point.
        SendDndStatus(d, d.Raised!.Accepted);
    }

    private void SendDndStatus(DndIn d, DragActions accepted)
    {
        d.Sent = accepted;
        d.SentOnce = true;
        var accept = accepted == DragActions.None ? 0 : 1;
        SendDnd(d.Source, _xdndStatus, d.Window.Handle, accept, 0, 0, (nint)AtomOf(accepted));
    }

    private void OnDndLeave(Xlib.XEvent* e)
    {
        if (_dndIn is { } d && (nuint)Xlib.At<nint>(e, 56) == d.Source && !d.Dropped)
        {
            EndDndIn(leave: true);
        }
    }

    private void OnDndDrop(Xlib.XEvent* e)
    {
        if (_dndIn is not { } d || (nuint)Xlib.At<nint>(e, 56) != d.Source || d.Dropped)
        {
            return;
        }

        d.Dropped = true;
        d.Time = d.Version >= 1 ? (nuint)Xlib.At<nint>(e, 72) : 0;
        int x, y;
        nuint child;
        _ = Xlib.TranslateCoordinates(_display, _root, d.Window.Handle, d.RootX, d.RootY, &x, &y, &child);
        d.Window.RaiseDrop(x, y, KeyModifiers.None);
    }

    private void EndDndIn(bool leave)
    {
        if (_dndIn is { } d)
        {
            _dndIn = null;
            if (leave && !d.Dropped)
            {
                d.Window.RaiseDragLeave();
            }
        }
    }

    internal void WindowGoneX11(nuint handle)
    {
        if (_dndIn?.Window.Handle == handle)
        {
            _dndIn = null;
        }

        if (_dndOut?.Window.Handle == handle)
        {
            EndDndOut(DragActions.None, sendLeave: true);
        }
    }

    private sealed class XdndSource(X11Backend backend, DndIn drag) : DragOfferSource
    {
        public override Task<byte[]> Read(string format, CancellationToken cancel) => backend.ReadDnd(drag, format, cancel);

        public override void Accepted(DragActions action)
        {
            if (backend._dndIn == drag && !drag.Dropped && drag.SentOnce && drag.Sent != action)
            {
                backend.SendDndStatus(drag, action);
            }
        }

        public override void Finished(DragActions performed, bool dropped)
        {
            if (dropped && drag.Version >= 2)
            {
                var ok = performed == DragActions.None ? 0 : 1;
                backend.SendDnd(drag.Source, backend._xdndFinished, drag.Window.Handle, ok, (nint)backend.AtomOf(performed), 0, 0);
            }

            if (backend._dndIn == drag)
            {
                backend._dndIn = null;
            }
        }
    }

    private Task<byte[]> ReadDnd(DndIn drag, string format, CancellationToken cancel)
    {
        var index = drag.Names.IndexOf(format);
        if (index < 0)
        {
            throw new IOException("The drag does not offer that format.");
        }

        var property = Atom("ONEPLATFORM_XDND_" + (_dndReadCounter++ % 16).ToString(System.Globalization.CultureInfo.InvariantCulture));
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dndReads[property] = tcs;
        Xlib.ConvertSelection(_display, _xdndSelection, drag.Types[index], property, drag.Window.Handle, drag.Time);
        Xlib.Flush(_display);
        return DndRead.Await(tcs, () => _dndReads.Remove(property), cancel);
    }

    private void OnDndSelectionNotify(Xlib.XEvent* e)
    {
        var property = Xlib.At<nuint>(e, 56);
        if (property == 0)
        {
            FailRefusedReads(e);
            return;
        }

        if (!_dndReads.TryGetValue(property, out var tcs))
        {
            return;
        }

        var window = Xlib.At<nuint>(e, 32);
        nuint actualType, count, after;
        int format;
        byte* data = null;
        var status = Xlib.GetWindowProperty(_display, window, property, 0, (nint)(DragFormats.MaxBytes / 4) + 1, 1, 0, &actualType, &format, &count, &after, &data);
        try
        {
            if (status != 0 || data is null)
            {
                tcs.TrySetException(new IOException("The drag source refused to convert the data."));
            }
            else if (after > 0)
            {
                tcs.TrySetException(new IOException("The drag data is larger than DragFormats.MaxBytes."));
            }
            else if (AtomName(actualType) == "INCR")
            {
                tcs.TrySetException(new IOException("The drag source sends this format in increments (INCR), which drops do not read."));
            }
            else if (format != 8)
            {
                tcs.TrySetException(new IOException("The drag source sent the data in an unexpected format."));
            }
            else
            {
                tcs.TrySetResult(new ReadOnlySpan<byte>(data, checked((int)count)).ToArray());
            }
        }
        finally
        {
            if (data is not null)
            {
                Xlib.Free(data);
            }
        }
    }

    // A refused conversion arrives with property None; nothing is waiting on that property name, so the oldest read fails.
    private void FailRefusedReads(Xlib.XEvent* e)
    {
        foreach (var tcs in _dndReads.Values)
        {
            tcs.TrySetException(new IOException("The drag source refused to convert the data."));
        }
    }

    private string? AtomName(nuint atom)
    {
        if (atom == 0)
        {
            return null;
        }

        var p = Xlib.GetAtomName(_display, atom);
        if (p is null)
        {
            return null;
        }

        var s = System.Runtime.InteropServices.Marshal.PtrToStringAnsi((nint)p);
        Xlib.Free(p);
        return s;
    }

    private List<nuint> ReadAtomList(nuint window, nuint property, int max)
    {
        var list = new List<nuint>();
        nuint type, count, after;
        int format;
        byte* data = null;
        if (Xlib.GetWindowProperty(_display, window, property, 0, max, 0, 4, &type, &format, &count, &after, &data) == 0 && data is not null)
        {
            if (type == 4 && format == 32)
            {
                var n = (int)Math.Min(count, (nuint)max);
                for (var i = 0; i < n; i++)
                {
                    list.Add((nuint)((nint*)data)[i]);
                }
            }

            Xlib.Free(data);
        }

        return list;
    }

    // ---- the app starts a drag ----

    private sealed class DndOut
    {
        public required X11Window Window;
        public required Window.PendingDrag Pending;
        public required List<string> Formats;
        public nuint Target;
        public int TargetVersion;
        public bool Entered, Accepted, WaitingStatus, Dropped;
        public DragActions Action = DragActions.None;
        public int PendingX, PendingY;
        public bool HasPending;
        public nuint Time;
        public Timer? Timeout;
    }

    private void StartDragCore(X11Window window, Window.PendingDrag pending)
    {
        InternDndAtoms();
        if (_dndOut is not null)
        {
            throw new InvalidOperationException("A drag is already running.");
        }

        if (!_pointerHeld)
        {
            throw new InvalidOperationException("Start a drag from the handler of the pointer press or move that began it, with a button held over this window.");
        }

        var formats = pending.Data.Formats();
        var run = new DndOut { Window = window, Pending = pending, Formats = formats, Time = _lastInputTime };
        _dndOut = run;

        Xlib.SetSelectionOwner(_display, _xdndSelection, window.Handle, _lastInputTime);
        if (formats.Count > 3)
        {
            var atoms = stackalloc nint[formats.Count];
            for (var i = 0; i < formats.Count; i++)
            {
                atoms[i] = (nint)Atom(formats[i]);
            }

            Xlib.ChangeProperty(_display, window.Handle, _xdndTypeList, 4, 32, Xlib.PropModeReplace, (byte*)atoms, formats.Count);
        }

        var acts = stackalloc nint[3];
        var n = 0;
        foreach (var a in (DragActions[])[DragActions.Copy, DragActions.Move, DragActions.Link])
        {
            if ((pending.Allowed & a) != 0)
            {
                acts[n++] = (nint)AtomOf(a);
            }
        }

        Xlib.ChangeProperty(_display, window.Handle, _xdndActionList, 4, 32, Xlib.PropModeReplace, (byte*)acts, n);
        var grab = Xlib.GrabPointer(_display, window.Handle, 0, (uint)(Xlib.ButtonReleaseMask | Xlib.PointerMotionMask), 1, 1, 0, 0, _lastInputTime);
        if (grab != 0)
        {
            _dndOut = null;
            throw new PlatformException("The X server would not give the drag the pointer (grab status " + grab + ").");
        }

        Xlib.Flush(_display);
    }

    internal void CancelDragX11() => EndDndOut(DragActions.None, sendLeave: true);

    private nuint FindDropWindow(int rootX, int rootY, out int version)
    {
        version = 0;
        var current = _root;
        var found = 0UL;
        int x = rootX, y = rootY;
        for (var depth = 0; depth < 32; depth++)
        {
            int dx, dy;
            nuint child;
            if (Xlib.TranslateCoordinates(_display, current, current, x, y, &dx, &dy, &child) == 0 || child == 0)
            {
                break;
            }

            // The point relative to the child's own origin.
            int cx, cy;
            nuint ignored;
            _ = Xlib.TranslateCoordinates(_display, _root, child, rootX, rootY, &cx, &cy, &ignored);
            (x, y) = (cx, cy);
            current = child;
            nuint type, count, after;
            int format;
            byte* data = null;
            if (Xlib.GetWindowProperty(_display, child, _xdndAware, 0, 1, 0, 4, &type, &format, &count, &after, &data) == 0 && data is not null)
            {
                if (type == 4 && format == 32 && count == 1)
                {
                    version = (int)Math.Min(*(nint*)data, XdndVersion);
                    found = child;
                    Xlib.Free(data);
                    break;
                }

                Xlib.Free(data);
            }
        }

        return (nuint)found;
    }

    private void OnDndOutMotion(int rootX, int rootY, nuint time)
    {
        if (_dndOut is not { } o || o.Dropped)
        {
            return;
        }

        o.Time = time;
        var target = FindDropWindow(rootX, rootY, out var version);
        if (target != o.Target)
        {
            if (o.Entered)
            {
                SendDnd(o.Target, _xdndLeave, o.Window.Handle, 0, 0, 0, 0);
            }

            o.Target = target;
            o.TargetVersion = version;
            o.Entered = false;
            o.Accepted = false;
            o.WaitingStatus = false;
            if (target != 0 && version >= 3)
            {
                var more = o.Formats.Count > 3 ? 1 : 0;
                var t = new nint[3];
                for (var i = 0; i < Math.Min(3, o.Formats.Count); i++)
                {
                    t[i] = (nint)Atom(o.Formats[i]);
                }

                SendDnd(target, _xdndEnter, o.Window.Handle, ((nint)version << 24) | more, t[0], t[1], t[2]);
                o.Entered = true;
            }
        }

        if (!o.Entered)
        {
            return;
        }

        o.PendingX = rootX;
        o.PendingY = rootY;
        o.HasPending = true;
        SendPendingPosition(o);
    }

    private void SendPendingPosition(DndOut o)
    {
        if (!o.HasPending || o.WaitingStatus)
        {
            return;
        }

        o.HasPending = false;
        o.WaitingStatus = true;
        var preferred = (o.Pending.Allowed & DragActions.Copy) != 0 ? DragActions.Copy : (o.Pending.Allowed & DragActions.Move) != 0 ? DragActions.Move : DragActions.Link;
        SendDnd(o.Target, _xdndPosition, o.Window.Handle, 0, ((nint)o.PendingX << 16) | (nint)(o.PendingY & 0xFFFF), (nint)o.Time, (nint)AtomOf(preferred));
    }

    private void OnDndStatus(Xlib.XEvent* e)
    {
        if (_dndOut is not { } o || (nuint)Xlib.At<nint>(e, 56) != o.Target)
        {
            return;
        }

        o.WaitingStatus = false;
        o.Accepted = (Xlib.At<nint>(e, 64) & 1) != 0;
        o.Action = o.Accepted ? ActionOf((nuint)Xlib.At<nint>(e, 88)) : DragActions.None;
        if (o.Accepted && o.Action == DragActions.None)
        {
            o.Action = DragActions.Copy;
        }

        if (o.Dropped)
        {
            return;
        }

        SendPendingPosition(o);
    }

    private bool OnDndOutButton(Xlib.XEvent* e)
    {
        if (e->Type != Xlib.ButtonRelease || _dndOut is not { } o)
        {
            return true;
        }

        o.Time = Xlib.At<nuint>(e, 56);
        if (o.Entered && o.Accepted)
        {
            o.Dropped = true;
            Xlib.UngrabPointer(_display, 0);
            SendDnd(o.Target, _xdndDrop, o.Window.Handle, 0, (nint)o.Time, 0, 0);
            if (o.TargetVersion < 2)
            {
                EndDndOut(o.Action, sendLeave: false);
            }
            else
            {
                // A target that never answers must not leave the app waiting; Pump notices the flag.
                o.Timeout = new Timer(
                    _ =>
                    {
                        _dndTimedOut = true;
                        Wake();
                    },
                    null,
                    DndTimeoutMilliseconds,
                    System.Threading.Timeout.Infinite);
            }
        }
        else
        {
            EndDndOut(DragActions.None, sendLeave: true);
        }

        return true;
    }

    private void OnDndFinished(Xlib.XEvent* e)
    {
        if (_dndOut is not { Dropped: true } o || (nuint)Xlib.At<nint>(e, 56) != o.Target)
        {
            return;
        }

        var ok = (Xlib.At<nint>(e, 64) & 1) != 0;
        var action = ok ? ActionOf((nuint)Xlib.At<nint>(e, 72)) : DragActions.None;
        if (ok && action == DragActions.None)
        {
            action = o.Action;
        }

        EndDndOut(action, sendLeave: false);
    }

    private void EndDndOut(DragActions result, bool sendLeave)
    {
        if (_dndOut is not { } o)
        {
            return;
        }

        _dndOut = null;
        o.Timeout?.Dispose();
        _dndTimedOut = false;
        if (sendLeave && o.Entered)
        {
            SendDnd(o.Target, _xdndLeave, o.Window.Handle, 0, 0, 0, 0);
        }

        Xlib.UngrabPointer(_display, 0);
        Xlib.SetSelectionOwner(_display, _xdndSelection, 0, 0);
        Xlib.DeleteProperty(_display, o.Window.Handle, _xdndActionList);
        Xlib.DeleteProperty(_display, o.Window.Handle, _xdndTypeList);
        Xlib.Flush(_display);
        o.Window.EndDrag(result);
    }

    private void CheckDndTimeout()
    {
        if (_dndTimedOut)
        {
            EndDndOut(DragActions.None, sendLeave: false);
        }
    }

    private void AnswerDndRequest(Xlib.XEvent* e)
    {
        var requestor = Xlib.At<nuint>(e, 40);
        var target = Xlib.At<nuint>(e, 56);
        var property = Xlib.At<nuint>(e, 64);
        var time = Xlib.At<nuint>(e, 72);
        var reply = property == 0 ? target : property;
        var ok = false;
        if (_dndOut is { } o)
        {
            var name = AtomName(target);
            if (target == _aTargets)
            {
                var atoms = new List<nint> { (nint)_aTargets };
                foreach (var f in o.Formats)
                {
                    atoms.Add((nint)Atom(f));
                }

                if (o.Formats.Contains(DragFormats.Text))
                {
                    atoms.Add((nint)_utf8String);
                }

                var arr = atoms.ToArray();
                fixed (nint* p = arr)
                {
                    Xlib.ChangeProperty(_display, requestor, reply, 4, 32, Xlib.PropModeReplace, (byte*)p, arr.Length);
                }

                ok = true;
            }
            else if (name is not null)
            {
                var mime = name == "UTF8_STRING" ? DragFormats.Text : name;
                if (o.Pending.Data.Bytes(mime) is { } bytes && bytes.Length <= MaxPropertyBytes())
                {
                    fixed (byte* p = bytes)
                    {
                        Xlib.ChangeProperty(_display, requestor, reply, target, 8, Xlib.PropModeReplace, p, bytes.Length);
                    }

                    ok = true;
                }
            }
        }

        Xlib.XEvent ev = default;
        ev.Type = Xlib.SelectionNotify;
        *(int*)((byte*)&ev + 16) = 1;
        *(nint*)((byte*)&ev + 24) = _display;
        *(nuint*)((byte*)&ev + 32) = requestor;
        *(nuint*)((byte*)&ev + 40) = _xdndSelection;
        *(nuint*)((byte*)&ev + 48) = target;
        *(nuint*)((byte*)&ev + 56) = ok ? reply : 0;
        *(nuint*)((byte*)&ev + 64) = time;
        Xlib.SendEvent(_display, requestor, 0, 0, &ev);
        Xlib.Flush(_display);
    }
}

/// <summary>Waits for a drag read with a bound; separate from the unsafe backend because an async method cannot be unsafe.</summary>
internal static class DndRead
{
    public static async Task<byte[]> Await(TaskCompletionSource<byte[]> tcs, Action done, CancellationToken cancel)
    {
        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new IOException("The drag source did not deliver its data in time.");
        }
        finally
        {
            done();
        }
    }
}
