using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform;

/// <summary>
/// The Windows share UI: <c>DataTransferManager</c> reached for a window through <c>IDataTransferManagerInterop</c>. The share UI asks for the
/// content when it opens (the <c>DataRequested</c> event), so the package is filled then. Vtable slots follow the Windows SDK's
/// windows.applicationmodel.datatransfer.h and windows.storage.h; every slot counts IUnknown (3) and IInspectable (3).
/// </summary>
internal static unsafe partial class WindowsShare
{
    private static readonly Guid s_interop = new("3a3dcd6c-3eab-43dc-bcde-45671ce800c8");
    private static readonly Guid s_manager = new("a5caee9b-8708-49d1-8d36-67d25a8da00c");
    private static readonly Guid s_package2 = new("041c1fe9-2409-45e1-a538-4c53eeee04a7");
    private static readonly Guid s_storageFolder = new("72d1cb78-b3ef-4f75-a80b-6fd9dae2944b");
    private static readonly Guid s_folderStatics = new("08f327ff-85d5-48b9-aee9-28511e339f9f");
    private static readonly Guid s_uriFactory = new("44a9796f-723e-4fdf-a218-033e75b0c084");
    private static readonly Guid s_unknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid s_asyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid s_marshal = new("00000003-0000-0000-c000-000000000046");

    private const int Release = 2;
    private const int ManagerAddDataRequested = 6, ManagerRemoveDataRequested = 7, ManagerAddChosen = 8, ManagerRemoveChosen = 9;
    private const int InteropGetForWindow = 3, InteropShowShareUI = 4;
    private const int RequestGetData = 6, RequestFail = 9;
    private const int PackageGetProperties = 7, PackageAddOperationCompleted = 10, PackageAddDestroyed = 12, PackageSetText = 16, PackageSetStorageItemsReadOnly = 22;
    private const int Package2SetWebLink = 7, PropertiesPutTitle = 7;
    private const int FolderGetItems = 15, FolderStaticsGetFolder = 6, UriFactoryCreate = 6;
    private const int AsyncInfoStatus = 7, AsyncGetResults = 8;

