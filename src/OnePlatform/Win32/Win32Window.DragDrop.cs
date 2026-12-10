using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform;

// Drag and drop on Windows through OLE (Microsoft Learn, "OLE Drag and Drop"): the window is registered with RegisterDragDrop and answers
// IDropTarget; a drag the app starts calls DoDragDrop with an IDataObject and an IDropSource. The COM objects are small native blocks with a
// vtable of function pointers (the method order is the interface's), so there is no COM interop to generate and nothing for the trimmer or
// NativeAOT to lose. The calls arrive on the window's thread, inside the system's drag loop or the app's message pump.
internal sealed unsafe partial class Win32Window
{
    private const uint WmDragStart = 0x8000 + 0x33;
    private const int SOk = 0, DropEffectNone = 0, DragDropSDrop = 0x40100, DragDropSCancel = 0x40101, DragDropSUseDefaultCursors = 0x40102;
    private const int EFail = unchecked((int)0x80004005), ENotImpl = unchecked((int)0x80004001), ENoInterface = unchecked((int)0x80004002);
    private const int DvEFormatEtc = unchecked((int)0x80040064), OleEAdviseNotSupported = unchecked((int)0x80040003), DataSSameFormatEtc = 0x40130;
    private const uint CfText = 1, CfUnicodeText = 13, CfHdrop = 15, TymedHGlobal = 1;

    private nint _dropTarget;
    private DragSession? _session; // The drop target's view of the drag over this window.
    private Window.PendingDrag? _startingDrag;
    private static bool s_oleReady;

    public override bool IsDragTargetSupported => true;

    public override bool IsDragSourceSupported => true;

    private static void EnsureOle()
    {
        if (s_oleReady)
        {
            return;
        }

        var hr = DragNative.OleInitialize(0);
        // S_FALSE means it was already initialized here; RPC_E_CHANGED_MODE means the thread chose the multithreaded apartment, where drag and drop cannot run.
        if (hr < 0)
        {
            throw new DragDropUnavailableException($"OLE could not start on the window's thread (HRESULT 0x{hr:X8}); drag and drop needs a single-threaded apartment");
        }

        s_oleReady = true;
    }

    private protected override void ApplyAcceptDrops(bool accept)
    {
        if (accept)
        {
            EnsureOle();
            _dropTarget = DropTargetObject.Create(this);
            var hr = DragNative.RegisterDragDrop(_hwnd, _dropTarget);
            if (hr < 0)
            {
                DropTargetObject.Release(_dropTarget);
                _dropTarget = 0;
                throw new DragDropUnavailableException($"RegisterDragDrop failed (HRESULT 0x{hr:X8})");
            }
        }
        else if (_dropTarget != 0)
        {
            _ = DragNative.RevokeDragDrop(_hwnd);
            DropTargetObject.Release(_dropTarget);
            _dropTarget = 0;
        }
    }

    private void ReleaseDropTarget()
    {
        _session?.Dispose();
        _session = null;
        if (_dropTarget != 0)
        {
            _ = DragNative.RevokeDragDrop(_hwnd);
            DropTargetObject.Release(_dropTarget);
            _dropTarget = 0;
        }
    }

    // DoDragDrop runs the system's modal drag loop and returns when the drag ends, so it is started from a posted message: StartDragAsync
    // returns its task at once, and messages for the window still reach OnMessage while the loop runs.
    private protected override void BeginDrag(PendingDrag drag, CancellationToken cancel)
    {
        EnsureOle();
        _startingDrag = drag;
        _ = Win32Native.PostMessage(_hwnd, WmDragStart, 0, 0);
    }

    private protected override void CancelNativeDrag()
    {
        // The drag loop asks QueryContinueDrag on every move; a cancelled flag ends it there.
        if (_startingDrag is { } d)
        {
            _startingDrag = null; // not started yet
            EndDrag(DragActions.None);
        }
        else
        {
            _dragCancelled = true;
        }
    }

    private bool _dragCancelled;

