using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Linq;
using System.Threading;
using OnePlatform;
using OnePlatform.Accessibility;
using OnePlatform.Cocoa;
using OnePlatform.DBus;
using OnePlatform.Printing;
using OnePlatform.Network;
using OnePlatform.Security;
using OnePlatform.Shell;
using OnePlatform.Spelling;
using OnePlatform.Speech;
using OnePlatform.SystemDesktop;

// Roots the headless backend, input injection, the clipboard, gamepads and the action map in a NativeAOT publish.
// Any trim or AOT warning fails the publish; any wrong answer here exits non-zero.
static int Check(bool ok, string what)
{
    if (!ok)
    {
        Console.Error.WriteLine("FAILED: " + what);
        return 1;
    }

    Console.WriteLine("ok: " + what);
    return 0;
}

static bool ThrowsNotSupported(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (NotSupportedException)
    {
        return true;
    }
}

var failures = 0;
using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
var window = app.CreateWindow(new WindowOptions { Width = 640, Height = 480, Title = "smoke" });
failures += Check(app.Backend == PlatformBackendKind.Headless && app.Windows.Count == 1, "headless window created");
window.Hide();
failures += Check(window.CanHide && !window.IsVisible, "a headless window hides");
window.Show();
failures += Check(window.IsVisible && app.GetDisplays().Count == 0 && !window.CanShowWindowMenu, "a headless window shows again and has no display list");

// Clipboard formats, the portal parent name and the colour chooser answer.
var content = new ClipboardContent { Text = "t", Html = "<b>x</b>", Files = ["/tmp/a b.txt"] };
content.SetData("application/x-smoke", [1, 2]);
failures += Check(
    app.Clipboard.Set(content) && app.Clipboard.GetHtml() == "<b>x</b>" && app.Clipboard.GetFiles() is { Count: 1 } files && files[0] == "/tmp/a b.txt" && app.Clipboard.GetData("application/x-smoke") is { Length: 2 },
    "clipboard carries HTML, files and a custom format");
failures += Check(window.GetPortalParent().Length == 0, "a headless window has no portal parent name");
failures += Check(
    PixelRect.Bounds([new PixelRect(2, 2, 3, 3), new PixelRect(50, 60, 10, 10), new PixelRect(-9, -9, 2, 2)], 100, 100) == new PixelRect(2, 2, 58, 68)
    && !window.CanPresentPixels && ThrowsNotSupported(() => window.PresentPixels(new byte[16], 2, 2, [new PixelRect(0, 0, 1, 1)])),
    "pixel rectangles clip and join, and a window without a pixel surface refuses a rectangle present");
if (!ColorChooser.IsAvailable)
{
    var chooser = ColorChooser.PickAsync(new ColorChooserOptions());
    failures += Check(chooser.IsFaulted && chooser.Exception!.InnerException is ShellUnavailableException, "no colour chooser says so with a typed exception");
}

// Taskbar status, links, permissions, autostart query and transparent windows.
window.SetTaskbarProgress(TaskbarProgressState.Normal, 0.5);
window.SetBadgeCount(2);
failures += Check(window.TaskbarState == TaskbarProgressState.Normal && window.TaskbarFraction == 0.5 && window.BadgeCount == 2, "taskbar status recorded");
failures += Check(UrlSchemes.IsValidScheme("smoke") && !UrlSchemes.IsValidScheme("https") && UrlSchemes.FromArguments(["x", "smoke:a"], "smoke").Count == 1, "URL scheme helpers");
failures += Check(app.PostUrl("smoke:open") && UrlSchemeManifests.AndroidIntentFilter("smoke").Contains("smoke", StringComparison.Ordinal), "URL events and manifests");
var smokeFile = Path.Combine(Path.GetTempPath(), "oneplatform-aot-doc-" + Environment.ProcessId + ".txt");
File.WriteAllText(smokeFile, "doc");
try
{
    failures += Check(Documents.FromArguments(["--x", smokeFile]).Count == 1 && app.PostDocument(smokeFile) && !app.PostDocument("nope"), "document arguments and events");
}
finally
{
    File.Delete(smokeFile);
}

failures += Check(DocumentTypes.IsMime("text/markdown") && !DocumentTypes.IsMime("text"), "document type checks");
failures += Check(app.GetPermissionStatusAsync(PermissionKind.Camera).GetAwaiter().GetResult() == PermissionStatus.Granted, "permission status");

