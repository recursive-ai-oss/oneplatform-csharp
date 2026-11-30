using OnePlatform;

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

var failures = 0;
using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
var window = app.CreateWindow(new WindowOptions { Width = 640, Height = 480, Title = "smoke" });
failures += Check(app.Backend == PlatformBackendKind.Headless && app.Windows.Count == 1, "headless window created");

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

window.RequestSize(800, 600);
window.SetTitle("renamed");
failures += Check(window.Title == "renamed", "window title and size requests");

failures += Check(app.Clipboard.SetText("one platform") && app.Clipboard.GetText() == "one platform", "clipboard round trip");

var dialog = app.CreateWindow(new WindowOptions { Parent = window, AppId = "org.example.smoke", Decorations = DecorationPreference.None });
var popup = app.CreatePopup(window, new PopupOptions { AnchorX = 10, AnchorY = 10, AnchorWidth = 50, AnchorHeight = 20 });
failures += Check(dialog.Role == WindowRole.Dialog && popup.Role == WindowRole.Popup && popup.PositionInParent == (10, 30), "dialog and popup windows");

var map = new ActionMap();
map.Context("play", c => c.Button("jump", Key.Space));
var loaded = map.LoadText(ActionMap.FileHeader + "\njump = key:Space");
failures += Check(loaded.Problems.Count == 0 && map["jump"].Bindings.Count == 1, "action bindings load");

return failures;
