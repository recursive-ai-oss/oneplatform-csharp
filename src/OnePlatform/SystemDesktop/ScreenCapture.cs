using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>One display (monitor) of the desktop.</summary>
/// <param name="Id">Identifies the display to <see cref="ScreenCapture.CaptureDisplay"/>. Take it from <see cref="ScreenCapture.GetDisplays"/>; do not store it across sessions or assume it is small or dense.</param>
/// <param name="Name">A name for the display: the monitor's output name where the system gives one.</param>
/// <param name="Bounds">Where the display sits on the desktop: pixels on Windows and X11, points on macOS (see <paramref name="Scale"/>). The origin is the primary display's top-left, so a display left of it has negative x. All zero when the system does not say (a Wayland desktop through the screenshot portal).</param>
/// <param name="IsPrimary">Whether this is the primary display.</param>
/// <param name="Scale">Pixels per unit of <paramref name="Bounds"/>: 2 on a Retina display, else 1. A capture's pixel size is the bounds times this.</param>
public sealed record DisplayInfo(int Id, string Name, ScreenRect Bounds, bool IsPrimary, float Scale);

/// <summary>How <see cref="ScreenCapture"/> reads the screen.</summary>
public enum ScreenCaptureBackend : byte
{
    /// <summary>The best one for this system: GDI on Windows, Core Graphics on macOS; on Linux the screenshot portal in a Wayland session, otherwise X11.</summary>
    Auto,

    /// <summary>Windows GDI: copies the screen's composed contents, so windows drawn by the GPU are included.</summary>
    Windows,

    /// <summary>macOS Core Graphics display images. Needs the Screen Recording permission.</summary>
    Quartz,

    /// <summary><c>XGetImage</c> on the root window of the X server named by <see cref="ScreenCaptureOptions.DisplayName"/> or <c>DISPLAY</c>. Under Xwayland this shows only X windows.</summary>
    X11,

    /// <summary>The XDG Screenshot portal. It captures the whole desktop in one image, and the desktop may ask the user to confirm.</summary>
    ScreenshotPortal,
}

/// <summary>Options for <see cref="ScreenCapture"/>.</summary>
public sealed record ScreenCaptureOptions
{
    /// <summary>The way to read the screen.</summary>
    public ScreenCaptureBackend Backend { get; init; } = ScreenCaptureBackend.Auto;

    /// <summary>X11: the display name such as <c>:1</c>; null reads <c>DISPLAY</c>.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Portal: the session bus connection to use; null makes one for the call. A shared connection should have <see cref="DBusConnection.PortalAppId"/> set.</summary>
    public DBusConnection? Connection { get; init; }

    /// <summary>Portal: the parent window identifier for any dialog, or empty.</summary>
    public string ParentWindow { get; init; } = "";

    /// <summary>
    /// Portal: let the user choose what to capture instead of taking the whole desktop at once. The portal decides whether a first
    /// non-interactive request from this app needs consent, so even with this false a dialog can appear once.
    /// </summary>
    public bool Interactive { get; init; }
}

/// <summary>
/// Reads the screen without the user choosing anything where the operating system allows it: the whole of one display as 32-bit pixels.
/// Windows needs nothing; macOS needs the Screen Recording permission (<see cref="OsPermissionException"/>); X11 needs nothing; a Wayland
/// desktop only offers the Screenshot portal, which captures the whole desktop and may ask the user.
/// Threading: any thread. A call takes as long as the copy, tens of milliseconds for a 4K display.
/// </summary>
public static class ScreenCapture
{
    /// <summary>Whether this system has a way to read the screen. It does not check permissions.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    private static ScreenCaptureBackend Resolve(ScreenCaptureOptions o)
    {
        if (o.Backend != ScreenCaptureBackend.Auto)
        {
            return o.Backend;
        }

        if (OperatingSystem.IsWindows())
        {
            return ScreenCaptureBackend.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return ScreenCaptureBackend.Quartz;
        }

        if (OperatingSystem.IsLinux())
        {
            var wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            var x = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
            return wayland || !x ? ScreenCaptureBackend.ScreenshotPortal : ScreenCaptureBackend.X11;
        }

        throw new ShellUnavailableException("Screen capture", "no way to read the screen is known for this system");
    }