// Position and "confirm it's you" off phones: the typed answers, in the native image.
failures += Check(UserPresence.CanConfirm() == UserPresenceResult.NotAvailable && UserPresence.ConfirmAsync("smoke").GetAwaiter().GetResult() == UserPresenceResult.NotAvailable || OperatingSystem.IsMacOS(), "no biometric prompt is reported as not available");
failures += Check(Geolocation.IsSupported == (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && new GeolocationOptions().Timeout == TimeSpan.FromSeconds(30), "geolocation support and defaults");
failures += Check(Autostart.Query("dev.oneplatform.smoke") is AutostartState.Disabled or AutostartState.Unknown, "autostart query");
failures += Check(app.CreateWindow(new WindowOptions { Transparent = true }).IsTransparent, "transparent window");

window.Minimize();
window.Activate("token");
failures += Check(!window.IsMinimized && window.IsFocused, "window activation restores and focuses");

window.SetCursor(SystemCursor.Text);
failures += Check(window.Cursor == SystemCursor.Text && !window.CursorShapesSupported, "headless window records the pointer shape");

var injector = app.Injector;
injector.Key(window.Id, Key.A, true);
injector.PointerMove(window.Id, 12, 34);
injector.PointerButton(window.Id, MouseButton.Left, true);
injector.Text(window.Id, "héllo");
injector.Wheel(window.Id, 0, 1);
var gamepad = injector.GamepadConnect();
injector.GamepadButton(gamepad, GamepadButton.South, true);
failures += Check(app.Input.IsKeyDown(Key.A) && app.Input.IsButtonDown(MouseButton.Left) && app.Input.PointerX == 12,
    "injected keys and pointer reach the input state");

var events = 0;
while (app.TryGetEvent(out _))
{
    events++;
}

failures += Check(events > 0, "injected input arrives as events");

window.SetTextInput(true, new TextInputOptions { Keyboard = KeyboardType.Email, ReturnKey = ReturnKey.Next }, 1, 2, 3, 4);
injector.KeyboardChanged(window.Id, 200);
injector.Swipe(window.Id, 1, 1, 9, 9, 3);
injector.Pinch(window.Id, 50, 50, 10, 30, 2);
failures += Check(window.TextInputOptions.Keyboard == KeyboardType.Email && window.KeyboardHeight == 200 && window.ContentInsets.Bottom == 200
    && window.VisibleArea.Height == window.Height - 200, "soft keyboard options, height and visible area");

injector.Gesture(window.Id, GestureKind.Pinch, GesturePhase.Update, 2, 1.5f, 10f);
var gestured = false;
while (app.TryGetEvent(out var gesture))
{
    gestured |= gesture is { Kind: PlatformEventKind.TouchpadGesture, Gesture: GestureKind.Pinch, GestureScale: 1.5f };
}

failures += Check(gestured && window.TouchpadGestures.HasFlag(GestureSupport.Pinch), "an injected pinch arrives with its scale and the window advertises it");

window.RequestSize(800, 600);
window.SetTitle("renamed");
failures += Check(window.Title == "renamed", "window title and size requests");

failures += Check(app.Clipboard.SetText("one platform") && app.Clipboard.GetText() == "one platform", "clipboard round trip");

var imagePixels = new byte[] { 1, 2, 3, 255, 4, 5, 6, 128 };
var imagePng = ImageFormats.EncodePng(2, 1, imagePixels);
failures += Check(app.Clipboard.SetImage(imagePng) && app.Clipboard.GetImage() is { } pasted && ImageFormats.TryDecodePng(pasted, out _, out _, out var pastedPixels) && pastedPixels.AsSpan().SequenceEqual(imagePixels)
    && ImageFormats.TryDecodeDib(ImageFormats.EncodeDibV5(2, 1, imagePixels), out _, out _, out var dibPixels) && dibPixels.AsSpan().SequenceEqual(imagePixels), "a clipboard image and a bitmap round trip");

app.Power.SetIdleThreshold(TimeSpan.FromSeconds(30));
app.Power.Simulate(PowerEventKind.UserIdle);
app.Power.Simulate(PowerEventKind.PowerSourceChanged, PowerSource.Battery);
var powerSeen = 0;
app.PumpEvents();
while (app.TryGetEvent(out var powerEvent))
{
    powerSeen += powerEvent.Kind == PlatformEventKind.Power ? 1 : 0;
}

failures += Check(powerSeen == 2 && app.Power.Status.Source == PowerSource.Battery, "simulated power events arrive");

var dialog = app.CreateWindow(new WindowOptions { Parent = window, AppId = "org.example.smoke", Decorations = DecorationPreference.None });
var popup = app.CreatePopup(window, new PopupOptions { AnchorX = 10, AnchorY = 10, AnchorWidth = 50, AnchorHeight = 20 });
failures += Check(dialog.Role == WindowRole.Dialog && popup.Role == WindowRole.Popup && popup.PositionInParent == (10, 30), "dialog and popup windows");

var map = new ActionMap();
map.Context("play", c => c.Button("jump", Key.Space));
var loaded = map.LoadText(ActionMap.FileHeader + "\njump = key:Space");
failures += Check(loaded.Problems.Count == 0 && map["jump"].Bindings.Count == 1, "action bindings load");

window.Accessibility.Provider = new SmokeProvider();
window.Accessibility.NotifyNameChanged(2);
window.Accessibility.Flush();
failures += Check(!window.Accessibility.IsSupported && !window.Accessibility.IsActive && window.Accessibility.Provider is SmokeProvider, "accessibility provider on a window without a bridge");

failures += DBusSmoke();
failures += PrintSmoke();
failures += CocoaSmoke();
failures += Win32Smoke();
failures += UiaSmoke();
failures += LocalSingleInstanceSmoke();
// System-wide input and display capture: the typed errors, the PNG reader the portal path uses, and click-through overlays.
{
    var typed = false;
    try
    {
        using var input = SystemInput.Open(new SystemInputOptions { Backend = SystemInputBackend.XTest, DisplayName = ":59998" });
    }
    catch (ShellUnavailableException)
    {
        typed = true;
    }

    failures += Check(typed || !OperatingSystem.IsLinux(), "system input on an unreachable X display is a typed error");
    typed = false;
    try
    {
        _ = ScreenCapture.GetDisplays(new ScreenCaptureOptions { Backend = ScreenCaptureBackend.X11, DisplayName = ":59998" });
    }
    catch (ShellUnavailableException)
    {
        typed = true;
    }

    failures += Check(typed || !OperatingSystem.IsLinux(), "display capture on an unreachable X display is a typed error");
    var px = new byte[4 * 4 * 4];
    for (var i = 0; i < px.Length; i++)
    {
        px[i] = (byte)(i * 3);
    }

    var back = OnePlatform.SystemDesktop.PngReader.Decode(new ScreenshotImage(4, 4, px).ToPng());
    failures += Check(back.Width == 4 && back.Height == 4 && back.Pixels.Span[0] == 0 && back.Pixels.Span[4] == 12, "a PNG decodes back to its pixels");
    var overlay = app.CreateWindow(new WindowOptions { Overlay = new OverlayOptions { ClickThrough = true, Keyboard = OverlayKeyboard.None } });
    failures += Check(overlay.ClickThrough && overlay.Role == WindowRole.Overlay, "a click-through overlay reports it");
}

// Menus: the headless window has no menu service, so both calls say so with their typed errors, and the Menu key still asks for a menu.
var menuUnavailable = false;
try
{
    _ = window.ShowContextMenuAsync([new NativeMenuItem(1, "Copy")], 0, 0);
}
catch (ContextMenuUnavailableException)
{
    menuUnavailable = true;
}

var textMenuUnavailable = false;
try
{
    window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Copy), new ScreenRect(0, 0, 1, 1));
}
catch (TextEditMenuUnavailableException)
{
    textMenuUnavailable = true;
}

app.Injector.KeyPress(window.Id, Key.Menu);
var asked = false;
while (app.TryGetEvent(out var queued))
{
    asked |= queued.Kind == PlatformEventKind.ContextMenuRequested;
}

failures += Check(menuUnavailable && textMenuUnavailable && !window.IsContextMenuSupported && window.TestHooks.OpenContextMenu is null, "menus report not available on the headless window");
failures += Check(asked && PlatformInput.LongPressTimeout > TimeSpan.Zero, "the Menu key asks for a context menu; the long-press delay is set");

// System appearance: the headless defaults, an override and its event, the helper-text parser, and the portal source with no bus to talk to.
failures += Check(app.Appearance == SystemAppearance.Default && !app.AppearanceSource.IsLive, "headless appearance is the defaults");
app.OverrideAppearance(SystemAppearance.Default with { ColorScheme = ColorScheme.Dark, TextScale = 1.5 });
var appearanceEvents = 0;
while (app.TryGetEvent(out var queued))
{
    appearanceEvents += queued.Kind == PlatformEventKind.AppearanceChanged ? 1 : 0;
}

failures += Check(appearanceEvents == 1 && app.Appearance.ColorScheme == ColorScheme.Dark, "overriding the appearance queues an event");
failures += Check(AppearanceText.Parse("scheme=dark;scale=1.3;pointer=coarse").TextScale == 1.3, "the helper text parses");
using (var portal = new PortalAppearanceSource("unix:path=/nonexistent/oneplatform-bus", () => null))
{
    failures += Check(!portal.Availability.IsLive && portal.Read() == SystemAppearance.Default, "the portal source without a bus reports defaults");
}

