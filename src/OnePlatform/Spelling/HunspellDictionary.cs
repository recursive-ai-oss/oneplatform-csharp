using System.Linq;
using System.Threading.Tasks;
using System.Globalization;
using System.Text;

namespace OnePlatform.Spelling;

/// <summary>
/// A spelling dictionary in the Hunspell file format, read from its documented layout (the hunspell(5) manual page): an affix file
/// (<c>.aff</c>) of settings and prefix/suffix rules, and a word file (<c>.dic</c>) of stems with flags. Implemented here from that format
/// description only. It checks single words and suggests corrections; it does not split text (see <see cref="WordBreaker"/>).
/// </summary>
internal sealed class HunspellDictionary
{
    private enum FlagMode { Char, Long, Num }

    private enum Casing { Lower, Init, All, Mixed }

    private sealed class Entry
    {
        public int[] Flags = [];
        public bool KeepCase, Forbidden, NeedAffix, OnlyInCompound, NoSuggest;
        public bool Has(int flag) => Array.IndexOf(Flags, flag) >= 0;
    }

    private readonly struct CondPart(bool any, bool negate, string set)
    {
        public readonly bool Any = any;
        public readonly bool Negate = negate;
        public readonly string Set = set;

        public bool Matches(char c) => Any || (Set.Contains(c) != Negate);
    }

    private sealed class Affix
    {
        public int Flag;
        public bool Prefix, Cross;
        public string Strip = "", Add = "";
        public int[] Cont = [];
        public CondPart[] Cond = [];

        // A suffix condition looks at the end of the stem the rule applies to, a prefix condition at its start.
        public bool CondMatches(string stem)
        {
            if (stem.Length < Cond.Length)
            {
                return false;
            }

            for (var i = 0; i < Cond.Length; i++)
            {
                var c = Prefix ? stem[i] : stem[stem.Length - Cond.Length + i];
                if (!Cond[i].Matches(c))
                {
                    return false;
                }
            }

            return true;
        }
    }

    // One element of a COMPOUNDRULE pattern: a flag with an optional '*' or '?'.
    private readonly record struct RuleItem(int Flag, char Quant);

    // The stems live in one flat table; stems with the same flags share one Entry.
    private StemTable _words = new(0);
    private readonly List<Entry> _entries = [];
    private Dictionary<string, int>? _entryIndex = [];
    private readonly Dictionary<string, int> _flagText = new(StringComparer.Ordinal);
    private readonly List<Affix> _prefixes = [];
    private readonly List<Affix> _suffixes = [];
    private readonly Dictionary<char, List<Affix>> _suffixByLast = [];
    private readonly Dictionary<char, List<Affix>> _prefixByFirst = [];
    private readonly List<Affix> _suffixAnyEnd = [];
    private readonly List<Affix> _prefixAnyStart = [];
    private readonly List<(string From, string To)> _iconv = [];
    private readonly List<(string From, string To)> _rep = [];
    private readonly List<RuleItem[]> _compoundRules = [];
    private readonly List<string> _aliases = [];
    private string _try = "";
    private readonly List<string> _keyRows = [];
    private readonly HashSet<char> _ignore = [];
    private FlagMode _flagMode = FlagMode.Char;
    private int _keepCase = -1, _noSuggest = -1, _forbidden = -1, _needAffix = -1, _onlyInCompound = -1;
    private int _compoundFlag = -1, _compoundBegin = -1, _compoundMiddle = -1, _compoundEnd = -1;
    private int _compoundMin = 3, _compoundWordMax = 8;
    private bool _breakHyphen = true;

    private HunspellDictionary()
    {
    }

    /// <summary>Reads a dictionary from its two files.</summary>
    /// <exception cref="IOException">A file cannot be read.</exception>
    /// <exception cref="InvalidDataException">The affix file names an encoding this runtime lacks, or is not an affix file.</exception>
    public static HunspellDictionary Load(string affixPath, string dictionaryPath)
    {
        var d = new HunspellDictionary();
        CheckSize(affixPath, 16 << 20);
        CheckSize(dictionaryPath, 128 << 20);
        var encoding = DetectEncoding(ReadHead(affixPath));

        // Both files are read line by line, so loading never holds a whole file (or its text) in memory.
        using (var aff = new StreamReader(affixPath, encoding, true))
        {
            d.ParseAffixes(aff);
        }

        using (var dic = new StreamReader(dictionaryPath, encoding, true))
        {
            d.ParseWords(dic);
        }

        d.IndexAffixes();
        return d;
    }

    /// <summary>Parses a dictionary from text already decoded, for tests and in-memory dictionaries.</summary>
    public static HunspellDictionary FromText(string affixes, string words)
    {
        var d = new HunspellDictionary();
        d.ParseAffixes(new StringReader(affixes));
        d.ParseWords(new StringReader(words));
        d.IndexAffixes();
        return d;
    }

