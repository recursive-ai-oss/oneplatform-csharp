using System.Globalization;
using System.Text;

namespace OnePlatform.Shell;

/// <summary>
/// Turns the shortcut spellings the app uses (<c>Ctrl+Shift+S</c>, or the portal style <c>CTRL+ALT+d</c>) into Windows virtual-key codes and
/// modifier bits. It does no native calls, so it runs anywhere.
/// </summary>
internal static class WinShortcut
{
    // RegisterHotKey modifier bits (Microsoft Learn, "RegisterHotKey") and ACCEL flags ("ACCEL structure").
    public const uint ModAlt = 1, ModControl = 2, ModShift = 4, ModWin = 8;

    /// <summary>Parses a shortcut. Ctrl and Control are the Control key, Alt and Option the Alt key, and Meta, Super, Logo, Win and Cmd the Windows key.</summary>
    /// <exception cref="ShellUnavailableException">The text names no key, two keys, or a key this table does not know.</exception>
    public static (ushort VirtualKey, uint Modifiers, string Shown) Parse(string trigger, string service)
    {
        uint modifiers = 0;
        ushort key = 0;
        string? keyName = null;
        foreach (var raw in trigger.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT" or "OPTION" or "OPT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "META" or "SUPER" or "LOGO" or "WIN" or "CMD" or "COMMAND":
                    modifiers |= ModWin;
                    break;
                default:
                    if (keyName is not null)
                    {
                        throw new ShellUnavailableException(service, $"'{trigger}' names more than one key");
                    }

                    key = KeyCode(raw);
                    keyName = raw.Length == 1 ? raw.ToUpperInvariant() : raw;
                    if (key == 0)
                    {
                        throw new ShellUnavailableException(service, $"'{raw}' is not a key Windows can bind here");
                    }

                    break;
            }
        }

        if (keyName is null)
        {
            throw new ShellUnavailableException(service, $"'{trigger}' names no key");
        }

        var shown = new StringBuilder();
        if ((modifiers & ModControl) != 0)
        {
            shown.Append("Ctrl+");
        }

        if ((modifiers & ModAlt) != 0)
        {
            shown.Append("Alt+");
        }

        if ((modifiers & ModShift) != 0)
        {
            shown.Append("Shift+");
        }

        if ((modifiers & ModWin) != 0)
        {
            shown.Append("Win+");
        }

        shown.Append(keyName);
        return (key, modifiers, shown.ToString());
    }

    /// <summary>The virtual-key code for a key name, or 0.</summary>
    public static ushort KeyCode(string name)
    {
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                return c;
            }

            return c switch
            {
                ';' => 0xBA, '=' => 0xBB, ',' => 0xBC, '-' => 0xBD, '.' => 0xBE, '/' => 0xBF, '`' => 0xC0, '[' => 0xDB, '\\' => 0xDC, ']' => 0xDD, '\'' => 0xDE,
                _ => 0,
            };
        }

        var upper = name.ToUpperInvariant();
        if (upper[0] == 'F' && int.TryParse(upper.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24)
        {
            return (ushort)(0x70 + f - 1);
        }

        return upper switch
        {
            "ENTER" or "RETURN" => 0x0D,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "INSERT" or "INS" => 0x2D,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            "PRINT" or "PRINTSCREEN" => 0x2C,
            _ => 0,
        };
    }
}