// Drag and drop: an injected drag through the offer, the answer, the data and the drop result; a drag started and ended by the test hooks.
window.AcceptDrops = true;
while (app.TryGetEvent(out _))
{
}

var dragged = new DragData { Text = "words" };
dragged.Files.Add(OperatingSystem.IsWindows() ? @"C:\tmp\a b.txt" : "/tmp/a b.txt");
var enteredDrag = window.TestHooks.DragEnter(dragged, DragActions.Copy | DragActions.Move, 5, 6);
DragOffer? dragOffer = null;
while (app.TryGetEvent(out var queued))
{
    if (queued.Kind == PlatformEventKind.DragEnter)
    {
        dragOffer = queued.Drag;
    }
}

dragOffer?.Accept(DragActions.Copy);
window.TestHooks.Drop(5, 6);
var droppedFiles = dragOffer is null ? [] : dragOffer.ReadFilesAsync().GetAwaiter().GetResult();
failures += Check(enteredDrag && dragOffer is not null && window.TestHooks.DragAnswer == DragActions.Copy && droppedFiles.Count == 1 && dragOffer.ReadTextAsync().GetAwaiter().GetResult() == "words", "a drag injected into the headless window reaches the app with its data");
var startedDrag = window.StartDragAsync(dragged, DragActions.Copy);
failures += Check(window.TestHooks.StartedDrag is not null && window.TestHooks.CompleteDrag(DragActions.Copy) && startedDrag.GetAwaiter().GetResult() == DragActions.Copy, "a drag the app starts ends with the target's action");
failures += Check(DragUri.ParseList("file:///a%20b\r\nhttps://x/\r\n"u8).Files[0] == "/a b" && DragUri.ParseHdrop(DragUri.FormatHdrop(["C:\\a"]))[0] == "C:\\a", "the URI list and HDROP parsers work in the native image");

failures += SpellingSmoke();
failures += SpeechSmoke();
failures += SecuritySmoke();

// Secret storage and opening files: with no session bus the calls end in the typed errors, and a missing path is checked first.
Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "unix:path=/nonexistent/smoke-bus");
if (OperatingSystem.IsLinux())
{
    failures += Check(!SecretStore.IsAvailableAsync().GetAwaiter().GetResult(), "the secret store reports itself unavailable without a bus");
    try
    {
        SecretStore.SetAsync("smoke", "user", "token").GetAwaiter().GetResult();
        failures += Check(false, "storing a secret without a bus throws");
    }
    catch (ShellUnavailableException e)
    {
        failures += Check(e.Service == "Secret storage", "the secret store says it is unavailable");
    }
}

try
{
    FileOpener.OpenAsync("/nonexistent/smoke/file").GetAwaiter().GetResult();
    failures += Check(false, "opening a missing file throws");
}
catch (FileNotFoundException)
{
    failures += Check(true, "opening a missing file throws FileNotFound");
}

return failures;

// The Hunspell-format reader and the checker facade in the NativeAOT image: a dictionary of our own written to a temporary folder.
static int SpellingSmoke()
{
    var root = Path.Combine(Path.GetTempPath(), "oneplatform-spelling-smoke-" + Environment.ProcessId);
    try
    {
        var dictionaries = Path.Combine(root, "d");
        Directory.CreateDirectory(dictionaries);
        File.WriteAllText(Path.Combine(dictionaries, "xx_YY.aff"), "SET UTF-8\nTRY esianrtolcdugm\nREP 1\nREP ie ei\nSFX S Y 1\nSFX S 0 s .\n");
        File.WriteAllText(Path.Combine(dictionaries, "xx_YY.dic"), "3\nwalk/S\nthe\nreceive/S\n");
        using var checker = SpellChecker.Create(new SpellCheckerOptions { Language = "xx", PersonalWordsFolder = Path.Combine(root, "p"), DictionaryFolders = [dictionaries] });
        const string text = "the walks wlak";
        var ranges = checker.CheckAsync(text).GetAwaiter().GetResult();
        var suggestions = checker.SuggestAsync("recieve", 4).GetAwaiter().GetResult();
        checker.AddWord("wlak");
        var after = checker.CheckAsync(text).GetAwaiter().GetResult();
        return Check(checker.Language == "xx-YY" && ranges.Count == 1 && ranges[0] == new MisspelledRange(10, 4) && suggestions.Contains("receive") && after.Count == 0, "spell checking: Hunspell-format dictionary, ranges, suggestions and a personal word");
    }
    finally
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }
}

// Speech synthesis in the NativeAOT image: the Speech Dispatcher client against a stand-in daemon in this process (a unix socket in a
// temporary folder), so the socket reader, the SSML and the event mapping run in the native image.
static int SpeechSmoke()
{
    // Speech Dispatcher is a Linux daemon; Windows and macOS speak through their own synthesizers, which this stand-in does not cover.
    if (!OperatingSystem.IsLinux())
    {
        return 0;
    }

    var root = Path.Combine(Path.GetTempPath(), "oneplatform-speech-smoke-" + Environment.ProcessId);
    Directory.CreateDirectory(root);
    var path = Path.Combine(root, "s.sock");
    using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
    try
    {
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var server = new Thread(() =>
        {
            using var c = listener.Accept();
            var buf = new byte[4096];
            var text = new System.Text.StringBuilder();
            var data = false;
            while (true)
            {
                var n = c.Receive(buf);
                if (n == 0)
                {
                    return;
                }

                text.Append(System.Text.Encoding.UTF8.GetString(buf, 0, n));
                int nl;
                while ((nl = text.ToString().IndexOf("\r\n", StringComparison.Ordinal)) >= 0)
                {
                    var line = text.ToString(0, nl);
                    text.Remove(0, nl + 2);
                    string reply;
                    if (data)
                    {
                        if (line != ".")
                        {
                            continue;
                        }

                        data = false;
                        reply = "225-1\r\n225 OK MESSAGE QUEUED\r\n701-1\r\n701-1\r\n701 BEGIN\r\n700-1\r\n700-1\r\n700-b0_5\r\n700 INDEX_MARK\r\n702-1\r\n702-1\r\n702 END\r\n";
                    }
                    else if (line == "SPEAK")
                    {
                        data = true;
                        reply = "230 OK RECEIVING DATA\r\n";
                    }
                    else if (line == "LIST SYNTHESIS_VOICES")
                    {
                        reply = "249-Voice A\ten-US\tnone\r\n249 OK VOICE LIST SENT\r\n";
                    }
                    else if (line == "QUIT")
                    {
                        return;
                    }
                    else
                    {
                        reply = "209 OK\r\n";
                    }

                    c.Send(System.Text.Encoding.UTF8.GetBytes(reply));
                }
            }
        })
        { IsBackground = true };
        server.Start();

        Environment.SetEnvironmentVariable("SPEECHD_ADDRESS", "unix_socket:" + path);
        using var speech = SpeechSynthesizer.Create();
        var words = new List<SpeechBoundary>();
        var utterance = new SpeechUtterance("Hello <world>") { Rate = 2 };
        utterance.Boundary += words.Add;
        var first = speech.Speak(utterance);
        var result = first.Completion.Wait(TimeSpan.FromSeconds(10)) ? first.Completion.Result : SpeechError.SynthesisFailed;
        var voices = speech.Voices;
        var refused = false;
        try
        {
            Environment.SetEnvironmentVariable("SPEECHD_ADDRESS", "unix_socket:" + Path.Combine(root, "none.sock"));
            using var none = SpeechSynthesizer.Create();
        }
        catch (SpeechUnavailableException)
        {
            refused = true;
        }

        return Check(result == SpeechError.None && words.Count == 1 && words[0] == new SpeechBoundary(0, 5) && voices.Count == 1 && voices[0].Language == "en-US" && refused,
            "speech: Speech Dispatcher client speaks, reports a word and lists voices, and says unavailable when no daemon answers");
    }
    finally
    {
        Environment.SetEnvironmentVariable("SPEECHD_ADDRESS", null);
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }
}