    private static string? s_folder;

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string source, uint length, out nint hstring);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint hstring);

    // IIterable<IStorageItem>: Windows Runtime derives a generic interface's id by hashing its signature,
    // pinterface({faa585ea-6214-4217-afda-7f46de5869b3};{4207a996-ca2f-42f7-bde8-8b10457a7f30}), as a name-based version 5 UUID. The share
    // package takes its files as that interface. (The same derivation gives IIterable<String> = e2fcc7c1-3bfc-5a0b-b2b0-72e769d1cb7e.)
    internal static readonly Guid IterableOfStorageItem = new("bb8b8418-65d1-544b-b083-6d172f568c73");

    /// <summary>Shows the share UI for a window. UI thread.</summary>
    public static Task<ShareResult> ShareAsync(nint hwnd, ShareRequest request, CancellationToken cancellation)
    {
        if (hwnd == 0)
        {
            return Task.FromResult(ShareResult.Unavailable("there is no window to attach the share UI to"));
        }

        var session = new Session(request);
        try
        {
            session.Start(hwnd);
        }
        catch (ShareUnavailableException e)
        {
            session.Dispose();
            return Task.FromResult(ShareResult.Unavailable(e.Message));
        }
        catch
        {
            session.Dispose();
            throw;
        }

        return session.Done.Task.WaitAsync(cancellation);
    }

    private sealed class ShareUnavailableException(string message) : Exception(message);

    private sealed class Session : IDisposable
    {
        private readonly ShareRequest _request;
        private nint _manager, _items, _uri;
        private long _requestedToken, _chosenToken;
        private nint _requestedHandler, _chosenHandler, _destroyedHandler, _operationHandler;
        private bool _chosen;
        private nint _hwnd;
        private Timer? _watch;
        private long _backSince;
        private bool _wasAway;
        private Timer? _timer;
        private int _disposed;

        public Session(ShareRequest request) => _request = request;

        public TaskCompletionSource<ShareResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Start(nint hwnd)
        {
            PrepareFiles();
            if (!string.IsNullOrEmpty(_request.Url))
            {
                using var factoryName = new Hstring("Windows.Foundation.Uri");
                var iid = s_uriFactory;
                nint factory;
                if (RoGetActivationFactory(factoryName.Value, iid, out factory) >= 0 && factory != 0)
                {
                    using var url = new Hstring(_request.Url);
                    nint uri;
                    if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)factory)[UriFactoryCreate])(factory, url.Value, &uri) >= 0)
                    {
                        _uri = uri;
                    }

                    ReleaseCom(factory);
                }
            }

            nint interop;
            using (var name = new Hstring("Windows.ApplicationModel.DataTransfer.DataTransferManager"))
            {
                var iid = s_interop;
                if (RoGetActivationFactory(name.Value, iid, out interop) < 0 || interop == 0)
                {
                    throw new ShareUnavailableException("this Windows has no share UI (DataTransferManager)");
                }
            }

            try
            {
                var managerId = s_manager;
                nint manager;
                var hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)interop)[InteropGetForWindow])(interop, hwnd, &managerId, &manager);
                if (hr < 0 || manager == 0)
                {
                    throw new ShareUnavailableException($"Windows would not make a share manager for the window (HRESULT 0x{hr:X8})");
                }

                _manager = manager;
                _requestedHandler = Handler.Create(OnDataRequested);
                _chosenHandler = Handler.Create((_, _) =>
                {
                    _chosen = true;
                    Done.TrySetResult(new ShareResult(ShareStatus.Completed));
                });
                _hwnd = hwnd;
                long token;
                hr = ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)(*(nint**)_manager)[ManagerAddDataRequested])(_manager, _requestedHandler, &token);
                if (hr < 0)
                {
                    throw new ShareUnavailableException($"Windows refused the share request (HRESULT 0x{hr:X8})");
                }

                _requestedToken = token;
                if (((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)(*(nint**)_manager)[ManagerAddChosen])(_manager, _chosenHandler, &token) >= 0)
                {
                    _chosenToken = token;
                }

                // The share UI asks for the content as it opens; if it never does, the window is not one Windows can share from.
                _timer = new Timer(_ => Done.TrySetResult(ShareResult.Unavailable("Windows did not open its share UI for the window")), null, 15000, Timeout.Infinite);
                hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)interop)[InteropShowShareUI])(interop, hwnd);
                if (hr < 0)
                {
                    throw new ShareUnavailableException($"Windows would not show its share UI (HRESULT 0x{hr:X8})");
                }
            }
            finally
            {
                ReleaseCom(interop);
            }

            _ = Done.Task.ContinueWith(static (_, state) => ((Session)state!).Dispose(), this, TaskScheduler.Default);
        }

        // Files go into a fresh folder, and the folder's own item list is the IIterable<IStorageItem> the package wants.
        private void PrepareFiles()
        {
            if (_request.Files is not { Count: > 0 } files)
            {
                return;
            }

            if (s_folder is not null)
            {
                try
                {
                    Directory.Delete(s_folder, true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            var folder = s_folder = Path.Combine(Path.GetTempPath(), "oneplatform-share-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var name = file.Name;
                for (var n = 2; !used.Add(name); n++)
                {
                    name = Path.GetFileNameWithoutExtension(file.Name) + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(file.Name);
                }

                File.WriteAllBytes(Path.Combine(folder, name), file.ReadAll());
            }

            nint statics;
            using (var name = new Hstring("Windows.Storage.StorageFolder"))
            {
                var iid = s_folderStatics;
                if (RoGetActivationFactory(name.Value, iid, out statics) < 0 || statics == 0)
                {
                    throw new ShareUnavailableException("this Windows cannot hand files to its share UI (Windows.Storage)");
                }
            }

            nint op = 0, folderObject = 0, listOp = 0, list = 0;
            try
            {
                using var path = new Hstring(folder);
                if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)statics)[FolderStaticsGetFolder])(statics, path.Value, &op) < 0)
                {
                    throw new ShareUnavailableException("Windows would not open the folder of files to share");
                }

                folderObject = AwaitResult(op);
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)folderObject)[FolderGetItems])(folderObject, &listOp) < 0)
                {
                    throw new ShareUnavailableException("Windows would not list the files to share");
                }

                list = AwaitResult(listOp);
                var iterable = IterableOfStorageItem;
                nint items;
                if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)list)[0])(list, &iterable, &items) < 0 || items == 0)
                {
                    throw new ShareUnavailableException("Windows' list of files cannot be iterated");
                }

                _items = items;
            }
            finally
            {
                ReleaseCom(list);
                ReleaseCom(listOp);
                ReleaseCom(folderObject);
                ReleaseCom(op);
                ReleaseCom(statics);
            }
        }

        // Waits for an IAsyncOperation<T> by polling its IAsyncInfo status (Started 0, Completed 1) and returns what GetResults hands back.
        private static nint AwaitResult(nint operation)
        {
            var infoId = s_asyncInfo;
            nint info;
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)operation)[0])(operation, &infoId, &info) < 0 || info == 0)
            {
                throw new ShareUnavailableException("Windows' storage call cannot be waited for");
            }

            try
            {
                var deadline = Environment.TickCount64 + 10000;
                int status;
                while (((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)info)[AsyncInfoStatus])(info, &status) >= 0 && status == 0)
                {
                    if (Environment.TickCount64 > deadline)
                    {
                        throw new ShareUnavailableException("Windows did not open the files to share in time");
                    }

                    Thread.Sleep(5);
                }

                if (status != 1)
                {
                    throw new ShareUnavailableException("Windows could not open the files to share");
                }
            }
            finally
            {
                ReleaseCom(info);
            }

            nint result;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)operation)[AsyncGetResults])(operation, &result) < 0 || result == 0)
            {
                throw new ShareUnavailableException("Windows could not open the files to share");
            }

            return result;
        }

        // The share UI is open and asks for the content: title, text, address and files go into the package.
        private int OnDataRequested(nint sender, nint args)
        {
            nint request = 0, package = 0, properties = 0, package2 = 0;
            try
            {
                _timer?.Dispose();
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)args)[6])(args, &request) < 0 || request == 0
                    || ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)request)[RequestGetData])(request, &package) < 0 || package == 0)
                {
                    return 0;
                }

                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)package)[PackageGetProperties])(package, &properties) >= 0 && properties != 0)
                {
                    // The share UI refuses a package with no title.
                    using var title = new Hstring(string.IsNullOrWhiteSpace(_request.Title) ? "Share" : _request.Title);
                    _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)properties)[PropertiesPutTitle])(properties, title.Value);
                }

                if (!string.IsNullOrEmpty(_request.Text))
                {
                    using var text = new Hstring(_request.Text);
                    _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)package)[PackageSetText])(package, text.Value);
                }

                if (_uri != 0)
                {
                    var id = s_package2;
                    if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)package)[0])(package, &id, &package2) >= 0 && package2 != 0)
                    {
                        _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)package2)[Package2SetWebLink])(package2, _uri);
                    }
                }

                if (_items != 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)package)[PackageSetStorageItemsReadOnly])(package, _items);
                }

                // Windows says nothing when the share UI is closed without a choice, and only releases the package later. The UI takes the
                // foreground from the window; once the window has it back for a moment with no target chosen, the share was dismissed.
                _watch = new Timer(_ => CheckDismissed(), null, 300, 250);
                // The package is destroyed when the share UI closes, whether or not a target took it.
                _destroyedHandler = Handler.Create((_, _) => { Done.TrySetResult(new ShareResult(_chosen ? ShareStatus.Completed : ShareStatus.Cancelled)); });
                _operationHandler = Handler.Create((_, _) => { Done.TrySetResult(new ShareResult(ShareStatus.Completed)); });
                long token;
                _ = ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)(*(nint**)package)[PackageAddDestroyed])(package, _destroyedHandler, &token);
                _ = ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)(*(nint**)package)[PackageAddOperationCompleted])(package, _operationHandler, &token);
                return 0;
            }
            finally
            {
                ReleaseCom(package2);
                ReleaseCom(properties);
                ReleaseCom(package);
                ReleaseCom(request);
            }
        }

        private void CheckDismissed()
        {
            if (Done.Task.IsCompleted)
            {
                return;
            }

            var front = Win32Native.GetForegroundWindow() == _hwnd;

            if (!front)
            {
                _wasAway = true;
                _backSince = 0;
            }
            else if (_wasAway)
            {
                var now = Environment.TickCount64;
                if (_backSince == 0)
                {
                    _backSince = now;
                }
                else if (now - _backSince > 900)
                {
                    Done.TrySetResult(new ShareResult(_chosen ? ShareStatus.Completed : ShareStatus.Cancelled));
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _timer?.Dispose();
            _watch?.Dispose();
            if (_manager != 0)
            {
                if (_requestedToken != 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)_manager)[ManagerRemoveDataRequested])(_manager, _requestedToken);
                }

                if (_chosenToken != 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)_manager)[ManagerRemoveChosen])(_manager, _chosenToken);
                }
            }

            ReleaseCom(_requestedHandler);
            ReleaseCom(_chosenHandler);
            ReleaseCom(_destroyedHandler);
            ReleaseCom(_operationHandler);
            ReleaseCom(_items);
            ReleaseCom(_uri);
            ReleaseCom(_manager);
        }
    }

    private static void ReleaseCom(nint o)
    {
        if (o != 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)o)[Release])(o);
        }
    }

    private readonly struct Hstring : IDisposable
    {
        public Hstring(string text)
        {
            _ = WindowsCreateString(text, (uint)text.Length, out var h);
            Value = h;
        }

        public nint Value { get; }

        public void Dispose() => _ = WindowsDeleteString(Value);
    }

    /// <summary>A <c>TypedEventHandler</c> as native memory: vtable pointer, reference count and a GCHandle to the callback. Answers for any interface but IMarshal, so Windows may call it from any thread.</summary>
    private static class Handler
    {
        private struct Object
        {
            public nint Vtable;
            public int References;
            public nint Callback;
        }

        private static nint s_vtable;

        public static nint Create(Func<nint, nint, int> callback)
        {
            if (s_vtable == 0)
            {
                var table = (nint*)NativeMemory.Alloc((nuint)(4 * sizeof(nint)));
                table[0] = (nint)(delegate* unmanaged[Stdcall]<Object*, Guid*, nint*, int>)&QueryInterfaceImpl;
                table[1] = (nint)(delegate* unmanaged[Stdcall]<Object*, uint>)&AddRefImpl;
                table[2] = (nint)(delegate* unmanaged[Stdcall]<Object*, uint>)&ReleaseImpl;
                table[3] = (nint)(delegate* unmanaged[Stdcall]<Object*, nint, nint, int>)&InvokeImpl;
                if (Interlocked.CompareExchange(ref s_vtable, (nint)table, 0) != 0)
                {
                    NativeMemory.Free(table);
                }
            }

            var o = (Object*)NativeMemory.AllocZeroed((nuint)sizeof(Object));
            o->Vtable = s_vtable;
            o->References = 1;
            o->Callback = GCHandle.ToIntPtr(GCHandle.Alloc(callback));
            return (nint)o;
        }

        public static nint Create(Action<nint, nint> callback) => Create((a, b) =>
        {
            callback(a, b);
            return 0;
        });

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterfaceImpl(Object* self, Guid* iid, nint* result)
        {
            if (result is null || *iid == s_marshal)
            {
                if (result is not null)
                {
                    *result = 0;
                }

                return unchecked((int)0x80004002);
            }

            _ = Interlocked.Increment(ref self->References);
            *result = (nint)self;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRefImpl(Object* self) => (uint)Interlocked.Increment(ref self->References);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseImpl(Object* self)
        {
            var left = Interlocked.Decrement(ref self->References);
            if (left == 0)
            {
                GCHandle.FromIntPtr(self->Callback).Free();
                NativeMemory.Free(self);
            }

            return (uint)left;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int InvokeImpl(Object* self, nint sender, nint args)
        {
            try
            {
                return ((Func<nint, nint, int>)GCHandle.FromIntPtr(self->Callback).Target!)(sender, args);
            }
            catch
            {
                return unchecked((int)0x80004001); // an exception must not cross into Windows
            }
        }
    }
}
