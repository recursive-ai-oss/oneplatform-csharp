using System.Linq;
namespace OnePlatform.SystemDesktop;

/// <summary>Key to operating-system code tables, built by inverting the tables that translate the other way, so the two never disagree.</summary>
internal static class KeyCodes
{
    private static readonly int[] s_evdev = Invert(256, KeyTables.FromEvdev);
    private static readonly int[] s_mac = Invert(0x80, Cocoa.CocoaKeys.FromVirtualKey);
    private static readonly int[] s_scan = BuildScan();
    private const int ExtendedBit = 0x100;

    private static int[] Invert(int count, Func<int, Key> forward)
    {
        var t = new int[Enum.GetValues<Key>().Max(k => (int)k) + 1];
        Array.Fill(t, -1);
        for (var code = count - 1; code >= 0; code--)
        {
            var key = forward(code);
            if (key != Key.Unknown)
            {
                t[(int)key] = code;
            }
        }

        return t;
    }

    private static int[] BuildScan()
    {
        var t = new int[Enum.GetValues<Key>().Max(k => (int)k) + 1];
        Array.Fill(t, -1);
        for (var scan = 0x7F; scan >= 1; scan--)
        {
            var plain = KeyTables.FromWindowsScan(scan, false);
            if (plain != Key.Unknown)
            {
                t[(int)plain] = scan;
            }

            var ext = KeyTables.FromWindowsScan(scan, true);
            if (ext != Key.Unknown)
            {
                t[(int)ext] = scan | ExtendedBit;
            }
        }

        return t;
    }

    /// <summary>The Linux evdev code of the key (X11 keycode minus 8), or -1.</summary>
    public static int Evdev(Key key) => (uint)(int)key < (uint)s_evdev.Length ? s_evdev[(int)key] : -1;

    /// <summary>The macOS virtual key code, or -1.</summary>
    public static int Mac(Key key) => (uint)(int)key < (uint)s_mac.Length ? s_mac[(int)key] : -1;

    /// <summary>The Windows set-1 scan code of the key and whether it is an extended key, or false when the key has none.</summary>
    public static bool TryWindowsScan(Key key, out int scan, out bool extended)
    {
        var v = (uint)(int)key < (uint)s_scan.Length ? s_scan[(int)key] : -1;
        scan = v & 0xFF;
        extended = (v & ExtendedBit) != 0;
        return v > 0;
    }
}