// Real AppKit windows in the NativeAOT image: the Objective-C callbacks, the window classes made at run time and the desktop window kinds.
static int CocoaSmoke()
{
    if (!OperatingSystem.IsMacOS())
    {
        return 0;
    }

    // Real windows would appear on whoever is logged in; only a run that asked for the live desktop opens them.
    if (Environment.GetEnvironmentVariable("ONEPLATFORM_LIVE_DESKTOP") != "1")
    {
        Console.WriteLine("skipped: cocoa windows (set ONEPLATFORM_LIVE_DESKTOP=1 to open real windows)");
        return 0;
    }

    var bad = 0;
    try
    {
        using var mac = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
        var parent = mac.CreateWindow(new WindowOptions { Title = "cocoa smoke", Width = 400, Height = 300, MinWidth = 200, MinHeight = 150 });
        var dialog = mac.CreateWindow(new WindowOptions { Parent = parent, Width = 200, Height = 100 });
        var popup = mac.CreatePopup(parent, new PopupOptions { AnchorX = 10, AnchorY = 10, AnchorWidth = 50, AnchorHeight = 20, Grab = false });
        var overlay = mac.CreateWindow(new WindowOptions { Width = 120, Height = 40, Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top } });
        mac.PumpEvents();
        var ok = dialog.Role == WindowRole.Dialog && popup.Role == WindowRole.Popup && overlay.Role == WindowRole.Overlay && popup.PositionInParent == (10, 30);
        parent.Minimize();
        parent.Activate();
        mac.PumpEvents();
        bad += Check(ok, "cocoa windows: dialog, popup, overlay, activation");
        bad += MacDesktopSmoke(mac);
        bad += MacAccessibilitySmoke(mac);
        return bad;
    }
    catch (PlatformException e)
    {
        Console.WriteLine("skipped: cocoa windows (" + e.Message + ")");
        return 0;
    }
}

// The macOS desktop services in the NativeAOT image: the Objective-C target class, blocks, Carbon's hotkey handler and the typed errors.
static int MacDesktopSmoke(PlatformApp mac)
{
    var posted = new Queue<Action>();
    using var desktop = new MacDesktop(a => { lock (posted) { posted.Enqueue(a); } });
    var chosen = new List<string>();
    desktop.SetMenuBar([new NativeMenu("Smoke", [new TrayMenuItem { Label = "Go", Shortcut = "Ctrl+G", Click = () => chosen.Add("go") }])]);
    var menuOk = desktop.ChooseMenuItem(["Smoke", "Go"]) == "Go";
    using var status = desktop.ShowStatusItem("smoke", "none", [new TrayMenuItem { Label = "Quit", Click = () => chosen.Add("quit") }]);
    var statusOk = desktop.DescribeStatusItem() is { } json && json.Contains("\"Quit\"", StringComparison.Ordinal) && desktop.ChooseMenuItem(["tray", "Quit"]) == "Quit";

    var pressed = new List<string>();
    desktop.Activated += (id, _) => pressed.Add(id);
    desktop.BindAsync([new GlobalShortcut { Id = "smoke", Description = "Smoke", PreferredTrigger = "CTRL+ALT+SHIFT+META+F10" }]).GetAwaiter().GetResult();
    var pressOk = desktop.PressHotkey("smoke");

    var panel = desktop.OpenFileAsync(new FileChooserOptions { Title = "smoke" });
    var panelOpen = desktop.IsPanelOpen && desktop.EndPanel(false);
    var deadline = Environment.TickCount64 + 10000;
    while (!panel.IsCompleted && Environment.TickCount64 < deadline)
    {
        mac.PumpEvents(20);
    }

    var cancelled = panel.IsCompleted && panel.Result.Cancelled;
    var typed = desktop.ShowAsync(new DesktopNotification { Id = "smoke", Title = "smoke" }).Exception?.InnerException is ShellUnavailableException;
    while (true)
    {
        Action? work;
        lock (posted)
        {
            if (!posted.TryDequeue(out work))
            {
                break;
            }
        }

        work();
    }

    return Check(menuOk && statusOk && pressOk && panelOpen && cancelled && typed && chosen.SequenceEqual(["go", "quit"]) && pressed.SequenceEqual(["smoke"]),
        "macOS desktop services: menu bar, status item, hotkey, panel, typed error");
}