    /// <summary>The number of stems.</summary>
    public int StemCount => _words.Count;

    private Entry? Lookup(ReadOnlySpan<char> word) => _words.Get(word) is var i and >= 0 ? _entries[i] : null;

    private static void CheckSize(string path, int max)
    {
        var length = new FileInfo(path).Length;
        if (length > max)
        {
            throw new InvalidDataException($"'{path}' is larger than {max} bytes; it is not a spelling dictionary.");
        }
    }

    // The SET line is within the first few kilobytes.
    private static byte[] ReadHead(string path)
    {
        using var f = File.OpenRead(path);
        var bytes = new byte[(int)Math.Min(f.Length, 4096)];
        f.ReadExactly(bytes);
        return bytes;
    }

    private static IEnumerable<string> Lines(TextReader reader)
    {
        var first = true;
        while (reader.ReadLine() is { } line)
        {
            if (first && line.Length > 0 && line[0] == '\uFEFF')
            {
                line = line[1..];
            }

            first = false;
            yield return line;
        }
    }

    // The SET line names the encoding of both files; it is ASCII, so it can be read before the rest is decoded.
    private static Encoding DetectEncoding(byte[] aff)
    {
        var head = Encoding.Latin1.GetString(aff);
        foreach (var raw in head.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("SET", StringComparison.Ordinal) || line.Length < 5 || !char.IsWhiteSpace(line[3]))
            {
                continue;
            }

            var name = line[3..].Trim();
            if (name.Equals("UTF-8", StringComparison.OrdinalIgnoreCase) || name.Equals("UTF8", StringComparison.OrdinalIgnoreCase))
            {
                return new UTF8Encoding(false);
            }

            if (name.StartsWith("ISO8859-", StringComparison.OrdinalIgnoreCase))
            {
                name = "iso-8859-" + name[8..];
            }

            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(name);
            }
            catch (ArgumentException e)
            {
                throw new InvalidDataException($"The dictionary uses the character set '{name}', which this system cannot decode.", e);
            }
        }

        return Encoding.Latin1; // the format's default
    }

    // ---- reading ----

    private static string[] Tokens(string line)
    {
        var hash = line.IndexOf('#');
        if (hash >= 0 && (hash == 0 || char.IsWhiteSpace(line[hash - 1])))
        {
            line = line[..hash];
        }

        return line.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
    }

    private int[] ParseFlags(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var list = new List<int>();
        switch (_flagMode)
        {
            case FlagMode.Long:
                for (var i = 0; i + 1 < text.Length; i += 2)
                {
                    list.Add((text[i] << 16) | text[i + 1]);
                }

                break;
            case FlagMode.Num:
                foreach (var part in text.Split(','))
                {
                    if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    {
                        list.Add(n);
                    }
                }

                break;
            default:
                foreach (var c in text)
                {
                    list.Add(c);
                }

                break;
        }

        list.Sort();
        return [.. list];
    }

    private int OneFlag(string text)
    {
        var f = ParseFlags(text);
        return f.Length == 0 ? -1 : f[0];
    }

    // With an AF table, a flag field of digits is an index into it.
    private string Resolve(string flags)
    {
        if (_aliases.Count > 0 && int.TryParse(flags, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i >= 1 && i <= _aliases.Count)
        {
            return _aliases[i - 1];
        }

        return flags;
    }

    private void ParseAffixes(TextReader text)
    {
        // FLAG and AF must be known before the rules that use them, and the format puts them early; one pass in file order suffices.
        var affixCount = new Dictionary<(bool, int), int>();
        var afCounted = false;
        foreach (var line in Lines(text))
        {
            var t = Tokens(line);
            if (t.Length == 0)
            {
                continue;
            }

            switch (t[0])
            {
                case "FLAG" when t.Length > 1:
                    _flagMode = t[1] switch
                    {
                        "long" => FlagMode.Long,
                        "num" => FlagMode.Num,
                        _ => FlagMode.Char,
                    };
                    break;
                case "TRY" when t.Length > 1:
                    _try = t[1];
                    break;
                case "KEY" when t.Length > 1:
                    _keyRows.AddRange(t[1].Split('|'));
                    break;
                case "IGNORE" when t.Length > 1:
                    foreach (var c in t[1])
                    {
                        _ignore.Add(c);
                    }

                    break;
                case "ICONV" when t.Length > 2:
                    _iconv.Add((t[1], t[2]));
                    break;
                case "REP" when t.Length > 2:
                    _rep.Add((t[1], t[2].Replace('_', ' ')));
                    break;
                case "AF" when t.Length > 1 && !afCounted:
                    afCounted = true; // the first AF line is the table's size
                    break;
                case "AF" when t.Length > 1:
                    _aliases.Add(t[1]);
                    break;
                case "BREAK" when t.Length > 1:
                    // "BREAK 0" turns breaking at hyphens off; other counts keep the default hyphen handling.
                    if (t[1] == "0")
                    {
                        _breakHyphen = false;
                    }

                    break;
                case "KEEPCASE" when t.Length > 1:
                    _keepCase = OneFlag(t[1]);
                    break;
                case "NOSUGGEST" when t.Length > 1:
                    _noSuggest = OneFlag(t[1]);
                    break;
                case "FORBIDDENWORD" when t.Length > 1:
                    _forbidden = OneFlag(t[1]);
                    break;
                case "NEEDAFFIX" or "PSEUDOROOT" when t.Length > 1:
                    _needAffix = OneFlag(t[1]);
                    break;
                case "ONLYINCOMPOUND" when t.Length > 1:
                    _onlyInCompound = OneFlag(t[1]);
                    break;
                case "COMPOUNDFLAG" when t.Length > 1:
                    _compoundFlag = OneFlag(t[1]);
                    break;
                case "COMPOUNDBEGIN" when t.Length > 1:
                    _compoundBegin = OneFlag(t[1]);
                    break;
                case "COMPOUNDMIDDLE" when t.Length > 1:
                    _compoundMiddle = OneFlag(t[1]);
                    break;
                case "COMPOUNDEND" when t.Length > 1:
                    _compoundEnd = OneFlag(t[1]);
                    break;
                case "COMPOUNDMIN" when t.Length > 1 && int.TryParse(t[1], out var min):
                    _compoundMin = Math.Max(1, min);
                    break;
                case "COMPOUNDWORDMAX" when t.Length > 1 && int.TryParse(t[1], out var max):
                    _compoundWordMax = Math.Clamp(max, 2, 12);
                    break;
                case "COMPOUNDRULE" when t.Length > 1 && !int.TryParse(t[1], out _):
                    ParseCompoundRule(t[1]);
                    break;
                case "PFX" or "SFX":
                    ParseAffixLine(t, affixCount);
                    break;
                default:
                    break;
            }
        }
    }

    private void ParseCompoundRule(string rule)
    {
        var items = new List<RuleItem>();
        if (_flagMode == FlagMode.Char)
        {
            foreach (var c in rule)
            {
                if (c is '*' or '?' && items.Count > 0)
                {
                    items[^1] = items[^1] with { Quant = c };
                }
                else if (c is not ('(' or ')'))
                {
                    items.Add(new RuleItem(c, '\0'));
                }
            }
        }
        else
        {
            // Long and numeric flags are written in parentheses: (aa)(bb)* .
            var i = 0;
            while (i < rule.Length)
            {
                if (rule[i] == '(')
                {
                    var close = rule.IndexOf(')', i);
                    if (close < 0)
                    {
                        break;
                    }

                    var f = OneFlag(rule[(i + 1)..close]);
                    i = close + 1;
                    var q = i < rule.Length && rule[i] is '*' or '?' ? rule[i++] : '\0';
                    items.Add(new RuleItem(f, q));
                }
                else
                {
                    i++;
                }
            }
        }

        if (items.Count > 0)
        {
            _compoundRules.Add([.. items]);
        }
    }

    private void ParseAffixLine(string[] t, Dictionary<(bool, int), int> headers)
    {
        var prefix = t[0] == "PFX";
        if (t.Length < 4)
        {
            return;
        }

        var flag = OneFlag(t[1]);
        if (flag < 0)
        {
            return;
        }

        // Header: "PFX A Y 3". Rule: "PFX A strip add condition [morphology]".
        if (t.Length == 4 && (t[2] == "Y" || t[2] == "N") && int.TryParse(t[3], out _))
        {
            headers[(prefix, flag)] = t[2] == "Y" ? 1 : 0;
            return;
        }

        var add = t[3];
        var cont = Array.Empty<int>();
        var slash = add.IndexOf('/');
        if (slash >= 0)
        {
            cont = ParseFlags(Resolve(add[(slash + 1)..]));
            add = add[..slash];
        }

        var a = new Affix
        {
            Flag = flag,
            Prefix = prefix,
            Cross = headers.TryGetValue((prefix, flag), out var y) && y == 1,
            Strip = t[2] == "0" ? "" : t[2],
            Add = add == "0" ? "" : add,
            Cont = cont,
            Cond = ParseCondition(t.Length > 4 ? t[4] : "."),
        };
        (prefix ? _prefixes : _suffixes).Add(a);
    }

    // The condition is the format's small pattern language: a literal, '.', [abc] and [^abc] per position.
    private static CondPart[] ParseCondition(string cond)
    {
        if (cond == ".")
        {
            return [];
        }

        var list = new List<CondPart>();
        for (var i = 0; i < cond.Length; i++)
        {
            var c = cond[i];
            if (c == '[')
            {
                var close = cond.IndexOf(']', i + 1);
                if (close < 0)
                {
                    break;
                }

                var body = cond[(i + 1)..close];
                var neg = body.StartsWith('^');
                list.Add(new CondPart(false, neg, neg ? body[1..] : body));
                i = close;
            }
            else if (c == '.')
            {
                list.Add(new CondPart(true, false, ""));
            }
            else
            {
                list.Add(new CondPart(false, false, c.ToString()));
            }
        }

        return [.. list];
    }

    private void ParseWords(TextReader text)
    {
        var flagLookup = _flagText.GetAlternateLookup<ReadOnlySpan<char>>();
        var first = true;
        foreach (var raw in Lines(text))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '\t' || line[0] == '#')
            {
                continue;
            }

            if (first)
            {
                first = false;
                var head = line.AsSpan().Trim();
                if (head.IndexOfAnyExceptInRange('0', '9') < 0)
                {
                    // The entry count sizes the table; a wild number is only a hint.
                    _words = new StemTable(int.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Min(n, 1 << 22) : 0);
                    continue; // the entry count
                }

                _words = new StemTable(0);
            }

            // Morphological fields follow a tab, or a space and a "xx:" tag; a space inside a stem is allowed otherwise.
            // The line is worked on as a span, so a stem that is already in its final form costs no further strings.
            var span = line.AsSpan();
            var cut = span.IndexOf('\t');
            if (cut >= 0)
            {
                span = span[..cut];
            }

            for (var i = 0; i + 3 < span.Length; i++)
            {
                if (span[i] == ' ' && char.IsLetter(span[i + 1]) && char.IsLetter(span[i + 2]) && span[i + 3] == ':')
                {
                    span = span[..i];
                    break;
                }
            }

            var slash = FindFlagSlash(span);
            var word = slash >= 0 ? span[..slash] : span;
            var flags = slash >= 0 ? span[(slash + 1)..].Trim() : default;
            if (word.Contains('\\'))
            {
                word = word.ToString().Replace("\\/", "/"); // an escaped slash inside a stem
            }

            word = word.Trim();
            if (word.Length == 0 || word.Length > StemTable.MaxStemLength)
            {
                continue;
            }

            string? aliased = null;
            if (_aliases.Count > 0 && int.TryParse(flags, NumberStyles.None, CultureInfo.InvariantCulture, out var alias) && alias >= 1 && alias <= _aliases.Count)
            {
                aliased = _aliases[alias - 1];
            }

            var known = aliased is null ? flagLookup.TryGetValue(flags, out var set) : _flagText.TryGetValue(aliased, out set);
            if (!known)
            {
                var resolved = aliased ?? flags.ToString();
                _flagText[resolved] = set = EntryIndex(ParseFlags(resolved));
            }

            var previous = _words.Add(word, set);
            if (previous >= 0)
            {
                _words.Replace(word, EntryIndex([.. _entries[previous].Flags.Union(_entries[set].Flags).Order()]));
            }
        }

        _words.Seal();
        _entryIndex = null;
        _flagText.Clear();
        _flagText.TrimExcess();
    }

    // Stems with the same flags share one entry; a dictionary has a few hundred distinct sets for tens of thousands of stems.
    private int EntryIndex(int[] flags)
    {
        var key = string.Join(',', flags);
        if (_entryIndex!.TryGetValue(key, out var i))
        {
            return i;
        }

        _entries.Add(Describe(flags));
        return _entryIndex[key] = _entries.Count - 1;
    }

    private static int FindFlagSlash(ReadOnlySpan<char> line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '/' && (i == 0 || line[i - 1] != '\\'))
            {
                return i;
            }
        }

        return -1;
    }

    private Entry Describe(int[] flags) => new()
    {
        Flags = flags,
        KeepCase = _keepCase >= 0 && Array.IndexOf(flags, _keepCase) >= 0,
        Forbidden = _forbidden >= 0 && Array.IndexOf(flags, _forbidden) >= 0,
        NeedAffix = _needAffix >= 0 && Array.IndexOf(flags, _needAffix) >= 0,
        OnlyInCompound = _onlyInCompound >= 0 && Array.IndexOf(flags, _onlyInCompound) >= 0,
        NoSuggest = _noSuggest >= 0 && Array.IndexOf(flags, _noSuggest) >= 0,
    };

    private void IndexAffixes()
    {
        foreach (var s in _suffixes)
        {
            if (s.Add.Length == 0)
            {
                _suffixAnyEnd.Add(s);
            }
            else
            {
                if (!_suffixByLast.TryGetValue(s.Add[^1], out var l))
                {
                    _suffixByLast[s.Add[^1]] = l = [];
                }

                l.Add(s);
            }
        }

        foreach (var p in _prefixes)
        {
            if (p.Add.Length == 0)
            {
                _prefixAnyStart.Add(p);
            }
            else
            {
                if (!_prefixByFirst.TryGetValue(p.Add[0], out var l))
                {
                    _prefixByFirst[p.Add[0]] = l = [];
                }

                l.Add(p);
            }
        }
    }

    // ---- checking ----

    /// <summary>Whether a single word is spelled correctly.</summary>
    public bool Check(string word) => Accepts(Normalize(word)) is not null;

    private string Normalize(string word)
    {
        if (_iconv.Count > 0)
        {
            var sb = new StringBuilder(word.Length);
            for (var i = 0; i < word.Length;)
            {
                var hit = false;
                foreach (var (from, to) in _iconv)
                {
                    if (from.Length > 0 && string.CompareOrdinal(word, i, from, 0, from.Length) == 0)
                    {
                        sb.Append(to);
                        i += from.Length;
                        hit = true;
                        break;
                    }
                }

                if (!hit)
                {
                    sb.Append(word[i++]);
                }
            }

            word = sb.ToString();
        }

        if (_ignore.Count > 0)
        {
            word = string.Concat(word.Where(c => !_ignore.Contains(c)));
        }

        return word;
    }

    private static readonly Entry s_composite = new();

    // The entry that makes the word valid, or null.
    private Entry? Accepts(string word)
    {
        if (word.Length == 0)
        {
            return s_composite;
        }

        var e = AcceptsWord(word);
        if (e is not null)
        {
            return e;
        }

        if (_breakHyphen && word.Contains('-'))
        {
            var parts = word.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && parts.All(p => AcceptsWord(p) is not null))
            {
                return s_composite;
            }
        }

        // An abbreviation entered with its full stop ("etc.") reaches here without it from a word breaker, and vice versa.
        if (word.Length > 1 && word[^1] == '.')
        {
            return AcceptsWord(word[..^1]);
        }

        return null;
    }

    private static Casing Classify(string w)
    {
        var upper = 0;
        var lower = 0;
        foreach (var c in w)
        {
            if (char.IsUpper(c))
            {
                upper++;
            }
            else if (char.IsLower(c))
            {
                lower++;
            }
        }

        if (upper == 0)
        {
            return Casing.Lower;
        }

        if (char.IsUpper(w[0]) && upper == 1)
        {
            return Casing.Init;
        }

        return lower == 0 && upper > 1 ? Casing.All : Casing.Mixed;
    }

    private static string InitCap(string lower) => lower.Length == 0 ? lower : char.ToUpperInvariant(lower[0]) + lower[1..];

    private Entry? AcceptsWord(string w)
    {
        var casing = Classify(w);
        if (Lookup(w) is { Forbidden: true })
        {
            return null;
        }

        // A forbidden lowercase word is forbidden in its capitalised and all-caps forms too.
        if (casing is Casing.Init or Casing.All && Lookup(w.ToLowerInvariant()) is { Forbidden: true })
        {
            return null;
        }

        var e = FindRoot(w, false);
        if (e is not null)
        {
            return e;
        }

        switch (casing)
        {
            case Casing.Init:
                e = FindRoot(w.ToLowerInvariant(), true);
                break;
            case Casing.All:
                var lower = w.ToLowerInvariant();
                e = FindRoot(lower, true) ?? FindRoot(InitCap(lower), true);
                break;
            default:
                break;
        }

        return e ?? (CheckCompound(w) ? s_composite : null);
    }

    private static bool Usable(Entry e, bool foldedCase) => !e.Forbidden && !e.OnlyInCompound && !(foldedCase && e.KeepCase);

    private Entry? FindRoot(string w, bool folded)
    {
        if (Lookup(w) is { } e && !e.NeedAffix && Usable(e, folded))
        {
            return e;
        }

        return StripAffixes(w, folded);
    }

    private Entry? Root(string stem, int flag, bool folded) =>
        Lookup(stem) is { } e && Usable(e, folded) && e.Has(flag) ? e : null;

    private IEnumerable<Affix> SuffixCandidates(string w)
    {
        foreach (var s in _suffixAnyEnd)
        {
            yield return s;
        }

        if (w.Length > 0 && _suffixByLast.TryGetValue(w[^1], out var l))
        {
            foreach (var s in l)
            {
                if (w.EndsWith(s.Add, StringComparison.Ordinal))
                {
                    yield return s;
                }
            }
        }
    }

    private IEnumerable<Affix> PrefixCandidates(string w)
    {
        foreach (var p in _prefixAnyStart)
        {
            yield return p;
        }

        if (w.Length > 0 && _prefixByFirst.TryGetValue(w[0], out var l))
        {
            foreach (var p in l)
            {
                if (w.StartsWith(p.Add, StringComparison.Ordinal))
                {
                    yield return p;
                }
            }
        }
    }

    // The stem a suffix rule would have produced this word from, or null when the rule does not apply.
    private static string? UnSuffix(string w, Affix s)
    {
        if (s.Add.Length > w.Length)
        {
            return null;
        }

        var stem = string.Concat(w.AsSpan(0, w.Length - s.Add.Length), s.Strip);
        return stem.Length > 0 && s.CondMatches(stem) ? stem : null;
    }

    private static string? UnPrefix(string w, Affix p)
    {
        if (p.Add.Length > w.Length)
        {
            return null;
        }

        var stem = string.Concat(p.Strip, w.AsSpan(p.Add.Length));
        return stem.Length > 0 && p.CondMatches(stem) ? stem : null;
    }

    private Entry? StripAffixes(string w, bool folded)
    {
        // Suffix alone, or a suffix that a second suffix (named in its continuation flags) was added to.
        foreach (var s in SuffixCandidates(w))
        {
            var stem = UnSuffix(w, s);
            if (stem is null)
            {
                continue;
            }

            if (Root(stem, s.Flag, folded) is { } e)
            {
                return e;
            }

            foreach (var s2 in SuffixCandidates(stem))
            {
                if (Array.IndexOf(s2.Cont, s.Flag) < 0)
                {
                    continue;
                }

                var stem2 = UnSuffix(stem, s2);
                if (stem2 is not null && Root(stem2, s2.Flag, folded) is { } e2)
                {
                    return e2;
                }
            }
        }

        foreach (var p in PrefixCandidates(w))
        {
            var stem = UnPrefix(w, p);
            if (stem is null)
            {
                continue;
            }

            if (Root(stem, p.Flag, folded) is { } e)
            {
                return e;
            }

            foreach (var p2 in PrefixCandidates(stem))
            {
                if (Array.IndexOf(p2.Cont, p.Flag) < 0)
                {
                    continue;
                }

                var stem2 = UnPrefix(stem, p2);
                if (stem2 is not null && Root(stem2, p2.Flag, folded) is { } e2)
                {
                    return e2;
                }
            }

            // Both: a prefix and a suffix on the same stem, when both rules allow combining.
            if (p.Cross)
            {
                foreach (var s in SuffixCandidates(stem))
                {
                    if (!s.Cross)
                    {
                        continue;
                    }

                    var stem2 = UnSuffix(stem, s);
                    if (stem2 is not null && Lookup(stem2) is { } e3 && Usable(e3, folded) && e3.Has(p.Flag) && e3.Has(s.Flag))
                    {
                        return e3;
                    }
                }
            }
        }

        return null;
    }

    // Compounds: parts that are stems carrying the compound flags, or a whole word matching a COMPOUNDRULE pattern.
    private bool CheckCompound(string w)
    {
        if (_compoundFlag < 0 && _compoundBegin < 0 && _compoundRules.Count == 0)
        {
            return false;
        }

        if (w.Length < _compoundMin * 2)
        {
            return false;
        }

        return SplitCompound(w, 0, 0, null);
    }

    private bool SplitCompound(string w, int pos, int parts, List<Entry>? chosen)
    {
        chosen ??= [];
        if (parts >= _compoundWordMax)
        {
            return false;
        }

        for (var end = pos + _compoundMin; end <= w.Length; end++)
        {
            var last = end == w.Length;
            if (!last && w.Length - end < _compoundMin)
            {
                continue;
            }

            var part = w[pos..end];
            if (Lookup(part) is not { Forbidden: false } e)
            {
                continue;
            }

            var okFlag = (parts == 0 ? (Has(e, _compoundBegin) || Has(e, _compoundFlag)) : last ? (Has(e, _compoundEnd) || Has(e, _compoundFlag)) : (Has(e, _compoundMiddle) || Has(e, _compoundFlag)));
            chosen.Add(e);
            if (last)
            {
                if ((parts > 0 && okFlag) || MatchesAnyRule(chosen))
                {
                    chosen.RemoveAt(chosen.Count - 1);
                    return parts > 0;
                }
            }
            else if ((okFlag || _compoundRules.Count > 0) && SplitCompound(w, end, parts + 1, chosen))
            {
                chosen.RemoveAt(chosen.Count - 1);
                return true;
            }

            chosen.RemoveAt(chosen.Count - 1);
        }

        return false;
    }

    private static bool Has(Entry e, int flag) => flag >= 0 && e.Has(flag);

    private bool MatchesAnyRule(List<Entry> parts)
    {
        if (parts.Count < 2)
        {
            return false;
        }

        foreach (var rule in _compoundRules)
        {
            if (MatchRule(rule, 0, parts, 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchRule(RuleItem[] rule, int ri, List<Entry> parts, int pi)
    {
        if (ri == rule.Length)
        {
            return pi == parts.Count;
        }

        var item = rule[ri];
        var hit = pi < parts.Count && parts[pi].Has(item.Flag);
        switch (item.Quant)
        {
            case '*':
                return (hit && MatchRule(rule, ri, parts, pi + 1)) || MatchRule(rule, ri + 1, parts, pi);
            case '?':
                return (hit && MatchRule(rule, ri + 1, parts, pi + 1)) || MatchRule(rule, ri + 1, parts, pi);
            default:
                return hit && MatchRule(rule, ri + 1, parts, pi + 1);
        }
    }

    // ---- suggestions ----

    /// <summary>Corrections for a misspelled word, best first.</summary>
    /// <param name="word">The word as typed.</param>
    /// <param name="max">The most to return.</param>
    public IReadOnlyList<string> Suggest(string word, int max)
    {
        if (word.Length == 0 || word.Length > 64 || max <= 0)
        {
            return [];
        }

        var typed = Normalize(word);
        var casing = Classify(typed);
        var baseForm = casing is Casing.Init or Casing.All ? typed.ToLowerInvariant() : typed;
        var typedLower = typed.ToLowerInvariant();
        var found = new List<(string Text, int Score)>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { word };

        string Recase(string s) => casing switch
        {
            Casing.All when typed.Length > 1 => s.ToUpperInvariant(),
            Casing.Init or Casing.All => InitCap(s),
            _ => s,
        };

        bool Offer(string candidate, int bias = 0)
        {
            // Two-word candidates (from "a_lot" style replacements and splits) hold only valid words.
            var shown = Recase(candidate);
            if (!seen.Add(shown) || AddsPunctuation(typedLower, shown))
            {
                return false;
            }

            foreach (var part in shown.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var e = Accepts(part);
                if (e is null || e.NoSuggest)
                {
                    return false;
                }
            }

            found.Add((shown, Score(typedLower, shown.ToLowerInvariant()) + bias));
            return true;
        }

        // Candidates are gathered in the order the slips are most common, a few more than wanted, then ranked by how little they change.
        var gather = Math.Max(max * 4, 16);
        bool Full() => found.Count >= gather;

        // Case: "paris" for "Paris", "NASA" typed as "nasa".
        if (casing == Casing.Lower)
        {
            Offer(InitCap(typed));
            Offer(typed.ToUpperInvariant());
        }

        foreach (var (from, to) in _rep)
        {
            if (Full())
            {
                break;
            }

            var anchoredStart = from.StartsWith('^');
            var anchoredEnd = from.EndsWith('$');
            var core = from.Trim('^', '$');
            if (core.Length == 0)
            {
                continue;
            }

            for (var at = baseForm.IndexOf(core, StringComparison.Ordinal); at >= 0; at = baseForm.IndexOf(core, at + 1, StringComparison.Ordinal))
            {
                if ((anchoredStart && at != 0) || (anchoredEnd && at + core.Length != baseForm.Length))
                {
                    continue;
                }

                Offer(string.Concat(baseForm.AsSpan(0, at), to, baseForm.AsSpan(at + core.Length)), -3); // a listed replacement is a likelier slip than a blind edit
            }
        }

        // One edit away, in the order people most often make the slip.
        var chars = baseForm;
        for (var i = 0; i + 1 < chars.Length && !Full(); i++)
        {
            if (chars[i] != chars[i + 1])
            {
                Offer(string.Concat(chars.AsSpan(0, i), chars[i + 1].ToString(), chars[i].ToString(), chars.AsSpan(i + 2)));
            }
        }

        for (var i = 0; i < chars.Length && !Full(); i++)
        {
            foreach (var near in Neighbours(chars[i]))
            {
                Offer(chars[..i] + near + chars[(i + 1)..]);
            }
        }

        for (var i = 0; i < chars.Length && !Full(); i++)
        {
            Offer(chars.Remove(i, 1));
        }

        foreach (var c in _try)
        {
            for (var i = 0; i <= chars.Length && !Full(); i++)
            {
                Offer(chars.Insert(i, c.ToString()));
            }
        }

        foreach (var c in _try)
        {
            for (var i = 0; i < chars.Length && !Full(); i++)
            {
                if (chars[i] != c)
                {
                    Offer(chars[..i] + c + chars[(i + 1)..]);
                }
            }
        }

        for (var i = 1; i < chars.Length && !Full(); i++)
        {
            // A split ranks after the one-edit corrections, and both halves must be more than a stray letter.
            if (i >= 2 && chars.Length - i >= 2 && Accepts(chars[..i]) is { NoSuggest: false } && Accepts(chars[i..]) is { NoSuggest: false })
            {
                Offer(chars[..i] + " " + chars[i..], 6);
            }
        }

        if (found.Count < max)
        {
            foreach (var stem in NearStems(chars, max - found.Count))
            {
                Offer(stem);
            }
        }

        return [.. found.Select((f, i) => (f.Text, f.Score, Index: i)).OrderBy(f => f.Score).ThenBy(f => f.Index).Take(max).Select(f => f.Text)];
    }

    // Hyphens and full stops are not typed by mistake into the middle of a word, and the hyphen rule would accept most of them.
    private static bool AddsPunctuation(string typedLower, string candidate)
    {
        foreach (var c in candidate)
        {
            if (!char.IsLetter(c) && c is not (' ' or '\'') && !typedLower.Contains(c))
            {
                return true;
            }
        }

        return false;
    }

    // Lower is better: edit distance first, then a changed first letter (rare in a slip) and one-letter doublings (common).
    private static int Score(string typedLower, string candidateLower)
    {
        var score = Distance(typedLower, candidateLower, 3) * 10;
        if (typedLower.Length == 0 || candidateLower.Length == 0 || typedLower[0] != candidateLower[0])
        {
            score += 4;
        }

        if (Math.Abs(typedLower.Length - candidateLower.Length) == 1 && DoubledPairs(candidateLower) != DoubledPairs(typedLower))
        {
            score -= 2;
        }

        return score;
    }

    private static int DoubledPairs(string s)
    {
        var n = 0;
        for (var i = 1; i < s.Length; i++)
        {
            if (s[i] == s[i - 1])
            {
                n++;
            }
        }

        return n;
    }

    private IEnumerable<char> Neighbours(char c)
    {
        var lower = char.ToLowerInvariant(c);
        foreach (var row in _keyRows)
        {
            var i = row.IndexOf(lower);
            if (i < 0)
            {
                continue;
            }

            if (i > 0)
            {
                yield return row[i - 1];
            }

            if (i + 1 < row.Length)
            {
                yield return row[i + 1];
            }
        }
    }

    // Stems within two edits (one for short words) by Damerau-Levenshtein distance, nearest first. Case is ignored in the comparison.
    // The stems are walked in the order they were added and decoded into one reused buffer; only the near ones become strings.
    private List<string> NearStems(string word, int wanted)
    {
        var limit = word.Length <= 4 ? 1 : 2;
        var found = new List<(string Stem, int Dist, int Prefix)>();
        Span<char> buffer = stackalloc char[StemTable.MaxStemLength];
        for (var i = 0; i < _words.Count; i++)
        {
            var length = _words.LengthAt(i);
            if (length < 255 && Math.Abs(length - word.Length) > limit)
            {
                continue;
            }

            var e = _entries[_words.FlagSetAt(i)];
            if (e.NoSuggest || e.Forbidden || e.OnlyInCompound)
            {
                continue;
            }

            var stem = buffer[.._words.CopyTo(i, buffer)];
            if (Math.Abs(stem.Length - word.Length) > limit)
            {
                continue;
            }

            var d = Distance(word, stem, limit);
            if (d <= limit)
            {
                var p = 0;
                while (p < word.Length && p < stem.Length && char.ToLowerInvariant(stem[p]) == word[p])
                {
                    p++;
                }

                found.Add((stem.ToString(), d, p));
            }
        }

        return [.. found.OrderBy(f => f.Dist).ThenByDescending(f => f.Prefix).ThenBy(f => Math.Abs(f.Stem.Length - word.Length)).Select(f => f.Stem).Take(Math.Max(wanted, 1) * 3)];
    }

    // Optimal string alignment distance with an early exit once every cell exceeds the limit.
    private static int Distance(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int limit)
    {
        var prev2 = new int[b.Length + 1];
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            var rowMin = cur[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                var v = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == char.ToLowerInvariant(b[j - 2]) && a[i - 2] == char.ToLowerInvariant(b[j - 1]))
                {
                    v = Math.Min(v, prev2[j - 2] + 1);
                }

                cur[j] = v;
                rowMin = Math.Min(rowMin, v);
            }

            if (rowMin > limit)
            {
                return limit + 1;
            }

            (prev2, prev, cur) = (prev, cur, prev2);
        }

        return prev[b.Length];
    }
}