    private void OnDragStartMessage()
    {
        if (_startingDrag is not { } drag)
        {
            return;
        }

        _startingDrag = null;
        _dragCancelled = false;
        var data = DataObject.Create(drag.Data);
        var source = DropSourceObject.Create(this);
        var effect = 0;
        int hr;
        try
        {
            hr = DragNative.DoDragDrop(data, source, (uint)(byte)drag.Allowed, &effect);
        }
        finally
        {
            DataObject.Release(data);
            DropSourceObject.Release(source);
        }

        var performed = hr == DragDropSDrop ? (DragActions)(effect & 7) : DragActions.None;
        // A drop that more than one effect describes counts as the first of copy, move, link.
        if (((byte)performed & ((byte)performed - 1)) != 0)
        {
            performed = (performed & DragActions.Copy) != 0 ? DragActions.Copy : (performed & DragActions.Move) != 0 ? DragActions.Move : DragActions.Link;
        }

        EndDrag(performed);
    }

    // ---- IDropTarget ----

    /// <summary>The data object of the drag over the window and what has been read from it.</summary>
    private sealed class DragSession : DragOfferSource, IDisposable
    {
        private readonly nint _object;
        private readonly Dictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);
        private bool _released;

        public DragSession(nint dataObject)
        {
            _object = dataObject;
            ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)dataObject)[1])(dataObject); // AddRef
        }

        public List<string> Formats()
        {
            var list = new List<string>();
            if (Has(CfHdrop) || Has(DragNative.UrlFormat))
            {
                list.Add(DragFormats.UriList);
            }

            if (Has(DragNative.HtmlFormat))
            {
                list.Add(DragFormats.Html);
            }

            if (Has(CfUnicodeText) || Has(CfText))
            {
                list.Add(DragFormats.Text);
            }

            return list;
        }

        private bool Has(uint format)
        {
            if (_released)
            {
                return false;
            }

            var fe = new DragNative.FormatEtc { Format = (ushort)format, Aspect = 1, Index = -1, Tymed = TymedHGlobal };
            return ((delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, int>)(*(nint**)_object)[5])(_object, &fe) == SOk;
        }

        public override Task<byte[]> Read(string format, CancellationToken cancel)
        {
            try
            {
                if (_cache.TryGetValue(format, out var cached))
                {
                    return Task.FromResult(cached);
                }

                return Task.FromResult(Load(format) ?? throw new IOException("The drag has no data in that format."));
            }
            catch (IOException ex)
            {
                return Task.FromException<byte[]>(ex);
            }
        }

        /// <summary>Reads every offered format now, while the source's data object is certain to be alive (during the drop call).</summary>
        public void LoadAll(IEnumerable<string> formats)
        {
            foreach (var f in formats)
            {
                try
                {
                    if (Load(f) is { } bytes)
                    {
                        _cache[f] = bytes;
                    }
                }
                catch (IOException)
                {
                    // Left out: reading it later reports it.
                }
            }
        }

        private byte[]? Load(string format)
        {
            if (_released)
            {
                return null;
            }

            var mime = DragUri.BaseType(format);
            if (mime.Equals(DragFormats.UriList, StringComparison.OrdinalIgnoreCase))
            {
                var files = new List<string>();
                var urls = new List<string>();
                if (Fetch(CfHdrop) is { } hdrop)
                {
                    files.AddRange(DragUri.ParseHdrop(hdrop));
                }

                if (Fetch(DragNative.UrlFormat) is { } url && DragUri.Utf16Z(url) is { Length: > 0 } link)
                {
                    urls.Add(link);
                }

                return files.Count == 0 && urls.Count == 0 ? null : Encoding.UTF8.GetBytes(DragUri.FormatList(files, urls));
            }

            if (mime.Equals(DragFormats.Html, StringComparison.OrdinalIgnoreCase))
            {
                return Fetch(DragNative.HtmlFormat) is { } html && DragUri.ParseHtmlFormat(html) is { } fragment ? Encoding.UTF8.GetBytes(fragment) : null;
            }

            if (mime.Equals(DragFormats.Text, StringComparison.OrdinalIgnoreCase))
            {
                if (Fetch(CfUnicodeText) is { } wide)
                {
                    return Encoding.UTF8.GetBytes(DragUri.Utf16Z(wide));
                }

                return Fetch(CfText) is { } ansi ? Encoding.UTF8.GetBytes(DragUri.AnsiZ(ansi)) : null;
            }

            return null;
        }

        // IDataObject::GetData for one HGLOBAL format: the bytes, bounded, or null when the source has none.
        private byte[]? Fetch(uint format)
        {
            var fe = new DragNative.FormatEtc { Format = (ushort)format, Aspect = 1, Index = -1, Tymed = TymedHGlobal };
            DragNative.StgMedium medium = default;
            if (((delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, DragNative.StgMedium*, int>)(*(nint**)_object)[3])(_object, &fe, &medium) != SOk)
            {
                return null;
            }

            try
            {
                if (medium.Tymed != TymedHGlobal || medium.Handle == 0)
                {
                    return null;
                }

                var size = Win32Native.GlobalSize(medium.Handle);
                if (size > DragFormats.MaxBytes)
                {
                    throw new IOException("The drag data is larger than DragFormats.MaxBytes.");
                }

                var p = Win32Native.GlobalLock(medium.Handle);
                if (p is null)
                {
                    return null;
                }

                try
                {
                    return new ReadOnlySpan<byte>(p, (int)size).ToArray();
                }
                finally
                {
                    _ = Win32Native.GlobalUnlock(medium.Handle);
                }
            }
            finally
            {
                DragNative.ReleaseStgMedium(&medium);
            }
        }

        public override void Accepted(DragActions action)
        {
        }

        public void Dispose()
        {
            if (!_released)
            {
                _released = true;
                ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)_object)[2])(_object); // Release
            }
        }
    }

    private static KeyModifiers DropModifiers(uint keyState)
    {
        var m = KeyModifiers.None;
        if ((keyState & 4) != 0)
        {
            m |= KeyModifiers.Shift;
        }

        if ((keyState & 8) != 0)
        {
            m |= KeyModifiers.Control;
        }

        if ((keyState & 0x20) != 0)
        {
            m |= KeyModifiers.Alt;
        }

        return m;
    }

    private (float X, float Y) ClientPoint(long pt)
    {
        var p = new Win32Native.Point { X = (int)(pt & 0xFFFFFFFF), Y = (int)(pt >> 32) };
        Win32Native.ScreenToClient(_hwnd, &p);
        return (p.X, p.Y);
    }

    private static int EffectFor(DragActions answer) => (int)(byte)answer;

    private int OnDragEnter(nint dataObject, uint keyState, long pt, int* effect)
    {
        _session?.Dispose();
        var session = new DragSession(dataObject);
        _session = session;
        var allowed = (DragActions)(*effect & 7);
        var offer = new DragOffer(Id, session.Formats(), allowed, session);
        var (x, y) = ClientPoint(pt);
        RaiseDragEnter(offer, x, y, DropModifiers(keyState));
        // The app answers from its own event loop: until it does, the cursor says no. Windows asks again on every DragOver.
        *effect = DropEffectNone;
        return SOk;
    }

    private int OnDragOver(uint keyState, long pt, int* effect)
    {
        var (x, y) = ClientPoint(pt);
        RaiseDragOver(x, y, DropModifiers(keyState));
        *effect = CurrentOffer is { } o ? EffectFor(o.Accepted) & *effect : DropEffectNone;
        return SOk;
    }

    private int OnDragLeave()
    {
        RaiseDragLeave();
        _session?.Dispose();
        _session = null;
        return SOk;
    }

    private int OnDrop(nint dataObject, uint keyState, long pt, int* effect)
    {
        var offer = CurrentOffer;
        var accepted = offer?.Accepted ?? DragActions.None;
        var (x, y) = ClientPoint(pt);
        if (offer is not null && _session is { } session)
        {
            // The source's data object is only certain to answer during this call, so everything it offers is read now.
            session.LoadAll(offer.Formats);
            RaiseDrop(x, y, DropModifiers(keyState));
        }

        *effect = EffectFor(accepted) & *effect;
        return SOk;
    }

    // ---- native COM objects ----

    private static class DropTargetObject
    {
        private static readonly nint s_vtable = MakeVtable();

        private static nint MakeVtable()
        {
            var v = (nint*)NativeMemory.Alloc((nuint)(7 * sizeof(nint)));
            v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
            v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
            v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&ReleaseThis;
            v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, uint, long, int*, int>)&DragEnter;
            v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, long, int*, int>)&DragOver;
            v[5] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&DragLeave;
            v[6] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, uint, long, int*, int>)&Drop;
            return (nint)v;
        }

        public static nint Create(Win32Window window) => ComBlock.Create(s_vtable, window);

        public static void Release(nint self) => ComBlock.Release(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(nint self, Guid* iid, nint* result) => ComBlock.Query(self, iid, result, DragNative.IidDropTarget);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(nint self) => ComBlock.AddRef(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseThis(nint self) => ComBlock.Release(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DragEnter(nint self, nint data, uint keyState, long pt, int* effect) => Guard(self, w => w.OnDragEnter(data, keyState, pt, effect));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DragOver(nint self, uint keyState, long pt, int* effect) => Guard(self, w => w.OnDragOver(keyState, pt, effect));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DragLeave(nint self) => Guard(self, w => w.OnDragLeave());

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Drop(nint self, nint data, uint keyState, long pt, int* effect) => Guard(self, w => w.OnDrop(data, keyState, pt, effect));

        // An exception must not cross into the system's drag loop.
        private static int Guard(nint self, Func<Win32Window, int> body)
        {
            try
            {
                return ComBlock.Owner(self) is Win32Window w && !w.IsClosed ? body(w) : EFail;
            }
            catch (Exception)
            {
                return EFail;
            }
        }
    }

    private static class DropSourceObject
    {
        private static readonly nint s_vtable = MakeVtable();

        private static nint MakeVtable()
        {
            var v = (nint*)NativeMemory.Alloc((nuint)(5 * sizeof(nint)));
            v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
            v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
            v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&ReleaseThis;
            v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, int, uint, int>)&QueryContinueDrag;
            v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&GiveFeedback;
            return (nint)v;
        }

        public static nint Create(Win32Window window) => ComBlock.Create(s_vtable, window);

        public static void Release(nint self) => ComBlock.Release(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(nint self, Guid* iid, nint* result) => ComBlock.Query(self, iid, result, DragNative.IidDropSource);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(nint self) => ComBlock.AddRef(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseThis(nint self) => ComBlock.Release(self);

        // Escape cancels; no button held ends the drag with a drop (Microsoft Learn, "IDropSource::QueryContinueDrag").
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryContinueDrag(nint self, int escapePressed, uint keyState)
        {
            if (ComBlock.Owner(self) is Win32Window { _dragCancelled: true } || escapePressed != 0)
            {
                return DragDropSCancel;
            }

            return (keyState & (1 | 2 | 0x10)) == 0 ? DragDropSDrop : SOk;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GiveFeedback(nint self, uint effect) => DragDropSUseDefaultCursors;
    }

    // IDataObject for a drag the app starts: the app's data as HGLOBAL formats, with the formats the system's shell and other programs know.
    private static class DataObject
    {
        private static readonly nint s_vtable = MakeVtable();

        private static nint MakeVtable()
        {
            var v = (nint*)NativeMemory.Alloc((nuint)(12 * sizeof(nint)));
            v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
            v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
            v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&ReleaseThis;
            v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, DragNative.StgMedium*, int>)&GetData;
            v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, DragNative.StgMedium*, int>)&GetDataHere;
            v[5] = (nint)(delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, int>)&QueryGetData;
            v[6] = (nint)(delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, DragNative.FormatEtc*, int>)&GetCanonicalFormatEtc;
            v[7] = (nint)(delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, DragNative.StgMedium*, int, int>)&SetData;
            v[8] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&EnumFormatEtc;
            v[9] = (nint)(delegate* unmanaged[Stdcall]<nint, DragNative.FormatEtc*, uint, nint, uint*, int>)&DAdvise;
            v[10] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&DUnadvise;
            v[11] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&EnumDAdvise;
            return (nint)v;
        }

        public static nint Create(DragData data) => ComBlock.Create(s_vtable, data);

        public static void Release(nint self) => ComBlock.Release(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(nint self, Guid* iid, nint* result) => ComBlock.Query(self, iid, result, DragNative.IidDataObject);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(nint self) => ComBlock.AddRef(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseThis(nint self) => ComBlock.Release(self);

        private static byte[]? Bytes(DragData data, uint format)
        {
            if (format == CfHdrop)
            {
                return data.Files.Count == 0 ? null : DragUri.FormatHdrop(System.Linq.Enumerable.Select(data.Files, f => f.Replace('/', '\\')));
            }

            if (format == CfUnicodeText)
            {
                var text = !string.IsNullOrEmpty(data.Text) ? data.Text : string.Join("\r\n", System.Linq.Enumerable.Concat(data.Files, data.Urls));
                return text.Length == 0 ? null : Encoding.Unicode.GetBytes(text + "\0");
            }

            if (format == DragNative.HtmlFormat)
            {
                return string.IsNullOrEmpty(data.Html) ? null : DragUri.FormatHtml(data.Html);
            }

            if (format == DragNative.UrlFormat)
            {
                return data.Urls.Count == 0 ? null : Encoding.Unicode.GetBytes(data.Urls[0] + "\0");
            }

            foreach (var (mime, bytes) in data.Custom)
            {
                if (DragNative.RegisterFormat(mime) == format)
                {
                    return bytes;
                }
            }

            return null;
        }

        private static List<uint> Formats(DragData data)
        {
            var list = new List<uint>();
            if (data.Files.Count > 0)
            {
                list.Add(CfHdrop);
            }

            if (data.Urls.Count > 0)
            {
                list.Add(DragNative.UrlFormat);
            }

            if (!string.IsNullOrEmpty(data.Html))
            {
                list.Add(DragNative.HtmlFormat);
            }

            if (!string.IsNullOrEmpty(data.Text) || data.Files.Count > 0 || data.Urls.Count > 0)
            {
                list.Add(CfUnicodeText);
            }

            foreach (var mime in data.Custom.Keys)
            {
                list.Add(DragNative.RegisterFormat(mime));
            }

            return list;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetData(nint self, DragNative.FormatEtc* fe, DragNative.StgMedium* medium)
        {
            try
            {
                if (ComBlock.Owner(self) is not DragData data || fe is null || medium is null)
                {
                    return EFail;
                }

                if ((fe->Tymed & TymedHGlobal) == 0 || Bytes(data, fe->Format) is not { } bytes)
                {
                    return DvEFormatEtc;
                }

                var h = Win32Native.GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (nuint)bytes.Length);
                if (h == 0)
                {
                    return unchecked((int)0x8007000E); // E_OUTOFMEMORY
                }

                var p = Win32Native.GlobalLock(h);
                bytes.CopyTo(new Span<byte>(p, bytes.Length));
                _ = Win32Native.GlobalUnlock(h);
                medium->Tymed = TymedHGlobal;
                medium->Handle = h;
                medium->Release = 0;
                return SOk;
            }
            catch (Exception)
            {
                return EFail;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetDataHere(nint self, DragNative.FormatEtc* fe, DragNative.StgMedium* medium) => ENotImpl;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryGetData(nint self, DragNative.FormatEtc* fe)
        {
            try
            {
                return ComBlock.Owner(self) is DragData data && fe is not null && (fe->Tymed & TymedHGlobal) != 0 && Bytes(data, fe->Format) is not null ? SOk : DvEFormatEtc;
            }
            catch (Exception)
            {
                return EFail;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetCanonicalFormatEtc(nint self, DragNative.FormatEtc* input, DragNative.FormatEtc* output)
        {
            if (output is not null)
            {
                output->Ptd = 0;
            }

            return DataSSameFormatEtc;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int SetData(nint self, DragNative.FormatEtc* fe, DragNative.StgMedium* medium, int release) => ENotImpl;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int EnumFormatEtc(nint self, uint direction, nint* result)
        {
            try
            {
                if (direction != 1 || ComBlock.Owner(self) is not DragData data)
                {
                    return ENotImpl; // Only DATADIR_GET.
                }

                var formats = Formats(data);
                var list = stackalloc DragNative.FormatEtc[formats.Count];
                for (var i = 0; i < formats.Count; i++)
                {
                    list[i] = new DragNative.FormatEtc { Format = (ushort)formats[i], Aspect = 1, Index = -1, Tymed = TymedHGlobal };
                }

                return DragNative.SHCreateStdEnumFmtEtc((uint)formats.Count, list, result);
            }
            catch (Exception)
            {
                return EFail;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DAdvise(nint self, DragNative.FormatEtc* fe, uint flags, nint sink, uint* connection) => OleEAdviseNotSupported;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DUnadvise(nint self, uint connection) => OleEAdviseNotSupported;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int EnumDAdvise(nint self, nint* result) => OleEAdviseNotSupported;
    }

    /// <summary>A native block that is a COM object: vtable pointer, reference count, and a handle to the managed state it stands for.</summary>
    private static class ComBlock
    {
        public static nint Create(nint vtable, object owner)
        {
            var p = (nint*)NativeMemory.AllocZeroed((nuint)(3 * sizeof(nint)));
            p[0] = vtable;
            p[1] = 1;
            p[2] = GCHandle.ToIntPtr(GCHandle.Alloc(owner));
            return (nint)p;
        }

        public static object? Owner(nint self) => GCHandle.FromIntPtr(((nint*)self)[2]).Target;

        public static uint AddRef(nint self) => (uint)Interlocked.Increment(ref ((long*)self)[1]);

        public static uint Release(nint self)
        {
            var n = Interlocked.Decrement(ref ((long*)self)[1]);
            if (n == 0)
            {
                GCHandle.FromIntPtr(((nint*)self)[2]).Free();
                NativeMemory.Free((void*)self);
            }

            return (uint)n;
        }

        public static int Query(nint self, Guid* iid, nint* result, Guid wanted)
        {
            if (result is null)
            {
                return unchecked((int)0x80004003); // E_POINTER
            }

            if (iid is not null && (*iid == wanted || *iid == DragNative.IidUnknown))
            {
                _ = AddRef(self);
                *result = self;
                return SOk;
            }

            *result = 0;
            return ENoInterface;
        }
    }

    private static unsafe partial class DragNative
    {
        public static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");
        public static readonly Guid IidDropTarget = new("00000122-0000-0000-C000-000000000046");
        public static readonly Guid IidDropSource = new("00000121-0000-0000-C000-000000000046");
        public static readonly Guid IidDataObject = new("0000010e-0000-0000-C000-000000000046");

        public static readonly uint HtmlFormat = RegisterFormat("HTML Format");
        public static readonly uint UrlFormat = RegisterFormat("UniformResourceLocatorW");

        [StructLayout(LayoutKind.Sequential)]
        public struct FormatEtc
        {
            public ushort Format;
            public nint Ptd;
            public uint Aspect;
            public int Index;
            public uint Tymed;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct StgMedium
        {
            public uint Tymed;
            public nint Handle;
            public nint Release;
        }

        public static uint RegisterFormat(string name) => RegisterClipboardFormat(name);

        [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint RegisterClipboardFormat(string name);

        [LibraryImport("ole32.dll", EntryPoint = "OleInitialize")]
        public static partial int OleInitialize(nint reserved);

        [LibraryImport("ole32.dll", EntryPoint = "RegisterDragDrop")]
        public static partial int RegisterDragDrop(nint hwnd, nint target);

        [LibraryImport("ole32.dll", EntryPoint = "RevokeDragDrop")]
        public static partial int RevokeDragDrop(nint hwnd);

        [LibraryImport("ole32.dll", EntryPoint = "DoDragDrop")]
        public static partial int DoDragDrop(nint data, nint source, uint okEffects, int* effect);

        [LibraryImport("ole32.dll", EntryPoint = "ReleaseStgMedium")]
        public static partial void ReleaseStgMedium(StgMedium* medium);

        [LibraryImport("shell32.dll", EntryPoint = "SHCreateStdEnumFmtEtc")]
        public static partial int SHCreateStdEnumFmtEtc(uint count, FormatEtc* formats, nint* result);
    }
}
