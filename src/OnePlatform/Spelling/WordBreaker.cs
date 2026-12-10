using System.Linq;
using System.Threading.Tasks;
using System.Globalization;

namespace OnePlatform.Spelling;

/// <summary>
/// Splits text into the words a spell checker looks at, after Unicode Standard Annex #29 (word boundaries): runs of letters and marks, joined
/// across an apostrophe or a full stop between letters; hyphens between letters join too, so a hyphenated word is checked as one and its
/// parts by the dictionary. Tokens with digits or underscores, web addresses and e-mail addresses are not words to check.
/// </summary>
internal static class WordBreaker
{
    private const int MaxWordLength = 64;

    /// <summary>The words of <paramref name="text"/> as (start, length) in UTF-16 units.</summary>
    public static List<(int Start, int Length)> Words(string text)
    {
        var words = new List<(int, int)>();
        var i = 0;
        while (i < text.Length)
        {
            // A whitespace-delimited chunk that is an address is skipped whole.
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var chunkEnd = i;
            while (chunkEnd < text.Length && !char.IsWhiteSpace(text[chunkEnd]))
            {
                chunkEnd++;
            }

            var chunk = text.AsSpan(i, chunkEnd - i);
            if (IsAddress(chunk))
            {
                i = chunkEnd;
                continue;
            }

            ScanChunk(text, i, chunkEnd, words);
            i = chunkEnd;
        }

        return words;
    }

    private static bool IsAddress(ReadOnlySpan<char> chunk) =>
        chunk.Contains("://", StringComparison.Ordinal) || chunk.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || chunk.IndexOf('@') > 0;

    private static bool IsWordChar(string t, int i)
    {
        var cat = CharUnicodeInfo.GetUnicodeCategory(t, i);
        return cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;
    }

    private static bool IsLetterAt(string t, int end, int i) => i >= 0 && i < end && IsWordChar(t, i);

    private static bool IsJoiner(char c) => c is '\'' or '’' or '.' or '-' or '\u2010';

    private static void ScanChunk(string t, int start, int end, List<(int, int)> words)
    {
        var i = start;
        while (i < end)
        {
            if (!IsWordChar(t, i))
            {
                // A digit or underscore glued to letters spoils the token; skip over the whole alphanumeric run.
                if (char.IsDigit(t[i]) || t[i] == '_')
                {
                    while (i < end && (char.IsLetterOrDigit(t[i]) || t[i] == '_' || IsWordChar(t, i)))
                    {
                        i++;
                    }
                }
                else
                {
                    i++;
                }

                continue;
            }

            var wordStart = i;
            var tainted = false;
            if (i > start && (char.IsDigit(t[i - 1]) || t[i - 1] == '_'))
            {
                tainted = true;
            }

            while (i < end)
            {
                if (IsWordChar(t, i))
                {
                    i += char.IsHighSurrogate(t[i]) && i + 1 < end ? 2 : 1;
                }
                else if (char.IsDigit(t[i]) || t[i] == '_')
                {
                    tainted = true;
                    i++;
                }
                else if (IsJoiner(t[i]) && i + 1 < end && IsLetterAt(t, end, i + 1) && i > wordStart)
                {
                    i++;
                }
                else
                {
                    break;
                }
            }

            var length = i - wordStart;
            if (!tainted && length <= MaxWordLength)
            {
                words.Add((wordStart, length));
            }
        }
    }
}