// NSAccessibility in the NativeAOT image: the element classes made at run time, the callbacks the system makes into them and the notifications.
static int MacAccessibilitySmoke(PlatformApp mac)
{
    var window = (CocoaWindow)mac.CreateWindow(new WindowOptions { Title = "accessibility smoke", Width = 300, Height = 200 });
    var provider = new SmokeProvider();
    window.Accessibility.Provider = provider;
    using var pool = new Pool();
    var children = Msg.Obj(window.ViewObject, ObjC.Sel("accessibilityChildren"));
    var count = children == 0 ? 0 : (int)Msg.UL(children, ObjC.Sel("count"));
    var button = count == 3 ? Msg.Obj(children, ObjC.Sel("objectAtIndex:"), (nuint)0) : 0;
    var roleOk = button != 0 && ObjC.ToManaged(ObjC.Send(button, "accessibilityRole")) == "AXButton" && ObjC.ToManaged(ObjC.Send(button, "accessibilityLabel")) == "Go";
    // The press is answered at once and runs when the loop next turns.
    var pressAnswered = button != 0 && Msg.Flag(button, ObjC.Sel("accessibilityPerformPress")) != 0;
    mac.PumpEvents();
    var pressed = pressAnswered && provider.Pressed;
    var frame = button == 0 ? default(OnePlatform.Cocoa.CGRect) : Msg.Ret<OnePlatform.Cocoa.CGRect>(button, ObjC.Sel("accessibilityFrame"));
    var frameOk = frame.Size.Width > 0 && frame.Size.Height > 0;
    var bridge = window.AccessibilityBridge!;
    bridge.Posted = [];
    window.Accessibility.NotifyNameChanged(2);
    window.Accessibility.Announce("smoke");
    window.Accessibility.Flush();
    var postedOk = bridge.Posted.Count == 2 && bridge.Posted[0].Notification == "AXTitleChanged";
    // Row spans: AXCellForColumnAndRow gives the spanning cell for each row it covers.
    string? CellLabel(int column, int row)
    {
        var tableElement = bridge.ElementFor(4);
        var parameter = ObjC.NSArray([Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithInteger:"), (nint)column), Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithInteger:"), (nint)row)]);
        var cell = tableElement == 0 ? 0 : Msg.Obj(tableElement, ObjC.Sel("accessibilityAttributeValue:forParameter:"), ObjC.NSString("AXCellForColumnAndRow"), parameter);
        return cell == 0 ? null : ObjC.ToManaged(ObjC.Send(cell, "accessibilityLabel"));
    }

    var spansOk = CellLabel(1, 0) == "b" && CellLabel(1, 1) == "b" && CellLabel(1, 2) == "b" && CellLabel(0, 0) == "a" && CellLabel(0, 1) == "c" && CellLabel(0, 2) == "c" && CellLabel(2, 0) is null;
    // The system's theme notification reaches the appearance observer. Distributed notifications are delivered on the process's main thread, which
    // this program runs on and a test runner's worker threads are not.
    var themeWakes = 0;
    using (var appearance = new MacAppearanceSource())
    using (var tracker = new AppearanceTracker(appearance, () => Interlocked.Increment(ref themeWakes)))
    {
        var center = ObjC.Send(ObjC.Class("NSDistributedNotificationCenter"), "defaultCenter");
        Msg.Void(center, ObjC.Sel("postNotificationName:object:"), ObjC.NSString("AppleInterfaceThemeChangedNotification"), (nint)0);
        var until = Msg.Obj(ObjC.Class("NSDate"), ObjC.Sel("dateWithTimeIntervalSinceNow:"), 1.0);
        Msg.Void(ObjC.Send(ObjC.Class("NSRunLoop"), "currentRunLoop"), ObjC.Sel("runUntilDate:"), until);
    }

    var basics = Check(themeWakes >= 1, "macOS appearance: the theme notification reaches the observer on the main thread") + Check(roleOk && pressed && frameOk && postedOk && window.Accessibility.IsSupported, "macOS accessibility: elements, press, frame, notifications");
    window.Accessibility.Provider = null;
    return basics + Check(spansOk, "macOS accessibility: AXCellForColumnAndRow returns a row-spanning cell for every row it covers");
}

// Real Win32 windows in the NativeAOT image: the window class and procedure callback, owned dialogs, popups, overlays and activation.
// Skipped where there is no desktop, such as a plain ssh session.
static int Win32Smoke()
{
    if (!OperatingSystem.IsWindows())
    {
        return 0;
    }

    try
    {
        using var win = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        var parent = win.CreateWindow(new WindowOptions { Title = "win32 smoke", Width = 400, Height = 300, MinWidth = 200, MinHeight = 150 });
        var dialog = win.CreateWindow(new WindowOptions { Parent = parent, Width = 200, Height = 100 });
        var popup = win.CreatePopup(parent, new PopupOptions { AnchorX = 10, AnchorY = 10, AnchorWidth = 50, AnchorHeight = 20, Grab = false });
        var overlay = win.CreateWindow(new WindowOptions { Width = 120, Height = 40, Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top } });
        win.PumpEvents();
        var ok = dialog.Role == WindowRole.Dialog && popup.Role == WindowRole.Popup && overlay.Role == WindowRole.Overlay && popup.PositionInParent == (10, 30);
        parent.Minimize();
        parent.Activate();
        win.PumpEvents();
        var bad = Check(ok, "win32 windows: dialog, popup, overlay, activation");
        return bad + WindowsDesktopSmoke(win, parent);
    }
    catch (PlatformException e)
    {
        Console.WriteLine("skipped: win32 windows (" + e.Message + ")");
        return 0;
    }
}

// The Windows desktop services in the NativeAOT image: the hidden window's callback, menu bars with accelerators, hotkeys, the screenshot,
// the tray icon and the generated COM wrappers of the file dialog.
static int WindowsDesktopSmoke(PlatformApp win, Window window)
{
    var bad = 0;
    var clicked = new List<string>();
    using var desktop = new WindowsDesktop(a => a());
    desktop.SetMenuBar(window, [new NativeMenu("&File", [new TrayMenuItem { Label = "&New", Shortcut = "Ctrl+N", Click = () => clicked.Add("new") }])]);
    win.PumpEvents();
    bad += Check(window.Width > 0, "windows menu bar set");
    desktop.ClearMenuBar(window);

    var hotkey = desktop.BindAsync([new GlobalShortcut { Id = "smoke", Description = "Smoke", PreferredTrigger = "CTRL+ALT+SHIFT+F11" }]);
    bad += Check(hotkey.IsCompletedSuccessfully && hotkey.Result[0].TriggerDescription == "Ctrl+Alt+Shift+F11", "windows global hotkey bound");

    var shot = desktop.CaptureWindow(window);
    bad += Check(shot.Width > 0 && shot.ToPng().Length > 8, "windows window screenshot and PNG");

    try
    {
        using var tray = desktop.ShowTrayIcon("smoke", null, [new TrayMenuItem { Label = "Go", Click = () => clicked.Add("go") }]);
        win.PumpEvents();
        bad += Check(desktop.ChooseTrayItem(["Go"]) == "Go" && clicked.Contains("go"), "windows tray icon and menu");
    }
    catch (ShellUnavailableException e)
    {
        Console.WriteLine("skipped: windows tray icon (" + e.Message + ")");
    }

    bad += Check(WindowsFileDialogs.SelfCheck(), "windows file dialog COM wrappers");
    return bad;
}

