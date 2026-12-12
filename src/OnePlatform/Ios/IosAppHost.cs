using System.Globalization;
using System.Threading;
using System.Text;

namespace OnePlatform;

/// <summary>What the UIKit callbacks on the main thread tell the app thread.</summary>
internal enum IosEventKind : byte
{
    TouchDown,
    TouchMove,
    TouchUp,
    TouchCancel,
    KeyDown,
    KeyUp,
    Text,
    Composition,
    Layout,
    Paused,
    Resumed,
    LowMemory,
    Url,
    Document,
    Focus,
    Keyboard,
    Autofill,
    Work,
}

/// <summary>One thing that happened on the main thread, queued for the app thread to turn into platform events.</summary>
internal struct IosEvent
{
    public IosEventKind Kind;
    public int Id;
    public float X;
    public float Y;
    public float Pressure;
    public Key Key;
    public KeyModifiers Modifiers;
    public bool Repeat;
    public string? Text;
    public int CursorStart;
    public int CursorEnd;
    public int Width;
    public int Height;
    public float Scale;
    public EdgeInsets Insets;
    public bool Flag;
    public PointerKind Pointer;
    public ScreenOrientation Orientation;
    public float Dpi;
    public Action? Work;
    public nint Handle;
}

/// <summary>
/// The iOS app: UIKit on the process's main thread, the app on a thread of its own. The main thread runs <c>UIApplicationMain</c>; its
/// delegate callbacks (scene lifecycle, touches, key presses, text input, layout) only queue events for the app thread. The app thread
/// owns the <see cref="PlatformApp"/> and turns the queue into platform events in the iOS backend's pump, so app code never
/// touches UIKit and UIKit never calls into app code.
/// </summary>
/// <remarks>
/// Command-line arguments are the process arguments (<c>xcrun simctl launch &lt;device&gt; &lt;bundle id&gt; --headless --frames 3</c>).
/// Standard output and error are written to the console and to <c>Documents/oneplatform-stdout.txt</c> in the app's data folder; the exit
/// code of <c>Main</c> is written to <c>Documents/oneplatform-exit.txt</c> when it returns, and the process then exits. That marker is how a
/// tool knows a headless run ended.
/// </remarks>
public sealed class IosAppHost
{
    internal const string StdoutFile = "oneplatform-stdout.txt";
    internal const string ExitFile = "oneplatform-exit.txt";

    private readonly object _gate = new();
    private readonly Queue<IosEvent> _events = new();
    private readonly string[] _args;
    private readonly Func<string[], int> _main;
    private bool _sceneReady;
    private int _pumpCount;
    private bool _gameStarted;
    private IosEvent _lastLayout;
    private bool _haveLayout;

    private IosAppHost(string[] args, Func<string[], int> main)
    {
        _args = args;
        _main = main;
    }

    /// <summary>The running host, or null outside an iOS app.</summary>
    internal static IosAppHost? Current { get; private set; }

    /// <summary>The app's data folder (its Documents directory).</summary>
    internal string Documents { get; private set; } = "";

    /// <summary>The drawing layer (<c>CAMetalLayer*</c>) of the app's view, or 0 before the scene connects.</summary>
    internal nint Layer { get; set; }

