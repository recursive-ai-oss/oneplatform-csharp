using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using OnePlatform.Cocoa;

namespace OnePlatform.Spelling;

/// <summary>An <c>NSRange</c>: two <c>NSUInteger</c>s, passed and returned by value.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NSRange(nuint location, nuint length)
{
    public nuint Location = location;
    public nuint Length = length;
}

/// <summary>
/// <c>NSSpellChecker</c> (Apple's AppKit reference): the shared checker is asked to find the next misspelled range of a string in a given
/// language, and for guesses for a range. It is used on the calling thread, which should be the application's main thread, as AppKit asks.
/// </summary>
internal sealed class MacSpellBackend : ISpellBackend
{
    private static readonly nuint s_notFound = (nuint)nint.MaxValue; // NSNotFound is NSIntegerMax

    private readonly string _systemLanguage;
    private readonly nint _tag;
    private int _disposed;

    private MacSpellBackend(string systemLanguage)
    {
        _systemLanguage = systemLanguage;
        Language = systemLanguage.Replace('_', '-');
        using var pool = new Pool();
        _tag = NewTag();
    }

    public string Language { get; }

    // The class lives in AppKit, which a program that opened no window may not have loaded yet.
    // userPreferredLanguages is an instance property of the shared checker; sent to the class it raises an unrecognized-selector exception.
    private static nint Checker()
    {
        if (ObjC.Class("NSSpellChecker") == 0)
        {
            ObjC.LoadFrameworks();
        }

        return ObjC.Send(ObjC.Class("NSSpellChecker"), "sharedSpellChecker");
    }

    private static nint NewTag() => Msg.Ret<nint>(ObjC.Class("NSSpellChecker"), ObjC.Sel("uniqueSpellDocumentTag"));

    private static List<string> Strings(nint array)
    {
        var list = new List<string>();
        if (array == 0)
        {
            return list;
        }

        var count = Msg.Ret<nuint>(array, ObjC.Sel("count"));
        for (nuint i = 0; i < count && i < 5000; i++)
        {
            list.Add(ObjC.ToManaged(Msg.Obj(array, ObjC.Sel("objectAtIndex:"), i)));
        }

        return list;
    }

    public static IReadOnlyList<string> Languages()
    {
        using var pool = new Pool();
        var checker = Checker();
        return checker == 0 ? [] : [.. Strings(ObjC.Send(checker, "availableLanguages")).Select(l => l.Replace('_', '-')).Distinct().Order(StringComparer.Ordinal)];
    }

    public static ISpellBackend Open(string? requested)
    {
        using var pool = new Pool();
        if (Checker() == 0)
        {
            throw new SpellingUnavailableException(requested ?? Backends.UserLanguage(), "AppKit did not provide the spell checker");
        }

        var available = Strings(ObjC.Send(Checker(), "availableLanguages"));
        var wanted = new List<string>();
        if (requested is { Length: > 0 })
        {
            wanted.Add(Backends.NormalizeTag(requested));
        }
        else
        {
            wanted.AddRange(Strings(ObjC.Send(Checker(), "userPreferredLanguages")).Select(l => l.Replace('_', '-')));
            wanted.Add("en-US");
        }

        foreach (var tag in wanted)
        {
            var hit = available.FirstOrDefault(a => a.Replace('_', '-').Equals(tag, StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(a => a.Split('_', '-')[0].Equals(tag.Split('-')[0], StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                return new MacSpellBackend(hit);
            }
        }

        throw new SpellingUnavailableException(wanted[0], "macOS has no spelling dictionary for it (System Settings, Keyboard, Text Input, Spelling)");
    }

    public Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken)
    {
        try
        {
            return Task.FromResult<IReadOnlyList<MisspelledRange>>(CheckNow(text));
        }
        catch (Exception e)
        {
            return Task.FromException<IReadOnlyList<MisspelledRange>>(e);
        }
    }

    private List<MisspelledRange> CheckNow(string text)
    {
        var found = new List<MisspelledRange>();
        using var pool = new Pool();
        var checker = Checker();
        var str = ObjC.NSString(text);
        var language = ObjC.NSString(_systemLanguage);
        var select = ObjC.Sel("checkSpellingOfString:startingAt:language:wrap:inSpellDocumentWithTag:wordCount:");
        nint start = 0;
        while (start < text.Length && found.Count < 100_000)
        {
            var r = Msg.Ret<NSRange, nint, nint, nint, byte, nint, nint>(checker, select, str, start, language, 0, _tag, 0);
            if (r.Location == s_notFound || r.Length == 0 || r.Location >= (nuint)text.Length)
            {
                break;
            }

            var length = (int)Math.Min(r.Length, (nuint)text.Length - r.Location);
            found.Add(new MisspelledRange((int)r.Location, length));
            start = (nint)r.Location + length;
        }

        return found;
    }

    public Task<IReadOnlyList<string>> SuggestAsync(string word, int max, CancellationToken cancellationToken)
    {
        using var pool = new Pool();
        var guesses = Msg.Obj(Checker(), ObjC.Sel("guessesForWordRange:inString:language:inSpellDocumentWithTag:"),
            new NSRange(0, (nuint)word.Length), ObjC.NSString(word), ObjC.NSString(_systemLanguage), _tag);
        return Task.FromResult<IReadOnlyList<string>>([.. Strings(guesses).Take(max)]);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            using var pool = new Pool();
            Msg.Void(Checker(), ObjC.Sel("closeSpellDocumentWithTag:"), _tag);
        }
    }
}
