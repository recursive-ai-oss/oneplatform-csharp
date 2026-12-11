using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OnePlatform.Media.Linux;

/// <summary>One open decode context on a VA-API device: a set of surfaces for decoded pictures and the calls that fill them.</summary>
internal interface IVaSession : IDisposable
{
    /// <summary>Decodes one picture into <paramref name="target"/> (an index into the session's surfaces). Buffers are libva's: the picture parameters, the optional inverse-quantisation matrix, <paramref name="sliceCount"/> slice parameter structures back to back, and the slice data.</summary>
    void Decode(int target, ReadOnlySpan<byte> pictureParams, ReadOnlySpan<byte> iqMatrix, ReadOnlySpan<byte> sliceParams, int sliceCount, ReadOnlySpan<byte> sliceData);

    /// <summary>Copies the surface as two planes (luma, then interleaved chroma), rows tightly packed at <paramref name="width"/> samples, the chroma plane <paramref name="height"/> rows after the luma plane start.</summary>
    unsafe void Read(int surface, int width, int height, byte* planes);

    /// <summary>The surface id libva knows picture <paramref name="index"/> by (what reference lists name).</summary>
    uint SurfaceId(int index);
}

/// <summary>A VA-API device opened on a DRM render node.</summary>
internal interface IVaDevice : IDisposable
{
    /// <summary>The driver's vendor string (for messages).</summary>
    string Name { get; }

    /// <summary>Whether the driver decodes (entrypoint VLD) this VAProfile.</summary>
    bool Supports(int profile);

    /// <summary>Creates a decode context for a profile with <paramref name="surfaces"/> pictures of <paramref name="width"/> by <paramref name="height"/> samples (already aligned for the codec) at 8 or 10 bits.</summary>
    IVaSession Open(int profile, int bitDepth, int width, int height, int surfaces);
}

/// <summary>libva's profile numbers (va.h, VAProfile).</summary>
internal static class VaProfile
{
    public const int H264Main = 6, H264High = 7, H264ConstrainedBaseline = 13, HevcMain = 17, HevcMain10 = 18, Vp9Profile0 = 19, Vp9Profile2 = 21, Av1Profile0 = 32, H264High10 = 36;
}

/// <summary>
/// libva and libva-drm, loaded by name at run time (their public API in va.h and va_drm.h). A missing library or driver is not an error until a
/// video that needs it is opened; then <see cref="MediaUnsupportedException"/> says what was expected.
/// </summary>
internal sealed unsafe class VaApi
{
    private static readonly object s_lock = new();
    private static VaApi? s_api;
    private static bool s_tried;
    private static readonly Dictionary<string, IVaDevice?> s_devices = [];

    public delegate* unmanaged<int, nint> vaGetDisplayDRM;
    public delegate* unmanaged<nint, int*, int*, int> vaInitialize;
    public delegate* unmanaged<nint, int> vaTerminate;
    public delegate* unmanaged<nint, byte*> vaQueryVendorString;
    public delegate* unmanaged<nint, int> vaMaxNumProfiles;
    public delegate* unmanaged<nint, int*, int*, int> vaQueryConfigProfiles;
    public delegate* unmanaged<nint, int, int*, int*, int> vaQueryConfigEntrypoints;
    public delegate* unmanaged<nint, int, int, VaConfigAttrib*, int, int> vaGetConfigAttributes;
    public delegate* unmanaged<nint, int, int, VaConfigAttrib*, int, uint*, int> vaCreateConfig;
    public delegate* unmanaged<nint, uint, int> vaDestroyConfig;
    public delegate* unmanaged<nint, uint, uint, uint, uint*, uint, VaSurfaceAttrib*, uint, int> vaCreateSurfaces;
    public delegate* unmanaged<nint, uint*, int, int> vaDestroySurfaces;
    public delegate* unmanaged<nint, uint, int, int, int, uint*, int, uint*, int> vaCreateContext;
    public delegate* unmanaged<nint, uint, int> vaDestroyContext;
    public delegate* unmanaged<nint, uint, int, uint, uint, void*, uint*, int> vaCreateBuffer;
    public delegate* unmanaged<nint, uint, int> vaDestroyBuffer;
    public delegate* unmanaged<nint, uint, void**, int> vaMapBuffer;
    public delegate* unmanaged<nint, uint, int> vaUnmapBuffer;
    public delegate* unmanaged<nint, uint, uint, int> vaBeginPicture;
    public delegate* unmanaged<nint, uint, uint*, int, int> vaRenderPicture;
    public delegate* unmanaged<nint, uint, int> vaEndPicture;
    public delegate* unmanaged<nint, uint, int> vaSyncSurface;
    public delegate* unmanaged<nint, uint, VaImage*, int> vaDeriveImage;
    public delegate* unmanaged<nint, uint, int> vaDestroyImage;
    public delegate* unmanaged<int, byte*> vaErrorStr;

