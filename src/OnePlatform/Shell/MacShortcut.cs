using System.Text;

namespace OnePlatform.Shell;

/// <summary>Turns the shortcut spellings the app uses into what AppKit and Carbon take.</summary>
internal static class MacShortcut
{
    // NSEventModifierFlags.
    private const ulong Shift = 1UL << 17;
    private const ulong Control = 1UL << 18;
    private const ulong Option = 1UL << 19;
    private const ulong Command = 1UL << 20;

    /// <summary>
    /// A menu item's key equivalent from a shortcut such as <c>Ctrl+Shift+S</c>. As on the other desktops, Ctrl means the platform's main
    /// modifier, which is Command here; <c>Alt</c> is Option, and <c>MacCtrl</c> is the Control key itself.
    /// </summary>
    public static (string Key, ulong Modifiers) ParseKeyEquivalent(string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut))
        {
            return ("", 0);
        }

        ulong mask = 0;
        string? key = null;
        foreach (var raw in shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL" or "CMD" or "COMMAND" or "META" or "SUPER":
                    mask |= Command;
                    break;
                case "SHIFT":
                    mask |= Shift;
                    break;
                case "ALT" or "OPTION" or "OPT":
                    mask |= Option;
                    break;
                case "MACCTRL" or "CONTROL":
                    mask |= Control;
                    break;
                default:
                    key = KeyEquivalent(raw);
                    break;
            }
        }

        // AppKit treats an upper-case letter as Shift plus the letter, so a letter is always given in lower case with the Shift flag.
        return (key ?? "", mask);
    }

    private static string KeyEquivalent(string name)
    {
        if (name.Length == 1)
        {
            return name.ToLowerInvariant();
        }

        var upper = name.ToUpperInvariant();
        if (upper.Length is 2 or 3 && upper[0] == 'F' && int.TryParse(upper.AsSpan(1), out var f) && f is >= 1 and <= 12)
        {
            return ((char)(0xF703 + f)).ToString();
        }

        return upper switch
        {
            "ENTER" or "RETURN" => "\r",
            "TAB" => "\t",
            "ESC" or "ESCAPE" => "\u001b",
            "BACKSPACE" => "\b",
            "DELETE" or "DEL" => "\u007f",
            "SPACE" => " ",
            "UP" => ((char)0xF700).ToString(),
            "DOWN" => ((char)0xF701).ToString(),
            "LEFT" => ((char)0xF702).ToString(),
            "RIGHT" => ((char)0xF703).ToString(),
            _ => "",
        };
    }

    private static readonly Dictionary<string, uint> KeyCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = 0, ["s"] = 1, ["d"] = 2, ["f"] = 3, ["h"] = 4, ["g"] = 5, ["z"] = 6, ["x"] = 7, ["c"] = 8, ["v"] = 9, ["b"] = 11,
        ["q"] = 12, ["w"] = 13, ["e"] = 14, ["r"] = 15, ["y"] = 16, ["t"] = 17, ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21,
        ["6"] = 22, ["5"] = 23, ["="] = 24, ["9"] = 25, ["7"] = 26, ["-"] = 27, ["8"] = 28, ["0"] = 29, ["]"] = 30, ["o"] = 31,
        ["u"] = 32, ["["] = 33, ["i"] = 34, ["p"] = 35, ["return"] = 36, ["enter"] = 36, ["l"] = 37, ["j"] = 38, ["'"] = 39,
        ["k"] = 40, [";"] = 41, ["\\"] = 42, [","] = 43, ["/"] = 44, ["n"] = 45, ["m"] = 46, ["."] = 47, ["tab"] = 48,
        ["space"] = 49, ["`"] = 50, ["backspace"] = 51, ["escape"] = 53, ["esc"] = 53,
        ["f1"] = 122, ["f2"] = 120, ["f3"] = 99, ["f4"] = 118, ["f5"] = 96, ["f6"] = 97, ["f7"] = 98, ["f8"] = 100, ["f9"] = 101,
        ["f10"] = 109, ["f11"] = 103, ["f12"] = 111, ["left"] = 123, ["right"] = 124, ["down"] = 125, ["up"] = 126,
    };

    /// <summary>
    /// A global hotkey from the portal-style trigger the app gives (<c>CTRL+ALT+d</c>): the virtual key code, Carbon's modifier bits, and
    /// the name shown for it (words rather than the key symbols, which not every font has). Here CTRL is the Control key, ALT is Option and LOGO, META, CMD and SUPER are Command.
    /// </summary>
    /// <exception cref="ShellUnavailableException">The trigger names no key, or a key this table does not know.</exception>
    public static (uint KeyCode, uint Modifiers, string Shown) ParseHotkey(string trigger)
    {
        uint modifiers = 0;
        var shown = new StringBuilder();
        string? key = null;
        foreach (var raw in trigger.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    modifiers |= 4096;
                    break;
                case "ALT" or "OPTION" or "OPT":
                    modifiers |= 2048;
                    break;
                case "SHIFT":
                    modifiers |= 512;
                    break;
                case "LOGO" or "META" or "CMD" or "COMMAND" or "SUPER":
                    modifiers |= 256;
                    break;
                default:
                    key = raw;
                    break;
            }
        }

        if (key is null || !KeyCodes.TryGetValue(key, out var code))
        {
            throw new ShellUnavailableException("Global hotkeys", $"'{trigger}' does not name a key macOS can bind (letters, digits, punctuation, F1 to F12, arrows, Space, Tab, Return, Escape)");
        }

        if ((modifiers & 4096) != 0)
        {
            shown.Append("Control+");
        }

        if ((modifiers & 2048) != 0)
        {
            shown.Append("Option+");
        }

        if ((modifiers & 512) != 0)
        {
            shown.Append("Shift+");
        }

        if ((modifiers & 256) != 0)
        {
            shown.Append("Command+");
        }

        shown.Append(key.Length == 1 ? key.ToUpperInvariant() : key);
        return (code, modifiers, shown.ToString());
    }
}
