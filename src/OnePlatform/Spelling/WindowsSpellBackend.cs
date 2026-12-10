using System.Linq;
using OnePlatform.Shell;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OnePlatform.Spelling;

/// <summary>
/// Windows' Spell Checking API (Microsoft Learn, "Spell Checking API": <c>ISpellCheckerFactory</c>, <c>ISpellChecker</c>,
/// <c>IEnumSpellingError</c>, <c>ISpellingError</c>), reached through the COM vtables directly. Every call runs on one worker thread that
/// joined the multithreaded apartment, so callers on any thread are served without COM threading concerns of their own.
/// </summary>
internal static unsafe class WindowsSpellBackendNative
{
    internal const uint CoinitMultithreaded = 0x0;
    internal const uint ClsctxInprocServer = 0x1;
    internal static readonly Guid ClsidFactory = new("7AB36653-1796-484B-BDFA-E74F1DB7C1DC");
    internal static readonly Guid IidFactory = new("8E018A9D-2415-4677-BF08-794EA61F94BB");

    // IUnknown is slots 0 to 2 on every interface below.
    internal static uint Release(nint o) => o == 0 ? 0 : ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)o)[2])(o);

    internal static nint Slot(nint o, int index) => (*(nint**)o)[index];

    /// <summary>Reads and frees a COM-allocated UTF-16 string.</summary>
    internal static string TakeString(nint p)
    {
        if (p == 0)
        {
            return "";
        }

        var s = Marshal.PtrToStringUni(p) ?? "";
        ShellNative.CoTaskMemFree(p);
        return s;
    }

    /// <summary>Drains an <c>IEnumString</c> (Next is slot 3), up to a limit, and releases it.</summary>
    internal static List<string> DrainStrings(nint enumerator, int limit)
    {
        var list = new List<string>();
        if (enumerator == 0)
        {
            return list;
        }

        try
        {
            while (list.Count < limit)
            {
                nint item = 0;
                uint fetched = 0;
                // S_OK with one item, S_FALSE at the end.
                var hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)Slot(enumerator, 3))(enumerator, 1, &item, &fetched);
                if (hr != 0 || fetched != 1)
                {
                    break;
                }

                list.Add(TakeString(item));
            }
        }
        finally
        {
            Release(enumerator);
        }

        return list;
    }
}

internal sealed unsafe class WindowsSpellBackend : ISpellBackend
{
    private static readonly Guid s_iidChecker = new("B6FD0B71-E2BC-4653-8D05-F197E412770B");

    private readonly BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private nint _factory;
    private nint _checker;

    private WindowsSpellBackend(string language)
    {
        Language = language;
        _thread = new Thread(Loop) { IsBackground = true, Name = "OnePlatform spell checker" };
        _thread.Start();
    }

    public string Language { get; private set; }

    private void Loop()
    {
        _ = ShellNative.CoInitializeEx(0, WindowsSpellBackendNative.CoinitMultithreaded);
        foreach (var job in _work.GetConsumingEnumerable())
        {
            job();
        }

        WindowsSpellBackendNative.Release(_checker);
        WindowsSpellBackendNative.Release(_factory);
    }