    private VaApi()
    {
    }

    /// <summary>The loaded libraries, or null when the system has no libva (or VA-API is switched off with <c>ONEPLATFORM_MEDIA_VAAPI=0</c>).</summary>
    public static VaApi? TryLoad()
    {
        lock (s_lock)
        {
            if (s_tried)
            {
                return s_api;
            }

            s_tried = true;
            if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VAAPI") == "0")
            {
                return null;
            }

            if (!NativeLibrary.TryLoad("libva.so.2", out var va) || !NativeLibrary.TryLoad("libva-drm.so.2", out var drm))
            {
                return null;
            }

            var a = new VaApi();
            try
            {
                a.vaGetDisplayDRM = (delegate* unmanaged<int, nint>)NativeLibrary.GetExport(drm, "vaGetDisplayDRM");
                a.vaInitialize = (delegate* unmanaged<nint, int*, int*, int>)NativeLibrary.GetExport(va, "vaInitialize");
                a.vaTerminate = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(va, "vaTerminate");
                a.vaQueryVendorString = (delegate* unmanaged<nint, byte*>)NativeLibrary.GetExport(va, "vaQueryVendorString");
                a.vaMaxNumProfiles = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(va, "vaMaxNumProfiles");
                a.vaQueryConfigProfiles = (delegate* unmanaged<nint, int*, int*, int>)NativeLibrary.GetExport(va, "vaQueryConfigProfiles");
                a.vaQueryConfigEntrypoints = (delegate* unmanaged<nint, int, int*, int*, int>)NativeLibrary.GetExport(va, "vaQueryConfigEntrypoints");
                a.vaGetConfigAttributes = (delegate* unmanaged<nint, int, int, VaConfigAttrib*, int, int>)NativeLibrary.GetExport(va, "vaGetConfigAttributes");
                a.vaCreateConfig = (delegate* unmanaged<nint, int, int, VaConfigAttrib*, int, uint*, int>)NativeLibrary.GetExport(va, "vaCreateConfig");
                a.vaDestroyConfig = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaDestroyConfig");
                a.vaCreateSurfaces = (delegate* unmanaged<nint, uint, uint, uint, uint*, uint, VaSurfaceAttrib*, uint, int>)NativeLibrary.GetExport(va, "vaCreateSurfaces");
                a.vaDestroySurfaces = (delegate* unmanaged<nint, uint*, int, int>)NativeLibrary.GetExport(va, "vaDestroySurfaces");
                a.vaCreateContext = (delegate* unmanaged<nint, uint, int, int, int, uint*, int, uint*, int>)NativeLibrary.GetExport(va, "vaCreateContext");
                a.vaDestroyContext = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaDestroyContext");
                a.vaCreateBuffer = (delegate* unmanaged<nint, uint, int, uint, uint, void*, uint*, int>)NativeLibrary.GetExport(va, "vaCreateBuffer");
                a.vaDestroyBuffer = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaDestroyBuffer");
                a.vaMapBuffer = (delegate* unmanaged<nint, uint, void**, int>)NativeLibrary.GetExport(va, "vaMapBuffer");
                a.vaUnmapBuffer = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaUnmapBuffer");
                a.vaBeginPicture = (delegate* unmanaged<nint, uint, uint, int>)NativeLibrary.GetExport(va, "vaBeginPicture");
                a.vaRenderPicture = (delegate* unmanaged<nint, uint, uint*, int, int>)NativeLibrary.GetExport(va, "vaRenderPicture");
                a.vaEndPicture = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaEndPicture");
                a.vaSyncSurface = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaSyncSurface");
                a.vaDeriveImage = (delegate* unmanaged<nint, uint, VaImage*, int>)NativeLibrary.GetExport(va, "vaDeriveImage");
                a.vaDestroyImage = (delegate* unmanaged<nint, uint, int>)NativeLibrary.GetExport(va, "vaDestroyImage");
                a.vaErrorStr = (delegate* unmanaged<int, byte*>)NativeLibrary.GetExport(va, "vaErrorStr");
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }

            s_api = a;
            return a;
        }
    }

