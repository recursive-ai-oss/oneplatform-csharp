using System.Linq;
using OnePlatform.Shell;
using System.Threading.Tasks;
using System.Globalization;
using System.Text;

namespace OnePlatform.Spelling;

/// <summary>A misspelled word in a text run, in UTF-16 code units of the string that was checked.</summary>
/// <param name="Start">Index of the first unit of the word.</param>
/// <param name="Length">Number of units in the word.</param>
public readonly record struct MisspelledRange(int Start, int Length);

/// <summary>
/// No spell checker can be made for the language: no dictionary is installed (Linux), the system has no checker for it, or the platform has
/// none. <see cref="Reason"/> says what to install or change.
/// </summary>
public sealed class SpellingUnavailableException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="language">The language that was asked for, as a BCP 47 tag.</param>
    /// <param name="reason">What is missing and how to get it.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public SpellingUnavailableException(string language, string reason)
        : base("Spell checking", Describe(language, reason))
    {
        Language = language;
        Reason = reason;
    }

    /// <summary>The language that was asked for.</summary>
    public string Language { get; }

    /// <summary>What is missing.</summary>
    public string Reason { get; }

    private static string Describe(string language, string reason)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(reason);
        return $"no dictionary for {language} ({reason})";
    }
}

/// <summary>How a <see cref="SpellChecker"/> is made.</summary>
public sealed class SpellCheckerOptions
{
    /// <summary>
    /// The language as a BCP 47 tag such as <c>en-US</c> or <c>de</c>. Null uses the user's language (the locale environment on Linux, the
    /// system's language settings elsewhere) and then <c>en-US</c>. A bare language such as <c>en</c> takes any region the system has.
    /// </summary>
    public string? Language { get; init; }

    /// <summary>
    /// The folder of the application's personal word list (<c>personal-words.txt</c>, one word per line, UTF-8). Null uses a <c>spelling</c>
    /// folder under the user's local application data, in a subfolder named for the entry assembly. Words added by
    /// <see cref="SpellChecker.AddWord"/> live there and apply to every language; the system's own learned-word lists are never changed.
    /// </summary>
    public string? PersonalWordsFolder { get; init; }

    /// <summary>
    /// Folders to search for Hunspell dictionaries (<c>&lt;tag&gt;.aff</c> with <c>&lt;tag&gt;.dic</c>). When set, the Hunspell reader is used
    /// on every system, so an app can ship its own dictionaries. Null: on Linux the folders <c>/usr/share/hunspell</c>,
    /// <c>/usr/share/myspell</c>, <c>/usr/local/share/hunspell</c> and the <c>hunspell</c> folder of each XDG data directory; other systems
    /// use their own checker.
    /// </summary>
    public IReadOnlyList<string>? DictionaryFolders { get; init; }
}

/// <summary>What one platform's checker provides; <see cref="SpellChecker"/> adds the personal word list on top.</summary>
internal interface ISpellBackend : IDisposable
{
    string Language { get; }

    Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> SuggestAsync(string word, int max, CancellationToken cancellationToken);
}

/// <summary>
/// The system's spell checker behind one API: Windows' Spell Checking API, <c>NSSpellChecker</c> on macOS, <c>UITextChecker</c> on iOS and the
/// text services' spell checker session on Android. Linux has no such service, so it reads the Hunspell-format dictionaries the system
/// already has installed. Check a text run to get the misspelled ranges, ask for suggestions for one word, and keep the application's own
/// word list.
/// </summary>
/// <remarks>
/// Threading: <see cref="CheckAsync"/> and <see cref="SuggestAsync"/> may be called from any thread on Linux and Windows. On macOS and iOS the
/// system checker is used on the calling thread, so call from the application's UI thread; the returned task is already complete. On Android
/// the answer arrives on the UI thread. <see cref="AddWord"/>, <see cref="RemoveWord"/> and <see cref="IgnoreWord"/> are thread-safe.
/// </remarks>
public sealed class SpellChecker : IDisposable
{
    private readonly ISpellBackend _backend;
    private readonly PersonalWords _personal;
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _disposed;

    private SpellChecker(ISpellBackend backend, PersonalWords personal)
    {
        _backend = backend;
        _personal = personal;
    }

    /// <summary>Raised after <see cref="AddWord"/>, <see cref="RemoveWord"/> or <see cref="IgnoreWord"/> changed what counts as correct, on the calling thread. Callers re-check the text they hold.</summary>
    public event Action? DictionaryChanged;

    /// <summary>The language in use, as a BCP 47 tag; it may be more specific than the one asked for (<c>en</c> becomes <c>en-US</c>).</summary>
    public string Language => _backend.Language;

