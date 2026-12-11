using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>user32, kernel32 and shcore entry points the Win32 backend uses. Strings are UTF-16, as the wide-character forms take.</summary>
internal static unsafe partial class Win32Native
{
    public const uint WsOverlappedWindow = 0x00CF0000, WsPopup = 0x80000000, WsVisible = 0x10000000, WsThickFrame = 0x00040000, WsMaximizeBox = 0x00010000;
    public const int SwShow = 5, SwMinimize = 6, SwMaximize = 3, SwRestore = 9;
    public const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020, SwpNoMove = 0x0002, SwpNoSize = 0x0001;
    public const uint PmRemove = 1, QsAllInput = 0x04FF;
    public const int GwlStyle = -16, GwlExStyle = -20, GwlpUserData = -21;
    public const nint HwndTopmost = -1, HwndNoTopmost = -2;
    public const uint WsExTopmost = 0x00000008;
    public const uint WsExTransparent = 0x00000020, WsExLayered = 0x00080000, LwaAlpha = 2;

    [LibraryImport("user32.dll", EntryPoint = "SetLayeredWindowAttributes")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetLayeredWindowAttributes(nint hwnd, uint colorKey, byte alpha, uint flags);
    public const nint DpiAwarenessPerMonitorV2 = -4;
    public const uint TmeLeave = 2, RidInput = 0x10000003, RidevRemove = 1;
    public const uint WmContextMenu = 0x007B, WmGetObject = 0x003D, WmInput = 0x00FF, WmSetCursor = 0x0020, WmMove = 0x0003, WmSize = 0x0005;
    public const int SizeRestored = 0, SizeMinimized = 1, SizeMaximized = 2;
    public const nint HtClient = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public delegate* unmanaged<nint, uint, nuint, nint, nint> WndProc;
        public int ClsExtra, WndExtra;
        public nint Instance, Icon, Cursor, Background, MenuName, ClassName, IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TrackMouseEvent
    {
        public uint Size, Flags;
        public nint Hwnd;
        public uint HoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawInputDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    /// <summary>MONITORINFOEXW: MONITORINFO plus the device name (<c>\\.\DISPLAY1</c>), 32 UTF-16 units.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfoEx
    {
        public MonitorInfo Info;
        public fixed char Device[32];
    }

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    public static partial int GetMonitorInfoEx(nint monitor, MonitorInfoEx* info);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    public static partial nint GetModuleHandle(nint name);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    public static partial ushort RegisterClassEx(WndClassEx* wc);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    public static partial nint DefWindowProc(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow")]
    public static partial void DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "ShowWindow")]
    public static partial void ShowWindow(nint hwnd, int command);

    [LibraryImport("user32.dll")]
    public static partial nuint SetTimer(nint hwnd, nuint id, uint elapseMilliseconds, nint callback);

    [LibraryImport("user32.dll")]
    public static partial int KillTimer(nint hwnd, nuint id);

    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    public static partial int PeekMessage(Msg* msg, nint hwnd, uint min, uint max, uint remove);

    [LibraryImport("user32.dll", EntryPoint = "TranslateMessage")]
    public static partial void TranslateMessage(Msg* msg);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    public static partial void DispatchMessage(Msg* msg);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW")]
    public static partial nint CreateEvent(nint attributes, int manualReset, int initialState, nint name);

    [LibraryImport("kernel32.dll", EntryPoint = "SetEvent")]
    public static partial int SetEvent(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    public static partial int CloseHandle(nint handle);

    [LibraryImport("user32.dll", EntryPoint = "MsgWaitForMultipleObjects")]
    public static partial void MsgWaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds, uint wakeMask);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial void SetWindowText(nint hwnd, string text);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowPos")]
    public static partial void SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "AdjustWindowRectEx")]
    public static partial void AdjustWindowRectEx(Rect* rect, uint style, int menu, uint exStyle);

    // Microsoft Learn, AdjustWindowRectExForDpi: the frame size depends on the monitor's dpi under per-monitor awareness.
    [LibraryImport("user32.dll", EntryPoint = "AdjustWindowRectExForDpi")]
    public static partial int AdjustWindowRectExForDpi(Rect* rect, uint style, int menu, uint exStyle, uint dpi);

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplayMonitors")]
    public static partial int EnumDisplayMonitors(nint hdc, Rect* clip, delegate* unmanaged<nint, nint, Rect*, nint, int> callback, nint data);

    [LibraryImport("user32.dll", EntryPoint = "IsZoomed")]
    public static partial int IsZoomed(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "IsIconic")]
    public static partial int IsIconic(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    public static partial int SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, uint* processId);

    [LibraryImport("user32.dll", EntryPoint = "AttachThreadInput")]
    public static partial int AttachThreadInput(uint fromThread, uint toThread, int attach);

    [LibraryImport("user32.dll", EntryPoint = "BringWindowToTop")]
    public static partial int BringWindowToTop(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "AllowSetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    public static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", EntryPoint = "GetClientRect")]
    public static partial void GetClientRect(nint hwnd, Rect* rect);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowRect")]
    public static partial void GetWindowRect(nint hwnd, Rect* rect);

    [LibraryImport("user32.dll", EntryPoint = "ClientToScreen")]
    public static partial void ClientToScreen(nint hwnd, Point* point);

    [LibraryImport("user32.dll", EntryPoint = "ScreenToClient")]
    public static partial void ScreenToClient(nint hwnd, Point* point);

    // Pointer input (Microsoft Learn, "POINTER_INFO", "POINTER_INPUT_TYPE"): the window messages say which pointer, these say what kind and where.
    public const uint WmPointerUpdate = 0x0245, WmPointerDown = 0x0246, WmPointerUp = 0x0247, WmPointerCaptureChanged = 0x024C;
    public const uint PtTouch = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct PointerInfo
    {
        public uint PointerType, PointerId, FrameId, PointerFlags;
        public nint SourceDevice, HwndTarget;
        public Point PixelLocation, HimetricLocation, PixelLocationRaw, HimetricLocationRaw;
        public uint Time, HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetPointerType")]
    public static partial int GetPointerType(uint pointerId, uint* type);

    [LibraryImport("user32.dll", EntryPoint = "GetPointerInfo")]
    public static partial int GetPointerInfo(uint pointerId, PointerInfo* info);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint hwnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static partial void SetWindowLongPtr(nint hwnd, int index, nint value);

    [LibraryImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    public static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext")]
    public static partial void SetProcessDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll", EntryPoint = "SetCursor")]
    public static partial void SetCursor(nint cursor);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    public static partial nint LoadCursor(nint instance, nint name);

    [LibraryImport("user32.dll", EntryPoint = "WindowFromPoint")]
    public static partial nint WindowFromPoint(Point point);

    [LibraryImport("user32.dll", EntryPoint = "ClipCursor")]
    public static partial void ClipCursor(Rect* rect);

    [LibraryImport("user32.dll", EntryPoint = "SetCursorPos")]
    public static partial void SetCursorPos(int x, int y);

    [LibraryImport("user32.dll", EntryPoint = "TrackMouseEvent")]
    public static partial void TrackMouse(TrackMouseEvent* e);

    [LibraryImport("user32.dll", EntryPoint = "GetKeyState")]
    public static partial short GetKeyState(int virtualKey);

    [LibraryImport("user32.dll", EntryPoint = "RegisterRawInputDevices")]
    public static partial void RegisterRawInputDevices(RawInputDevice* devices, uint count, uint size);

    [LibraryImport("user32.dll", EntryPoint = "GetRawInputData")]
    public static partial uint GetRawInputData(nint rawInput, uint command, void* data, uint* size, uint headerSize);

    [LibraryImport("user32.dll", EntryPoint = "MonitorFromWindow")]
    public static partial nint MonitorFromWindow(nint hwnd, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    public static partial void GetMonitorInfo(nint monitor, MonitorInfo* info);

    [LibraryImport("user32.dll", EntryPoint = "SetFocus")]
    public static partial void SetFocus(nint hwnd);

    public const uint CfUnicodeText = 13, CfHdrop = 15, CfDib = 8, CfDibV5 = 17, GmemMoveable = 0x0002;

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterClipboardFormat(string name);

    [LibraryImport("user32.dll", EntryPoint = "OpenClipboard")]
    public static partial int OpenClipboard(nint owner);

    [LibraryImport("user32.dll", EntryPoint = "CloseClipboard")]
    public static partial int CloseClipboard();

    [LibraryImport("user32.dll", EntryPoint = "EmptyClipboard")]
    public static partial int EmptyClipboard();

    [LibraryImport("user32.dll", EntryPoint = "IsClipboardFormatAvailable")]
    public static partial int IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", EntryPoint = "GetClipboardData")]
    public static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll", EntryPoint = "SetClipboardData")]
    public static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalAlloc")]
    public static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalFree")]
    public static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalLock")]
    public static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalUnlock")]
    public static partial int GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalSize")]
    public static partial nuint GlobalSize(nint memory);

    // Window styles, messages and calls used by dialogs, overlays, popups, size limits, painting and the input method.
    public const uint WsCaption = 0x00C00000, WsSysMenu = 0x00080000, WsMinimizeBox = 0x00020000, WsClipChildren = 0x02000000;
    public const uint WsExToolWindow = 0x00000080, WsExNoActivate = 0x08000000, WsExAppWindow = 0x00040000;
    public const int SwShowNoActivate = 4, SwHide = 0;
    public const uint SwpShowWindow = 0x0040;
    public const uint WmGetMinMaxInfo = 0x0024, WmNcCalcSize = 0x0083, WmActivateApp = 0x001C, WmMouseActivate = 0x0021, WmPaint = 0x000F,
        WmEraseBkgnd = 0x0014, WmSysCommand = 0x0112, WmDestroy = 0x0002, WmImeSetContext = 0x0281, WmImeStartComposition = 0x010D,
        WmImeComposition = 0x010F, WmImeEndComposition = 0x010E, WmCapture = 0x0215, WmDpiChanged = 0x02E0,
        WmSysColorChange = 0x0015, WmSettingChange = 0x001A, WmThemeChanged = 0x031A;
    public const nuint ScSize = 0xF000, ScMove = 0xF010;
    public const int MaNoActivate = 3;
    public const uint TpmReturnCmd = 0x0100;
    public const uint GcsCompStr = 0x0008, GcsCursorPos = 0x0080, GcsResultStr = 0x0800;
    public const uint IaceDefault = 0x0010;
    public const uint CfsPoint = 0x0002, CfsCandidatePos = 0x0040;
    public const long IscShowUiCompositionWindow = 0x80000000L;
    public const uint MonitorDefaultToPrimary = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct MinMaxInfo
    {
        public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PaintStruct
    {
        public nint Hdc;
        public int Erase;
        public Rect Paint;
        public int Restore, IncUpdate;
        public fixed byte Reserved[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CompositionForm
    {
        public uint Style;
        public Point CurrentPos;
        public Rect Area;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CandidateForm
    {
        public uint Index, Style;
        public Point CurrentPos;
        public Rect Area;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetCursorPos")]
    public static partial int GetCursorPos(Point* point);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    public static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "EndMenu")]
    public static partial int EndMenu();

    [LibraryImport("user32.dll", EntryPoint = "ReleaseCapture")]
    public static partial int ReleaseCapture();

    [LibraryImport("user32.dll", EntryPoint = "SetCapture")]
    public static partial nint SetCapture(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetCapture")]
    public static partial nint GetCapture();

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMenu")]
    public static partial nint GetSystemMenu(nint hwnd, int revert);

    [LibraryImport("user32.dll", EntryPoint = "TrackPopupMenu")]
    public static partial int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);

    [LibraryImport("user32.dll", EntryPoint = "GetDC")]
    public static partial nint GetDC(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "ReleaseDC")]
    public static partial int ReleaseDC(nint hwnd, nint hdc);

    [LibraryImport("user32.dll", EntryPoint = "BeginPaint")]
    public static partial nint BeginPaint(nint hwnd, PaintStruct* paint);

    [LibraryImport("user32.dll", EntryPoint = "EndPaint")]
    public static partial int EndPaint(nint hwnd, PaintStruct* paint);

    [LibraryImport("user32.dll", EntryPoint = "FillRect")]
    public static partial int FillRect(nint hdc, Rect* rect, nint brush);

    [LibraryImport("user32.dll", EntryPoint = "InvalidateRect")]
    public static partial int InvalidateRect(nint hwnd, Rect* rect, int erase);

    [LibraryImport("gdi32.dll", EntryPoint = "SetDIBitsToDevice")]
    public static partial int SetDIBitsToDevice(nint hdc, int x, int y, uint width, uint height, int srcX, int srcY, uint startScan, uint lines, byte* bits, OnePlatform.Shell.ShellNative.BitmapInfoHeader* info, uint usage);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateSolidBrush")]
    public static partial nint CreateSolidBrush(uint colorRef);

    [StructLayout(LayoutKind.Sequential)]
    public struct BlendFunction
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [LibraryImport("user32.dll", EntryPoint = "UpdateLayeredWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UpdateLayeredWindow(nint hwnd, nint destination, Point* position, Point* size, nint source, Point* sourcePosition, uint colorKey, BlendFunction* blend, uint flags);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")]
    public static partial nint CreateCompatibleDC(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC")]
    public static partial int DeleteDC(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "SelectObject")]
    public static partial nint SelectObject(nint dc, nint obj);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateDIBSection")]
    public static partial nint CreateDIBSection(nint dc, OnePlatform.Shell.ShellNative.BitmapInfoHeader* info, uint usage, byte** bits, nint section, uint offset);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteObject")]
    public static partial int DeleteObject(nint handle);

    [LibraryImport("shcore.dll", EntryPoint = "GetDpiForMonitor")]
    public static partial int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll", EntryPoint = "MonitorFromPoint")]
    public static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    public static partial short GetAsyncKeyState(int vk);

    [LibraryImport("user32.dll", EntryPoint = "IsWindow")]
    public static partial int IsWindow(nint hwnd);

    [LibraryImport("imm32.dll", EntryPoint = "ImmGetContext")]
    public static partial nint ImmGetContext(nint hwnd);

    [LibraryImport("imm32.dll", EntryPoint = "ImmReleaseContext")]
    public static partial int ImmReleaseContext(nint hwnd, nint himc);

    [LibraryImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
    public static partial int ImmGetCompositionString(nint himc, uint index, void* buffer, uint length);

    [LibraryImport("imm32.dll", EntryPoint = "ImmSetCompositionWindow")]
    public static partial int ImmSetCompositionWindow(nint himc, CompositionForm* form);

    [LibraryImport("imm32.dll", EntryPoint = "ImmSetCandidateWindow")]
    public static partial int ImmSetCandidateWindow(nint himc, CandidateForm* form);

    [LibraryImport("imm32.dll", EntryPoint = "ImmAssociateContextEx")]
    public static partial int ImmAssociateContextEx(nint hwnd, nint himc, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetThreadTimes")]
    public static partial int GetThreadTimes(nint thread, long* creation, long* exit, long* kernel, long* user);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentThread")]
    public static partial nint GetCurrentThread();

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetricsForDpi")]
    public static partial int GetSystemMetricsForDpi(int index, uint dpi);
}