    public string Error(int status)
    {
        var p = vaErrorStr(status);
        return (p == null ? "" : Marshal.PtrToStringAnsi((nint)p)) + $" ({status})";
    }

    /// <summary>Render nodes to try, best first: the one <c>ONEPLATFORM_MEDIA_VAAPI_DEVICE</c> names, else every <c>/dev/dri/renderD*</c> in order.</summary>
    public static List<string> RenderNodes()
    {
        var list = new List<string>();
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VAAPI_DEVICE") is { Length: > 0 } one)
        {
            list.Add(one);
            return list;
        }

        try
        {
            if (Directory.Exists("/dev/dri"))
            {
                foreach (var f in Directory.GetFileSystemEntries("/dev/dri", "renderD*"))
                {
                    list.Add(f);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        list.Sort(StringComparer.Ordinal);
        return list;
    }

    /// <summary>The device on a render node, or null when libva or the driver does not open it. Opened once per node and kept for the process.</summary>
    public static IVaDevice? OpenDevice(string node)
    {
        lock (s_lock)
        {
            if (s_devices.TryGetValue(node, out var known))
            {
                return known;
            }

            IVaDevice? dev = null;
            if (TryLoad() is { } api)
            {
                dev = VaDevice.TryOpen(api, node);
            }

            s_devices[node] = dev;
            return dev;
        }
    }

    /// <summary>The first device that decodes one of <paramref name="profiles"/>, with the profile it picked.</summary>
    public static IVaDevice? Find(ReadOnlySpan<int> profiles, out int profile)
    {
        profile = 0;
        foreach (var node in RenderNodes())
        {
            if (OpenDevice(node) is not { } d)
            {
                continue;
            }

            foreach (var p in profiles)
            {
                if (d.Supports(p))
                {
                    profile = p;
                    return d;
                }
            }
        }

        return null;
    }

    /// <summary>Overrides device discovery (tests inject a recording device here). Null restores discovery.</summary>
    internal static Func<IVaDevice?>? TestDevice;

    /// <summary>The device for a codec's profiles, or <see cref="MediaUnsupportedException"/> naming what was expected.</summary>
    public static IVaDevice Require(string codecName, string label, ReadOnlySpan<int> profiles, out int profile)
    {
        if (TestDevice?.Invoke() is { } t)
        {
            foreach (var p in profiles)
            {
                if (t.Supports(p))
                {
                    profile = p;
                    return t;
                }
            }
        }
        else if (Find(profiles, out profile) is { } d)
        {
            return d;
        }

        profile = 0;
        throw new MediaUnsupportedException(codecName, $"No hardware decoder for {label} video: expected libva (libva.so.2 and libva-drm.so.2) with a driver that decodes {label} on a /dev/dri render node, or a graphics driver with Vulkan Video decode (set ONEPLATFORM_MEDIA_VAAPI_DEVICE to pick a render node).");
    }

    public static bool Supports(ReadOnlySpan<int> profiles)
    {
        if (TestDevice?.Invoke() is { } t)
        {
            foreach (var p in profiles)
            {
                if (t.Supports(p))
                {
                    return true;
                }
            }

            return false;
        }

        return Find(profiles, out _) is not null;
    }
}

internal sealed unsafe class VaDevice : IVaDevice
{
    private readonly VaApi _api;
    private readonly nint _dpy;
    private readonly SafeFileHandle _fd;
    private readonly HashSet<int> _vld = [];

    public string Name { get; }

    private VaDevice(VaApi api, nint dpy, SafeFileHandle fd, string name)
    {
        _api = api;
        _dpy = dpy;
        _fd = fd;
        Name = name;
    }

    public static VaDevice? TryOpen(VaApi api, string node)
    {
        SafeFileHandle fd;
        try
        {
            fd = File.OpenHandle(node, FileMode.Open, FileAccess.ReadWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var dpy = api.vaGetDisplayDRM((int)fd.DangerousGetHandle());
        int major = 0, minor = 0;
        if (dpy == 0 || api.vaInitialize(dpy, &major, &minor) != 0)
        {
            fd.Dispose();
            return null;
        }

        var vendor = api.vaQueryVendorString(dpy);
        var dev = new VaDevice(api, dpy, fd, (vendor == null ? "" : Marshal.PtrToStringAnsi((nint)vendor)) + " on " + node);
        var max = api.vaMaxNumProfiles(dpy);
        var profiles = new int[Math.Max(max, 1)];
        int n = 0;
        fixed (int* p = profiles)
        {
            if (api.vaQueryConfigProfiles(dpy, p, &n) != 0)
            {
                n = 0;
            }
        }

        var eps = stackalloc int[32];
        for (var i = 0; i < n; i++)
        {
            int en = 0;
            if (api.vaQueryConfigEntrypoints(dpy, profiles[i], eps, &en) != 0)
            {
                continue;
            }

            for (var k = 0; k < en && k < 32; k++)
            {
                if (eps[k] == 1)   // VAEntrypointVLD
                {
                    dev._vld.Add(profiles[i]);
                }
            }
        }

        return dev;
    }

    public bool Supports(int profile) => _vld.Contains(profile);

    public IVaSession Open(int profile, int bitDepth, int width, int height, int surfaces) => new VaSession(this, _api, _dpy, profile, bitDepth, width, height, surfaces);

    public void Dispose()
    {
        _api.vaTerminate(_dpy);
        _fd.Dispose();
    }

    private sealed class VaSession : IVaSession
    {
        private const int VaRtFormatYuv420 = 1, VaRtFormatYuv42010 = 0x100;
        private const int BufPicture = 0, BufIq = 1, BufSliceParam = 4, BufSliceData = 5;

        private readonly VaApi _api;
        private readonly nint _dpy;
        private readonly uint _config;
        private readonly uint _context;
        private readonly uint[] _surfaces;
        private readonly int _bytes;

        public VaSession(VaDevice dev, VaApi api, nint dpy, int profile, int bitDepth, int width, int height, int surfaces)
        {
            _api = api;
            _dpy = dpy;
            _bytes = bitDepth > 8 ? 2 : 1;
            var rt = new VaConfigAttrib { Type = 0, Value = bitDepth > 8 ? (uint)VaRtFormatYuv42010 : (uint)VaRtFormatYuv420 };   // VAConfigAttribRTFormat
            uint cfg;
            Check(api.vaCreateConfig(dpy, profile, 1, &rt, 1, &cfg), "vaCreateConfig");
            _config = cfg;
            _surfaces = new uint[surfaces];
            // Ask for the 4:2:0 two-plane layouts the read-back expects: NV12 at 8 bits, P010 at 10.
            var attr = new VaSurfaceAttrib { Type = 1, Flags = 2, ValueType = 1, Value = bitDepth > 8 ? 0x30313050 : 0x3231564E };   // VASurfaceAttribPixelFormat, VA_SURFACE_ATTRIB_SETTABLE, integer: P010 / NV12
            fixed (uint* s = _surfaces)
            {
                var r = api.vaCreateSurfaces(dpy, (uint)(bitDepth > 8 ? VaRtFormatYuv42010 : VaRtFormatYuv420), (uint)width, (uint)height, s, (uint)surfaces, &attr, 1);
                if (r != 0)
                {
                    api.vaDestroyConfig(dpy, cfg);
                    throw new MediaException("vaCreateSurfaces failed: " + api.Error(r));
                }

                uint ctx;
                r = api.vaCreateContext(dpy, cfg, width, height, 1, s, surfaces, &ctx);   // VA_PROGRESSIVE
                if (r != 0)
                {
                    api.vaDestroySurfaces(dpy, s, surfaces);
                    api.vaDestroyConfig(dpy, cfg);
                    throw new MediaException("vaCreateContext failed: " + api.Error(r));
                }

                _context = ctx;
            }
        }

        private void Check(int status, string what)
        {
            if (status != 0)
            {
                throw new MediaException($"{what} failed: {_api.Error(status)}");
            }
        }

        public uint SurfaceId(int index) => _surfaces[index];

        public void Decode(int target, ReadOnlySpan<byte> pictureParams, ReadOnlySpan<byte> iqMatrix, ReadOnlySpan<byte> sliceParams, int sliceCount, ReadOnlySpan<byte> sliceData)
        {
            var ids = stackalloc uint[4];
            var n = 0;
            try
            {
                ids[n++] = Buffer(BufPicture, pictureParams, 1);
                if (!iqMatrix.IsEmpty)
                {
                    ids[n++] = Buffer(BufIq, iqMatrix, 1);
                }

                ids[n++] = Buffer(BufSliceParam, sliceParams, sliceCount);
                ids[n++] = Buffer(BufSliceData, sliceData, 1);
                Check(_api.vaBeginPicture(_dpy, _context, _surfaces[target]), "vaBeginPicture");
                var r = _api.vaRenderPicture(_dpy, _context, ids, n);
                // The picture is ended even when the render call failed, so the context is usable again.
                var e = _api.vaEndPicture(_dpy, _context);
                Check(r, "vaRenderPicture");
                Check(e, "vaEndPicture");
                Check(_api.vaSyncSurface(_dpy, _surfaces[target]), "vaSyncSurface");
            }
            finally
            {
                for (var i = 0; i < n; i++)
                {
                    // libva may already have released a rendered buffer; the status says so and is not an error.
                    _ = _api.vaDestroyBuffer(_dpy, ids[i]);
                }
            }
        }

        private uint Buffer(int type, ReadOnlySpan<byte> data, int elements)
        {
            if (elements < 1 || data.Length % elements != 0)
            {
                throw new MediaException("A decode buffer has an uneven element size.");
            }

            uint id;
            fixed (byte* p = data)
            {
                Check(_api.vaCreateBuffer(_dpy, _context, type, (uint)(data.Length / elements), (uint)elements, p, &id), "vaCreateBuffer");
            }

            return id;
        }

        public void Read(int surface, int width, int height, byte* planes)
        {
            VaImage img;
            Check(_api.vaSyncSurface(_dpy, _surfaces[surface]), "vaSyncSurface");
            Check(_api.vaDeriveImage(_dpy, _surfaces[surface], &img), "vaDeriveImage");
            try
            {
                void* map;
                Check(_api.vaMapBuffer(_dpy, img.Buf, &map), "vaMapBuffer");
                try
                {
                    if (img.NumPlanes < 2 || img.Width < width || img.Height < height)
                    {
                        throw new MediaException($"The driver's picture is {img.Width}x{img.Height} in {img.NumPlanes} planes, not the {width}x{height} two-plane picture the decoder made.");
                    }

                    var rowBytes = (long)width * _bytes;
                    for (var plane = 0; plane < 2; plane++)
                    {
                        var rows = plane == 0 ? height : height / 2;
                        var pitch = (long)img.Pitches[plane];
                        var offset = (long)img.Offsets[plane];
                        if (pitch < rowBytes || offset + pitch * rows > img.DataSize)
                        {
                            throw new MediaException("The driver's picture planes lie outside its buffer.");
                        }

                        var src = (byte*)map + offset;
                        var dst = planes + (plane == 0 ? 0 : rowBytes * height);
                        for (var y = 0; y < rows; y++)
                        {
                            new ReadOnlySpan<byte>(src + y * pitch, (int)rowBytes).CopyTo(new Span<byte>(dst + y * rowBytes, (int)rowBytes));
                        }
                    }
                }
                finally
                {
                    _api.vaUnmapBuffer(_dpy, img.Buf);
                }
            }
            finally
            {
                _api.vaDestroyImage(_dpy, img.ImageId);
            }
        }

        public void Dispose()
        {
            _api.vaDestroyContext(_dpy, _context);
            fixed (uint* s = _surfaces)
            {
                _api.vaDestroySurfaces(_dpy, s, _surfaces.Length);
            }

            _api.vaDestroyConfig(_dpy, _config);
        }
    }
}