    /// <summary>Lists the displays, primary first.</summary>
    /// <param name="options">Options, or null for the defaults.</param>
    /// <returns>At least one display.</returns>
    /// <exception cref="ShellUnavailableException">This system has no way to list displays, or the chosen backend is not available here.</exception>
    public static IReadOnlyList<DisplayInfo> GetDisplays(ScreenCaptureOptions? options = null)
    {
        options ??= new ScreenCaptureOptions();
        return Resolve(options) switch
        {
            ScreenCaptureBackend.Windows => WindowsCapture.Displays(),
            ScreenCaptureBackend.Quartz => QuartzCapture.Displays(),
            ScreenCaptureBackend.X11 => X11Capture.Displays(options.DisplayName),
            ScreenCaptureBackend.ScreenshotPortal => [new DisplayInfo(0, "desktop", default, true, 1)],
            _ => throw new ShellUnavailableException("Screen capture", "no such backend"),
        };
    }

    /// <summary>Captures one display. Use <see cref="CaptureDisplayAsync"/> for the portal, whose reply arrives asynchronously.</summary>
    /// <param name="displayId">An <see cref="DisplayInfo.Id"/> from <see cref="GetDisplays"/>.</param>
    /// <param name="options">Options, or null for the defaults.</param>
    /// <returns>BGRA pixels, rows top to bottom, alpha 255.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No display has this id.</exception>
    /// <exception cref="OsPermissionException">The user has not granted the permission or declined the dialog.</exception>
    /// <exception cref="ShellUnavailableException">The system cannot capture, or the capture failed; the message says why.</exception>
    public static ScreenshotImage CaptureDisplay(int displayId, ScreenCaptureOptions? options = null) =>
        CaptureDisplayAsync(displayId, options).GetAwaiter().GetResult();

    /// <summary>Captures one display without blocking on the portal's reply.</summary>
    /// <param name="displayId">An <see cref="DisplayInfo.Id"/> from <see cref="GetDisplays"/>.</param>
    /// <param name="options">Options, or null for the defaults.</param>
    /// <param name="cancellation">Cancels the wait for the portal.</param>
    /// <returns>BGRA pixels, rows top to bottom, alpha 255.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No display has this id.</exception>
    /// <exception cref="OsPermissionException">The user has not granted the permission or declined the dialog.</exception>
    /// <exception cref="ShellUnavailableException">The system cannot capture, or the capture failed; the message says why.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public static async Task<ScreenshotImage> CaptureDisplayAsync(int displayId, ScreenCaptureOptions? options = null, CancellationToken cancellation = default)
    {
        options ??= new ScreenCaptureOptions();
        switch (Resolve(options))
        {
            case ScreenCaptureBackend.Windows:
                return WindowsCapture.Capture(displayId);
            case ScreenCaptureBackend.Quartz:
                return QuartzCapture.Capture(displayId);
            case ScreenCaptureBackend.X11:
                return X11Capture.Capture(displayId, options.DisplayName);
            case ScreenCaptureBackend.ScreenshotPortal:
                if (displayId != 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(displayId), "The screenshot portal has one display, 0: the whole desktop.");
                }

                return await PortalCapture.CaptureAsync(options, cancellation).ConfigureAwait(false);
            default:
                throw new ShellUnavailableException("Screen capture", "no such backend");
        }
    }
}

internal static unsafe class WindowsCapture
{
    private static readonly nint PerMonitorV2 = -4;

