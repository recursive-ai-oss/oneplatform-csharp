using System.Collections.Concurrent;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>
/// The macOS desktop services. The shortcut parsing, the typed errors and the single-instance hand-over run everywhere; the rest drives the
/// real AppKit, Carbon and UserNotifications on a Mac. Each test opens only its own panels and status item and removes them again.
/// </summary>
[Collection("cocoa")]
public class MacDesktopTests
{
    private static bool OnMac => OperatingSystem.IsMacOS() && MacDesktop.IsSupported;

    private sealed class Rig : IDisposable
    {
        private readonly ConcurrentQueue<Action> _posted = new();

        public Rig()
        {
            App = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
            Desktop = new MacDesktop(_posted.Enqueue);
        }

        public PlatformApp App { get; }

        public MacDesktop Desktop { get; }

        /// <summary>Pumps the loop and runs what AppKit posted until <paramref name="done"/>, or the time is up.</summary>
        public bool PumpUntil(Func<bool> done, int timeoutMs = 10000)
        {
            var end = Environment.TickCount64 + timeoutMs;
            while (!done() && Environment.TickCount64 < end)
            {
                App.PumpEvents(20);
                while (App.TryGetEvent(out _))
                {
                }

                while (_posted.TryDequeue(out var work))
                {
                    work();
                }
            }

            return done();
        }

        public void RunPosted()
        {
            while (_posted.TryDequeue(out var work))
            {
                work();
            }
        }

        public void Dispose()
        {
            Desktop.Dispose();
            App.Dispose();
        }
    }

    [Theory]
    [InlineData("Ctrl+S", "s", 1UL << 20)]
    [InlineData("Ctrl+Shift+O", "o", (1UL << 20) | (1UL << 17))]
    [InlineData("Alt+F5", "\uF708", 1UL << 19)]
    [InlineData("Enter", "\r", 0UL)]
    [InlineData("", "", 0UL)]
    public void MenuShortcutsBecomeKeyEquivalents(string shortcut, string key, ulong modifiers)
    {
        var (k, m) = MacShortcut.ParseKeyEquivalent(shortcut);
        Assert.Equal(key, k);
        Assert.Equal(modifiers, m);
    }

    [Fact]
    public void HotkeyTriggersBecomeVirtualKeyCodesAndCarbonModifiers()
    {
        var (code, modifiers, shown) = MacShortcut.ParseHotkey("CTRL+ALT+d");
        Assert.Equal(2u, code);
        Assert.Equal(4096u | 2048u, modifiers);
        Assert.Equal("Control+Option+D", shown);
        Assert.Equal(256u | 512u, MacShortcut.ParseHotkey("META+SHIFT+F1").Modifiers);
    }

    [Theory]
    [InlineData("CTRL+ALT")]
    [InlineData("CTRL+€")]
    public void ATriggerWithoutAKnownKeyIsRefusedByName(string trigger)
    {
        var ex = Assert.Throws<ShellUnavailableException>(() => MacShortcut.ParseHotkey(trigger));
        Assert.Equal("Global hotkeys", ex.Service);
        Assert.Contains("does not name a key", ex.Requirement);
    }

    [Fact]
    public void TheServicesNameTheirRequirementWhereTheyCannotRun()
    {
        Assert.SkipWhen(OnMac, "this is the platform they run on");
        var ex = Assert.Throws<ShellUnavailableException>(() => new MacDesktop(_ => { }));
        Assert.Contains("Apple silicon", ex.Requirement);
        Assert.IsAssignableFrom<PlatformException>(ex);
    }

    [Fact]
    public async Task ALongTemporaryFolderFallsBackToAShortOneInsteadOfThrowing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows keeps its per-user temporary folder");
        var id = "org.example.Long" + Guid.NewGuid().ToString("N");
        var longRoot = Path.Combine(Path.GetTempPath(), new string('d', 120));
        var received = new TaskCompletionSource<ActivationRequest>();
        using var first = LocalSingleInstance.Acquire(id, ["first"], a => received.TrySetResult(a), longRoot);
        Assert.True(first.IsPrimary);
        Assert.False(Directory.Exists(longRoot));
        using var second = LocalSingleInstance.Acquire(id, ["again"], _ => { }, longRoot);
        Assert.False(second.IsPrimary);
        Assert.Equal(["again"], (await received.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Arguments);
    }

    [Fact]
    public async Task ASecondLaunchHandsItsArgumentsToTheFirst()
    {
        var id = "org.example.Single" + Guid.NewGuid().ToString("N");
        var received = new TaskCompletionSource<ActivationRequest>();
        using var first = LocalSingleInstance.Acquire(id, ["first"], a => received.TrySetResult(a));
        Assert.True(first.IsPrimary);

        using var second = LocalSingleInstance.Acquire(id, ["--open", "a b.txt", "demo://x/1"], _ => { });
        Assert.False(second.IsPrimary);
        var request = await received.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(["--open", "a b.txt", "demo://x/1"], request.Arguments);
        Assert.Equal(ActivationKind.Open, request.Kind);
        Assert.Equal(["demo://x/1"], request.Uris);
    }