    /// <summary>Runs the app. Call it from the program's entry point; it returns only if UIKit stops the process loop.</summary>
    /// <param name="args">The process arguments.</param>
    /// <param name="main">The app's <c>Main</c>; it runs on its own thread once the window exists and its result is the exit code.</param>
    /// <returns>The exit code of <c>UIApplicationMain</c>.</returns>
    public static int Run(string[] args, Func<string[], int> main)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(main);
        var host = new IosAppHost(args, main);
        Current = host;
        IosObjc.LoadFrameworks();
        var home = Environment.GetEnvironmentVariable("HOME") ?? Path.GetTempPath();
        host.Documents = Path.Combine(home, "Documents");
        Directory.CreateDirectory(host.Documents);
        IosUi.Register();
        return IosObjc.ApplicationMain(IosUi.AppDelegateClass);
    }

    // ---- queue ----

    internal void Post(in IosEvent e)
    {
        lock (_gate)
        {
            if (e.Kind == IosEventKind.Layout)
            {
                _lastLayout = e;
                _haveLayout = true;
            }

            _events.Enqueue(e);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>The newest layout the main thread reported, if any.</summary>
    internal bool TryGetLayout(out IosEvent layout)
    {
        lock (_gate)
        {
            layout = _lastLayout;
            return _haveLayout;
        }
    }

    private bool _woken;

    /// <summary>Ends a wait in <see cref="Drain"/> early, from any thread; the next wait returns at once if none is in progress. Wakes coalesce.</summary>
    internal void Wake()
    {
        lock (_gate)
        {
            _woken = true;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Takes everything queued, waiting up to <paramref name="timeoutMilliseconds"/> for the first event.</summary>
    internal int Drain(List<IosEvent> into, int timeoutMilliseconds)
    {
        lock (_gate)
        {
            _pumpCount++;
            Monitor.PulseAll(_gate);
            if (_events.Count == 0 && timeoutMilliseconds > 0 && !_woken)
            {
                Monitor.Wait(_gate, timeoutMilliseconds);
            }

            _woken = false;

            while (_events.Count > 0)
            {
                into.Add(_events.Dequeue());
            }
        }

        return into.Count;
    }

    /// <summary>Blocks the caller (the main thread) until the app thread has looked at its queue twice more, or the time is up.</summary>
    internal void WaitForGamePump(int timeoutMilliseconds)
    {
        if (!_gameStarted)
        {
            return;
        }

        lock (_gate)
        {
            var target = _pumpCount + 2;
            var deadline = Environment.TickCount64 + timeoutMilliseconds;
            while (_pumpCount < target)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0)
                {
                    break;
                }

                Monitor.Wait(_gate, (int)left);
            }
        }
    }

    internal bool WaitForScene(int timeoutMilliseconds)
    {
        lock (_gate)
        {
            var deadline = Environment.TickCount64 + timeoutMilliseconds;
            while (!_sceneReady)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0)
                {
                    return false;
                }

                Monitor.Wait(_gate, (int)left);
            }

            return true;
        }
    }

    // ---- scene ----

    internal void SceneConnected()
    {
        lock (_gate)
        {
            _sceneReady = true;
            Monitor.PulseAll(_gate);
        }

        if (_gameStarted)
        {
            return;
        }

        _gameStarted = true;
        // UIKit stays on this thread. The app gets a generous stack: the default for secondary threads on Apple platforms is small.
        var thread = new Thread(GameThread, 16 * 1024 * 1024) { Name = "oneplatform", IsBackground = true };
        thread.Start();
    }

    private void GameThread()
    {
        var exit = 4;
        TeeWriter? tee = null;
        try
        {
            Directory.SetCurrentDirectory(Documents);
            TryDelete(Path.Combine(Documents, ExitFile));
            TeeWriter.StdoutPath = Path.Combine(Documents, StdoutFile);
            tee = new TeeWriter(Console.Out, Path.Combine(Documents, StdoutFile));
            Console.SetOut(tee);
            Console.SetError(tee);
            exit = _main(_args);
            tee.Flush();
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(Documents, StdoutFile), "unhandled exception: " + ex + "\n");
                Console.Error.WriteLine("unhandled exception: " + ex);
            }
            catch (IOException)
            {
                // Nothing else can be said.
            }
        }
        finally
        {
            try
            {
                File.WriteAllText(Path.Combine(Documents, ExitFile), exit.ToString(CultureInfo.InvariantCulture));
            }
            catch (IOException)
            {
                // Without the marker a waiting tool times out, which is the best that can be said.
            }

            tee?.Flush();
            // The app's entry point has returned, so the process ends: iOS has no other way to leave a process that was started to do one job.
            IosObjc.exit(exit);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // A stale marker is replaced when the run ends.
        }
    }

    /// <summary>Standard output with a copy in a file.</summary>
    private sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _console;
        private readonly StreamWriter _file;
        private readonly object _lock = new();

        public TeeWriter(TextWriter console, string path)
        {
            _console = console;
            _file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        }

        public override Encoding Encoding => Encoding.UTF8;

        // On iOS the runtime's console writes to the system log, not to file descriptor 1, so a launcher that gave the app a stdout (a pipe or
        // a file, as `simctl launch --stdout` or a debugger does) saw nothing. The descriptor is written too, as UTF-8.
        internal static string StdoutPath = "";

        private static unsafe void ToDescriptor(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            fixed (byte* p = bytes)
            {
                var done = 0;
                while (done < bytes.Length)
                {
                    var n = Libc.Write(1, p + done, (nuint)(bytes.Length - done));
                    if (n <= 0)
                    {
                        // Say why in the file copy, since the descriptor itself is what failed.
                        File.AppendAllText(Path.Combine(Path.GetDirectoryName(StdoutPath) ?? ".", StdoutFile + ".fd1"), "write to fd 1 failed, errno " + System.Runtime.InteropServices.Marshal.GetLastPInvokeError() + "\n");
                        return;
                    }

                    done += (int)n;
                }
            }
        }

        public override void Write(char value)
        {
            lock (_lock)
            {
                _console.Write(value);
                _file.Write(value);
                ToDescriptor(value.ToString());
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            lock (_lock)
            {
                _console.Write(value);
                _file.Write(value);
                ToDescriptor(value);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_lock)
            {
                _console.WriteLine(value);
                _file.WriteLine(value);
                ToDescriptor(value + "\n");
            }
        }

        public override void Flush()
        {
            lock (_lock)
            {
                _console.Flush();
                _file.Flush();
            }
        }
    }
}