    private static nint SetThreadDpiAwarenessContext(nint context) => WindowsSystemInput.SetThreadDpiAwarenessContext(context);

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ShellUnavailableException("Screen capture", "GDI capture needs Windows");
        }
    }

    public static IReadOnlyList<DisplayInfo> Displays()
    {
        RequireWindows();
        var old = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            var found = new List<(ScreenRect Area, bool Primary)>();
            var handle = GCHandle.Alloc(found);
            try
            {
                _ = Win32Native.EnumDisplayMonitors(0, null, &Found, GCHandle.ToIntPtr(handle));
            }
            finally
            {
                handle.Free();
            }

            var ordered = found.Where(f => f.Primary).Concat(found.Where(f => !f.Primary)).ToArray();
            if (ordered.Length == 0)
            {
                throw new ShellUnavailableException("Screen capture", "Windows reports no display (no interactive session)");
            }

            return ordered.Select((f, i) => new DisplayInfo(i, "Display " + (i + 1), f.Area, f.Primary, 1f)).ToArray();
        }
        finally
        {
            if (old != 0)
            {
                _ = SetThreadDpiAwarenessContext(old);
            }
        }
    }

    [UnmanagedCallersOnly]
    private static int Found(nint monitor, nint hdc, Win32Native.Rect* rect, nint data)
    {
        var info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
        Win32Native.GetMonitorInfo(monitor, &info);
        if (GCHandle.FromIntPtr(data).Target is List<(ScreenRect, bool)> list)
        {
            var m = info.Monitor;
            list.Add((new ScreenRect(m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top), (info.Flags & 1) != 0));
        }

        return 1;
    }

    public static ScreenshotImage Capture(int displayId)
    {
        var displays = Displays();
        if ((uint)displayId >= (uint)displays.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(displayId), $"There is no display {displayId}; there are {displays.Count}.");
        }

        var area = displays[displayId].Bounds;
        var old = SetThreadDpiAwarenessContext(PerMonitorV2);
        var screen = Win32Native.GetDC(0);
        if (screen == 0)
        {
            throw new ShellUnavailableException("Screen capture", "Windows gave no device context for the screen (no interactive session)");
        }

        var dc = ShellNative.CreateCompatibleDC(screen);
        var bitmap = ShellNative.CreateCompatibleBitmap(screen, area.Width, area.Height);
        var previous = ShellNative.SelectObject(dc, bitmap);
        try
        {
            // CAPTUREBLT includes layered windows, which overlays and many modern apps are.
            if (!ShellNative.BitBlt(dc, 0, 0, area.Width, area.Height, screen, area.X, area.Y, ShellNative.Srccopy | ShellNative.CaptureBlt))
            {
                throw new ShellUnavailableException("Screen capture", "Windows could not copy the screen (the desktop may be locked or a secure prompt may be showing)");
            }

            _ = ShellNative.SelectObject(dc, previous);
            previous = 0;
            var pixels = new byte[checked(area.Width * area.Height * 4)];
            var header = new ShellNative.BitmapInfoHeader
            {
                Size = (uint)sizeof(ShellNative.BitmapInfoHeader),
                Width = area.Width,
                Height = -area.Height, // negative: rows top to bottom
                Planes = 1,
                BitCount = 32,
            };
            fixed (byte* p = pixels)
            {
                if (ShellNative.GetDIBits(dc, bitmap, 0, (uint)area.Height, p, &header, 0) != area.Height)
                {
                    throw new ShellUnavailableException("Screen capture", "Windows could not read the copied pixels");
                }
            }

            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255; // GDI leaves the fourth byte undefined
            }

            return new ScreenshotImage(area.Width, area.Height, pixels);
        }
        finally
        {
            if (previous != 0)
            {
                _ = ShellNative.SelectObject(dc, previous);
            }

            _ = Win32Native.DeleteObject(bitmap);
            _ = ShellNative.DeleteDC(dc);
            _ = Win32Native.ReleaseDC(0, screen);
            if (old != 0)
            {
                _ = SetThreadDpiAwarenessContext(old);
            }
        }
    }
}

