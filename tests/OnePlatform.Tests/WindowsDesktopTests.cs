using System.Diagnostics;
using System.Runtime.InteropServices;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>
/// The Windows desktop services on a real desktop: tray icon, notifications, file dialogs, hotkeys, menu bar and screenshots, driven with real
/// input (SendInput) from a second thread while the test thread pumps, since menus and dialogs run their own loops inside the pump. Run from a
/// session that has a desktop (an ssh session on Windows has none). Set ONEPLATFORM_EVIDENCE to a folder to keep a full-screen picture at
/// the key moments.
/// </summary>
internal static unsafe partial class WinProbe
{
    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static partial int GetClassName(nint hwnd, char* text, int max);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    private static partial int GetWindowText(nint hwnd, char* text, int max);

    [LibraryImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, uint* process);

    public static string Describe(nint hwnd)
    {
        if (hwnd == 0)
        {
            return "none";
        }

        var cls = stackalloc char[128];
        var title = stackalloc char[128];
        var n1 = GetClassName(hwnd, cls, 128);
        var n2 = GetWindowText(hwnd, title, 128);
        uint pid = 0;
        _ = GetWindowThreadProcessId(hwnd, &pid);
        return $"0x{hwnd:X} class={new string(cls, 0, n1)} title='{new string(title, 0, n2)}' owner=0x{Win32Test.GetWindow(hwnd, Win32Test.GwOwner):X} visible={IsWindowVisible(hwnd)} pid={pid}";
    }
}

// One desktop has one foreground window and one pointer, so the classes that drive it with real input run one after another.
[Collection("windows desktop")]
public sealed unsafe class WindowsDesktopTests : IDisposable
{
    private readonly PlatformApp? _app;
    private readonly WindowsDesktop? _desk;
    private readonly Queue<Action> _posted = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _driver = new(); // what the input thread saw, for a failure
    private readonly string _evidence = Environment.GetEnvironmentVariable("ONEPLATFORM_EVIDENCE") ?? "";

    public WindowsDesktopTests()
    {
        if (OperatingSystem.IsWindows())
        {
            _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
            _desk = new WindowsDesktop(a =>
            {
                lock (_posted)
                {
                    _posted.Enqueue(a);
                }
            });
            if (_evidence.Length > 0)
            {
                Directory.CreateDirectory(_evidence);
            }
        }
    }