    [Fact]
    public async Task ALaunchWithoutUrisIsAnActivationAndTheSocketIsFreedOnDispose()
    {
        var id = "org.example.Single" + Guid.NewGuid().ToString("N");
        var received = new TaskCompletionSource<ActivationRequest>();
        var first = LocalSingleInstance.Acquire(id, [], a => received.TrySetResult(a));
        using (var second = LocalSingleInstance.Acquire(id, ["x"], _ => { }))
        {
            Assert.False(second.IsPrimary);
        }

        Assert.Equal(ActivationKind.Activate, (await received.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Kind);
        first.Dispose();
        using var again = LocalSingleInstance.Acquire(id, [], _ => { });
        Assert.True(again.IsPrimary);
    }

    [Fact]
    public void ALaunchWhileTheRunningCopyIsBusyIsNotLost()
    {
        var id = "org.example.Single" + Guid.NewGuid().ToString("N");
        using var handling = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var second = new ManualResetEventSlim();
        using var first = LocalSingleInstance.Acquire(id, [], a =>
        {
            if (a.Arguments[0] == "one")
            {
                handling.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            }
            else
            {
                second.Set();
            }
        });
        using (LocalSingleInstance.Acquire(id, ["one"], _ => { }))
        {
        }

        Assert.True(handling.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // The running copy cannot answer while its handler runs, so this launch gives up waiting for it, sends and goes.
        using (var late = LocalSingleInstance.Acquire(id, ["two"], _ => { }))
        {
            Assert.False(late.IsPrimary);
        }

        release.Set();
        Assert.True(second.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void MenuBarItemsAreChosenLikeAClick() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var log = new List<string>();
        TrayMenuItem Item(string label, bool enabled = true, string? shortcut = null) =>
            new() { Label = label, Enabled = enabled, Shortcut = shortcut, Click = () => log.Add(label) };

        rig.Desktop.SetMenuBar(
        [
            new NativeMenu("File",
            [
                Item("Open", shortcut: "Ctrl+O"),
                TrayMenuItem.Separator(),
                Item("Locked", enabled: false),
                new TrayMenuItem { Label = "Recent", Children = [Item("one.txt"), Item("two.txt")] },
                new TrayMenuItem { Label = "Pinned", Checked = true, Click = () => log.Add("Pinned") },
            ]),
        ]);

        var json = rig.Desktop.DescribeMenuBar();
        Console.WriteLine("[mac] menu bar: " + json);
        Assert.Contains("\"title\":\"File\"", json);
        Assert.Contains("\"key\":\"o\"", json);
        Assert.Contains("\"separator\":true", json);
        Assert.Contains("\"checked\":true", json);
        Assert.Contains("\"title\":\"two.txt\"", json);

        Assert.Equal("Open", rig.Desktop.ChooseMenuItem(["File", "Open"]));
        Assert.Equal("two.txt", rig.Desktop.ChooseMenuItem(["File", "Recent", "two.txt"]));
        Assert.Null(rig.Desktop.ChooseMenuItem(["File", "Locked"]));
        Assert.Null(rig.Desktop.ChooseMenuItem(["File", "Missing"]));
        Assert.Empty(log);
        rig.RunPosted();
        Assert.Equal(["Open", "two.txt"], log);

        // A second menu bar replaces the first and the old actions are gone.
        rig.Desktop.SetMenuBar([new NativeMenu("Go", [Item("Home")])]);
        Assert.Null(rig.Desktop.ChooseMenuItem(["File", "Open"]));
        Assert.Equal("Home", rig.Desktop.ChooseMenuItem(["Go", "Home"]));
        Assert.DoesNotContain("\"title\":\"File\"", rig.Desktop.DescribeMenuBar());
    });

    [Fact]
    public void AStatusItemShowsItsMenuAndGoesAway() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var quit = 0;
        Assert.Null(rig.Desktop.DescribeStatusItem());
        var item = rig.Desktop.ShowStatusItem("Test item", "no-such-image", [new TrayMenuItem { Label = "Quit", Click = () => quit++ }, TrayMenuItem.Separator()]);

        var json = rig.Desktop.DescribeStatusItem();
        Assert.NotNull(json);
        Assert.Contains("\"visible\":true", json);
        Assert.Contains("\"hasWindow\":true", json);
        Console.WriteLine("[mac] status item: " + json);
        Assert.Contains("\"title\":\"Quit\"", json);

        Assert.Equal("Quit", rig.Desktop.ChooseMenuItem(["tray", "Quit"]));
        rig.RunPosted();
        Assert.Equal(1, quit);

        item.Dispose();
        Assert.Null(rig.Desktop.DescribeStatusItem());
        item.Dispose();
    });

    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("save")]
    public void APanelOpensFromCodeAndCancels(string kind) => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var options = new FileChooserOptions
        {
            Title = "OnePlatform test panel",
            CurrentFolder = Path.GetTempPath(),
            CurrentName = "note.txt",
            Filters = [new FileFilter { Name = "Text", Globs = ["*.txt"] }],
        };
        var task = kind switch
        {
            "file" => rig.Desktop.OpenFileAsync(options),
            "folder" => rig.Desktop.OpenFolderAsync(options),
            _ => rig.Desktop.SaveFileAsync(options),
        };
        Assert.True(rig.Desktop.IsPanelOpen);

        // Only one at a time, and the failure comes through the task.
        var second = rig.Desktop.OpenFileAsync(options);
        Assert.True(second.IsFaulted);
        Assert.IsType<InvalidOperationException>(second.Exception!.InnerException);

        rig.PumpUntil(() => false, 300);
        Assert.False(task.IsCompleted);
        Assert.True(rig.Desktop.EndPanel(accept: false));
        Assert.True(rig.PumpUntil(() => task.IsCompleted));
        var result = task.Result;
        Assert.True(result.Cancelled);
        Assert.Empty(result.Uris);
        Assert.False(rig.Desktop.IsPanelOpen);
        Assert.False(rig.Desktop.EndPanel(accept: false));
    });

    [Fact]
    public void APanelFilterThatIsNotAnExtensionIsRefusedBeforeAnythingOpens() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var task = rig.Desktop.OpenFileAsync(new FileChooserOptions { Filters = [new FileFilter { Name = "Odd", Globs = ["report*"] }] });
        Assert.True(task.IsFaulted);
        Assert.IsType<ArgumentException>(task.Exception!.InnerException);
        Assert.False(rig.Desktop.IsPanelOpen);
    });

    [Fact]
    public void AHotkeyPressReachesTheHandlerThroughTheSystemEvent() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var pressed = new List<string>();
        rig.Desktop.Activated += (id, _) => pressed.Add(id);

        var bound = rig.Desktop.BindAsync([new GlobalShortcut { Id = "toggle", Description = "Toggle", PreferredTrigger = "CTRL+ALT+SHIFT+META+F12" }]).Result;
        Assert.Equal("Control+Option+Shift+Command+F12", Assert.Single(bound).TriggerDescription);

        Assert.True(rig.Desktop.PressHotkey("toggle"));
        Assert.Empty(pressed);
        rig.RunPosted();
        Assert.Equal(["toggle"], pressed);

        Assert.False(rig.Desktop.PressHotkey("unknown"));

        // Binding the id again moves it to the new keys and the handler still fires once per press.
        rig.Desktop.BindAsync([new GlobalShortcut { Id = "toggle", Description = "Toggle", PreferredTrigger = "CTRL+ALT+SHIFT+META+F11" }]).Wait();
        Assert.True(rig.Desktop.PressHotkey("toggle"));
        rig.RunPosted();
        Assert.Equal(["toggle", "toggle"], pressed);

        rig.Desktop.Dispose();
        Assert.False(rig.Desktop.PressHotkey("toggle"));
    });

    [Fact]
    public void HotkeysThatCannotBeBoundThrowTypedErrorsThroughTheTask() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var none = rig.Desktop.BindAsync([new GlobalShortcut { Id = "x", Description = "x" }]);
        var ex = Assert.IsType<ShellUnavailableException>(none.Exception!.InnerException);
        Assert.Equal("Global hotkeys", ex.Service);
        Assert.Contains("PreferredTrigger", ex.Requirement);

        var bad = rig.Desktop.BindAsync([new GlobalShortcut { Id = "y", Description = "y", PreferredTrigger = "CTRL+€" }]);
        Assert.IsType<ShellUnavailableException>(bad.Exception!.InnerException);
    });

    [Fact]
    public void NotificationsNeedAnAppBundleAndSayWhat() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var rig = new Rig();
        var task = rig.Desktop.ShowAsync(new DesktopNotification { Id = "t1", Title = "Test", Body = "Not shown" });
        var ex = Assert.IsType<ShellUnavailableException>(task.Exception!.InnerException);
        Assert.Equal("Notifications", ex.Service);
        Assert.Contains("app bundle", ex.Requirement);
        Assert.IsType<ShellUnavailableException>(rig.Desktop.CloseAsync("t1").Exception!.InnerException);
    });
}
