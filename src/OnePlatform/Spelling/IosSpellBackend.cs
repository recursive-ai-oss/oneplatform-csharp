using System.Linq;
using System.Threading.Tasks;
namespace OnePlatform.Spelling;

/// <summary>
/// <c>UITextChecker</c> (Apple's UIKit reference): finds the next misspelled word in a range of a string for a language, and guesses
/// corrections for a range. Used on the calling thread, which should be the main thread.
/// </summary>
internal sealed class IosSpellBackend : ISpellBackend
{
    private static readonly nuint s_notFound = (nuint)nint.MaxValue; // NSNotFound is NSIntegerMax

    private readonly nint _checker;
    private readonly string _systemLanguage;

    private IosSpellBackend(nint checker, string systemLanguage)
    {
        _checker = checker;
        _systemLanguage = systemLanguage;
        Language = systemLanguage.Replace('_', '-');
    }

    public string Language { get; }

    private static List<string> Strings(nint array)
    {
        var list = new List<string>();
        if (array == 0)
        {
            return list;
        }

        var count = IosObjc.Ret<nuint>(array, IosObjc.Sel("count"));
        for (nuint i = 0; i < count && i < 5000; i++)
        {
            list.Add(IosObjc.ToManaged(IosObjc.Obj(array, IosObjc.Sel("objectAtIndex:"), i)));
        }

        return list;
    }

    public static IReadOnlyList<string> Languages()
    {
        var pool = IosObjc.objc_autoreleasePoolPush();
        try
        {
            return [.. Strings(IosObjc.Obj(IosObjc.Cls("UITextChecker"), IosObjc.Sel("availableLanguages"))).Select(l => l.Replace('_', '-')).Distinct().Order(StringComparer.Ordinal)];
        }
        finally
        {
            IosObjc.objc_autoreleasePoolPop(pool);
        }
    }

    public static ISpellBackend Open(string? requested)
    {
        var pool = IosObjc.objc_autoreleasePoolPush();
        try
        {
            var available = Strings(IosObjc.Obj(IosObjc.Cls("UITextChecker"), IosObjc.Sel("availableLanguages")));
            var wanted = new List<string>();
            if (requested is { Length: > 0 })
            {
                wanted.Add(Backends.NormalizeTag(requested));
            }
            else
            {
                wanted.Add(Backends.UserLanguage());
                wanted.Add("en-US");
            }

            foreach (var tag in wanted)
            {
                var hit = available.FirstOrDefault(a => a.Replace('_', '-').Equals(tag, StringComparison.OrdinalIgnoreCase))
                    ?? available.FirstOrDefault(a => a.Split('_', '-')[0].Equals(tag.Split('-')[0], StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    var checker = IosObjc.Obj(IosObjc.Obj(IosObjc.Cls("UITextChecker"), IosObjc.Sel("alloc")), IosObjc.Sel("init"));
                    return new IosSpellBackend(checker, hit);
                }
            }

            throw new SpellingUnavailableException(wanted[0], "iOS has no spelling dictionary for it (Settings, General, Keyboard)");
        }
        finally
        {
            IosObjc.objc_autoreleasePoolPop(pool);
        }
    }

    public Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken)
    {
        var found = new List<MisspelledRange>();
        var pool = IosObjc.objc_autoreleasePoolPush();
        try
        {
            var str = IosObjc.NSString(text);
            var language = IosObjc.NSString(_systemLanguage);
            var select = IosObjc.Sel("rangeOfMisspelledWordInString:range:startingAt:wrap:language:");
            var whole = new NSRange(0, (nuint)text.Length);
            nint start = 0;
            while (start < text.Length && found.Count < 100_000)
            {
                var r = IosObjc.Ret<NSRange, nint, NSRange, nint, byte, nint>(_checker, select, str, whole, start, 0, language);
                if (r.Location == s_notFound || r.Length == 0 || r.Location >= (nuint)text.Length)
                {
                    break;
                }

                var length = (int)Math.Min(r.Length, (nuint)text.Length - r.Location);
                found.Add(new MisspelledRange((int)r.Location, length));
                start = (nint)r.Location + length;
            }
        }
        finally
        {
            IosObjc.objc_autoreleasePoolPop(pool);
        }

        return Task.FromResult<IReadOnlyList<MisspelledRange>>(found);
    }

    public Task<IReadOnlyList<string>> SuggestAsync(string word, int max, CancellationToken cancellationToken)
    {
        var pool = IosObjc.objc_autoreleasePoolPush();
        try
        {
            var guesses = IosObjc.Obj(_checker, IosObjc.Sel("guessesForWordRange:inString:language:"), new NSRange(0, (nuint)word.Length), IosObjc.NSString(word), IosObjc.NSString(_systemLanguage));
            return Task.FromResult<IReadOnlyList<string>>([.. Strings(guesses).Take(max)]);
        }
        finally
        {
            IosObjc.objc_autoreleasePoolPop(pool);
        }
    }

    public void Dispose() => IosObjc.objc_release(_checker);
}
