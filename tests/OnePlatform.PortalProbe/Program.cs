// Usage:
//   PortalProbe call <feature>...     features: openfile savefile openfolder openurl notify screenshot shortcuts (default: all)
//                                     uses DBUS_SESSION_BUS_ADDRESS; each call has a 30 s cap and a fresh connection
//   PortalProbe serve silent|dialog|answer
//                                     a stand-in portal frontend. `silent`: accepts requests, never sends a Response, and no portal backend is on
//                                     the bus. `dialog`: the same with a backend on the bus (a dialog the user has not closed). `answer`: backend, answers.
using System.Diagnostics;
using OnePlatform.DBus;
using OnePlatform.Printing;
using OnePlatform.Shell;

if (args.Length >= 2 && args[0] == "serve")
{
    return Serve(args[1]);
}

if (args.Length >= 2 && args[0] is "idle" or "clip" or "clipget")
{
    return WaylandProof(args[0], args[1], args.Length > 2 ? args[2] : "");
}

// open <path> <seconds>: FileOpener.OpenAsync on the session bus, printing how it ended (or that it was still waiting).
if (args.Length >= 2 && args[0] == "open")
{
    var seconds = args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 15;
    using var cts = new CancellationTokenSource();
    var clock = Stopwatch.StartNew();
    var opening = OnePlatform.Shell.FileOpener.OpenAsync(args[1], cts.Token);
    if (await Task.WhenAny(opening, Task.Delay(TimeSpan.FromSeconds(seconds))) != opening)
    {
        Console.WriteLine($"open: no outcome after {seconds} s");
        cts.Cancel();
    }

    try
    {
        await opening;
        Console.WriteLine($"open: returned after {clock.ElapsedMilliseconds} ms");
    }
    catch (Exception e)
    {
        Console.WriteLine($"open: {e.GetType().Name} after {clock.ElapsedMilliseconds} ms: {e.Message.ReplaceLineEndings(" ")}");
    }

    return 0;
}

if (args.Length >= 2 && args[0] == "parent")
{
    return await Parent(args[1], args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 8, args.Length > 3 && args[3] == "print");
}

var features = args.Length > 1 && args[0] == "call" ? args[1..] : new[] { "openfile", "savefile", "openfolder", "openurl", "notify", "screenshot", "shortcuts" };
foreach (var f in features)
{
    var clock = Stopwatch.StartNew();
    string result;
    var task = Task.Run(() => Run(f));
    if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30))) == task)
    {
        try
        {
            await task;
            result = "returned";
        }
        catch (Exception e)
        {
            result = e.GetType().Name + ": " + e.Message.ReplaceLineEndings(" ");
        }
    }
    else
    {
        result = "NO RESULT within 30 s (still waiting)";
    }

    Console.WriteLine($"{f,-11} {clock.ElapsedMilliseconds,6} ms  {result}");
}

Environment.Exit(0);
return 0;

static async Task Run(string feature)
{
    var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")!;
    using var c = DBusConnection.Connect(address);
    switch (feature)
    {
        case "openfile":
            await new FileChooserPortal(c).OpenFileAsync(new FileChooserOptions { Multiple = true });
            break;
        case "savefile":
            await new FileChooserPortal(c).SaveFileAsync(new FileChooserOptions { CurrentName = "a.txt" });
            break;
        case "openfolder":
            await new FileChooserPortal(c).OpenFolderAsync(new FileChooserOptions());
            break;
        case "openurl":
            // What a window's OpenUrl does on Wayland and X11. The class is internal, so reach it the way the backends do, by name.
            var shell = typeof(FileChooserPortal).Assembly.GetType("OnePlatform.Shell.OpenUrlShell")!;
            try
            {
                shell.GetMethod("OpenWithPortal", new[] { typeof(string), typeof(string) })!.Invoke(null, new object?[] { "https://example.com/", address });
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                throw e.InnerException!;
            }

            break;
        case "notify":
            var n = await NotificationService.CreateAsync(c, "probe");
            await n.ShowAsync(new DesktopNotification { Id = "a", Title = "Hello" });
            break;
        case "screenshot":
            await new ScreenshotPortal(c).TakeAsync();
            break;
        case "shortcuts":
            await GlobalShortcutsSession.CreateAsync(c);
            break;
        default:
            throw new ArgumentException("unknown feature " + feature);
    }
}

static int Serve(string mode)
{
    var answer = mode == "answer";
    var backend = mode != "silent";
    var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")!;
    using var c = DBusConnection.Connect(address);
    const string Path = "/org/freedesktop/portal/desktop";
    foreach (var name in new[] { "FileChooser", "Screenshot", "GlobalShortcuts", "Notification", "OpenURI" })
    {
        c.Export(Path, new Portal("org.freedesktop.portal." + name, c, answer));
    }

    if (backend)
    {
        c.RequestName("org.freedesktop.impl.portal.desktop.probe");
    }

    c.RequestName("org.freedesktop.portal.Desktop");
    Console.WriteLine("serving " + mode);
    Thread.Sleep(Timeout.Infinite);
    return 0;
}


