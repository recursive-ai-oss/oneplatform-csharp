# Spell checking

`OnePlatform.Spelling.SpellChecker` puts each system's spell checker behind one API: check a run of text and get the misspelled ranges, ask for suggestions for one word, keep the app's own word list, choose the language.

```csharp
using OnePlatform.Spelling;

using var checker = SpellChecker.Create(new SpellCheckerOptions { Language = "en-US" });   // null: the user's language, then en-US
var ranges = await checker.CheckAsync("The quick brown fox recieve the mail.");           // [(26, 7)]
var words = await checker.SuggestAsync("recieve");                                        // ["receive", ...]
checker.AddWord("OnePlatform");       // saved in the app's personal list; DictionaryChanged fires, re-check what you hold
checker.IgnoreWord("teh");            // this checker only
```

`CheckAsync` splits the run into words itself, so a caller hands over whole paragraphs and draws what comes back. Ranges are UTF-16 offsets into the string that was checked. A malformed answer from a system checker (an offset outside the text) is dropped.

| System | Checker | Languages |
|---|---|---|
| Windows 8+ | Spell Checking API (`ISpellCheckerFactory`, `ISpellChecker`) through its COM vtables, on one worker thread in the multithreaded apartment | the ones Windows has installed, `AvailableLanguages()` |
| macOS | `NSSpellChecker`, on the calling thread (use the main thread) | `availableLanguages` |
| iOS | `UITextChecker`, on the calling thread (use the main thread) | `availableLanguages` |
| Android | the text services' spell checker session, through the package's activity class (`opSpell` in `OnePlatformActivity`); the answer arrives on the app thread, with a 10 s limit | the user's spell checker settings, or a language tag |
| Linux | none exists, so our own reader of Hunspell-format dictionaries the system already has installed | every `<tag>.aff` + `<tag>.dic` pair in `/usr/share/hunspell`, `/usr/share/myspell`, `/usr/local/share/hunspell` and the `hunspell` folder of each XDG data directory (or `SpellCheckerOptions.DictionaryFolders`; setting it makes every system use this reader, so an app can ship its own dictionaries) |
| Browser | none: the page's own checker is used | – |

## Failure

`SpellChecker.Create` throws `SpellingUnavailableException` (a `ShellUnavailableException`) with the `Language` asked for and a `Reason`; on Linux with no dictionary the message reads `no dictionary for de-DE (install a Hunspell dictionary such as the hunspell-de package; ...)`. `SpellChecker.IsAvailable` answers the same question without throwing.

## Personal word list

`personal-words.txt` (one word per line, UTF-8) in `SpellCheckerOptions.PersonalWordsFolder`, by default `<local application data>/<entry assembly>/spelling`. It applies to every language and every backend, and the system's own learned-word lists are never written (they are shared with other programs). An all-lowercase entry also covers `Word` and `WORD`; an entry with capitals covers itself and its all-caps form. Saving writes a temporary file and moves it over the list. The file is read with a 4 MB and 100 000 word limit.

## The Hunspell reader

Written from the documented file format (the hunspell(5) manual page). Supported: `SET` (UTF-8 and the legacy character sets the runtime can decode), `FLAG` char/long/num/UTF-8, `AF` aliases, `PFX`/`SFX` with strip, add, the condition pattern language (`.`, `[abc]`, `[^abc]`), cross products and continuation flags (a suffix on a suffix, a prefix on a prefix), `KEEPCASE`, `FORBIDDENWORD`, `NEEDAFFIX`, `ONLYINCOMPOUND`, `NOSUGGEST`, `ICONV`, `IGNORE`, `REP`, `KEY`, `TRY`, `BREAK 0`, hyphenated words checked part by part, and compounds by `COMPOUNDFLAG`/`BEGIN`/`MIDDLE`/`END`/`MIN`/`WORDMAX` and `COMPOUNDRULE` patterns. Not supported: `MAP`, `PHONE`, n-gram suggestion settings, `CHECKCOMPOUND*` rules, `CIRCUMFIX`, morphological analysis; a `.dic` over 128 MB or an `.aff` over 16 MB is refused as not a dictionary.

A loaded dictionary is kept in flat arrays (the stems as UTF-8 in one block, one hash table), about 2.5 MB of managed memory for en-US, and checkers over the same files share one copy. The files are read line by line.

Capitalisation follows the format: a lowercase entry matches its capitalised and all-caps forms; a capitalised entry (`Paris`) matches only itself and its all-caps form; a mixed-case entry or `KEEPCASE` matches only itself. Locale-specific case mapping (Turkish dotted I) is not applied.

Suggestions come from, in this order of preference after ranking by edit distance: capitalisation fixes, the `REP` table, a swapped pair, a neighbouring key (`KEY`), a missing, extra or wrong letter (`TRY`), a split into two words, and stems within two edits. Candidates that would add a hyphen or full stop are dropped, since the hyphen rule would accept most of them.

## Words

The built-in word breaker follows Unicode word boundaries (UAX #29): letters and marks, joined across an apostrophe, a full stop or a hyphen between letters. Tokens with digits or underscores, web addresses and e-mail addresses are skipped, as are words longer than 64 units. The system checkers on Windows, macOS, iOS and Android do their own segmentation.