// UI Automation in the NativeAOT image: the window answers WM_GETOBJECT with its root, and the source-generated COM interfaces are called through
// their native vtables, as UI Automation does, for a property, a pattern and an action.
static unsafe int UiaSmoke()
{
    if (!OperatingSystem.IsWindows())
    {
        return 0;
    }

    try
    {
        using var win = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        var window = (Win32Window)win.CreateWindow(new WindowOptions { Title = "uia smoke", Width = 300, Height = 200 });
        var provider = new SmokeProvider();
        window.Accessibility.Provider = provider;
        _ = Win32Native.SendMessage(window.NativeHandle.Window, Win32Native.WmGetObject, 0, UiaNative.UiaRootObjectId);
        var asked = window.Accessibility.IsActive;
        var button = window.Uia!.Element(2)!;
        var pointer = UiaNative.Pointer<IRawElementProviderSimple>(button);
        var simple = ComInterfaceMarshaller<IRawElementProviderSimple>.ConvertToManaged((void*)pointer)!;
        var name = default(UiaVariant);
        var nameHr = simple.GetPropertyValue(UiaMap.NameProperty, &name);
        var text = name.Vt == UiaNative.VtBstr ? Marshal.PtrToStringBSTR((nint)name.Data) : null;
        var patternHr = simple.GetPatternProvider(UiaMap.InvokePattern, out var invokePointer);
        var invoke = ComInterfaceMarshaller<IInvokeProvider>.ConvertToManaged((void*)invokePointer)!;
        var invokeHr = invoke.Invoke();
        var failed = Check(asked && nameHr == 0 && text == "Go" && patternHr == 0 && invokeHr == 0 && provider.Pressed, "UI Automation: root answered, property, pattern and action through COM");

        // The Text pattern: the document range and the selection are read back, and a range expands to the word around it.
        var field = UiaNative.Pointer<IRawElementProviderSimple>(window.Uia!.Element(3)!);
        var fieldSimple = ComInterfaceMarshaller<IRawElementProviderSimple>.ConvertToManaged((void*)field)!;
        var textHr = fieldSimple.GetPatternProvider(UiaMap.TextPattern, out var textPointer);
        var textProvider = ComInterfaceMarshaller<ITextProvider>.ConvertToManaged((void*)textPointer)!;
        _ = textProvider.GetDocumentRange(out var documentPointer);
        var document = ComInterfaceMarshaller<ITextRangeProvider>.ConvertToManaged((void*)documentPointer)!;
        _ = document.GetText(-1, out var documentText);
        _ = document.ExpandToEnclosingUnit(2);
        _ = document.Move(2, 1, out var moved);
        _ = document.GetText(-1, out var wordText);
        failed += Check(textHr == 0 && Marshal.PtrToStringBSTR(documentText) == "Ada Lovelace" && moved == 1 && Marshal.PtrToStringBSTR(wordText) == "Lovelace", "UI Automation: Text pattern ranges through COM");

        // The Grid pattern: counts and a cell by row and column.
        var table = UiaNative.Pointer<IRawElementProviderSimple>(window.Uia!.Element(4)!);
        var tableSimple = ComInterfaceMarshaller<IRawElementProviderSimple>.ConvertToManaged((void*)table)!;
        var gridHr = tableSimple.GetPatternProvider(UiaMap.GridPattern, out var gridPointer);
        var grid = ComInterfaceMarshaller<IGridProvider>.ConvertToManaged((void*)gridPointer)!;
        _ = grid.GetRowCount(out var rows);
        _ = grid.GetColumnCount(out var columns);
        var itemHr = grid.GetItem(0, 1, out var itemPointer);
        var item = ComInterfaceMarshaller<IRawElementProviderSimple>.ConvertToManaged((void*)itemPointer)!;
        var itemName = default(UiaVariant);
        _ = item.GetPropertyValue(UiaMap.NameProperty, &itemName);
        failed += Check(gridHr == 0 && rows == 3 && columns == 2 && itemHr == 0 && Marshal.PtrToStringBSTR((nint)itemName.Data) == "b", "UI Automation: Grid pattern counts and cell through COM");

        // Row spans: "b" covers rows 0 to 2 of column 1 (the whole row group), "c" rows 1 and 2 of column 0; the last row has no cells of its own.
        string? CellName(int row, int column, out int rowSpan, out int firstRow)
        {
            rowSpan = firstRow = -1;
            if (grid.GetItem(row, column, out var pointer) != 0 || pointer == 0)
            {
                return null;
            }

            var cell = ComInterfaceMarshaller<IRawElementProviderSimple>.ConvertToManaged((void*)pointer)!;
            var value = default(UiaVariant);
            _ = cell.GetPropertyValue(UiaMap.NameProperty, &value);
            if (cell.GetPatternProvider(UiaMap.GridItemPattern, out var itemPatternPointer) == 0)
            {
                var gridItem = ComInterfaceMarshaller<IGridItemProvider>.ConvertToManaged((void*)itemPatternPointer)!;
                _ = gridItem.GetRowSpan(out rowSpan);
                _ = gridItem.GetRow(out firstRow);
            }

            return Marshal.PtrToStringBSTR((nint)value.Data);
        }

        var top = CellName(0, 1, out var topSpan, out var topRow);
        var middle = CellName(1, 1, out var middleSpan, out var middleRow);
        var last = CellName(2, 1, out var lastSpan, out var lastRow);
        var cMiddle = CellName(1, 0, out var cSpan, out var cRow);
        var cLast = CellName(2, 0, out _, out _);
        failed += Check(top == "b" && middle == "b" && last == "b" && new[] { topSpan, middleSpan, lastSpan } is [3, 3, 3] && new[] { topRow, middleRow, lastRow } is [0, 0, 0]
            && cMiddle == "c" && cLast == "c" && cSpan == 2 && cRow == 1, "UI Automation: Grid pattern returns a row-spanning cell for every row it covers, with its row and span");
        return failed;
    }
    catch (PlatformException e)
    {
        Console.WriteLine("skipped: UI Automation (" + e.Message + ")");
        return 0;
    }
}

// A second launch handed to the first over the per-user socket, in the NativeAOT image.
static int LocalSingleInstanceSmoke()
{
    var id = "org.example.smoke" + Guid.NewGuid().ToString("N");
    ActivationRequest? got = null;
    using var first = LocalSingleInstance.Acquire(id, [], r => got = r);
    using var second = LocalSingleInstance.Acquire(id, ["--open", "x://y"], _ => { });
    var deadline = Environment.TickCount64 + 5000;
    while (got is null && Environment.TickCount64 < deadline)
    {
        Thread.Sleep(10);
    }

    return Check(first.IsPrimary && !second.IsPrimary && got is { Kind: ActivationKind.Open } && got.Arguments.SequenceEqual(["--open", "x://y"]), "single instance over a local socket");
}

