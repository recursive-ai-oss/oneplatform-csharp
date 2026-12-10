using System.Runtime.InteropServices;

namespace OnePlatform.Shell;

/// <summary>
/// The per-user registry operations autostart and URL schemes need, behind an interface so the layout they write can be tested on any
/// system. Keys are paths under <c>HKEY_CURRENT_USER</c>; a null value name is the key's default value.
/// </summary>
internal interface IRegistryStore
{
    string? GetString(string key, string? name);

    void SetString(string key, string? name, string value);

    bool DeleteValue(string key, string name);

    /// <summary>Deletes a key and everything under it. Returns whether it existed.</summary>
    bool DeleteTree(string key);
}

/// <summary>The real current-user hive, through advapi32.</summary>
internal sealed unsafe partial class WindowsRegistry : IRegistryStore
{
    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private const uint KeyRead = 0x20019, KeyWrite = 0x20006, Delete = 0x10000, RegSz = 1;
    private const int ErrorSuccess = 0;

    [LibraryImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyEx(nint key, string subKey, uint reserved, nint cls, uint options, uint access, nint security, out nint result, out uint disposition);

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(nint key, string subKey, uint options, uint access, out nint result);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueEx(nint key, string? name, uint reserved, uint type, char* data, uint bytes);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(nint key, string? name, nint reserved, out uint type, char* data, ref uint bytes);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteValue(nint key, string name);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteTreeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteTree(nint key, string subKey);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint key);

    public string? GetString(string key, string? name)
    {
        if (RegOpenKeyEx(HkeyCurrentUser, key, 0, KeyRead, out var h) != ErrorSuccess)
        {
            return null;
        }

        try
        {
            uint bytes = 0;
            if (RegQueryValueEx(h, name, 0, out var type, null, ref bytes) != ErrorSuccess || type != RegSz || bytes > 64 * 1024)
            {
                return null;
            }

            var buffer = new char[bytes / 2 + 1];
            fixed (char* p = buffer)
            {
                if (RegQueryValueEx(h, name, 0, out _, p, ref bytes) != ErrorSuccess)
                {
                    return null;
                }
            }

            return new string(buffer, 0, (int)(bytes / 2)).TrimEnd('\0');
        }
        finally
        {
            _ = RegCloseKey(h);
        }
    }

    public void SetString(string key, string? name, string value)
    {
        var rc = RegCreateKeyEx(HkeyCurrentUser, key, 0, 0, 0, KeyWrite, 0, out var h, out _);
        if (rc != ErrorSuccess)
        {
            throw new ShellUnavailableException("Registry", $"the registry key HKCU\\{key} could not be opened (error {rc})");
        }

        try
        {
            var text = value + "\0";
            fixed (char* p = text)
            {
                rc = RegSetValueEx(h, name, 0, RegSz, p, checked((uint)(text.Length * 2)));
            }

            if (rc != ErrorSuccess)
            {
                throw new ShellUnavailableException("Registry", $"the value could not be written (error {rc})");
            }
        }
        finally
        {
            _ = RegCloseKey(h);
        }
    }

    public bool DeleteValue(string key, string name)
    {
        if (RegOpenKeyEx(HkeyCurrentUser, key, 0, KeyWrite, out var h) != ErrorSuccess)
        {
            return false;
        }

        try
        {
            return RegDeleteValue(h, name) == ErrorSuccess;
        }
        finally
        {
            _ = RegCloseKey(h);
        }
    }

    public bool DeleteTree(string key)
    {
        // The tree is removed relative to a key opened for deletion; the parent holds it.
        var slash = key.LastIndexOf('\\');
        var parent = slash < 0 ? "" : key[..slash];
        var leaf = slash < 0 ? key : key[(slash + 1)..];
        if (RegOpenKeyEx(HkeyCurrentUser, parent, 0, KeyWrite | Delete | KeyRead, out var h) != ErrorSuccess)
        {
            return false;
        }

        try
        {
            var rc = RegDeleteTree(h, leaf);
            return rc == ErrorSuccess;
        }
        finally
        {
            _ = RegCloseKey(h);
        }
    }
}
