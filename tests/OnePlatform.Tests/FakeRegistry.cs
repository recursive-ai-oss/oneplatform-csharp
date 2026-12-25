using System.Linq;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>The current user's hive in memory, with what is set for every user beside it.</summary>
internal sealed class FakeRegistry : IRegistryStore
{
    public Dictionary<string, Dictionary<string, string>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, Dictionary<string, string>> Machine { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every value under a path, one per line, to compare before and after.</summary>
    public string Dump(string path) => string.Join('\n', Keys
        .Where(k => Under(k.Key, path))
        .SelectMany(k => k.Value.Select(v => k.Key + "|" + v.Key + "|" + v.Value))
        .Order(StringComparer.Ordinal));

    public string? GetString(string key, string? name) => Get(Keys, key, name);

    public string? GetMachineString(string key, string? name) => Get(Machine, key, name);

    public void SetString(string key, string? name, string value)
    {
        if (!Keys.TryGetValue(key, out var k))
        {
            Keys[key] = k = new(StringComparer.OrdinalIgnoreCase);
        }

        k[name ?? ""] = value;
    }

    public void SetMachine(string key, string? name, string value)
    {
        if (!Machine.TryGetValue(key, out var k))
        {
            Machine[key] = k = new(StringComparer.OrdinalIgnoreCase);
        }

        k[name ?? ""] = value;
    }

    public bool DeleteValue(string key, string name) => Keys.TryGetValue(key, out var k) && k.Remove(name);

    public bool DeleteTree(string key)
    {
        var any = false;
        foreach (var k in Keys.Keys.Where(k => Under(k, key)).ToList())
        {
            any |= Keys.Remove(k);
        }

        return any;
    }

    public bool HasContent(string key) => Content(Keys, key);

    public bool HasMachineContent(string key) => Content(Machine, key);

    public void DeleteKeyIfEmpty(string key)
    {
        if (!HasContent(key))
        {
            _ = Keys.Remove(key);
        }
    }

    private static string? Get(Dictionary<string, Dictionary<string, string>> hive, string key, string? name) =>
        hive.TryGetValue(key, out var k) && k.TryGetValue(name ?? "", out var v) ? v : null;

    private static bool Under(string key, string path) =>
        key.Equals(path, StringComparison.OrdinalIgnoreCase) || key.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase);

    // A key with values, or with a subkey (which in this fake exists only once something was written in or under it).
    private static bool Content(Dictionary<string, Dictionary<string, string>> hive, string key) =>
        hive.Any(k => Under(k.Key, key) && (k.Value.Count > 0 || k.Key.Length > key.Length));
}
