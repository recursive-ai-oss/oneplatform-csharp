using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace OnePlatform;

// The taskbar button's COM interfaces (Microsoft Learn: ITaskbarList, ITaskbarList2, ITaskbarList3; shobjidl_core.h). The order of the
// methods is the order of the vtable, so none may be reordered or left out.

[GeneratedComInterface]
[Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
internal partial interface ITaskbarList
{
    void HrInit();

    void AddTab(nint hwnd);

    void DeleteTab(nint hwnd);

    void ActivateTab(nint hwnd);

    void SetActiveAlt(nint hwnd);
}

[GeneratedComInterface]
[Guid("602D4995-B13A-429b-A66E-1935E44F4317")]
internal partial interface ITaskbarList2 : ITaskbarList
{
    void MarkFullscreenWindow(nint hwnd, int fullscreen);
}

[GeneratedComInterface]
[Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF")]
internal partial interface ITaskbarList3 : ITaskbarList2
{
    void SetProgressValue(nint hwnd, ulong completed, ulong total);

    void SetProgressState(nint hwnd, int flags);

    void RegisterTab(nint hwndTab, nint hwndMdi);

    void UnregisterTab(nint hwndTab);

    void SetTabOrder(nint hwndTab, nint hwndInsertBefore);

    void SetTabActive(nint hwndTab, nint hwndMdi, uint reserved);

    void ThumbBarAddButtons(nint hwnd, uint count, nint buttons);

    void ThumbBarUpdateButtons(nint hwnd, uint count, nint buttons);

    void ThumbBarSetImageList(nint hwnd, nint imageList);

    void SetOverlayIcon(nint hwnd, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);

    void SetThumbnailTooltip(nint hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? tip);

    void SetThumbnailClip(nint hwnd, nint clip);
}

/// <summary>
/// Progress and a count on a window's taskbar button: <c>ITaskbarList3::SetProgressState</c>/<c>SetProgressValue</c> and an overlay icon
/// drawn here (a red disc with the number). The count is drawn from a built-in 3x5 digit font so no font or image is needed.
/// </summary>
internal static unsafe partial class WindowsTaskbar
{
    private const int NoProgress = 0, Indeterminate = 1, Normal = 2, Error = 4, Paused = 8;
    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");
    private static readonly StrategyBasedComWrappers Wrappers = new();
    private static ITaskbarList3? s_list;
    private static uint s_buttonCreated;

    /// <summary>The registered message Explorer sends a window when its taskbar button exists; progress set earlier is lost and must be sent again.</summary>
    public static uint ButtonCreatedMessage => s_buttonCreated != 0 ? s_buttonCreated : (s_buttonCreated = Shell.ShellNative.RegisterWindowMessage("TaskbarButtonCreated"));

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public uint XHotspot, YHotspot;
        public nint Mask, Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPels, YPels;
        public uint ClrUsed, ClrImportant;
    }

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconIndirect(IconInfo* info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint dc, BitmapInfoHeader* info, uint usage, byte** bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, byte* bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);

    /// <summary>Applies a status to a window's button.</summary>
    /// <exception cref="Shell.ShellUnavailableException">Windows has no taskbar (a service session) or refused.</exception>
    public static void Apply(nint hwnd, TaskbarStatus status)
    {
        try
        {
            var list = List();
            var state = status.State switch
            {
                TaskbarProgressState.Indeterminate => Indeterminate,
                TaskbarProgressState.Normal => Normal,
                TaskbarProgressState.Error => Error,
                TaskbarProgressState.Paused => Paused,
                _ => NoProgress,
            };
            // The value is set before the state: an Error or Paused bar with no value shows nothing.
            if (state is Normal or Error or Paused)
            {
                list.SetProgressValue(hwnd, (ulong)status.Percent, 100);
            }

            list.SetProgressState(hwnd, state);
            var icon = status.BadgeCount > 0 ? CreateBadgeIcon(status.BadgeCount) : 0;
            try
            {
                list.SetOverlayIcon(hwnd, icon, status.BadgeCount > 0 ? status.BadgeCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            }
            finally
            {
                if (icon != 0)
                {
                    _ = DestroyIcon(icon); // the taskbar keeps its own copy
                }
            }
        }
        catch (COMException e)
        {
            throw new Shell.ShellUnavailableException("Taskbar status", $"the taskbar refused it (HRESULT 0x{e.HResult:X8})", e);
        }
    }

    private static ITaskbarList3 List()
    {
        if (s_list is { } existing)
        {
            return existing;
        }

        _ = Shell.ShellNative.CoInitializeEx(0, 2);
        var hr = Shell.ShellNative.CoCreateInstance(ClsidTaskbarList, 0, 1, typeof(ITaskbarList3).GUID, out var raw);
        if (hr < 0 || raw == 0)
        {
            throw new Shell.ShellUnavailableException("Taskbar status", $"Windows could not create the taskbar list (HRESULT 0x{hr:X8})");
        }

        var list = (ITaskbarList3)Wrappers.GetOrCreateObjectForComInstance(raw, CreateObjectFlags.UniqueInstance);
        list.HrInit();
        return s_list = list;
    }

    private const int Size = 16;

    // 3 wide, 5 high; one row per element, the low three bits are the columns left to right (bit 2 is the left column).
    private static readonly byte[][] Glyphs =
    [
        [7, 5, 5, 5, 7], [2, 6, 2, 2, 7], [7, 1, 7, 4, 7], [7, 1, 7, 1, 7], [5, 5, 7, 1, 1],
        [7, 4, 7, 1, 7], [7, 4, 7, 5, 7], [7, 1, 1, 1, 1], [7, 5, 7, 5, 7], [7, 5, 7, 1, 7],
    ];

    private static readonly byte[] Plus = [0, 2, 7, 2, 0];

    /// <summary>The 16 by 16 overlay as BGRA pixels, top row first: a red disc and the count in white, "9+" for ten or more.</summary>
    internal static byte[] RenderBadge(int count)
    {
        var px = new byte[Size * Size * 4];
        const double Centre = (Size - 1) / 2.0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var d = Math.Sqrt(((x - Centre) * (x - Centre)) + ((y - Centre) * (y - Centre)));
                if (d <= Size / 2.0 - 0.3)
                {
                    Put(px, x, y, 0x35, 0x39, 0xE5);
                }
            }
        }

        var glyphs = count > 9 ? new[] { Glyphs[9], Plus } : new[] { Glyphs[count] };
        var width = (glyphs.Length * 3 * 2) + ((glyphs.Length - 1) * 2);
        var left = (Size - width) / 2;
        const int Top = (Size - 10) / 2;
        for (var g = 0; g < glyphs.Length; g++)
        {
            for (var row = 0; row < 5; row++)
            {
                for (var col = 0; col < 3; col++)
                {
                    if ((glyphs[g][row] & (4 >> col)) == 0)
                    {
                        continue;
                    }

                    for (var dy = 0; dy < 2; dy++)
                    {
                        for (var dx = 0; dx < 2; dx++)
                        {
                            Put(px, left + (g * 8) + (col * 2) + dx, Top + (row * 2) + dy, 0xFF, 0xFF, 0xFF);
                        }
                    }
                }
            }
        }

        return px;
    }

    private static void Put(byte[] px, int x, int y, byte b, byte g, byte r)
    {
        var i = ((y * Size) + x) * 4;
        (px[i], px[i + 1], px[i + 2], px[i + 3]) = (b, g, r, 0xFF);
    }

    private static nint CreateBadgeIcon(int count)
    {
        var pixels = RenderBadge(count);
        var header = new BitmapInfoHeader { Size = (uint)sizeof(BitmapInfoHeader), Width = Size, Height = -Size, Planes = 1, BitCount = 32 };
        byte* bits = null;
        var color = CreateDIBSection(0, &header, 0, &bits, 0, 0);
        if (color == 0 || bits == null)
        {
            return 0;
        }

        // Premultiplied alpha is what a 32-bit icon bitmap takes; the disc is opaque or absent, so the colour needs no scaling.
        pixels.CopyTo(new Span<byte>(bits, pixels.Length));
        var maskBits = stackalloc byte[Size * 2]; // all zero: the colour bitmap's alpha decides what shows
        var mask = CreateBitmap(Size, Size, 1, 1, maskBits);
        var info = new IconInfo { IsIcon = 1, Mask = mask, Color = color };
        var icon = CreateIconIndirect(&info);
        _ = DeleteObject(color);
        _ = DeleteObject(mask);
        return icon;
    }
}
