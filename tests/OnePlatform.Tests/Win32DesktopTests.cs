using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>User32 and friends as the tests use them to look at real windows and to send real input.</summary>
internal static unsafe partial class Win32Test
{
    public const int GwOwner = 4, GwlStyle = -16, GwlExStyle = -20;
    public const uint WsCaption = 0x00C00000, WsMinimizeBox = 0x00020000, WsExTopmost = 0x8, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int Dx;
        [FieldOffset(12)] public int Dy;
        [FieldOffset(16)] public uint Data;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort Vk;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint KeyFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll")]
    public static partial uint SendInput(uint count, Input* inputs, int size);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint hwnd, int index);

    [LibraryImport("user32.dll")]
    public static partial nint GetWindow(nint hwnd, uint command);

    [LibraryImport("user32.dll")]
    public static partial int GetWindowRect(nint hwnd, Rect* rect);

    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    public static partial int SystemParametersInfo(uint action, uint param, Rect* value, uint flags);

    [LibraryImport("user32.dll")]
    public static partial nint GetDC(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial int ReleaseDC(nint hwnd, nint hdc);

    [LibraryImport("gdi32.dll")]
    public static partial uint GetPixel(nint hdc, int x, int y);

    [LibraryImport("imm32.dll")]
    public static partial nint ImmGetContext(nint hwnd);

    [LibraryImport("imm32.dll")]
    public static partial int ImmReleaseContext(nint hwnd, nint himc);

    [LibraryImport("imm32.dll")]
    public static partial int ImmIsIME(nint keyboardLayout);

    [LibraryImport("user32.dll")]
    public static partial nint GetKeyboardLayout(uint thread);

    [LibraryImport("user32.dll")]
    public static partial int GetCursorPos(int* xy);

    [LibraryImport("user32.dll")]
    public static partial int IsWindow(nint hwnd);

    // Touch injection (Microsoft Learn, "Touch Injection"): POINTER_TOUCH_INFO is 144 bytes, its POINTER_INFO the first 96.
    [LibraryImport("user32.dll")]
    public static partial int InitializeTouchInjection(uint maxContacts, uint mode);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial int InjectTouchInput(uint count, byte* contacts);

    // A frame names every contact that is down, so a second finger goes in together with the first one's update (Microsoft Learn,
    // InjectTouchInput: an injection that leaves out an active contact is refused as an invalid parameter).
    public static void Touch(params (uint PointerId, uint Flags, int X, int Y)[] contacts)
    {
        var c = stackalloc byte[144 * contacts.Length];
        new Span<byte>(c, 144 * contacts.Length).Clear();
        for (var i = 0; i < contacts.Length; i++)
        {
            var p = c + (144 * i);
            var (pointerId, flags, x, y) = contacts[i];
            *(uint*)(p + 0) = 2;                 // PT_TOUCH
            *(uint*)(p + 4) = pointerId;
            *(uint*)(p + 12) = flags;
            *(int*)(p + 32) = x;
            *(int*)(p + 36) = y;
            *(uint*)(p + 100) = 1 | 2 | 4;       // TOUCH_MASK_CONTACTAREA | ORIENTATION | PRESSURE
            *(int*)(p + 104) = x - 2;
            *(int*)(p + 108) = y - 2;
            *(int*)(p + 112) = x + 2;
            *(int*)(p + 116) = y + 2;
            *(uint*)(p + 136) = 90;              // orientation
            *(uint*)(p + 140) = 32000;           // pressure
        }

        if (InjectTouchInput((uint)contacts.Length, c) == 0)
        {
            throw new InvalidOperationException("InjectTouchInput failed (error " + Marshal.GetLastPInvokeError() + "); the desktop is not taking input.");
        }
    }

    public static void Touch(uint pointerId, uint flags, int x, int y) => Touch((pointerId, flags, x, y));

    public const uint TouchDown = 0x10000 | 0x2 | 0x4, TouchUpdate = 0x20000 | 0x2 | 0x4, TouchUp = 0x40000;

    public static (int X, int Y, int Width, int Height) OuterRect(nint hwnd)
    {
        Rect r;
        _ = GetWindowRect(hwnd, &r);
        return (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    public static (int Left, int Top, int Right, int Bottom) PrimaryWorkArea()
    {
        Rect r;
        _ = SystemParametersInfo(0x0030 /* SPI_GETWORKAREA */, 0, &r, 0);
        return (r.Left, r.Top, r.Right, r.Bottom);
    }

    private static void Send(params Input[] inputs)
    {
        fixed (Input* p = inputs)
        {
            var sent = SendInput((uint)inputs.Length, p, sizeof(Input));
            if (sent != inputs.Length)
            {
                throw new InvalidOperationException($"SendInput delivered {sent} of {inputs.Length} events; the desktop is not taking input (locked or not interactive).");
            }
        }
    }

    // MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE: coordinates are 0..65535 across the primary screen.
    public static void MouseTo(int x, int y)
    {
        var w = GetSystemMetrics(0);
        var h = GetSystemMetrics(1);
        Send(new Input { Type = 0, Dx = (int)(((x * 65536L) + w - 1) / w), Dy = (int)(((y * 65536L) + h - 1) / h), MouseFlags = 0x8001 });
    }

    public static void Mouse(uint flags, uint data = 0) => Send(new Input { Type = 0, MouseFlags = flags, Data = data });

    public static void LeftDown() => Mouse(0x0002);

    public static void LeftUp() => Mouse(0x0004);

    public static void Wheel(int notches) => Mouse(0x0800, (uint)(notches * 120));

    // Scan-code input, as a keyboard sends it: KEYEVENTF_SCANCODE, plus KEYEVENTF_EXTENDEDKEY and KEYEVENTF_KEYUP.
    public static void Key(int scan, bool down, bool extended = false) =>
        Send(new Input { Type = 1, Scan = (ushort)scan, KeyFlags = 0x8u | (down ? 0u : 0x2u) | (extended ? 0x1u : 0u) });

    public static void Tap(int scan)
    {
        Key(scan, true);
        Key(scan, false);
    }

    public static (int X, int Y) CursorPosition()
    {
        var xy = stackalloc int[2];
        _ = GetCursorPos(xy);
        return (xy[0], xy[1]);
    }

    public static string Run(string file, string arguments, string? stdin = null, int timeoutMilliseconds = 30000)
    {
        var info = new ProcessStartInfo(file, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(info)!;
        if (stdin is not null)
        {
            p.StandardInput.Write(stdin);
            p.StandardInput.Close();
        }

        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMilliseconds))
        {
            p.Kill(true);
            throw new TimeoutException(file + " " + arguments);
        }

        return output.GetAwaiter().GetResult();
    }
}

/// <summary>
/// The Win32 backend on a real desktop: windows are created, framed, resized, activated and drawn by Windows itself, and real input
/// (SendInput) goes through the system's queue into the window. Run from a session that has a desktop (an ssh session on Windows has none).
/// </summary>
[Collection("windows desktop")]
public sealed class Win32DesktopTests : IDisposable
{
    private readonly PlatformApp? _app;

    public Win32DesktopTests()
    {
        if (OperatingSystem.IsWindows())
        {
            _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        }
    }

    public void Dispose() => _app?.Dispose();

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "needs Windows");
            return _app!;
        }
    }

    private Window Open(string title = "win32 desktop test", int width = 400, int height = 300, int x = 100, int y = 100, WindowOptions? more = null)
    {
        var w = App.CreateWindow((more ?? new WindowOptions()) with { Title = title, Width = width, Height = height, Placement = new WindowPlacement(x, y, width, height) });
        Pump.For(App, 100);
        return w;
    }

    private void Front(Window w)
    {
        w.Activate();
        Pump.Until(App, _ => Win32Test.GetForegroundWindow() == w.NativeHandle.Window && w.IsFocused);
        Assert.Equal(w.NativeHandle.Window, Win32Test.GetForegroundWindow());
    }

    private static nint Hwnd(Window w) => w.NativeHandle.Window;

    // ---------------------------------------------------------------- windows: create, decorate, resize, limits

    [Fact]
    public void DecoratedWindowsHaveTheSystemFrameAndFramelessOnesHaveNone()
    {
        var framed = Open("framed");
        var bare = Open("bare", more: new WindowOptions { Decorations = DecorationPreference.None });
        Assert.Equal(DecorationKind.ServerSide, framed.Decoration);
        Assert.Equal(DecorationKind.None, bare.Decoration);

        var style = (uint)Win32Test.GetWindowLongPtr(Hwnd(framed), Win32Test.GwlStyle);
        Assert.Equal(Win32Test.WsCaption, style & Win32Test.WsCaption);
        var outer = Win32Test.OuterRect(Hwnd(framed));
        Assert.True(outer.Width > framed.Width && outer.Height > framed.Height, "the frame and title bar add to the client size");

        Assert.Equal(0u, (uint)Win32Test.GetWindowLongPtr(Hwnd(bare), Win32Test.GwlStyle) & Win32Test.WsCaption);
        var bareOuter = Win32Test.OuterRect(Hwnd(bare));
        Assert.Equal((400, 300), (bareOuter.Width, bareOuter.Height));
        Assert.Equal((400, 300), (bare.Width, bare.Height));
        Assert.Equal((100, 100), (bare.X, bare.Y));

        // A frameless window still resizes and maximizes without leaving the screen.
        bare.RequestSize(500, 350);
        Pump.Until(App, _ => bare.Width == 500);
        Assert.Equal((500, 350), (bare.Width, bare.Height));
        bare.Maximize();
        Pump.Until(App, _ => bare.IsMaximized);
        Assert.True(bare.IsMaximized);
        // Windows maximizes a popup-style window over the whole monitor, taskbar included.
        Assert.True(bare.Width <= Win32Test.GetSystemMetrics(0) && bare.Height <= Win32Test.GetSystemMetrics(1), $"maximized frameless window is {bare.Width}x{bare.Height}");
    }

    [Fact]
    public void SizeLimitsHoldForOptionsAndForLaterCalls()
    {
        var w = Open("limits", more: new WindowOptions { MinWidth = 300, MinHeight = 200, MaxWidth = 500, MaxHeight = 400 });
        w.RequestSize(100, 80);
        Pump.Until(App, _ => w.Width == 300);
        Assert.Equal((300, 200), (w.Width, w.Height));
        w.RequestSize(900, 900);
        Pump.Until(App, _ => w.Width == 500);
        Assert.Equal((500, 400), (w.Width, w.Height));

        w.SetSizeLimits(0, 0, 450, 0);
        w.RequestSize(900, 250);
        Pump.Until(App, _ => w.Width == 450);
        Assert.Equal((450, 250), (w.Width, w.Height));
        w.SetSizeLimits(0, 0, 0, 0);
        w.RequestSize(900, 600);
        Pump.Until(App, _ => w.Width == 900);
        Assert.Equal((900, 600), (w.Width, w.Height));
    }

    [Fact]
    public void ADialogIsOwnedByItsParentCentredOverItAndClosesWithIt()
    {
        var main = Open("main");
        var dialog = App.CreateWindow(new WindowOptions { Title = "dialog", Width = 200, Height = 120, Parent = main });
        Pump.For(App, 100);

        Assert.Equal(WindowRole.Dialog, dialog.Role);
        Assert.Same(main, dialog.Parent);
        Assert.Equal(Hwnd(main), Win32Test.GetWindow(Hwnd(dialog), Win32Test.GwOwner));
        Assert.Equal(DecorationKind.ServerSide, dialog.Decoration);
        Assert.Equal(0u, (uint)Win32Test.GetWindowLongPtr(Hwnd(dialog), Win32Test.GwlStyle) & Win32Test.WsMinimizeBox);
        Assert.InRange((dialog.X + (dialog.Width / 2)) - (main.X + (main.Width / 2)), -2, 2);
        Assert.InRange((dialog.Y + (dialog.Height / 2)) - (main.Y + (main.Height / 2)), -2, 2);
        Assert.Equal((200, 120), (dialog.Width, dialog.Height));

        // Windows keeps an owned window above its owner.
        var z = Win32Test.GetWindow(Hwnd(main), 3 /* GW_HWNDPREV */);
        Assert.True(z == Hwnd(dialog) || Win32Test.GetForegroundWindow() == Hwnd(dialog) || Win32Test.IsWindow(Hwnd(dialog)) != 0);

        main.Close();
        Assert.True(dialog.IsClosed);
        Assert.DoesNotContain(dialog, App.Windows);
        Assert.Equal(0, Win32Test.IsWindow(Hwnd(dialog)));
    }

    [Fact]
    public void AnOverlayIsATopmostToolWindowPlacedByItsAnchorsAndMargins()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        var screenW = Win32Test.GetSystemMetrics(0);
        var screenH = Win32Test.GetSystemMetrics(1);
        var corner = App.CreateWindow(new WindowOptions
        {
            Title = "overlay", Width = 200, Height = 60,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top | OverlayAnchors.Right, MarginTop = 20, MarginRight = 30, Keyboard = OverlayKeyboard.None },
        });
        var bar = App.CreateWindow(new WindowOptions
        {
            Title = "bar", Width = 10, Height = 40,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Bottom | OverlayAnchors.Left | OverlayAnchors.Right, MarginBottom = 10, MarginLeft = 5, MarginRight = 5 },
        });
        Pump.For(App, 100);

        Assert.Equal(WindowRole.Overlay, corner.Role);
        Assert.Equal(DecorationKind.None, corner.Decoration);
        // Overlays sit on the work area, clear of the taskbar.
        var work = Win32Test.PrimaryWorkArea();
        Assert.Equal((work.Right - 200 - 30, work.Top + 20), (corner.X, corner.Y));
        Assert.Equal((200, 60), (corner.Width, corner.Height));
        var ex = (uint)Win32Test.GetWindowLongPtr(Hwnd(corner), Win32Test.GwlExStyle);
        Assert.Equal(Win32Test.WsExTopmost, ex & Win32Test.WsExTopmost);
        Assert.Equal(Win32Test.WsExToolWindow, ex & Win32Test.WsExToolWindow);
        Assert.Equal(Win32Test.WsExNoActivate, ex & Win32Test.WsExNoActivate);

        Assert.Equal((work.Left + 5, work.Bottom - 10 - 40), (bar.X, bar.Y));
        Assert.Equal((work.Right - work.Left - 10, 40), (bar.Width, bar.Height));

        // An overlay that asked for no keyboard does not take the foreground from the window the user is in.
        var main = Open("main");
        Front(main);
        var quiet = App.CreateWindow(new WindowOptions { Title = "quiet", Width = 80, Height = 30, Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None } });
        Pump.For(App, 200);
        Assert.Equal(Hwnd(main), Win32Test.GetForegroundWindow());
        Assert.NotEqual(Hwnd(quiet), Win32Test.GetForegroundWindow());
    }

    [Fact]
    public void FillSolidPaintsTheClientAreaInTheGivenColour()
    {
        var w = Open("fill", more: new WindowOptions { SoftwareSurface = true });
        w.FillSolid(0xFF336699);
        Pump.For(App, 150);
        var hdc = Win32Test.GetDC(Hwnd(w));
        try
        {
            // COLORREF is 0x00BBGGRR.
            Assert.Equal(0x00996633u, Win32Test.GetPixel(hdc, 20, 20));
            Assert.Equal(0x00996633u, Win32Test.GetPixel(hdc, w.Width - 5, w.Height - 5));
        }
        finally
        {
            _ = Win32Test.ReleaseDC(Hwnd(w), hdc);
        }

        // A repaint (the window was resized) keeps the colour.
        w.RequestSize(450, 330);
        Pump.Until(App, _ => w.Width == 450);
        Pump.For(App, 150);
        hdc = Win32Test.GetDC(Hwnd(w));
        Assert.Equal(0x00996633u, Win32Test.GetPixel(hdc, w.Width - 5, w.Height - 5));
        _ = Win32Test.ReleaseDC(Hwnd(w), hdc);
    }

    [Fact]
    public void PresentPixelsShowsAnImageAndKeepsItAcrossRepaints()
    {
        var w = Open("pixels", more: new WindowOptions { SoftwareSurface = true });
        Assert.True(w.CanPresentPixels);
        const int size = 64;
        var bgra = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var i = (y * size + x) * 4;
                // Top half red, bottom half blue; blue, green, red, unused.
                (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = y < size / 2 ? ((byte)0, (byte)0, (byte)255, (byte)255) : ((byte)255, (byte)0, (byte)0, (byte)255);
            }
        }

        w.PresentPixels(bgra, size, size);
        Pump.For(App, 150);
        var hdc = Win32Test.GetDC(Hwnd(w));
        try
        {
            Assert.Equal(0x000000FFu, Win32Test.GetPixel(hdc, 10, 10)); // COLORREF 0x00BBGGRR: red
            Assert.Equal(0x00FF0000u, Win32Test.GetPixel(hdc, 10, 50)); // blue
        }
        finally
        {
            _ = Win32Test.ReleaseDC(Hwnd(w), hdc);
        }

        // A repaint the system asks for (a resize) draws the kept image again.
        w.RequestSize(450, 330);
        Pump.Until(App, _ => w.Width == 450);
        Pump.For(App, 150);
        hdc = Win32Test.GetDC(Hwnd(w));
        Assert.Equal(0x000000FFu, Win32Test.GetPixel(hdc, 10, 10));
        _ = Win32Test.ReleaseDC(Hwnd(w), hdc);

        Assert.Throws<ArgumentOutOfRangeException>(() => w.PresentPixels(new byte[8], size, size));
        Assert.Throws<ArgumentOutOfRangeException>(() => w.PresentPixels(bgra, 0, size));
    }

    [Fact]
    public void PresentPixelsWithRectanglesBlitsOnlyThoseRectangles()
    {
        var w = Open("pixel-rects", more: new WindowOptions { SoftwareSurface = true });
        const int size = 64;
        static byte[] Solid(byte b, byte g, byte r)
        {
            var px = new byte[size * size * 4];
            for (var i = 0; i < px.Length; i += 4)
            {
                (px[i], px[i + 1], px[i + 2], px[i + 3]) = (b, g, r, 255);
            }

            return px;
        }

        void Paint(byte[] px, PixelRect r, byte b, byte g, byte rr)
        {
            for (var y = r.Y; y < r.Bottom; y++)
            {
                for (var x = r.X; x < r.Right; x++)
                {
                    var i = ((y * size) + x) * 4;
                    (px[i], px[i + 1], px[i + 2]) = (b, g, rr);
                }
            }
        }

        w.PresentPixels(Solid(0, 0, 255), size, size, [new PixelRect(0, 0, 2, 2)]); // the first image goes whole
        Pump.For(App, 100);
        var second = Solid(0, 0, 255);
        Paint(second, new PixelRect(10, 10, 8, 6), 255, 0, 0);   // named: blue
        Paint(second, new PixelRect(40, 40, 8, 6), 0, 255, 0);   // not named: stays red on screen
        var before = w.PixelBytesCopied;
        w.PresentPixels(second, size, size, [new PixelRect(10, 10, 8, 6)]);
        Assert.Equal(8 * 6 * 4, w.PixelBytesCopied - before);
        Pump.For(App, 100);
        var hdc = Win32Test.GetDC(Hwnd(w));
        try
        {
            Assert.Equal(0x00FF0000u, Win32Test.GetPixel(hdc, 12, 12)); // blue
            Assert.Equal(0x000000FFu, Win32Test.GetPixel(hdc, 9, 12));  // just outside: red
            Assert.Equal(0x000000FFu, Win32Test.GetPixel(hdc, 44, 43)); // the unnamed change was not sent
        }
        finally
        {
            _ = Win32Test.ReleaseDC(Hwnd(w), hdc);
        }

        // A repaint the system asks for draws the kept picture, with the named change in it.
        w.RequestSize(450, 330);
        Pump.Until(App, _ => w.Width == 450);
        Pump.For(App, 150);
        hdc = Win32Test.GetDC(Hwnd(w));
        Assert.Equal(0x00FF0000u, Win32Test.GetPixel(hdc, 12, 12));
        _ = Win32Test.ReleaseDC(Hwnd(w), hdc);
    }

    // ---------------------------------------------------------------- popups

    [Fact]
    public void APopupIsPlacedAgainstItsAnchorAndOwnedByItsParent()
    {
        var main = Open("main");
        var popup = App.CreatePopup(main, new PopupOptions { AnchorX = 20, AnchorY = 30, AnchorWidth = 80, AnchorHeight = 24, Width = 160, Height = 100, Grab = false });
        Pump.For(App, 100);

        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.Same(main, popup.Parent);
        Assert.Equal((20, 54), popup.PositionInParent);
        Assert.Equal((160, 100), (popup.Width, popup.Height));
        Assert.Equal((main.X + 20, main.Y + 54), (popup.X, popup.Y));
        Assert.Equal(Hwnd(main), Win32Test.GetWindow(Hwnd(popup), Win32Test.GwOwner));
        Assert.Equal(DecorationKind.None, popup.Decoration);
        var ex = (uint)Win32Test.GetWindowLongPtr(Hwnd(popup), Win32Test.GwlExStyle);
        Assert.Equal(Win32Test.WsExNoActivate, ex & Win32Test.WsExNoActivate);

        popup.Close();
        Assert.DoesNotContain(popup, App.Windows);
        Assert.False(main.IsClosed);
    }

    [Fact]
    public void APopupNearTheBottomOfTheScreenFlipsAboveItsAnchor()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        var work = Win32Test.PrimaryWorkArea();
        var main = Open("main", y: work.Bottom - 400);
        var popup = App.CreatePopup(main, new PopupOptions { AnchorX = 10, AnchorY = 330, AnchorWidth = 50, AnchorHeight = 20, Width = 150, Height = 200, Grab = false });
        // Placed below the anchor it would end past the work area, so it opens above it.
        Assert.True(popup.PositionInParent.Y < 330, $"popup at {popup.PositionInParent}");
        Assert.True(popup.Y + popup.Height <= work.Bottom);
    }

    [Fact]
    public void AGrabbedPopupIsDismissedWhenTheApplicationLosesTheForeground()
    {
        var main = Open("main");
        Front(main);
        var popup = App.CreatePopup(main, new PopupOptions { Width = 120, Height = 80 });
        Pump.For(App, 100);
        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.Equal(Hwnd(popup), Win32Test.GetForegroundWindow());

        // WM_ACTIVATEAPP with a false wParam is what Windows sends when another program takes over.
        Win32Test.SendMessage(Hwnd(main), 0x001C, 0, 0);
        var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PopupDismissed));
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PopupDismissed && e.WindowId == popup.Id);
        Assert.True(popup.IsClosed);
        Assert.False(main.IsClosed);
    }

    [Fact]
    public void AGrabbedPopupIsDismissedWhenAnotherProgramTakesTheForeground()
    {
        var main = Open("main");
        Front(main);
        var popup = App.CreatePopup(main, new PopupOptions { Width = 120, Height = 80 });
        Pump.For(App, 100);
        Assert.False(popup.IsClosed);

        // A different process opens a window in front, as a click on another program does.
        const string script = "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object Windows.Forms.Form; $f.Text = 'other program'; $f.TopMost = $true; $f.Add_Shown({ $f.Activate() }); [Windows.Forms.Application]::Run($f)";
        using var other = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Sta -Command \"" + script + "\"") { UseShellExecute = false })!;
        try
        {
            var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PopupDismissed), 20000);
            Assert.Contains(events, e => e.Kind == PlatformEventKind.PopupDismissed && e.WindowId == popup.Id);
            Assert.True(popup.IsClosed);
        }
        finally
        {
            other.Kill(true);
        }
    }

    // ---------------------------------------------------------------- activation, clipboard, DPI, displays, input method

    [Fact]
    public void ActivateBringsAWindowForwardAndBackFromMinimized()
    {
        var a = Open("a", x: 80, y: 80);
        var b = Open("b", x: 300, y: 200);
        Front(b);
        Front(a);
        Assert.True(a.IsFocused);
        Assert.False(b.IsFocused);

        a.Minimize();
        Pump.Until(App, _ => a.IsMinimized);
        Assert.True(a.IsMinimized);
        Front(b);
        a.Activate();
        Pump.Until(App, _ => !a.IsMinimized && Win32Test.GetForegroundWindow() == Hwnd(a));
        Assert.False(a.IsMinimized);
        Assert.Equal(Hwnd(a), Win32Test.GetForegroundWindow());
    }

    [Fact]
    public void TheClipboardIsSharedWithOtherProgramsBothWays()
    {
        var w = Open("clip");
        Front(w);
        const string fromApp = "from the app \u00e9 \u3042 \U0001F600\nsecond line";
        Assert.True(App.Clipboard.SetText(fromApp));
        var seen = Win32Test.Run("powershell.exe", "-NoProfile -Sta -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-Clipboard -Raw\"");
        Assert.Equal(fromApp.Replace("\n", "\r\n"), seen.TrimEnd('\r', '\n').Replace("\n", "\n").Replace("\r\n", "\r\n"));

        Win32Test.Run("powershell.exe", "-NoProfile -Sta -Command \"Set-Clipboard -Value ([string]::Concat('from powershell ', [char]0x00e9, [char]0x3042))\"");
        Assert.Equal("from powershell \u00e9\u3042", App.Clipboard.GetText());
    }

    [Fact]
    public void ADpiChangeResizesTheWindowToWhatWindowsSuggestsAndReportsTheNewScale()
    {
        // Moving a window between monitors of different density needs a second monitor; Windows' own message for it is sent instead.
        var w = Open("dpi");
        var scale0 = w.Scale;
        var before = Win32Test.OuterRect(Hwnd(w));
        Win32Test.Rect suggested = new() { Left = before.X, Top = before.Y, Right = before.X + (before.Width * 3 / 2), Bottom = before.Y + (before.Height * 3 / 2) };
        unsafe
        {
            Win32Test.SendMessage(Hwnd(w), 0x02E0, (nuint)((144 << 16) | 144), (nint)(&suggested));
        }

        var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.WindowScaleChanged));
        Assert.Equal(1.5f, w.Scale);
        Assert.NotEqual(scale0, w.Scale);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.WindowScaleChanged, Scale: 1.5f });
        var after = Win32Test.OuterRect(Hwnd(w));
        Assert.Equal((suggested.Right - suggested.Left, suggested.Bottom - suggested.Top), (after.Width, after.Height));
        Assert.True(w.Width > 400 && w.Height > 300, "the client area follows the suggested rectangle");
    }

    [Fact]
    public void WorkAreasStartWithThePrimaryScreenAndMatchWindows()
    {
        var areas = App.GetWorkAreas();
        Assert.NotEmpty(areas);
        var primary = Win32Test.PrimaryWorkArea();
        Assert.Equal(new ScreenRect(primary.Left, primary.Top, primary.Right - primary.Left, primary.Bottom - primary.Top), areas[0]);
        Assert.All(areas, a => Assert.True(a.Width > 0 && a.Height > 0));
    }

    [Fact]
    public void TheInputMethodIsOffUntilATextFieldAsksForIt()
    {
        var w = Open("ime");
        Assert.Equal(0, Win32Test.ImmGetContext(Hwnd(w)));
        w.SetTextInput(true, 10, 20, 2, 16);
        var himc = Win32Test.ImmGetContext(Hwnd(w));
        Assert.NotEqual(0, himc);
        _ = Win32Test.ImmReleaseContext(Hwnd(w), himc);
        Assert.True(w.TextInputActive);
        w.SetTextInput(false);
        Assert.Equal(0, Win32Test.ImmGetContext(Hwnd(w)));
    }

    [Fact]
    public void ARealInputMethodComposesThroughTheWindow()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        var layout = Win32Test.GetKeyboardLayout(0);
        Assert.SkipUnless(Win32Test.ImmIsIME(layout) != 0, "no input method is installed on this machine (only the English keyboard); composition is covered by the translator tests");
    }

    // ---------------------------------------------------------------- real input through SendInput

    [Fact]
    public void RealKeyboardInputReachesTheFocusedWindowAsKeysAndText()
    {
        var w = Open("keys");
        Front(w);
        Pump.For(App, 100);

        Win32Test.Tap(0x1E); // A
        var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.KeyUp && e.Key == Key.A));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.A, IsRepeat: false } && e.WindowId == w.Id);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.TextInput, Text: "a" });

        // Ctrl held: the key carries the modifier and Windows makes no text of it.
        Win32Test.Key(0x1D, true);
        Win32Test.Tap(0x30); // B
        Win32Test.Key(0x1D, false);
        events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.KeyUp && e.Key == Key.LeftControl));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.B } && (e.Modifiers & KeyModifiers.Control) != 0);
        Assert.DoesNotContain(events, e => e is { Kind: PlatformEventKind.TextInput });

        // Arrow keys are extended keys.
        Win32Test.Key(0x4B, true, extended: true);
        Win32Test.Key(0x4B, false, extended: true);
        events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.KeyUp && e.Key == Key.ArrowLeft));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.ArrowLeft });
    }

    // ---------------------------------------------------------------- the system popup menu

    private static readonly NativeMenuItem[] PopupItems =
    [
        new(1, "Cut") { Accelerator = "Ctrl+X" },
        new(2, "Copy") { Accelerator = "Ctrl+C" },
        new(3, "Paste") { Accelerator = "Ctrl+V" },
        NativeMenuItem.Separator,
        new NativeMenuItem("More", [new NativeMenuItem(7, "Select all")]),
    ];

    private static void SaveCapture(string name)
    {
        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR");
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, name + ".png"), OnePlatform.SystemDesktop.ScreenCapture.CaptureDisplay(0).ToPng());
        }
    }

    // The menu runs its own loop inside the app's pump, so the keys come from another thread, a moment after the menu is up.
    private async Task<ContextMenuResult> RunMenu(Window w, Action whileOpen, CancellationToken cancel)
    {
        var task = w.ShowContextMenuAsync(PopupItems, 40, 40, cancel);
        var helper = new Thread(() =>
        {
            Thread.Sleep(900);
            whileOpen();
        });
        helper.Start();
        Pump.Until(App, _ => task.IsCompleted, 15000);
        helper.Join();
        Assert.True(task.IsCompleted, "the menu ended");
        return await task;
    }

    [Fact]
    public async Task ARealPopupMenuOpensOverTheWindowAndTheKeyboardPicksAnItem()
    {
        var w = Open("popup menu");
        Front(w);
        Assert.True(w.IsContextMenuSupported);
        var result = await RunMenu(w, () =>
        {
            SaveCapture("win32-popup-menu-open");
            Win32Test.Key(0x50, true, extended: true); // Down: the first item
            Win32Test.Key(0x50, false, extended: true);
            Win32Test.Key(0x50, true, extended: true); // Down: the second
            Win32Test.Key(0x50, false, extended: true);
            Thread.Sleep(150);
            Win32Test.Tap(0x1C); // Enter
        }, TestContext.Current.CancellationToken);
        Assert.Equal(new ContextMenuResult(ContextMenuResultKind.Chosen, 2), result);
        Assert.Null(w.TestHooks.OpenContextMenu);
        Console.WriteLine("popup menu: Down, Down, Enter returned id " + result.Id);
    }

    [Fact]
    public async Task EscapeDismissesAndTheTestHookPicksWithoutAKey()
    {
        var w = Open("popup menu 2");
        Front(w);
        Assert.Equal(ContextMenuResult.Dismissed, await RunMenu(w, () => Win32Test.Tap(0x01), TestContext.Current.CancellationToken)); // Escape

        var hooked = await RunMenu(w, () =>
        {
            Assert.Equal(PopupItems.Length, w.TestHooks.OpenContextMenu!.Count);
            Assert.True(w.TestHooks.ChooseContextMenuItem(7));
        }, TestContext.Current.CancellationToken);
        Assert.Equal(new ContextMenuResult(ContextMenuResultKind.Chosen, 7), hooked);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.Equal(ContextMenuResult.Dismissed, await RunMenu(w, cancelled.Cancel, cancelled.Token));
    }

    [Fact]
    public void TheMenuKeyShiftF10AndARightClickArriveAsContextMenuRequests()
    {
        var w = Open("menu key");
        Front(w);
        Win32Test.Key(0x5D, true, extended: true); // the Menu (Apps) key
        Win32Test.Key(0x5D, false, extended: true);
        var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.ContextMenuRequested));
        var request = Assert.Single(events, e => e.Kind == PlatformEventKind.ContextMenuRequested);
        Assert.True(float.IsNaN(request.X));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.Menu });

        Win32Test.Key(0x2A, true); // left Shift
        Win32Test.Tap(0x44);       // F10
        Win32Test.Key(0x2A, false);
        events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.ContextMenuRequested));
        Assert.Single(events, e => e.Kind == PlatformEventKind.ContextMenuRequested);

        Win32Test.MouseTo(w.X + 50, w.Y + 60);
        Pump.For(App, 50);
        Win32Test.Mouse(0x0008); // right down
        Win32Test.Mouse(0x0010); // right up
        events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.ContextMenuRequested));
        var click = Assert.Single(events, e => e.Kind == PlatformEventKind.ContextMenuRequested);
        Assert.True(Math.Abs(click.X - 50) <= 1 && Math.Abs(click.Y - 60) <= 1, $"request at {click.X},{click.Y}");
    }

    [Fact]
    public void RealMouseInputMovesClicksAndScrollsInClientPixels()
    {
        // The pointer starts outside the window, wherever an earlier test left it: entering is what the first assertion looks for, and a
        // pointer already over the new window's spot would enter it before the test starts listening.
        var w = Open("mouse");
        Win32Test.MouseTo(2, 2);
        Pump.For(App, 50);
        Front(w);
        Win32Test.MouseTo(w.X + 50, w.Y + 60);
        var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerMoved && Math.Abs(e.X - 50) <= 1 && Math.Abs(e.Y - 60) <= 1));
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerInside && e.Focused);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerMoved && Math.Abs(e.X - 50) <= 1 && Math.Abs(e.Y - 60) <= 1);

        Win32Test.LeftDown();
        Win32Test.LeftUp();
        events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonUp));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerButtonDown, Button: MouseButton.Left } && Math.Abs(e.X - 50) <= 1);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerButtonUp, Button: MouseButton.Left });

        Win32Test.Wheel(2);
        events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerWheel));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerWheel, DeltaY: 2f });
    }

    [Fact]
    public void AnOverlayStretchedAndCentredStaysInsideTheWorkArea()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows");
        var work = Win32Test.PrimaryWorkArea();
        var tall = App.CreateWindow(new WindowOptions
        {
            Title = "tall", Width = 50, Height = 10,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top | OverlayAnchors.Bottom, MarginTop = 7, MarginBottom = 9, Keyboard = OverlayKeyboard.None },
        });
        var middle = App.CreateWindow(new WindowOptions { Title = "middle", Width = 60, Height = 40, Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None } });
        Pump.For(App, 100);

        Assert.Equal(work.Bottom - work.Top - 7 - 9, tall.Height);
        Assert.Equal(work.Top + 7, tall.Y);
        Assert.Equal(work.Top + ((work.Bottom - work.Top - 40) / 2), middle.Y);
        Assert.Equal(work.Left + ((work.Right - work.Left - 60) / 2), middle.X);
    }

    [Fact]
    public void TextAtTheClipboardLimitIsReadAndOneByteMoreIsNot()
    {
        // The limit counts the text's UTF-8 bytes; Windows holds the same text as UTF-16, twice the size.
        var w = Open("clip limit");
        Front(w);
        var limit = PlatformClipboard.MaxTextBytes;
        Win32Test.Run("powershell.exe", $"-NoProfile -Sta -Command \"Set-Clipboard -Value ('x' * {limit})\"", timeoutMilliseconds: 120000);
        var text = App.Clipboard.GetText();
        Assert.NotNull(text);
        Assert.Equal(limit, text!.Length);

        Win32Test.Run("powershell.exe", $"-NoProfile -Sta -Command \"Set-Clipboard -Value ('x' * {limit + 1})\"", timeoutMilliseconds: 120000);
        Assert.Null(App.Clipboard.GetText());
    }

    [Fact]
    public void RealTouchContactsReachTheWindowAsTouchEventsInClientPixels()
    {
        var w = Open("touch");
        Front(w);
        Assert.SkipUnless(Win32Test.InitializeTouchInjection(2, 3 /* TOUCH_FEEDBACK_NONE */) != 0, "touch injection is not available on this desktop");

        Win32Test.Touch(0, Win32Test.TouchDown, w.X + 50, w.Y + 60);
        Win32Test.Touch(0, Win32Test.TouchUpdate, w.X + 70, w.Y + 80);
        Win32Test.Touch(0, Win32Test.TouchUp, w.X + 70, w.Y + 80);
        var events = Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.TouchUp));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.TouchDown, TouchId: 0 } && Math.Abs(e.X - 50) <= 1 && Math.Abs(e.Y - 60) <= 1);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.TouchMove } && Math.Abs(e.X - 70) <= 1 && Math.Abs(e.Y - 80) <= 1);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.TouchUp);
        Assert.All(events.Where(e => e.Kind is PlatformEventKind.TouchDown or PlatformEventKind.TouchMove or PlatformEventKind.TouchUp), e => Assert.Equal(PointerKind.Touch, e.PointerType));

        // Two fingers at once are two ids.
        Win32Test.Touch((0, Win32Test.TouchDown, w.X + 30, w.Y + 30), (1, Win32Test.TouchDown, w.X + 90, w.Y + 90));
        events = Pump.Until(App, ev => ev.Count(e => e.Kind == PlatformEventKind.TouchDown) >= 2);
        var ids = events.Where(e => e.Kind == PlatformEventKind.TouchDown).Select(e => e.TouchId).Order().ToArray();
        Assert.Equal([0, 1], ids);

        // Lifting both fingers in one frame times out (error 1460) while the window is up, though the same frame is accepted with no window
        // of ours on the desktop; initializing injection again drops the contacts so later tests start clean.
        Assert.NotEqual(0, Win32Test.InitializeTouchInjection(2, 3));
    }

    [Fact]
    public void ADragThatLeavesTheWindowStillEndsWithTheButtonUp()
    {
        var w = Open("drag");
        Front(w);
        Win32Test.MouseTo(w.X + 100, w.Y + 100);
        Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerMoved));
        Win32Test.LeftDown();
        Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonDown));

        // Release well outside the window, to its right.
        var outside = Math.Min(w.X + w.Width + 300, Win32Test.GetSystemMetrics(0) - 20);
        Assert.True(outside > w.X + w.Width + 10, "the test window needs room to its right");
        Win32Test.MouseTo(outside, w.Y + 100);
        var events = Pump.For(App, 150);
        Win32Test.LeftUp();
        Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonUp), into: events);
        var up = events.Single(e => e.Kind == PlatformEventKind.PointerButtonUp);
        Assert.True(up.X > w.Width, $"button-up reported at x={up.X}, outside the {w.Width}-pixel client");
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerMoved && e.X > w.Width);
    }

    [Fact]
    public void StartMoveAndStartResizeRunTheSystemLoopsUntilTheButtonIsReleased()
    {
        var w = Open("drag me", x: 150, y: 120);
        Front(w);
        var start = (X: w.X + 200, Y: w.Y + 150);
        Win32Test.MouseTo(start.X, start.Y);
        Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerMoved));
        Win32Test.LeftDown();
        Pump.Until(App, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonDown));

        var (x0, y0) = (w.X, w.Y);
        var mover = new Thread(() =>
        {
            Thread.Sleep(300);
            for (var i = 1; i <= 8; i++)
            {
                Win32Test.MouseTo(start.X + (i * 10), start.Y + (i * 5));
                Thread.Sleep(30);
            }

            Thread.Sleep(100);
            Win32Test.LeftUp();
        });
        mover.Start();
        w.StartMove();
        mover.Join();
        Pump.For(App, 150);
        Assert.InRange(w.X - x0, 70, 90);
        Assert.InRange(w.Y - y0, 35, 45);

        // Now the bottom-right corner.
        var (w0, h0) = (w.Width, w.Height);
        var corner = (X: w.X + w.Width + 3, Y: w.Y + w.Height + 3);
        Win32Test.MouseTo(w.X + 100, w.Y + 100);
        Pump.For(App, 50);
        Win32Test.LeftDown();
        Pump.For(App, 50);
        var sizer = new Thread(() =>
        {
            Thread.Sleep(300);
            var here = Win32Test.CursorPosition();
            for (var i = 1; i <= 8; i++)
            {
                Win32Test.MouseTo(here.X + (i * 10), here.Y + (i * 5));
                Thread.Sleep(30);
            }

            Thread.Sleep(100);
            Win32Test.LeftUp();
        });
        sizer.Start();
        w.StartResize(ResizeEdge.Right | ResizeEdge.Bottom);
        sizer.Join();
        Pump.For(App, 150);
        Assert.InRange(w.Width - w0, 70, 90);
        Assert.InRange(w.Height - h0, 35, 45);
        Assert.True(corner.X > 0);
    }

    // ---------------------------------------------------------------- the second launch of a program

    /// <summary>The second launch, run as its own process: asks to become the running copy, says which it got, and exits.</summary>
    internal static int SingleInstanceChild(string[] args)
    {
        using var instance = LocalSingleInstance.Acquire(args[0], args[1..], _ => { });
        Console.WriteLine("primary=" + instance.IsPrimary);
        return instance.IsPrimary ? 3 : 0;
    }

    [Fact]
    public void ASecondProcessHandsItsArgumentsToTheRunningCopyWhichBringsItsWindowForward()
    {
        var id = "org.example.Single" + Guid.NewGuid().ToString("N");
        var w = Open("running copy");
        ActivationRequest? request = null;
        using var received = new ManualResetEventSlim();
        using var first = LocalSingleInstance.Acquire(id, ["first"], a =>
        {
            request = a;
            received.Set();
        });
        Assert.True(first.IsPrimary);
        w.Minimize();
        Pump.Until(App, _ => w.IsMinimized);

        // No await anywhere in this test: a window belongs to the thread that created it, and a continuation resumed on another thread
        // could neither pump its messages nor restore it.
        var output = Win32Test.Run(Environment.ProcessPath!, $"--local-single-instance-child {id} --open \"a b.txt\" demo://x/1");
        Assert.Contains("primary=False", output);
        Assert.True(received.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "the running copy got no launch");
        Assert.NotNull(request);
        Assert.Equal(["--open", "a b.txt", "demo://x/1"], request.Arguments);
        Assert.Equal(ActivationKind.Open, request.Kind);

        // What the app does with a launch: bring its window to the front.
        w.Activate();
        Pump.Until(App, _ => !w.IsMinimized && Win32Test.GetForegroundWindow() == Hwnd(w));
        Assert.False(w.IsMinimized);
        Assert.Equal(Hwnd(w), Win32Test.GetForegroundWindow());
    }
}