// Starts a private message bus, exports an object, calls it from a second connection, receives a signal and hands a second launch to the
// first instance. This is the D-Bus client and the single-instance service in the NativeAOT image.
static int DBusSmoke()
{
    if (!OperatingSystem.IsLinux())
    {
        return 0;
    }

    var config = Path.Combine(Path.GetTempPath(), "oneplatform-smoke-" + Guid.NewGuid().ToString("N") + ".conf");
    File.WriteAllText(config, "<busconfig><type>session</type><listen>unix:tmpdir=/tmp</listen><auth>EXTERNAL</auth>"
        + "<policy context=\"default\"><allow send_destination=\"*\" eavesdrop=\"true\"/><allow eavesdrop=\"true\"/><allow own=\"*\"/></policy></busconfig>");
    var info = new ProcessStartInfo("dbus-daemon", "--config-file=" + config + " --nofork --print-address=1")
    {
        RedirectStandardOutput = true,
        UseShellExecute = false,
    };
    info.Environment.Remove("DBUS_SESSION_BUS_ADDRESS");
    Process? daemon;
    try
    {
        daemon = Process.Start(info);
    }
    catch (System.ComponentModel.Win32Exception)
    {
        Console.WriteLine("skipped: dbus-daemon is not installed");
        File.Delete(config);
        return 0;
    }

    var failed = 0;
    try
    {
        var address = daemon!.StandardOutput.ReadLine()!;
        using var server = DBusConnection.Connect(address);
        using var client = DBusConnection.Connect(address);
        server.Export("/smoke", new Echo());
        var reply = client.Call(server.UniqueName, "/smoke", "org.example.Smoke", "Echo", DBusValue.FromString("héllo"), DBusValue.FromOptions(new[] { KeyValuePair.Create("k", DBusValue.FromUInt32(7)) }));
        failed += Check(reply.BodySignature == "sa{sv}" && reply.Body[0].GetString() == "héllo" && reply.Body[1].GetOptions()["k"].GetUInt32() == 7, "D-Bus call round trip");

        using var got = new ManualResetEventSlim();
        using var sub = client.Subscribe(new DBusMatchRule { Interface = "org.example.Smoke", Member = "Ping" }, _ => got.Set());
        server.EmitSignal("/smoke", "org.example.Smoke", "Ping");
        failed += Check(got.Wait(5000), "D-Bus signal delivered");

        failed += PrintPortalSmoke(address);
        failed += MenuBarSmoke(address);

        string[]? seen = null;
        string? forwardedToken = null;
        using var first = SingleInstance.Acquire(server, "org.example.Smoke", Array.Empty<string>(), r =>
        {
            forwardedToken = r.ActivationToken;
            seen = r.Arguments.ToArray();
        });
        string[] launchArgs = ["--again"];
        using var second = SingleInstance.Acquire(client, "org.example.Smoke", launchArgs, _ => { }, "smoke-token");
        var wait = Stopwatch.StartNew();
        while (seen is null && wait.ElapsedMilliseconds < 5000)
        {
            Thread.Sleep(10);
        }

        failed += Check(first.IsPrimary && !second.IsPrimary && seen is { Length: 1 } && seen[0] == "--again" && forwardedToken == "smoke-token", "single instance hand-off with an activation token");
    }
    finally
    {
        daemon!.Kill();
        daemon.WaitForExit(5000);
        daemon.Dispose();
        File.Delete(config);
    }

    return failed;
}

// A menu bar served as dbusmenu on a window that can carry the address, found through the registrar: a client reads the layout and
// activates an item, in the native image.
static int MenuBarSmoke(string address)
{
    using var shell = DBusConnection.Connect(address);
    using var appBus = DBusConnection.Connect(address);
    using var panel = DBusConnection.Connect(address);
    using var menuApp = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
    var window = menuApp.CreateWindow(new WindowOptions { Title = "menu smoke" });
    var failed = Check(LinuxMenuBar.Probe(appBus, window).Reason == GlobalMenuReason.NoMenuHost, "no global menu host is reported with its reason");
    shell.RequestName("com.canonical.AppMenu.Registrar");
    var picked = 0;
    using var bar = LinuxMenuBar.Create(appBus, window, [new NativeMenu("File", [new TrayMenuItem { Label = "Open", Shortcut = "Ctrl+O", Click = () => picked++ }])]);
    var layout = panel.Call(bar.ServiceName, bar.ObjectPath, "com.canonical.dbusmenu", "GetLayout", DBusValue.FromInt32(0), DBusValue.FromInt32(-1), DBusValue.FromStrings([])).Body[1];
    var open = layout.Items[2].Items[0].GetVariant().Items[2].Items[0].GetVariant();
    failed += Check(open.Items[1].GetOptions()["label"].GetString() == "Open" && open.Items[1].GetOptions()["shortcut"].Signature == "aas", "the menu bar layout is served");
    panel.Call(bar.ServiceName, bar.ObjectPath, "com.canonical.dbusmenu", "Event", DBusValue.FromInt32(open.Items[0].GetInt32()), DBusValue.FromString("clicked"), DBusValue.FromVariant(DBusValue.FromInt32(0)), DBusValue.FromUInt32(0));
    failed += Check(picked == 1 && window.AppMenuAddress is { } a && a.ObjectPath == bar.ObjectPath, "a menu item is activated and the window carries the address");
    return failed;
}

// The Print portal end to end in the native image: a stand-in portal answers PreparePrint with the user's choices, then reads the
// descriptor Print hands it, as a backend would.
static int PrintPortalSmoke(string address)
{
    using var desk = DBusConnection.ConnectWithUnixFds(address);
    using var client = DBusConnection.Connect(address);
    desk.RequestName("org.freedesktop.portal.Desktop");
    desk.RequestName("org.freedesktop.impl.portal.desktop.smoke"); // the backend the frontend forwards to; without one the call is refused
    byte[]? received = null;
    void Respond(DBusMessage m, params KeyValuePair<string, DBusValue>[] results)
    {
        var handle = "/org/freedesktop/portal/desktop/request/" + m.Sender![1..].Replace('.', '_') + "/" + m.Body[^1].GetOptions()["handle_token"].GetString();
        desk.Export(handle, new SmokeRequest());
        desk.EmitSignal(handle, "org.freedesktop.portal.Request", "Response", DBusValue.FromUInt32(0), DBusValue.FromOptions(results));
    }

    desk.Export("/org/freedesktop/portal/desktop", new PrintPortalStandIn(Respond, bytes => received = bytes));
    using var service = new PrintService(bus: client);
    var dialog = service.ShowDialogAsync(new PrintDialogOptions { PageCount = 3 }).GetAwaiter().GetResult();
    var settings = dialog.Session?.Settings;
    var failed = Check(!dialog.Cancelled && settings is { Copies: 2, Orientation: PrintOrientation.Landscape } && settings.PageRanges is [{ First: 2, Last: 3 }], "the print dialog's choices come back through the portal");
    var pdf = "%PDF-1.4\n% smoke\n"u8.ToArray();
    var result = dialog.Session!.PrintAsync(new PrintDocument { Title = "smoke", Pdf = pdf, PageCount = 1 }).GetAwaiter().GetResult();
    failed += Check(!result.Cancelled && received is not null && received.AsSpan().SequenceEqual(pdf), "the PDF reaches the print portal as a file descriptor");
    dialog.Session.Dispose();
    desk.ReleaseName("org.freedesktop.portal.Desktop");
    return failed;
}

// Printing on every system: the types and, where the system has a spooler, the calls that open a printer that is not there.
static int PrintSmoke()
{
    var failed = Check(new PageRange(2, 3).First == 2 && new PrintPageBitmap(1, 1, new byte[4]).Width == 1, "print value types");
    using var service = new PrintService();
    if (OperatingSystem.IsWindows())
    {
        try
        {
            service.OpenSession(new PrintSettings { Printer = "No such printer for the smoke test" });
            failed += Check(false, "an unknown Windows printer is refused");
        }
        catch (PrintException e)
        {
            failed += Check(e.Failure == PrintFailure.InvalidSettings, "an unknown Windows printer is refused with a typed error");
        }
    }
    else if (OperatingSystem.IsMacOS())
    {
        try
        {
            using var session = service.OpenSession(new PrintSettings { Copies = 2, Orientation = PrintOrientation.Landscape });
            failed += Check(session.Settings.Copies == 2 && session.Settings.Orientation == PrintOrientation.Landscape, "a macOS print session keeps its settings");
        }
        catch (ShellUnavailableException e)
        {
            Console.WriteLine("skipped: macOS printing (" + e.Message + ")");
        }
    }

    return failed;
}

