using System.Runtime.InteropServices;

namespace OnePlatform.Shell;

/// <summary>Shell, menu, hotkey, COM and GDI entry points the Windows desktop services use (Microsoft Learn names each one). Windows only.</summary>
internal static unsafe partial class ShellNative
{
    // Notification area (Shell_NotifyIcon): NIM_*, NIF_*, NIIF_*, and the callback events of version 4.
    public const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    public const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifState = 8, NifInfo = 0x10, NifShowTip = 0x80;
    public const uint NiisHidden = 1;
    public const uint NiifInfo = 1, NiifNoSound = 0x10, NiifLargeIcon = 0x20;
    public const uint WmUser = 0x0400, WmApp = 0x8000;
    public const uint NinSelect = WmUser, NinKeySelect = WmUser + 1, NinBalloonShow = WmUser + 2, NinBalloonHide = WmUser + 3, NinBalloonTimeout = WmUser + 4, NinBalloonUserClick = WmUser + 5;
    public const uint WmContextMenu = 0x007B, WmCommand = 0x0111, WmTimer = 0x0113, WmHotkey = 0x0312, WmDestroy = 0x0002, WmPaint = 0x000F, WmKeyDown = 0x0100;
    public const uint WmLButtonDown = 0x0201, WmLButtonUp = 0x0202, WmMouseMove = 0x0200, WmSetCursor = 0x0020, WmEraseBkgnd = 0x0014, WmCaptureChanged = 0x0215;
    public const uint TpmReturnCmd = 0x0100, TpmRightButton = 0x0002, TpmNoNotify = 0x0080, TpmBottomAlign = 0x0020, TpmLeftAlign = 0, TpmRightAlign = 8;
    public const uint MfString = 0, MfGrayed = 1, MfChecked = 8, MfPopup = 0x10, MfSeparator = 0x800;
    public const uint FVirtKey = 1, FShift = 4, FControl = 8, FAlt = 0x10;
    public const uint ModNoRepeat = 0x4000;
    public const int ErrorHotkeyAlreadyRegistered = 1409;
    public const uint LwaColorKey = 1, LwaAlpha = 2;
    public const uint WsExLayered = 0x00080000, WsExTopmost = 8, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    public const uint WsPopup = 0x80000000, WsVisible = 0x10000000;
    public const int SmXVirtualScreen = 76, SmYVirtualScreen = 77, SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;
    public const uint Srccopy = 0x00CC0020, CaptureBlt = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    public struct NotifyIconData
    {
        public uint Size;
        public nint Hwnd;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint TimeoutOrVersion;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Hwnd;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Accel
    {
        public byte Virt;
        public ushort Key, Cmd;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShellNotifyIcon(uint message, NotifyIconData* data);

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect")]
    public static partial int ShellNotifyIconGetRect(NotifyIconIdentifier* id, Win32Native.Rect* rect);

    [LibraryImport("shell32.dll", EntryPoint = "SHCreateItemFromParsingName", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid riid, out nint item);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint memory);

    [LibraryImport("user32.dll", EntryPoint = "CreatePopupMenu")]
    public static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", EntryPoint = "CreateMenu")]
    public static partial nint CreateMenu();

    [LibraryImport("user32.dll", EntryPoint = "DestroyMenu")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenu(nint menu, uint flags, nuint idOrSubmenu, string? text);

    [LibraryImport("user32.dll", EntryPoint = "TrackPopupMenuEx")]
    public static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);

    [LibraryImport("user32.dll", EntryPoint = "SetMenu")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetMenu(nint hwnd, nint menu);

    [LibraryImport("user32.dll", EntryPoint = "GetMenu")]
    public static partial nint GetMenu(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "DrawMenuBar")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DrawMenuBar(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);

    [LibraryImport("user32.dll", EntryPoint = "UnregisterHotKey")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterHotKey(nint hwnd, int id);

    [LibraryImport("user32.dll", EntryPoint = "SetTimer")]
    public static partial nuint SetTimer(nint hwnd, nuint id, uint elapsed, nint proc);

    [LibraryImport("user32.dll", EntryPoint = "KillTimer")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool KillTimer(nint hwnd, nuint id);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterWindowMessage(string name);

    [LibraryImport("user32.dll", EntryPoint = "CreateAcceleratorTableW")]
    public static partial nint CreateAcceleratorTable(Accel* accels, int count);

    [LibraryImport("user32.dll", EntryPoint = "DestroyAcceleratorTable")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyAcceleratorTable(nint table);

    [LibraryImport("user32.dll", EntryPoint = "TranslateAcceleratorW")]
    public static partial int TranslateAccelerator(nint hwnd, nint table, Win32Native.Msg* msg);

    [LibraryImport("user32.dll", EntryPoint = "LoadIconW")]
    public static partial nint LoadIcon(nint instance, nint name);

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "CreateIconFromResourceEx")]
    public static partial nint CreateIconFromResourceEx(byte* bits, uint size, int icon, uint version, int width, int height, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "DestroyIcon")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    public static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll", EntryPoint = "SetLayeredWindowAttributes")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetLayeredWindowAttributes(nint hwnd, uint colorKey, byte alpha, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "PrintWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PrintWindow(nint hwnd, nint hdc, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    public static partial nint LoadCursor(nint instance, nint name);

    [LibraryImport("user32.dll", EntryPoint = "ScreenToClient")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ScreenToClient(nint hwnd, Win32Native.Point* point);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")]
    public static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleBitmap")]
    public static partial nint CreateCompatibleBitmap(nint hdc, int width, int height);

    [LibraryImport("gdi32.dll", EntryPoint = "SelectObject")]
    public static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "BitBlt")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool BitBlt(nint dest, int x, int y, int width, int height, nint src, int sx, int sy, uint rop);

    [LibraryImport("gdi32.dll", EntryPoint = "GetDIBits")]
    public static partial int GetDIBits(nint hdc, nint bitmap, uint start, uint lines, byte* bits, BitmapInfoHeader* info, uint usage);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmFlush")]
    public static partial int DwmFlush();
}
