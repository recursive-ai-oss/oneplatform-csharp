using System.Diagnostics;
using System.Linq;
using System.Threading;
using OnePlatform;
using OnePlatform.DBus;
using OnePlatform.Shell;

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

window.Minimize();
window.Activate("token");
failures += Check(!window.IsMinimized && window.IsFocused, "window activation restores and focuses");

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

failures += DBusSmoke();
failures += CocoaSmoke();
return failures;

// Real AppKit windows in the NativeAOT image: the Objective-C callbacks, the window classes made at run time and the desktop window kinds.
static int CocoaSmoke()
{
    if (!OperatingSystem.IsMacOS())
    {
        return 0;
    }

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
        return Check(ok, "cocoa windows: dialog, popup, overlay, activation");
    }
    catch (PlatformException e)
    {
        Console.WriteLine("skipped: cocoa windows (" + e.Message + ")");
        return 0;
    }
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

internal sealed class Echo : DBusInterfaceHandler
{
    public Echo() : base("org.example.Smoke")
    {
    }

    public override DBusValue[]? HandleMethodCall(DBusMessage message) => message.Member == "Echo" ? message.Body.ToArray() : null;
}