internal static unsafe class QuartzCapture
{
    private static void Require()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new ShellUnavailableException("Screen capture", "Core Graphics capture needs macOS");
        }
    }

    public static IReadOnlyList<DisplayInfo> Displays()
    {
        Require();
        var ids = stackalloc uint[32];
        uint count;
        if (MacNative.CGGetActiveDisplayList(32, ids, &count) != 0 || count == 0)
        {
            throw new ShellUnavailableException("Screen capture", "macOS reports no active display");
        }

        var main = MacNative.CGMainDisplayID();
        var list = new List<DisplayInfo>();
        for (var i = 0; i < count; i++)
        {
            var b = MacNative.CGDisplayBounds(ids[i]);
            var points = Math.Max(1.0, b.Size.Width);
            var scale = (float)(MacNative.CGDisplayPixelsWide(ids[i]) / points);
            list.Add(new DisplayInfo((int)ids[i], "Display " + ids[i], new ScreenRect((int)b.Origin.X, (int)b.Origin.Y, (int)b.Size.Width, (int)b.Size.Height), ids[i] == main, scale));
        }

        return list.OrderByDescending(d => d.IsPrimary).ToArray();
    }

    public static ScreenshotImage Capture(int displayId)
    {
        Require();
        if (!Displays().Any(d => d.Id == displayId))
        {
            throw new ArgumentOutOfRangeException(nameof(displayId), $"There is no display {displayId}.");
        }

        // Without the permission the system returns only the desktop picture, which would look like a capture but is not one.
        if (!MacNative.CGPreflightScreenCaptureAccess())
        {
            throw new OsPermissionException("Screen capture", "Screen Recording",
                "open System Settings, Privacy & Security, Screen Recording and switch this program on, then start it again");
        }

        var image = MacNative.CGDisplayCreateImage((uint)displayId);
        if (image == 0)
        {
            throw new ShellUnavailableException("Screen capture", "macOS returned no image for the display");
        }

        var space = MacNative.CGColorSpaceCreateDeviceRGB();
        try
        {
            var w = (int)MacNative.CGImageGetWidth(image);
            var h = (int)MacNative.CGImageGetHeight(image);
            var pixels = new byte[checked(w * h * 4)];
            fixed (byte* p = pixels)
            {
                // kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little: bytes in memory are blue, green, red, alpha.
                var ctx = MacNative.CGBitmapContextCreate(p, (nuint)w, (nuint)h, 8, (nuint)(w * 4), space, 2u | (2u << 12));
                if (ctx == 0)
                {
                    throw new ShellUnavailableException("Screen capture", "macOS could not make a bitmap to copy the display into");
                }

                MacNative.CGContextDrawImage(ctx, new Cocoa.CGRect { Size = { Width = w, Height = h } }, image);
                MacNative.CGContextRelease(ctx);
            }

            return new ScreenshotImage(w, h, pixels);
        }
        finally
        {
            MacNative.CGColorSpaceRelease(space);
            MacNative.CGImageRelease(image);
        }
    }
}