    public void Dispose()
    {
        _desk?.Dispose();
        _app?.Dispose();
    }

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "needs Windows");
            return _app!;
        }
    }

    private WindowsDesktop Desk
    {
        get
        {
            _ = App;
            return _desk!;
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------------------

    private bool Wait(Func<bool> done, int timeoutMilliseconds = 8000)
    {
        var end = Environment.TickCount64 + timeoutMilliseconds;
        while (true)
        {
            App.PumpEvents(20);
            while (App.TryGetEvent(out _))
            {
            }

            while (true)
            {
                Action? a;
                lock (_posted)
                {
                    if (!_posted.TryDequeue(out a))
                    {
                        break;
                    }
                }

                a();
            }

            if (done())
            {
                return true;
            }

            if (Environment.TickCount64 > end)
            {
                return false;
            }
        }
    }

    private Window Open(string title, int x = 100, int y = 100, int width = 500, int height = 300, WindowOptions? more = null)
    {
        var w = App.CreateWindow((more ?? new WindowOptions()) with { Title = title, Width = width, Height = height, Placement = new WindowPlacement(x, y, width, height) });
        Wait(() => false, 100);
        return w;
    }

    // Brings a window forward the way a person would if the program cannot: Windows keeps another program's toast in the foreground for a
    // few seconds, and nothing but a click on the window takes it back.
    private void Front(Window w)
    {
        w.Activate();
        if (!Wait(() => Win32Test.GetForegroundWindow() == Hwnd(w) && w.IsFocused, 2500))
        {
            Win32Native.Rect r;
            Win32Native.GetWindowRect(Hwnd(w), &r);
            Click(r.Left + 60, r.Top + 12);
        }

        Assert.True(Wait(() => Win32Test.GetForegroundWindow() == Hwnd(w) && w.IsFocused), "the window did not get the foreground; it is " + WinProbe.Describe(Win32Test.GetForegroundWindow()) + " and ours is " + WinProbe.Describe(Hwnd(w)));
    }

    private static nint Hwnd(Window w) => w.NativeHandle.Window;

    private static (int X, int Y) ClientOrigin(Window w)
    {
        var p = new Win32Native.Point();
        Win32Native.ClientToScreen(Hwnd(w), &p);
        return (p.X, p.Y);
    }

    private static void Click(int x, int y, bool right = false)
    {
        Win32Test.MouseTo(x, y);
        Thread.Sleep(80);
        Win32Test.Mouse(right ? 0x0008u : 0x0002u);
        Thread.Sleep(40);
        Win32Test.Mouse(right ? 0x0010u : 0x0004u);
    }

    // Scan codes (set 1) the tests press.
    private const int ScEnter = 0x1C, ScCtrl = 0x1D, ScShift = 0x2A, ScAlt = 0x38, ScEsc = 0x01, ScF = 0x21, ScN = 0x31, ScX = 0x2D, ScF10 = 0x44;

    private static void Chord(params int[] scans)
    {
        foreach (var s in scans)
        {
            Win32Test.Key(s, true);
            Thread.Sleep(30);
        }

        Thread.Sleep(60);
        foreach (var s in scans.Reverse())
        {
            Win32Test.Key(s, false);
            Thread.Sleep(30);
        }
    }

    private static void TypeText(string text)
    {
        foreach (var c in text)
        {
            foreach (var up in new[] { false, true })
            {
                var input = new Win32Test.Input { Type = 1, Scan = c, KeyFlags = 0x4u | (up ? 0x2u : 0u) };
                _ = Win32Test.SendInput(1, &input, sizeof(Win32Test.Input));
            }

            Thread.Sleep(15);
        }
    }

    private void Snap(string name)
    {
        if (_evidence.Length == 0)
        {
            return;
        }

        var (pixels, w, h) = GrabScreen();
        File.WriteAllBytes(Path.Combine(_evidence, name + ".png"), new ScreenshotImage(w, h, pixels).ToPng());
    }

    // The whole primary screen as BGRA, top row first.
    private static (byte[] Pixels, int Width, int Height) GrabScreen()
    {
        int w = ShellNative.GetSystemMetrics(0), h = ShellNative.GetSystemMetrics(1);
        var screen = Win32Native.GetDC(0);
        var dc = ShellNative.CreateCompatibleDC(screen);
        var bmp = ShellNative.CreateCompatibleBitmap(screen, w, h);
        var old = ShellNative.SelectObject(dc, bmp);
        _ = ShellNative.BitBlt(dc, 0, 0, w, h, screen, 0, 0, ShellNative.Srccopy | ShellNative.CaptureBlt);
        var pixels = new byte[w * h * 4];
        var info = new ShellNative.BitmapInfoHeader { Size = (uint)sizeof(ShellNative.BitmapInfoHeader), Width = w, Height = -h, Planes = 1, BitCount = 32 };
        fixed (byte* p = pixels)
        {
            _ = ShellNative.GetDIBits(dc, bmp, 0, (uint)h, p, &info, 0);
        }

        _ = ShellNative.SelectObject(dc, old);
        _ = Win32Native.DeleteObject(bmp);
        _ = ShellNative.DeleteDC(dc);
        _ = Win32Native.ReleaseDC(0, screen);
        return (pixels, w, h);
    }

    // What share of the pixels in a box around a point differ between two screen grabs: a notification banner drawn there changes most of it.
    private static double ChangedShare((byte[] Pixels, int Width, int Height) before, (byte[] Pixels, int Width, int Height) after, int cx, int cy, int halfWidth, int halfHeight)
    {
        int changed = 0, total = 0;
        for (var y = Math.Max(0, cy - halfHeight); y < Math.Min(before.Height, cy + halfHeight); y++)
        {
            for (var x = Math.Max(0, cx - halfWidth); x < Math.Min(before.Width, cx + halfWidth); x++)
            {
                var i = ((y * before.Width) + x) * 4;
                total++;
                if (Math.Abs(before.Pixels[i] - after.Pixels[i]) + Math.Abs(before.Pixels[i + 1] - after.Pixels[i + 1]) + Math.Abs(before.Pixels[i + 2] - after.Pixels[i + 2]) > 24)
                {
                    changed++;
                }
            }
        }

        return total == 0 ? 0 : (double)changed / total;
    }

    // Runs input from another thread, since the test thread has to keep pumping (menus and dialogs run inside the pump).
    private static Thread Drive(Action script)
    {
        var t = new Thread(() => script()) { IsBackground = true };
        t.Start();
        return t;
    }

    // The services' tasks are complete when the call returns; these read them without blocking on anything that is still running.
    private static T Done<T>(Task<T> task)
    {
        Assert.True(task.IsCompleted);
        return task.Result;
    }

    // Waits (pumping) for a task that finishes on another thread, then reads it.
    private T Finished<T>(Task<T> task)
    {
        if (!Wait(() => task.IsCompleted, 30000))
        {
            Snap("dialog-did-not-finish");
            Assert.Fail("the dialog did not finish; foreground " + WinProbe.Describe(Win32Test.GetForegroundWindow()) + " (our pid " + Environment.ProcessId + "); driver: " + string.Join("; ", _driver));
        }

        return Done(task);
    }

    private static TException Fault<TException>(Task task)
        where TException : Exception
    {
        Assert.True(task.IsFaulted);
        return Assert.IsType<TException>(task.Exception!.InnerException);
    }

    private static int ForegroundOwnedBy(nint owner)
    {
        var fg = Win32Test.GetForegroundWindow();
        return fg != 0 && Win32Test.GetWindow(fg, Win32Test.GwOwner) == owner ? 1 : 0;
    }

    // ---- menu bar -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMenuBarWorksByMouseByAltKeyAndByAccelerator()
    {
        var w = Open("menu bar test");
        Front(w);
        var log = new List<string>();
        Desk.SetMenuBar(w,
        [
            new NativeMenu("&File",
            [
                new TrayMenuItem { Label = "&New", Shortcut = "Ctrl+N", Click = () => log.Add("new") },
                new TrayMenuItem { Label = "&Open", Click = () => log.Add("open") },
                TrayMenuItem.Separator(),
                new TrayMenuItem { Label = "E&xit", Shortcut = "Alt+F4", Click = () => log.Add("exit") },
            ]),
            new NativeMenu("&View", [new TrayMenuItem { Label = "&Wrap", Checked = true, Click = () => log.Add("wrap") }]),
        ]);
        Wait(() => false, 300);

        // The client area keeps its size; the frame grew.
        Assert.Equal(500, w.Width);
        Assert.Equal(300, w.Height);
        Win32Native.Rect client;
        Win32Native.GetClientRect(Hwnd(w), &client);
        Assert.Equal((500, 300), (client.Right, client.Bottom));
        var (cx, cy) = ClientOrigin(w);
        Snap("menubar-closed");

        // Mouse: open File with a click on its title, then click New.
        var mouse = Drive(() =>
        {
            Click(cx + 22, cy - 10);
            Thread.Sleep(900);
            Snap("menubar-file-open");
            Click(cx + 40, cy + 14);
        });
        Assert.True(Wait(() => log.Count == 1), "choosing New with the mouse did nothing");
        Assert.Equal("new", log[0]);
        mouse.Join();

        // Alt+F opens File, N chooses New (the mnemonics), Alt+F then O chooses Open.
        Front(w);
        var alt = Drive(() =>
        {
            Win32Test.Key(ScAlt, true);
            Thread.Sleep(80);
            Win32Test.Tap(ScF);
            Thread.Sleep(700);
            Snap("menubar-alt-f");
            Win32Test.Tap(ScN);
            Thread.Sleep(80);
            Win32Test.Key(ScAlt, false);
        });
        Assert.True(Wait(() => log.Count == 2), "Alt+F, N did nothing");
        Assert.Equal("new", log[1]);
        alt.Join();

        // The accelerator works without opening the bar.
        Front(w);
        var accel = Drive(() => Chord(ScCtrl, ScN));
        Assert.True(Wait(() => log.Count == 3), "Ctrl+N did nothing");
        Assert.Equal("new", log[2]);
        accel.Join();

        Desk.ClearMenuBar(w);
        Wait(() => false, 200);
        Assert.Equal(300, w.Height);
        Assert.Equal(0, ShellNative.GetMenu(Hwnd(w)));
    }

    [Fact]
    public void AMenuBarNeedsAWindowWithAFrame()
    {
        var bare = Open("bare", more: new WindowOptions { Decorations = DecorationPreference.None });
        var e = Assert.Throws<ShellUnavailableException>(() => Desk.SetMenuBar(bare, [new NativeMenu("File", [])]));
        Assert.Equal("Menu bar", e.Service);
    }

    // ---- hotkeys --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AGlobalHotkeyFiresFromAnotherFocusedWindowAndItsReleaseIsReported()
    {
        var other = Open("some other window", x: 700, y: 400, width: 300, height: 200);
        Front(other);
        var events = new List<string>();
        Desk.Activated += (id, _) => events.Add("down:" + id);
        Desk.Deactivated += (id, _) => events.Add("up:" + id);
        var bound = Done(Desk.BindAsync([new GlobalShortcut { Id = "record", Description = "Record", PreferredTrigger = "CTRL+ALT+SHIFT+F10" }]));
        Assert.Equal("Ctrl+Alt+Shift+F10", bound[0].TriggerDescription);

        var press = Drive(() =>
        {
            Win32Test.Key(ScCtrl, true);
            Win32Test.Key(ScAlt, true);
            Win32Test.Key(ScShift, true);
            Win32Test.Key(ScF10, true);
            Thread.Sleep(600); // held
            Snap("hotkey-held");
            Win32Test.Key(ScF10, false);
            Win32Test.Key(ScShift, false);
            Win32Test.Key(ScAlt, false);
            Win32Test.Key(ScCtrl, false);
        });
        Assert.True(Wait(() => events.Contains("down:record")), "the press was not reported");
        Assert.DoesNotContain("up:record", events); // still held
        Assert.True(Wait(() => events.Contains("up:record")), "the release was not reported");
        Assert.Equal(["down:record", "up:record"], events);
        press.Join();
        Assert.True(other.IsFocused || Win32Test.GetForegroundWindow() == Hwnd(other), "the hotkey must not move the focus");
    }

    [Fact]
    public void AKeyAnotherProgramHoldsIsATypedError()
    {
        _ = Done(Desk.BindAsync([new GlobalShortcut { Id = "a", Description = "A", PreferredTrigger = "CTRL+ALT+SHIFT+F9" }]));
        using var second = new WindowsDesktop(a => a());
        var e = Fault<ShellUnavailableException>(second.BindAsync(
        [
            new GlobalShortcut { Id = "fine", Description = "F", PreferredTrigger = "CTRL+ALT+SHIFT+F8" },
            new GlobalShortcut { Id = "taken", Description = "T", PreferredTrigger = "CTRL+ALT+SHIFT+F9" },
        ]));
        Assert.Contains("already uses Ctrl+Alt+Shift+F9", e.Message);

        // The one bound before the failure was given back: the first desktop can take it.
        var again = Done(Desk.BindAsync([new GlobalShortcut { Id = "b", Description = "B", PreferredTrigger = "CTRL+ALT+SHIFT+F8" }]));
        Assert.Single(again);
    }

    // ---- file dialogs ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheOpenDialogOwnedByTheWindowReturnsTheFileTheUserTypedIn()
    {
        var w = Open("dialog owner");
        Front(w);
        var dir = Path.Combine(Path.GetTempPath(), "oneplatform-dialog-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "pick me.txt");
        File.WriteAllText(file, "x");
        var owned = 0;
        var drive = Drive(() => AnswerDialog(Hwnd(w), "open-dialog", file, ref owned));
        var result = Finished(Desk.OpenFileAsync(new FileChooserOptions
        {
            Title = "Pick a text file",
            ParentWindow = "win32:" + Hwnd(w).ToString("X"),
            CurrentFolder = dir,
            Filters = [new FileFilter { Name = "Text files", Globs = ["*.txt"] }, new FileFilter { Name = "All files", Globs = ["*.*"] }],
        }));
        drive.Join();
        Assert.Equal(1, owned);
        Assert.False(result.Cancelled);
        Assert.Equal([file], result.Paths);
        Assert.StartsWith("file:///", result.Uris[0]);
    }

    [Fact]
    public void TheSaveDialogReturnsTheNameTheUserTypedAndAddsTheFilterExtension()
    {
        var w = Open("save owner");
        Front(w);
        var dir = Path.Combine(Path.GetTempPath(), "oneplatform-save-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var owned = 0;
        var drive = Drive(() => AnswerDialog(Hwnd(w), "save-dialog", Path.Combine(dir, "notes"), ref owned));
        var result = Finished(Desk.SaveFileAsync(new FileChooserOptions
        {
            Title = "Save the notes",
            ParentWindow = "win32:" + Hwnd(w).ToString("X"),
            CurrentFolder = dir,
            CurrentName = "untitled",
            Filters = [new FileFilter { Name = "Text files", Globs = ["*.txt"] }],
        }));
        drive.Join();
        Assert.Equal(1, owned);
        Assert.False(result.Cancelled);
        Assert.Equal([Path.Combine(dir, "notes.txt")], result.Paths);
    }

    [Fact]
    public void TheFolderDialogPicksAFolderAndCancelReturnsCancelled()
    {
        var w = Open("folder owner");
        Front(w);
        var dir = Path.Combine(Path.GetTempPath(), "oneplatform-folder-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var owned = 0;
        var drive = Drive(() => AnswerDialog(Hwnd(w), "folder-dialog", dir, ref owned));
        var result = Finished(Desk.OpenFolderAsync(new FileChooserOptions { ParentWindow = "win32:" + Hwnd(w).ToString("X") }));
        drive.Join();
        Assert.False(result.Cancelled);
        Assert.Equal([dir], result.Paths.Select(p => p.TrimEnd('\\')).ToArray());

        var esc = Drive(() =>
        {
            var o = 0;
            WaitForDialog(Hwnd(w), ref o);
            if (WaitForSettledBox(Hwnd(w), "folder-cancel") != 0)
            {
                Chord(ScEsc);
            }
        });
        var cancelled = Finished(Desk.OpenFileAsync(new FileChooserOptions { ParentWindow = "win32:" + Hwnd(w).ToString("X") }));
        esc.Join();
        Assert.True(cancelled.Cancelled);
        Assert.Empty(cancelled.Paths);
    }

    [Fact]
    public void TheFolderDialogOpensInTheGivenFolderEvenAfterAnotherDialogEndedElsewhere()
    {
        var w = Open("start folder owner");
        Front(w);
        var dir = Path.Combine(Path.GetTempPath(), "oneplatform-start-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "elsewhere"));
        Directory.CreateDirectory(Path.Combine(dir, "start"));
        var owner = "win32:" + Hwnd(w).ToString("X");

        // A first dialog ends in another folder, so Windows has a "last used" folder that the start folder must beat.
        var owned = 0;
        var first = Drive(() => AnswerDialog(Hwnd(w), "start-folder-first", Path.Combine(dir, "elsewhere"), ref owned));
        var picked = Finished(Desk.OpenFolderAsync(new FileChooserOptions { ParentWindow = owner }));
        first.Join();
        Assert.Equal([Path.Combine(dir, "elsewhere")], picked.Paths.Select(p => p.TrimEnd('\\')).ToArray());

        // The start folder is spelled with a forward slash, as an app that joins paths by hand would.
        var accept = Drive(() =>
        {
            var o = 0;
            WaitForDialog(Hwnd(w), ref o);
            var box = WaitForSettledBox(Hwnd(w), "start-folder");
            Snap("start-folder");
            if (box != 0)
            {
                PressEnterUntilClosed(Hwnd(w), "start-folder");
            }
        });
        var result = Finished(Desk.OpenFolderAsync(new FileChooserOptions { ParentWindow = owner, CurrentFolder = dir + "/start" }));
        accept.Join();
        Assert.False(result.Cancelled);
        Assert.Equal([Path.Combine(dir, "start")], result.Paths.Select(p => p.TrimEnd('\\')).ToArray());
    }

    [Fact]
    public void ADialogOwnerThatIsNotAWindowsWindowIsATypedError()
    {
        var e = Fault<ShellUnavailableException>(Desk.OpenFileAsync(new FileChooserOptions { ParentWindow = "x11:1234" }));
        Assert.Equal("File dialogs", e.Service);
    }

    private static void WaitForDialog(nint owner, ref int owned)
    {
        var end = Environment.TickCount64 + 15000;
        while (Environment.TickCount64 < end)
        {
            if (ForegroundOwnedBy(owner) == 1)
            {
                owned = 1;
                return;
            }

            Thread.Sleep(50);
        }
    }

    // Waits for the dialog to be ready for typing, takes a picture, types the answer in the file-name box and presses Enter until it closes.
    // The keys arrive well after they are sent (the box looks up suggestions for each one), and a dialog that is still setting itself up
    // can wipe the first of them, so Enter is pressed only once the box holds exactly the answer.
    private void AnswerDialog(nint owner, string name, string answer, ref int owned)
    {
        WaitForDialog(owner, ref owned);
        var box = WaitForSettledBox(owner, name);
        Snap(name);
        if (_evidence.Length > 0)
        {
            File.AppendAllText(Path.Combine(_evidence, "dialog.log"), name + ": foreground " + WinProbe.Describe(Win32Test.GetForegroundWindow()) + " (our pid " + Environment.ProcessId + ")\n");
        }

        // The owner goes away with the test, so a test that has given up gets no more keys from here.
        for (var attempt = 0; attempt < 3 && box != 0 && IsWindow(owner); attempt++)
        {
            if (!Empty(box))
            {
                Note(name + ": the box would not stay empty, it reads '" + TextOf(box) + "'");
            }
            else
            {
                Note(name + ": typing");
                TypeText(answer);
                if (Arrived(box, answer))
                {
                    PressEnterUntilClosed(owner, name);
                    return;
                }

                Note(name + ": the box reads '" + TextOf(box) + "'");
            }

            box = WaitForBox(owner, name);
        }
    }

    // Clears the box and waits until it has stayed empty, so that nothing typed earlier can still arrive in front of what comes next.
    private static bool Empty(nint box)
    {
        var end = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < end)
        {
            _ = SendMessage(box, WmSetText, 0, "");
            Thread.Sleep(TextOf(box).Length == 0 ? 500 : 100);
            if (TextOf(box).Length == 0)
            {
                return true;
            }
        }

        return false;
    }

    // Follows the box while the keys arrive: true once it holds the answer; false when it has stopped changing without that, or after 10 s.
    private static bool Arrived(nint box, string answer)
    {
        var end = Environment.TickCount64 + 10000;
        var last = "";
        var changed = Environment.TickCount64;
        while (Environment.TickCount64 < end)
        {
            var text = TextOf(box);
            if (text.StartsWith(answer, StringComparison.Ordinal))
            {
                Thread.Sleep(200); // a suggestion can still be appended
                text = TextOf(box);
                if (text == answer)
                {
                    return true;
                }

                // An appended suggestion is left selected: remove it, so that Enter takes what was typed.
                var selection = (uint)SendMessage(box, EmGetSel, 0, 0);
                if (text.StartsWith(answer, StringComparison.Ordinal) && (selection & 0xFFFF) == answer.Length && selection >> 16 == text.Length)
                {
                    _ = SendMessage(box, WmClear, 0, 0);
                    return TextOf(box) == answer;
                }
            }

            if (text != last)
            {
                last = text;
                changed = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - changed > 1500)
            {
                return false;
            }

            Thread.Sleep(100);
        }

        return false;
    }

    // The edit box once the dialog has had a moment to finish setting itself up: a window counts as visible before it has painted.
    private nint WaitForSettledBox(nint owner, string name)
    {
        if (WaitForBox(owner, name) == 0)
        {
            return 0;
        }

        Thread.Sleep(900);
        return WaitForBox(owner, name);
    }

    // The edit box that has the keyboard in the dialog over this owner, once the dialog is visible and in front; 0 if none shows up.
    private nint WaitForBox(nint owner, string name)
    {
        var end = Environment.TickCount64 + 10000;
        while (Environment.TickCount64 < end)
        {
            var dialog = Win32Test.GetForegroundWindow();
            if (ForegroundOwnedBy(owner) == 1 && IsWindowVisible(dialog))
            {
                var info = new GuiThreadInfo { Size = (uint)sizeof(GuiThreadInfo) };
                if (GetGUIThreadInfo(GetWindowThreadProcessId(dialog, 0), ref info) && info.Focus != 0 && IsWindowVisible(info.Focus)
                    && WinProbe.Describe(info.Focus).Contains(" class=Edit ", StringComparison.Ordinal))
                {
                    return info.Focus;
                }
            }

            Thread.Sleep(50);
        }

        Note(name + ": no visible dialog with its edit box focused");
        return 0;
    }

    private static string TextOf(nint window)
    {
        var text = stackalloc char[1024];
        return new string(text, 0, GetWindowText(window, text, 1024));
    }

    private void Note(string what) => _driver.Enqueue(what + ", foreground " + WinProbe.Describe(Win32Test.GetForegroundWindow()));

    // A folder dialog takes one Enter to go to the typed folder and another to pick it, and on a loaded machine either can come before
    // the dialog is ready for it. So Enter is pressed again for as long as the dialog is there, and only while it is in front.
    private void PressEnterUntilClosed(nint owner, string name)
    {
        nint dialog = 0;
        var end = Environment.TickCount64 + 12000;
        while (Environment.TickCount64 < end)
        {
            var foreground = Win32Test.GetForegroundWindow();
            if (ForegroundOwnedBy(owner) == 1)
            {
                dialog = foreground;
                Note(name + ": Enter");
                Chord(ScEnter);
            }
            else if (dialog != 0 && !IsWindow(dialog))
            {
                return;
            }
            else
            {
                Note(name + ": dialog not in front");
            }

            Thread.Sleep(1000);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    private const uint EmGetSel = 0xB0, WmSetText = 0x0C, WmClear = 0x303;

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size;
        public uint Flags;
        public nint Active;
        public nint Focus;
        public nint Capture;
        public nint MenuOwner;
        public nint MoveSize;
        public nint Caret;
        public Win32Native.Rect CaretRect;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, nint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, char* text, int max);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, string lParam);

    // ---- screenshots ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AWindowScreenshotHoldsOnlyThatWindowEvenWhenAnotherCoversIt()
    {
        var w = Open("shot target", x: 120, y: 120, width: 300, height: 200);
        w.FillSolid(0xFF336699);
        var cover = Open("cover", x: 150, y: 150, width: 300, height: 200);
        cover.FillSolid(0xFFCC3333);
        Front(cover);
        Snap("screenshot-covered");

        var shot = Desk.CaptureWindow(w);
        Assert.Equal((300, 200), (shot.Width, shot.Height));
        var px = shot.Pixels.Span;
        foreach (var (x, y) in new[] { (10, 10), (150, 100), (290, 190), (100, 80) })
        {
            var i = (y * shot.Width + x) * 4;
            Assert.Equal((byte)0x99, px[i]);
            Assert.Equal((byte)0x66, px[i + 1]);
            Assert.Equal((byte)0x33, px[i + 2]);
        }

        if (_evidence.Length > 0)
        {
            File.WriteAllBytes(Path.Combine(_evidence, "screenshot-window.png"), shot.ToPng());
        }

        var framed = Desk.CaptureWindow(w, clientAreaOnly: false);
        Assert.True(framed.Width > shot.Width && framed.Height > shot.Height);
        w.Minimize();
        Wait(() => w.IsMinimized);
        Assert.Throws<ShellUnavailableException>(() => Desk.CaptureWindow(w));
    }

    [Fact]
    public void TheRegionPickerCapturesOnlyWhatTheUserDraggedAndEscapeCancels()
    {
        var w = Open("region target", x: 200, y: 150, width: 400, height: 300);
        w.FillSolid(0xFF22AA55);
        Front(w);
        Wait(() => false, 300);

        var pick = Desk.CaptureRegionAsync();
        Assert.False(pick.IsCompleted);
        var drag = Drive(() =>
        {
            Thread.Sleep(700);
            Snap("region-picker");
            Win32Test.MouseTo(260, 220);
            Thread.Sleep(100);
            Win32Test.LeftDown();
            Thread.Sleep(100);
            Win32Test.MouseTo(360, 280);
            Thread.Sleep(100);
            Win32Test.MouseTo(420, 320);
            Thread.Sleep(150);
            Snap("region-dragging");
            Win32Test.LeftUp();
        });
        Assert.True(Wait(() => pick.IsCompleted), "the picker did not finish");
        drag.Join();
        var shot = Done(pick);
        Assert.NotNull(shot);
        Assert.InRange(shot.Width, 158, 162);
        Assert.InRange(shot.Height, 98, 102);
        var px = shot.Pixels.Span;
        var mid = ((shot.Height / 2) * shot.Width + shot.Width / 2) * 4;
        Assert.Equal((byte)0x55, px[mid]);
        Assert.Equal((byte)0xAA, px[mid + 1]);
        Assert.Equal((byte)0x22, px[mid + 2]);
        if (_evidence.Length > 0)
        {
            File.WriteAllBytes(Path.Combine(_evidence, "region-result.png"), shot.ToPng());
        }

        var second = Desk.CaptureRegionAsync();
        var esc = Drive(() =>
        {
            Thread.Sleep(500);
            Chord(ScEsc);
        });
        Assert.True(Wait(() => second.IsCompleted));
        esc.Join();
        Assert.Null(Done(second));
    }

    // ---- tray icon and notifications ------------------------------------------------------------------------------------------------

    // Windows 11 puts a new tray icon in the overflow flyout. Marking the test program's icon as promoted (the per-user setting the taskbar
    // settings page writes) puts it on the taskbar, where it can be clicked. Returns false when the shell keeps no such setting for the
    // program: a desktop without that taskbar (a hosted build machine's, for one) cannot show the icon where a click can reach it.
    private static bool Promote()
    {
        var found = false;
        if (OperatingSystem.IsWindows())
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", writable: false);
            foreach (var name in root?.GetSubKeyNames() ?? [])
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings\" + name, writable: true);
                if (key?.GetValue("ExecutablePath") is string path && path.Contains("OnePlatform.Tests", StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    found = true;
                }
            }
        }

        return found;
    }

    // Waits for the shell to take the program's tray icon and put it on the taskbar; skips the test where the shell never lists it.
    private void RequireTaskbarIcon()
    {
        Wait(() => false, 2000);
        var found = Promote();
        Assert.SkipUnless(found, "this desktop's shell keeps no notification-icon setting for the test program, so its icon cannot be placed on the taskbar for a real click");
        Wait(() => false, 2000);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void DumpNotifyIcons()
    {
        using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
        var lines = (root?.GetSubKeyNames() ?? []).Select(n =>
        {
            using var k = root!.OpenSubKey(n);
            return n + " " + k?.GetValue("ExecutablePath") + " promoted=" + k?.GetValue("IsPromoted");
        });
        File.WriteAllLines(Path.Combine(_evidence, "notifyicons.txt"), lines);
    }

    private (int X, int Y) TrayCentre()
    {
        // Wait for the shell to register the icon, promote it, and give the taskbar a moment to move it.
        RequireTaskbarIcon();
        if (_evidence.Length > 0 && OperatingSystem.IsWindows())
        {
            DumpNotifyIcons();
        }

        var bounds = Desk.GetTrayBounds();
        Assert.NotNull(bounds);
        File.AppendAllText(Path.Combine(_evidence.Length > 0 ? _evidence : Path.GetTempPath(), "tray-bounds.txt"), bounds.ToString() + "\n");
        return (bounds.Value.X + bounds.Value.Width / 2, bounds.Value.Y + bounds.Value.Height / 2);
    }

    [Fact]
    public void TheTrayIconOpensItsMenuOnARightClickAndAnItemFires()
    {
        var w = Open("tray owner");
        Front(w);
        var log = new List<string>();
        var activated = 0;
        Desk.TrayActivated += () => activated++;
        using var tray = Desk.ShowTrayIcon("OnePlatform tray test", null,
        [
            new TrayMenuItem { Label = "&Open window", Click = () => log.Add("open") },
            TrayMenuItem.Separator(),
            new TrayMenuItem { Label = "Muted", Checked = true, Click = () => log.Add("muted") },
            new TrayMenuItem { Label = "Quit", Shortcut = "Ctrl+Q", Click = () => log.Add("quit") },
        ]);
        var (x, y) = TrayCentre();
        Snap("tray-icon");

        var right = Drive(() =>
        {
            Click(x, y, right: true);
            Thread.Sleep(1000);
            Snap("tray-menu");
            Win32Test.Tap(0x50 /* Down */); // keyboard selection of the first item is the same path for any item
            Thread.Sleep(150);
            Chord(ScEnter);
        });
        Assert.True(Wait(() => log.Count == 1, 12000), $"the tray menu did not run an item (icon at {x},{y}, screen {ShellNative.GetSystemMetrics(0)}x{ShellNative.GetSystemMetrics(1)}, foreground {WinProbe.Describe(Win32Test.GetForegroundWindow())})");
        Assert.Equal("open", log[0]);
        right.Join();

        var left = Drive(() => Click(x, y));
        Assert.True(Wait(() => activated > 0), "a left click on the icon was not reported");
        left.Join();

        Assert.Equal("Quit", Desk.ChooseTrayItem(["Quit"]));
        Wait(() => log.Contains("quit"));
        Assert.Null(Desk.ChooseTrayItem(["Nothing"]));
    }

    [Fact]
    public void ANotificationShowsAndClickingItBringsTheWindowForward()
    {
        var w = Open("notified window", x: 100, y: 100);
        var behind = Open("window in front", x: 300, y: 200);
        Front(behind);
        using var tray = Desk.ShowTrayIcon("OnePlatform notification test", null, []);
        RequireTaskbarIcon();
        Front(behind);
        var clicked = new List<string>();
        Desk.ActionInvoked += (id, action) =>
        {
            clicked.Add(id + "/" + action);
            w.Activate();
        };

        var screenW = ShellNative.GetSystemMetrics(0);
        var screenH = ShellNative.GetSystemMetrics(1);

        // The toast sits above the taskbar at the right edge. Whether the shell draws it at all depends on the machine's notification
        // settings (quiet hours, a server image), so the test looks at the screen where it will click and skips if nothing appeared there.
        int clickX = screenW - 150, clickY = screenH - 150;
        var before = GrabScreen();
        Assert.True(Desk.ShowAsync(new DesktopNotification { Id = "note-1", Title = "Build finished", Body = "All 494 tests passed.", DefaultAction = "open" }).IsCompletedSuccessfully);
        Wait(() => false, 2500);
        var share = ChangedShare(before, GrabScreen(), clickX, clickY, 100, 30);
        Snap("notification");
        Assert.SkipUnless(share > 0.3, $"the shell drew no notification banner where the test clicks ({share:P0} of the pixels there changed on a {screenW}x{screenH} screen); notifications are probably switched off or held back on this machine");
        var drive = Drive(() => Click(clickX, clickY));
        Assert.True(Wait(() => clicked.Count == 1, 15000), $"clicking the notification was not reported ({share:P0} of the pixels around the click changed when it was shown)");
        Assert.Equal("note-1/open", clicked[0]);
        drive.Join();
        Assert.True(Wait(() => Win32Test.GetForegroundWindow() == Hwnd(w)), "the window was not raised");
        Snap("notification-raised");
    }

    [Fact]
    public void ANotificationWithButtonsIsATypedError()
    {
        var e = Fault<ShellUnavailableException>(Desk.ShowAsync(new DesktopNotification
        {
            Id = "x",
            Title = "t",
            Buttons = [new NotificationButton("Reply", "reply")],
        }));
        Assert.Equal("Notification buttons", e.Service);
    }
}