// Opens a window on the Wayland socket, then a portal file chooser (or, with `print` as the fourth argument, the print dialog) attached to it (FileChooserOptions.Window), and keeps pumping for the given
// seconds so a witness can look at the compositor's window list and the portal backend's log. Prints the parent name the dialog was given.
static async Task<int> Parent(string socket, int seconds, bool print)
{
    using var app = OnePlatform.PlatformApp.Create(new OnePlatform.PlatformOptions { Backend = OnePlatform.PlatformBackendKind.Wayland, DisplayName = socket, EnableGamepadDevices = false });
    var window = app.CreateWindow(new OnePlatform.WindowOptions { Title = "Parent probe window", Width = 480, Height = 320 });
    for (var i = 0; i < 20; i++)
    {
        app.PumpEvents(20);
        // A toplevel is on screen once it has a buffer; a window that was never drawn cannot be a dialog's parent.
        window.FillSolid(0xFF336699);
    }

    Console.WriteLine("parent=" + window.GetPortalParent());
    using var c = DBusConnection.ConnectSession();
    using var cts = new CancellationTokenSource();
    using var printer = print ? new PrintService(null, c) : null;
    Task task = print
        ? printer!.ShowDialogAsync(new PrintDialogOptions { Window = window, Title = "Parent probe print" }, cts.Token)
        : new FileChooserPortal(c).OpenFileAsync(new FileChooserOptions { Window = window, Title = "Parent probe dialog" }, cts.Token);
    var end = Environment.TickCount64 + (seconds * 1000L);
    while (Environment.TickCount64 < end && !task.IsCompleted)
    {
        app.PumpEvents(50);
    }

    Console.WriteLine("dialog " + (task.IsCompleted ? task.Status.ToString() : "still open"));
    cts.Cancel();
    try
    {
        await task;
    }
    catch (Exception e)
    {
        Console.WriteLine("after cancel: " + e.GetType().Name);
    }

    return 0;
}

// idle <socket>: turns idle detection on at one second and prints the power events of eight quiet seconds.
// clip <socket> <png out>: puts an image on the clipboard and waits so another program can paste it; reads back what another program put there
// when that is a file named by the third argument's ".in" sibling.
static int WaylandProof(string mode, string socket, string path)
{
    using var app = OnePlatform.PlatformApp.Create(new OnePlatform.PlatformOptions { Backend = OnePlatform.PlatformBackendKind.Wayland, DisplayName = socket, EnableGamepadDevices = false });
    var window = app.CreateWindow(new OnePlatform.WindowOptions { Title = "Wayland proof window", Width = 320, Height = 200 });
    for (var i = 0; i < 20; i++)
    {
        app.PumpEvents(20);
    }

    if (mode == "clipget")
    {
        // The other program's side: waits for an image on the clipboard and writes what it read to the path.
        var until = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < until)
        {
            app.PumpEvents(50);
            if (app.Clipboard.GetImage() is { } got)
            {
                File.WriteAllBytes(path, got);
                Console.WriteLine("got " + got.Length + " bytes");
                return 0;
            }
        }

        Console.WriteLine("no image seen");
        return 1;
    }

    if (mode == "idle")
    {
        Console.WriteLine("capabilities=" + app.Power.Capabilities);
        try
        {
            app.Power.SetIdleThreshold(TimeSpan.FromSeconds(1));
        }
        catch (ShellUnavailableException e)
        {
            Console.WriteLine("idle unavailable: " + e.Message);
            return 0;
        }

        var end = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < end)
        {
            app.PumpEvents(100);
            while (app.TryGetEvent(out var e))
            {
                if (e.Kind == OnePlatform.PlatformEventKind.Power)
                {
                    Console.WriteLine("power event " + e.PowerKind);
                }
            }
        }

        return 0;
    }

    var pixels = new byte[48 * 32 * 4];
    for (var i = 0; i < pixels.Length; i += 4)
    {
        pixels[i] = (byte)(i / 4 % 48 * 5);
        pixels[i + 1] = (byte)(i / 4 / 48 * 7);
        pixels[i + 2] = 128;
        pixels[i + 3] = 255;
    }

    var png = OnePlatform.ImageFormats.EncodePng(48, 32, pixels);
    File.WriteAllBytes(path + ".expected", png);
    Console.WriteLine("set=" + app.Clipboard.SetImage(png));
    var end2 = Environment.TickCount64 + 10000;
    while (Environment.TickCount64 < end2)
    {
        app.PumpEvents(50);
        if (File.Exists(path + ".done"))
        {
            break;
        }
    }

    return 0;
}

sealed class Portal(string name, DBusConnection c, bool answer) : DBusInterfaceHandler(name)
{
    private static readonly string[] Uris = ["file:///tmp/a"];

    public override DBusValue? GetProperty(string property) => property == "version" ? DBusValue.FromUInt32(1) : null;

    public override DBusValue[]? HandleMethodCall(DBusMessage m)
    {
        if (m.Member == "AddNotification" || m.Member == "RemoveNotification")
        {
            return [];
        }

        var options = m.Body[^1].GetOptions();
        if (!options.TryGetValue("handle_token", out var token))
        {
            return null;
        }

        var handle = "/org/freedesktop/portal/desktop/request/" + m.Sender![1..].Replace('.', '_') + "/" + token.GetString();
        if (answer)
        {
            var results = new Dictionary<string, DBusValue>
            {
                ["uris"] = DBusValue.FromStrings(Uris),
                ["uri"] = DBusValue.FromString("file:///tmp/a.png"),
                ["session_handle"] = DBusValue.FromString("/org/freedesktop/portal/desktop/session/x/y"),
            };
            Task.Run(() =>
            {
                Thread.Sleep(50);
                c.EmitSignal(handle, "org.freedesktop.portal.Request", "Response", DBusValue.FromUInt32(0), DBusValue.FromOptions(results));
            });
        }

        return [DBusValue.FromObjectPath(handle)];
    }
}
