using System.Linq;
using System.Threading.Tasks;
using System.Globalization;

namespace OnePlatform.Spelling;

/// <summary>
/// Android's spell checker session (<c>TextServicesManager.newSpellCheckerSession</c> and
/// <c>SpellCheckerSession.getSentenceSuggestions</c>, Android developer reference), reached through the package's activity class. The system
/// answers asynchronously, on the activity's UI thread; this class asks from the application thread and completes there.
/// </summary>
internal sealed class AndroidSpellBackend : ISpellBackend
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    // Empty asks the system to use the user's spell checker settings.
    private readonly string _requested;

    private AndroidSpellBackend(string requested, string language)
    {
        _requested = requested;
        Language = language;
    }

    public string Language { get; }

    public static IReadOnlyList<string> Languages() => [];

    public static ISpellBackend Open(string? requested)
    {
        var host = AndroidActivityHost.Current ?? throw new SpellingUnavailableException(requested ?? "", "spell checking needs the package's activity (OnePlatformActivity)");
        if (!host.HasActivityHooks)
        {
            throw new SpellingUnavailableException(requested ?? "", "the app's activity is not the package's OnePlatformActivity");
        }

        var tag = requested is { Length: > 0 } r ? Backends.NormalizeTag(r) : "";
        var shown = tag.Length > 0 ? tag : (CultureInfo.CurrentUICulture.Name is { Length: > 0 } n ? n : "en-US");
        return new AndroidSpellBackend(tag, shown);
    }

    private static async Task<string> Ask(string language, string text, CancellationToken cancellationToken)
    {
        var host = AndroidActivityHost.Current ?? throw new SpellingUnavailableException(language, "the activity is gone");
        var reply = await host.SpellQuery(language, text).WaitAsync(s_timeout, cancellationToken).ConfigureAwait(true);
        if (reply.StartsWith('!'))
        {
            throw new SpellingUnavailableException(language, reply[1..]);
        }

        return reply;
    }

    public async Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var reply = await Ask(_requested, text, cancellationToken).ConfigureAwait(true);
        return [.. Parse(reply).Select(p => new MisspelledRange(p.Start, p.Length))];
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(string word, int max, CancellationToken cancellationToken)
    {
        var reply = await Ask(_requested, word, cancellationToken).ConfigureAwait(true);
        return [.. Parse(reply).FirstOrDefault().Suggestions?.Take(max) ?? []];
    }

    // One line per misspelled word: "start TAB length TAB suggestion US suggestion". A malformed line is dropped.
    internal static List<(int Start, int Length, string[] Suggestions)> Parse(string reply)
    {
        var list = new List<(int, int, string[])>();
        foreach (var line in reply.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\t', 3);
            if (f.Length >= 2 && int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                && int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length > 0)
            {
                list.Add((start, length, f.Length == 3 ? f[2].Split('\u001f', StringSplitOptions.RemoveEmptyEntries) : []));
            }
        }

        return list;
    }

    public void Dispose()
    {
    }
}