    private Task<T> Run<T>(Func<T> job)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _work.Add(() =>
            {
                try
                {
                    done.TrySetResult(job());
                }
                catch (Exception e)
                {
                    done.TrySetException(e);
                }
            });
        }
        catch (InvalidOperationException)
        {
            done.TrySetException(new ObjectDisposedException(nameof(SpellChecker)));
        }

        return done.Task;
    }

    public static IReadOnlyList<string> Languages()
    {
        using var probe = new Probe();
        return probe.Run(() =>
        {
            var factory = CreateFactory();
            try
            {
                nint list = 0;
                // get_SupportedLanguages is slot 3.
                return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)WindowsSpellBackendNative.Slot(factory, 3))(factory, &list) < 0
                    ? []
                    : (IReadOnlyList<string>)WindowsSpellBackendNative.DrainStrings(list, 1000);
            }
            finally
            {
                WindowsSpellBackendNative.Release(factory);
            }
        });
    }

    public static ISpellBackend Open(string? requested)
    {
        var backend = new WindowsSpellBackend("");
        try
        {
            var tags = new List<string>();
            if (requested is { Length: > 0 })
            {
                tags.Add(Backends.NormalizeTag(requested));
            }
            else
            {
                tags.Add(Backends.UserLanguage());
                tags.Add("en-US");
            }

            var (language, factory, checker) = backend.Run<(string, nint, nint)>(() =>
            {
                var f = CreateFactory();
                foreach (var tag in tags)
                {
                    foreach (var candidate in Candidates(f, tag))
                    {
                        var made = Create(f, candidate);
                        if (made != 0)
                        {
                            return (candidate, f, made);
                        }
                    }
                }

                WindowsSpellBackendNative.Release(f);
                return (tags[0], 0, 0);
            }).GetAwaiter().GetResult();
            if (checker == 0)
            {
                throw new SpellingUnavailableException(language, "Windows has no spelling dictionary for it; add the language in Settings, Time & language");
            }

            backend._factory = factory;
            backend._checker = checker;
            backend.Language = language;
            return backend;
        }
        catch
        {
            backend.Dispose();
            throw;
        }
    }

    // A bare language is tried as it is; Windows answers for a language when it has any region of it installed.
    private static IEnumerable<string> Candidates(nint factory, string tag)
    {
        yield return tag;
        if (!tag.Contains('-'))
        {
            yield return tag + "-" + tag.ToUpperInvariant();
        }
    }

    private static nint CreateFactory()
    {
        var hr = ShellNative.CoCreateInstance(WindowsSpellBackendNative.ClsidFactory, 0, WindowsSpellBackendNative.ClsctxInprocServer, WindowsSpellBackendNative.IidFactory, out var factory);
        if (hr < 0 || factory == 0)
        {
            throw new SpellingUnavailableException("", $"Windows' spell checking service could not be created (error 0x{hr:X8}); it needs Windows 8 or later");
        }

        return factory;
    }

    // IsSupported is slot 4, CreateSpellChecker slot 5.
    private static nint Create(nint factory, string tag)
    {
        var p = Marshal.StringToCoTaskMemUni(tag);
        try
        {
            int supported = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint, int*, int>)WindowsSpellBackendNative.Slot(factory, 4))(factory, p, &supported) < 0 || supported == 0)
            {
                return 0;
            }

            nint checker = 0;
            return ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)WindowsSpellBackendNative.Slot(factory, 5))(factory, p, &checker) < 0 ? 0 : checker;
        }
        finally
        {
            Marshal.FreeCoTaskMem(p);
        }
    }

    public Task<IReadOnlyList<MisspelledRange>> CheckAsync(string text, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<MisspelledRange>>(() => CheckNow(text));

    // ComprehensiveCheck is slot 16; Check (4) leaves out the autocorrect and delete cases a person also wants flagged.
    private List<MisspelledRange> CheckNow(string text)
    {
        var found = new List<MisspelledRange>();
        if (text.Length == 0)
        {
            return found;
        }

        var p = Marshal.StringToCoTaskMemUni(text);
        nint errors = 0;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)WindowsSpellBackendNative.Slot(_checker, 16))(_checker, p, &errors) < 0 || errors == 0)
            {
                return found;
            }

            while (found.Count < 100_000)
            {
                nint error = 0;
                // IEnumSpellingError.Next is slot 3: S_OK with an item, S_FALSE at the end.
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)WindowsSpellBackendNative.Slot(errors, 3))(errors, &error) != 0 || error == 0)
                {
                    break;
                }

                try
                {
                    uint start = 0, length = 0;
                    int action = 0;
                    // ISpellingError: StartIndex 3, Length 4, CorrectiveAction 5 (NONE 0, GET_SUGGESTIONS 1, REPLACE 2, DELETE 3).
                    _ = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)WindowsSpellBackendNative.Slot(error, 3))(error, &start);
                    _ = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)WindowsSpellBackendNative.Slot(error, 4))(error, &length);
                    _ = ((delegate* unmanaged[Stdcall]<nint, int*, int>)WindowsSpellBackendNative.Slot(error, 5))(error, &action);
                    if (action is 1 or 2 && length > 0 && start <= int.MaxValue && length <= int.MaxValue)
                    {
                        found.Add(new MisspelledRange((int)start, (int)length));
                    }
                }
                finally
                {
                    WindowsSpellBackendNative.Release(error);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(p);
            WindowsSpellBackendNative.Release(errors);
        }

        return found;
    }

    public Task<IReadOnlyList<string>> SuggestAsync(string word, int max, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>>(() =>
        {
            var p = Marshal.StringToCoTaskMemUni(word);
            try
            {
                nint list = 0;
                // Suggest is slot 5.
                return ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)WindowsSpellBackendNative.Slot(_checker, 5))(_checker, p, &list) < 0
                    ? []
                    : WindowsSpellBackendNative.DrainStrings(list, max);
            }
            finally
            {
                Marshal.FreeCoTaskMem(p);
            }
        });

    public void Dispose() => _work.CompleteAdding();

    private sealed class Probe : IDisposable
    {
        private readonly WindowsSpellBackend _inner = new("");

        public T Run<T>(Func<T> job) => _inner.Run(job).GetAwaiter().GetResult();

        public void Dispose() => _inner.Dispose();
    }
}