// Hashes, HMAC, random bytes and the HTTP handler in the NativeAOT image (off Android these are the runtime's own types).
static int SecuritySmoke()
{
    var abc = "abc"u8;
    var sha = Convert.ToHexString(PlatformCrypto.Hash(PlatformHashAlgorithm.Sha256, abc)).ToLowerInvariant();
    var mac = Convert.ToHexString(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, "Jefe"u8, "what do ya want for nothing?"u8)).ToLowerInvariant();
    var f = Check(sha == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" && mac == "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843", "SHA-256 and HMAC match their standard vectors in the native image");
    f += Check(!PlatformCrypto.GetBytes(32).AsSpan().SequenceEqual(PlatformCrypto.GetBytes(32)) && PlatformHttp.CreateHandler() is not null, "random bytes and the HTTP handler work in the native image");
    var ecPub = OnePlatform.Tests.SignatureVectors.EcPublic();
    var ecSig = PlatformCrypto.EcdsaP256Sign(OnePlatform.Tests.SignatureVectors.EcPrivate(), abc);
    var rsaSig = PlatformCrypto.RsaSign(OnePlatform.Tests.SignatureVectors.RsaPrivate, abc, PlatformRsaPadding.Pss);
    f += Check(PlatformCrypto.EcdsaP256Verify(ecPub, "sample"u8, Convert.FromHexString(OnePlatform.Tests.SignatureVectors.R + OnePlatform.Tests.SignatureVectors.S))
        && PlatformCrypto.EcdsaP256Verify(ecPub, abc, ecSig) && PlatformCrypto.RsaVerify(OnePlatform.Tests.SignatureVectors.RsaPublic, abc, rsaSig, PlatformRsaPadding.Pss)
        && PlatformCrypto.RsaVerify(OnePlatform.Tests.SignatureVectors.RsaPublic, OnePlatform.Tests.SignatureVectors.Message, OnePlatform.Tests.SignatureVectors.RsaPkcs1Signature),
        "ECDSA P-256 and RSA signatures sign and verify in the native image");
    return f;
}

internal sealed class SmokeRequest : DBusInterfaceHandler
{
    public SmokeRequest() : base("org.freedesktop.portal.Request")
    {
    }

    public override DBusValue[]? HandleMethodCall(DBusMessage message) => message.Member == "Close" ? [] : null;
}

internal sealed class PrintPortalStandIn(Action<DBusMessage, KeyValuePair<string, DBusValue>[]> respond, Action<byte[]> keep) : DBusInterfaceHandler("org.freedesktop.portal.Print")
{
    public override DBusValue? GetProperty(string name) => name == "version" ? DBusValue.FromUInt32(4) : null;

    public override DBusValue[]? HandleMethodCall(DBusMessage message)
    {
        var handle = "/org/freedesktop/portal/desktop/request/" + message.Sender![1..].Replace('.', '_') + "/" + message.Body[^1].GetOptions()["handle_token"].GetString();
        switch (message.Member)
        {
            case "PreparePrint":
                respond(message,
                [
                    new("settings", DBusValue.FromOptions([new("n-copies", DBusValue.FromString("2")), new("orientation", DBusValue.FromString("landscape")), new("print-pages", DBusValue.FromString("ranges")), new("page-ranges", DBusValue.FromString("1-2"))])),
                    new("page-setup", DBusValue.FromOptions([])),
                    new("token", DBusValue.FromUInt32(5)),
                ]);
                return [DBusValue.FromObjectPath(handle)];
            case "Print":
                using (var fd = message.UnixFds[(int)message.Body[2].GetUInt32()])
                using (var stream = new FileStream(fd, FileAccess.Read, 1))
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    keep(memory.ToArray());
                }

                respond(message, []);
                return [DBusValue.FromObjectPath(handle)];
            default:
                return null;
        }
    }
}

internal sealed class Echo : DBusInterfaceHandler
{
    public Echo() : base("org.example.Smoke")
    {
    }

    public override DBusValue[]? HandleMethodCall(DBusMessage message) => message.Member == "Echo" ? message.Body.ToArray() : null;
}

// A window with one button, for the accessibility smoke.
internal sealed class SmokeProvider : IAccessibilityProvider
{
    public bool Pressed { get; private set; }

    public int RootId => 1;

    public int FocusedId => 0;

    public AccessibleNode? GetNode(int id) => id switch
    {
        1 => new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Name = "smoke", Bounds = new(0, 0, 300, 200), Children = [2, 3, 4] },
        2 => new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Button, Name = "Go", Bounds = new(10, 10, 80, 30), Actions = AccessibleActions.Press },
        3 => new AccessibleNode { Id = 3, ParentId = 1, Role = AccessibleRole.TextField, Name = "Name", Text = "Ada Lovelace", SelectionStart = 4, SelectionEnd = 7, Bounds = new(10, 50, 200, 30) },
        4 => new AccessibleNode { Id = 4, ParentId = 1, Role = AccessibleRole.Table, Name = "Grid", Bounds = new(10, 90, 200, 60), Children = [11] },
        5 => new AccessibleNode { Id = 5, ParentId = 11, Role = AccessibleRole.Row, Bounds = new(10, 90, 200, 30), Children = [6, 7] },
        6 => new AccessibleNode { Id = 6, ParentId = 5, Role = AccessibleRole.Cell, Name = "a", Bounds = new(10, 90, 100, 30) },
        7 => new AccessibleNode { Id = 7, ParentId = 5, Role = AccessibleRole.Cell, Name = "b", RowSpan = 3, Bounds = new(110, 90, 100, 90) },
        11 => new AccessibleNode { Id = 11, ParentId = 4, Role = AccessibleRole.RowGroup, Bounds = new(10, 120, 200, 60), Children = [5, 12, 13] },
        12 => new AccessibleNode { Id = 12, ParentId = 11, Role = AccessibleRole.Row, Bounds = new(10, 120, 200, 30), Children = [14] },
        13 => new AccessibleNode { Id = 13, ParentId = 11, Role = AccessibleRole.Row, Bounds = new(10, 150, 200, 30) },
        14 => new AccessibleNode { Id = 14, ParentId = 12, Role = AccessibleRole.Cell, Name = "c", RowSpan = 2, Bounds = new(10, 120, 100, 60) },
        _ => null,
    };

    public int HitTest(float x, float y) => 0;

    public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args)
    {
        Pressed |= id == 2 && action == AccessibleAction.Press;
        return true;
    }
}
