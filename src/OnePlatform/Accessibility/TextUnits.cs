using System.Globalization;

namespace OnePlatform.Accessibility;

/// <summary>A unit of text a screen reader moves by (UI Automation's TextUnit values).</summary>
internal enum TextUnit
{
    Character = 0,
    Format = 1,
    Word = 2,
    Line = 3,
    Paragraph = 4,
    Page = 5,
    Document = 6,
}

/// <summary>
/// Where the units of a text begin, and the moves of a text range built on them, as UI Automation's text range provider defines them. Free of COM, so it is tested
/// anywhere. A character is a text element (a letter with its combining marks, a surrogate pair), a word is a run of letters and digits, or a run of
/// other marks, with the spaces after it, a line and a paragraph end at a line feed, since the platform is not told where the app wraps, and
/// the other units are the whole text. A range is two UTF-16 indexes, <c>start</c> up to <c>end</c>, and an empty range is a caret.
/// </summary>
internal static class TextUnits
{
    /// <summary>The first boundary after <paramref name="index"/>, or the end of the text when there is none; <paramref name="index"/> at the end stays there.</summary>
    public static int Next(string text, int index, TextUnit unit)
    {
        index = Math.Clamp(index, 0, text.Length);
        if (index >= text.Length)
        {
            return text.Length;
        }

        switch (unit)
        {
            case TextUnit.Character:
                return index + StringInfo.GetNextTextElementLength(text, index);
            case TextUnit.Word:
                for (var i = index + 1; i < text.Length; i++)
                {
                    if (IsWordStart(text, i))
                    {
                        return i;
                    }
                }

                return text.Length;
            case TextUnit.Line or TextUnit.Paragraph:
                var lf = text.IndexOf('\n', index);
                return lf < 0 ? text.Length : lf + 1;
            default:
                return text.Length;
        }
    }

    /// <summary>The last boundary before <paramref name="index"/>, or 0.</summary>
    public static int Previous(string text, int index, TextUnit unit)
    {
        index = Math.Clamp(index, 0, text.Length);
        if (index <= 0)
        {
            return 0;
        }

        switch (unit)
        {
            case TextUnit.Character:
                var start = Math.Max(0, index - 1);
                // Back up over a low surrogate and combining marks to the start of the element the previous character belongs to.
                while (start > 0 && (char.IsLowSurrogate(text[start]) || CharUnicodeInfo.GetUnicodeCategory(text, start) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark))
                {
                    start--;
                }

                return start;
            case TextUnit.Word:
                for (var i = index - 1; i > 0; i--)
                {
                    if (IsWordStart(text, i))
                    {
                        return i;
                    }
                }

                return 0;
            case TextUnit.Line or TextUnit.Paragraph:
                var lf = index >= 2 ? text.LastIndexOf('\n', index - 2) : -1;
                return lf + 1;
            default:
                return 0;
        }
    }

    /// <summary>The start of the unit that contains <paramref name="index"/>: the index itself when it is a boundary.</summary>
    public static int StartOf(string text, int index, TextUnit unit)
    {
        index = Math.Clamp(index, 0, text.Length);
        if (index >= text.Length)
        {
            return text.Length;
        }

        return Previous(text, index + 1, unit);
    }

    /// <summary>The range of the unit that contains <paramref name="index"/> (empty at the end of the text).</summary>
    public static (int Start, int End) Enclosing(string text, int index, TextUnit unit)
    {
        var start = StartOf(text, index, unit);
        return (start, Next(text, start, unit));
    }

    /// <summary>Moves a range as a whole by units: it becomes one unit, <paramref name="count"/> units away. Returns the units it moved, fewer than asked at either end of the text.</summary>
    public static int Move(string text, ref int start, ref int end, TextUnit unit, int count)
    {
        var (s, e) = Enclosing(text, start, unit);
        var moved = 0;
        for (; moved < count && e < text.Length; moved++)
        {
            s = e;
            e = Next(text, s, unit);
        }

        for (; moved > count && s > 0; moved--)
        {
            e = s;
            s = Previous(text, s, unit);
        }

        start = s;
        end = e;
        return moved;
    }

    /// <summary>
    /// Moves one end of a range by units. When the moved end passes the other, the other follows it and the range is empty. Returns the units moved.
    /// </summary>
    public static int MoveEndpoint(string text, ref int start, ref int end, bool moveEnd, TextUnit unit, int count)
    {
        var position = moveEnd ? end : start;
        var moved = 0;
        for (; moved < count && position < text.Length; moved++)
        {
            position = Next(text, position, unit);
        }

        for (; moved > count && position > 0; moved--)
        {
            position = Previous(text, position, unit);
        }

        if (moveEnd)
        {
            end = position;
            start = Math.Min(start, end);
        }
        else
        {
            start = position;
            end = Math.Max(start, end);
        }

        return moved;
    }

    private enum Class
    {
        Space,
        Word,
        Mark,
        LineFeed,
    }

    private static Class ClassOf(char c) =>
        c == '\n' ? Class.LineFeed : char.IsWhiteSpace(c) ? Class.Space : char.IsLetterOrDigit(c) || c == '_' ? Class.Word : Class.Mark;

    // A word starts where a run of letters, digits or marks starts after a space or another kind of run, and either side of a line feed.
    private static bool IsWordStart(string text, int i)
    {
        var here = ClassOf(text[i]);
        var before = ClassOf(text[i - 1]);
        return here == Class.LineFeed || before == Class.LineFeed || (here != Class.Space && here != before);
    }
}