    /// <summary>Whether a checker can be made on this system for the user's language or, failing that, <c>en-US</c>. False means <see cref="Create"/> throws <see cref="SpellingUnavailableException"/>.</summary>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                using var c = Create(null);
                return true;
            }
            catch (SpellingUnavailableException)
            {
                return false;
            }
        }
    }

    /// <summary>The languages this system can check, as BCP 47 tags. On Linux, the installed Hunspell dictionaries.</summary>
    /// <param name="options">Where to look on Linux; null for the defaults.</param>
    /// <returns>The tags, sorted; empty when the system has none.</returns>
    public static IReadOnlyList<string> AvailableLanguages(SpellCheckerOptions? options = null) => Backends.Languages(options);

    /// <summary>Makes a checker.</summary>
    /// <param name="options">The language and folders; null for the defaults.</param>
    /// <returns>The checker. Dispose it when done.</returns>
    /// <exception cref="SpellingUnavailableException">There is no dictionary or checker for the language, or this platform has none.</exception>
    /// <exception cref="IOException">The personal word list or a dictionary cannot be read.</exception>
    public static SpellChecker Create(SpellCheckerOptions? options = null)
    {
        options ??= new SpellCheckerOptions();
        var backend = Backends.Open(options);
        try
        {
            var folder = options.PersonalWordsFolder ?? PersonalWords.DefaultFolder();
            return new SpellChecker(backend, PersonalWords.Open(folder));
        }
        catch
        {
            backend.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Finds the misspelled words in a run of text. The checker splits the run into words itself, skips numbers and web and e-mail
    /// addresses, and drops words in the personal list or ignored by <see cref="IgnoreWord"/>.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The misspelled words in order, never overlapping; empty when all are fine.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The checker is disposed.</exception>
    public async Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var found = await _backend.CheckAsync(text, cancellationToken).ConfigureAwait(true);
        var kept = new List<MisspelledRange>(found.Count);
        foreach (var r in found)
        {
            if (r.Start < 0 || r.Length <= 0 || (long)r.Start + r.Length > text.Length)
            {
                continue; // a backend answer outside the text is dropped
            }

            if (!Known(text.Substring(r.Start, r.Length)))
            {
                kept.Add(r);
            }
        }

        return kept;
    }

    /// <summary>Corrections for one misspelled word, best first.</summary>
    /// <param name="word">The word as written.</param>
    /// <param name="max">The most to return; at least 1.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>Suggestions; empty when there are none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="word"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is below 1.</exception>
    /// <exception cref="ObjectDisposedException">The checker is disposed.</exception>
    public Task<IReadOnlyList<string>> SuggestAsync(string word, int max = 8, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(word);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _backend.SuggestAsync(word, max, cancellationToken);
    }

    /// <summary>Adds a word to this application's personal list, which is saved, so it is correct from now on and in later runs.</summary>
    /// <param name="word">One word: no whitespace, up to 128 units.</param>
    /// <exception cref="ArgumentException">The word is empty, has whitespace or is too long.</exception>
    /// <exception cref="IOException">The list cannot be saved; the word still counts until the checker is disposed.</exception>
    public void AddWord(string word)
    {
        PersonalWords.Validate(word);
        if (_personal.Add(word))
        {
            DictionaryChanged?.Invoke();
        }
    }

    /// <summary>Takes a word out of the personal list (and out of the ignored words).</summary>
    /// <param name="word">The word.</param>
    /// <exception cref="ArgumentException">The word is empty, has whitespace or is too long.</exception>
    /// <exception cref="IOException">The list cannot be saved.</exception>
    public void RemoveWord(string word)
    {
        PersonalWords.Validate(word);
        bool changed;
        lock (_gate)
        {
            changed = _ignored.Remove(word);
        }

        changed |= _personal.Remove(word);
        if (changed)
        {
            DictionaryChanged?.Invoke();
        }
    }

    /// <summary>Treats a word as correct for the life of this checker, without saving it.</summary>
    /// <param name="word">The word.</param>
    /// <exception cref="ArgumentException">The word is empty, has whitespace or is too long.</exception>
    public void IgnoreWord(string word)
    {
        PersonalWords.Validate(word);
        bool added;
        lock (_gate)
        {
            added = _ignored.Add(word);
        }

        if (added)
        {
            DictionaryChanged?.Invoke();
        }
    }

    /// <summary>Releases the system checker.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _backend.Dispose();
        }
    }

    private bool Known(string word)
    {
        lock (_gate)
        {
            if (_ignored.Contains(word))
            {
                return true;
            }
        }

        return _personal.Contains(word);
    }
}