internal static unsafe class X11Capture
{
    private static nint Open(string? name)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new ShellUnavailableException("Screen capture", "X11 capture needs Linux");
        }

        try
        {
            var d = XSystemNative.Open(name);
            if (d == 0)
            {
                throw new ShellUnavailableException("Screen capture", $"the X display '{name ?? Environment.GetEnvironmentVariable("DISPLAY") ?? "(DISPLAY is not set)"}' cannot be opened");
            }

            XSystemNative.IgnoreErrors();
            return d;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new ShellUnavailableException("Screen capture", "libX11 is needed (" + e.Message + ")");
        }
    }

    public static IReadOnlyList<DisplayInfo> Displays(string? name)
    {
        var d = Open(name);
        try
        {
            return ListMonitors(d);
        }
        finally
        {
            Xlib.CloseDisplay(d);
        }
    }

    private static List<DisplayInfo> ListMonitors(nint d)
    {
        var list = new List<DisplayInfo>();
        var root = Xlib.RootWindow(d, Xlib.DefaultScreen(d));
        try
        {
            // RandR's first call on a connection sets the extension up.
            using var connections = Xlib.Connections.EnterScope();
            int n;
            var monitors = XSystemNative.RRGetMonitors(d, root, 1, &n);
            if (monitors is not null)
            {
                for (var i = 0; i < n; i++)
                {
                    var m = monitors[i];
                    var nameBytes = m.Name != 0 ? XSystemNative.GetAtomName(d, m.Name) : null;
                    var label = nameBytes is null ? "Monitor " + (i + 1) : Marshal.PtrToStringUTF8((nint)nameBytes) ?? "Monitor " + (i + 1);
                    if (nameBytes is not null)
                    {
                        Xlib.Free(nameBytes);
                    }

                    list.Add(new DisplayInfo(i, label, new ScreenRect(m.X, m.Y, m.Width, m.Height), m.Primary != 0, 1f));
                }

                XSystemNative.RRFreeMonitors(monitors);
            }
        }
        catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
        {
            // No RandR library: the whole screen is the one display.
        }

        if (list.Count == 0)
        {
            list.Add(new DisplayInfo(0, "Screen", new ScreenRect(0, 0, Xlib.DisplayWidth(d, Xlib.DefaultScreen(d)), Xlib.DisplayHeight(d, Xlib.DefaultScreen(d))), true, 1f));
        }

        if (!list.Any(m => m.IsPrimary))
        {
            list[0] = list[0] with { IsPrimary = true }; // RandR has no primary output until the user sets one
        }

        // The primary one first, so id order matches the other systems.
        var ordered = list.OrderByDescending(m => m.IsPrimary).Select((m, i) => m with { Id = i }).ToList();
        return ordered;
    }

    public static ScreenshotImage Capture(int displayId, string? name)
    {
        var d = Open(name);
        try
        {
            var displays = ListMonitors(d);
            if ((uint)displayId >= (uint)displays.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(displayId), $"There is no display {displayId}; there are {displays.Count}.");
            }

            var a = displays[displayId].Bounds;
            var root = Xlib.RootWindow(d, Xlib.DefaultScreen(d));
            var image = XSystemNative.GetImage(d, root, a.X, a.Y, (uint)a.Width, (uint)a.Height, nuint.MaxValue, 2 /* ZPixmap */);
            if (image is null)
            {
                throw new ShellUnavailableException("Screen capture", "the X server refused to give the screen's pixels");
            }

            try
            {
                var im = *image;
                if (im.BitsPerPixel != 32 || im.ByteOrder != 0 || im.RedMask != 0xFF0000 || im.GreenMask != 0xFF00 || im.BlueMask != 0xFF)
                {
                    throw new ShellUnavailableException("Screen capture", $"the X server's pixel format ({im.BitsPerPixel} bits, masks {im.RedMask:X}/{im.GreenMask:X}/{im.BlueMask:X}) is not 32-bit BGRX");
                }

                var pixels = new byte[checked(im.Width * im.Height * 4)];
                for (var y = 0; y < im.Height; y++)
                {
                    new ReadOnlySpan<byte>(im.Data + (long)y * im.BytesPerLine, im.Width * 4).CopyTo(pixels.AsSpan(y * im.Width * 4));
                }

                for (var i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }

                return new ScreenshotImage(im.Width, im.Height, pixels);
            }
            finally
            {
                _ = XSystemNative.DestroyImage(image);
            }
        }
        finally
        {
            Xlib.CloseDisplay(d);
        }
    }
}

internal static class PortalCapture
{
    public static async Task<ScreenshotImage> CaptureAsync(ScreenCaptureOptions options, CancellationToken ct)
    {
        var owns = options.Connection is null;
        DBusConnection connection;
        try
        {
            connection = options.Connection ?? DBusConnection.ConnectSession();
        }
        catch (Exception e) when (e is DBusException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new ShellUnavailableException("Screen capture", "there is no session bus to reach the desktop portal on (" + e.Message + ")");
        }

        try
        {
            string? uri;
            try
            {
                uri = await new ScreenshotPortal(connection).TakeAsync(options.Interactive, options.ParentWindow, ct).ConfigureAwait(false);
            }
            catch (DBusServiceUnavailableException e)
            {
                throw new ShellUnavailableException("Screen capture", "this desktop has no Screenshot portal: " + e.Message);
            }

            if (uri is null)
            {
                throw new OsPermissionException("Screen capture", "Screenshot", "accept the desktop's screenshot request; it was declined or cancelled");
            }

            if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
            {
                throw new ShellUnavailableException("Screen capture", "the portal answered with a location that is not a file: " + uri);
            }

            var path = parsed.LocalPath;
            try
            {
                return PngReader.Decode(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new ShellUnavailableException("Screen capture", "the portal's screenshot could not be read: " + e.Message);
            }
            finally
            {
                // The file is only this call's way of getting the pixels.
                try
                {
                    File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            if (owns)
            {
                connection.Dispose();
            }
        }
    }
}
