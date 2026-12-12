using System.Linq;
using System.Threading.Tasks;
namespace OnePlatform.Spelling;

/// <summary>
/// Linux and other systems with no spell checking service: reads the Hunspell-format dictionaries the system already has installed
/// (<c>/usr/share/hunspell/*.aff</c> with <c>*.dic</c>). Nothing is bundled; with none installed for the language, creating a checker throws a
/// typed <see cref="SpellingUnavailableException"/> that says which package kind to install.
/// </summary>
internal sealed class HunspellBackend : ISpellBackend
{
    private readonly HunspellDictionary _dictionary;

    private HunspellBackend(string language, HunspellDictionary dictionary)
    {
        Language = language;
        _dictionary = dictionary;
    }

    public string Language { get; }

    public static IReadOnlyList<string> Languages(SpellCheckerOptions options) =>
        [.. Installed(options).Select(d => d.Tag).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)];

    public static ISpellBackend Open(SpellCheckerOptions options)
    {
        var asked = options.Language is { Length: > 0 } l ? Backends.NormalizeTag(l) : Backends.UserLanguage();
        var installed = Installed(options).ToList();
        var chosen = Pick(installed, asked) ?? (options.Language is null ? Pick(installed, "en-US") : null);
        if (chosen is null)
        {
            var lang = asked.Split('-')[0];
            throw new SpellingUnavailableException(asked, $"install a Hunspell dictionary such as the hunspell-{lang.ToLowerInvariant()} package; none was found in {string.Join(", ", Folders(options))}");
        }

        try
        {
            return new HunspellBackend(chosen.Tag, Shared(chosen.AffixPath, chosen.WordPath));
        }
        catch (InvalidDataException e)
        {
            throw new SpellingUnavailableException(asked, "the installed dictionary could not be read: " + e.Message);
        }
    }

    // A loaded dictionary never changes, so every checker (one per text field or window) over the same files uses one copy.
    // It is held weakly: when the last checker is gone the memory can go too.
    private static readonly Dictionary<string, WeakReference<HunspellDictionary>> s_loaded = new(StringComparer.Ordinal);

    private static HunspellDictionary Shared(string affixPath, string wordPath)
    {
        var a = new FileInfo(affixPath);
        var w = new FileInfo(wordPath);
        var key = $"{a.FullName}|{a.Length}|{a.LastWriteTimeUtc.Ticks}|{w.FullName}|{w.Length}|{w.LastWriteTimeUtc.Ticks}";
        lock (s_loaded)
        {
            if (s_loaded.TryGetValue(key, out var weak) && weak.TryGetTarget(out var known))
            {
                return known;
            }

            var loaded = HunspellDictionary.Load(affixPath, wordPath);
            s_loaded[key] = new WeakReference<HunspellDictionary>(loaded);
            return loaded;
        }
    }

    public Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<MisspelledRange>>(() =>
        {
            var bad = new List<MisspelledRange>();
            foreach (var (start, length) in WordBreaker.Words(text))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var word = text.Substring(start, length);
                if (!Accepts(word))
                {
                    bad.Add(new MisspelledRange(start, length));
                }
            }

            return bad;
        }, cancellationToken);

    public Task<IReadOnlyList<string>> SuggestAsync(string word, int max, CancellationToken cancellationToken) =>
        Task.Run(() => _dictionary.Suggest(word.Replace('’', '\''), max), cancellationToken);

    public void Dispose()
    {
    }

    // Typographic apostrophes are typed far more often than dictionaries list them.
    private bool Accepts(string word) => _dictionary.Check(word) || (word.Contains('’') && _dictionary.Check(word.Replace('’', '\'')));

    private sealed record Found(string Tag, string AffixPath, string WordPath, bool Plain);

    private static IEnumerable<string> Folders(SpellCheckerOptions options)
    {
        if (options.DictionaryFolders is { } given)
        {
            return given;
        }

        var list = new List<string> { "/usr/share/hunspell", "/usr/share/myspell", "/usr/share/myspell/dicts", "/usr/local/share/hunspell" };
        var home = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(home))
        {
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = user.Length > 0 ? Path.Combine(user, ".local", "share") : "";
        }

        if (home.Length > 0)
        {
            list.Add(Path.Combine(home, "hunspell"));
        }

        var dirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
        foreach (var d in (string.IsNullOrEmpty(dirs) ? "/usr/local/share:/usr/share" : dirs).Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            list.Add(Path.Combine(d, "hunspell"));
        }

        return list.Distinct();
    }

    private static IEnumerable<Found> Installed(SpellCheckerOptions options)
    {
        foreach (var folder in Folders(options))
        {
            string[] files;
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                files = Directory.GetFiles(folder, "*.dic");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(files, StringComparer.Ordinal);
            foreach (var dic in files)
            {
                var aff = Path.ChangeExtension(dic, ".aff");
                var name = Path.GetFileNameWithoutExtension(dic);
                if (!File.Exists(aff) || TagOf(name) is not { } tag)
                {
                    continue;
                }

                // "en_US" is the plain dictionary; "en_US-large" and "de_DE_frami" are variants, used only when nothing plain exists.
                yield return new Found(tag, aff, dic, name.Replace('_', '-').Equals(tag, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    // "en_US" -> "en-US", "de_DE_frami" -> "de-DE", "sr-Latn" -> "sr-Latn", "ca" -> "ca".
    private static string? TagOf(string name)
    {
        var parts = name.Split('_', '-');
        if (parts.Length == 0 || parts[0].Length is < 2 or > 3 || !parts[0].All(char.IsAsciiLetter))
        {
            return null;
        }

        var tag = parts[0].ToLowerInvariant();
        if (parts.Length > 1 && ((parts[1].Length == 2 && parts[1].All(char.IsAsciiLetterUpper)) || (parts[1].Length == 3 && parts[1].All(char.IsAsciiDigit))))
        {
            tag += "-" + parts[1];
        }
        else if (parts.Length > 1 && parts[1].Length == 4 && parts[1].All(char.IsAsciiLetter))
        {
            tag += "-" + char.ToUpperInvariant(parts[1][0]) + parts[1][1..].ToLowerInvariant();
        }

        return tag;
    }

    private static Found? Pick(List<Found> installed, string tag)
    {
        var want = tag.Split('-');
        var lang = want[0].ToLowerInvariant();
        var sameLang = installed.Where(d => d.Tag.Split('-')[0].Equals(lang, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameLang.Count == 0)
        {
            return null;
        }

        var exact = sameLang.Where(d => d.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0)
        {
            return exact.FirstOrDefault(d => d.Plain) ?? exact[0];
        }

        // A bare language, or a region this system lacks: the language's own region (de for de-DE), then the first plain one by name.
        if (want.Length == 1)
        {
            var own = sameLang.FirstOrDefault(d => d.Plain && d.Tag.Equals(lang + "-" + lang.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase));
            if (own is not null)
            {
                return own;
            }
        }

        return sameLang.FirstOrDefault(d => d.Plain) ?? sameLang[0];
    }
}