internal sealed class PersonalWords
{
    private const int MaxWords = 100_000;
    private const long MaxFileBytes = 4 << 20;

    private readonly string _path;
    private readonly HashSet<string> _words = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    private PersonalWords(string path) => _path = path;

    public static string DefaultFolder()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (root.Length == 0)
        {
            root = Path.GetTempPath();
        }

        var app = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        return Path.Combine(root, string.IsNullOrEmpty(app) ? "app" : app, "spelling");
    }

    public static PersonalWords Open(string folder)
    {
        var list = new PersonalWords(Path.Combine(folder, "personal-words.txt"));
        var info = new FileInfo(list._path);
        if (info.Exists && info.Length <= MaxFileBytes)
        {
            foreach (var line in File.ReadLines(list._path, Encoding.UTF8))
            {
                var w = line.Trim();
                if (w.Length is > 0 and <= 128 && !w.Any(char.IsWhiteSpace) && list._words.Count < MaxWords)
                {
                    list._words.Add(w);
                }
            }
        }

        return list;
    }

    public static void Validate(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (word.Length is 0 or > 128 || word.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("A word is 1 to 128 characters with no whitespace.", nameof(word));
        }
    }

    // An all-lowercase entry also covers "Word" and "WORD"; an entry with capitals covers itself and its all-caps form.
    public bool Contains(string word)
    {
        lock (_gate)
        {
            if (_words.Count == 0)
            {
                return false;
            }

            if (_words.Contains(word))
            {
                return true;
            }

            var lower = word.ToLowerInvariant();
            if (_words.Contains(lower))
            {
                return true;
            }

            return word.Length > 1 && string.Equals(word, word.ToUpperInvariant(), StringComparison.Ordinal) && _words.Any(w => w.Equals(word, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool Add(string word)
    {
        lock (_gate)
        {
            if (_words.Count >= MaxWords || !_words.Add(word))
            {
                return false;
            }

            Save();
            return true;
        }
    }

    public bool Remove(string word)
    {
        lock (_gate)
        {
            if (!_words.Remove(word))
            {
                return false;
            }

            Save();
            return true;
        }
    }

    // Written beside the list and moved over it, so a crash never leaves half a file.
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllLines(temp, _words.Order(StringComparer.Ordinal), new UTF8Encoding(false));
        File.Move(temp, _path, true);
    }
}

internal static class Backends
{
    public static ISpellBackend Open(SpellCheckerOptions options)
    {
        // Folders named by the app mean the app ships its own dictionaries: they are read on every system.
        if (options.DictionaryFolders is not null)
        {
            return HunspellBackend.Open(options);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsSpellBackend.Open(options.Language);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacSpellBackend.Open(options.Language);
        }

        if (OperatingSystem.IsIOS())
        {
            return IosSpellBackend.Open(options.Language);
        }

        if (OperatingSystem.IsAndroid())
        {
            return AndroidSpellBackend.Open(options.Language);
        }

        if (OperatingSystem.IsBrowser())
        {
            throw new SpellingUnavailableException(options.Language ?? "en-US", "the browser checks spelling itself");
        }

        return HunspellBackend.Open(options);
    }

    public static IReadOnlyList<string> Languages(SpellCheckerOptions? options)
    {
        if (options?.DictionaryFolders is not null)
        {
            return HunspellBackend.Languages(options);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsSpellBackend.Languages();
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacSpellBackend.Languages();
        }

        if (OperatingSystem.IsIOS())
        {
            return IosSpellBackend.Languages();
        }

        if (OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser())
        {
            return [];
        }

        return HunspellBackend.Languages(options ?? new SpellCheckerOptions());
    }

    /// <summary>The language to use when none was asked for: the user's locale as a BCP 47 tag, or <c>en-US</c>.</summary>
    public static string UserLanguage()
    {
        foreach (var name in new[] { "LANGUAGE", "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(v))
            {
                // LANGUAGE is a colon-separated preference list.
                var first = v.Split(':')[0];
                var tag = NormalizeTag(first);
                if (tag.Length > 0 && tag is not ("C" or "POSIX"))
                {
                    return tag;
                }
            }
        }

        var culture = CultureInfo.CurrentUICulture.Name;
        return culture.Length > 0 ? culture : "en-US";
    }

    /// <summary>"en_US.UTF-8@euro" becomes "en-US".</summary>
    public static string NormalizeTag(string tag)
    {
        var cut = tag.IndexOfAny(['.', '@']);
        if (cut >= 0)
        {
            tag = tag[..cut];
        }

        return tag.Replace('_', '-').Trim();
    }
}
