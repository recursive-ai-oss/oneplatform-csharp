// Usage:
//   PortalProbe call <feature>...     features: openfile savefile openfolder openurl notify screenshot shortcuts (default: all)
//                                     uses DBUS_SESSION_BUS_ADDRESS; each call has a 30 s cap and a fresh connection
//   PortalProbe serve silent|dialog|answer
//                                     a stand-in portal frontend. `silent`: accepts requests, never sends a Response, and no portal backend is on
//                                     the bus. `dialog`: the same with a backend on the bus (a dialog the user has not closed). `answer`: backend, answers.
using System.Diagnostics;
using OnePlatform.DBus;
using OnePlatform.Shell;

if (args.Length >= 2 && args[0] == "serve")
{
    return Serve(args[1]);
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
