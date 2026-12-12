using OnePlatform;
using OnePlatform.DBus;
using OnePlatform.Shell;

// OnePlatform.ShellProof <mode> [arguments]
//
//   taskbar <app id> <seconds>              a window with progress 40% and a badge of 3, held for the time, then cleared
//   transparent <app id> <seconds>          a frameless window whose corners and middle are see-through
//   links <scheme> <app id> <seconds> [register|unregister]
//                                           a window that prints "URL <link>" for each link it is given (cold start argument, or handed over
//                                           by a later launch), and with register/unregister adds/removes the per-user scheme registration
//   documents <app id> <seconds> [register <ext> <mime>|unregister|recent-add <file>|recent-clear]
//                                           a window that prints "DOC <path or address> <name> [mime]" for each document it is given (cold start
//                                           argument, a later launch handed over, or the system's own delivery), and with register/unregister adds/removes
//                                           the per-user file type registration; recent-add and recent-clear use the system's recent-documents list
//   autostart <enable|disable|query> <app id>
//   permissions                             what the system says about each permission, without prompting
//   notify                                  shows one desktop notification on macOS and prints the typed outcome (a program outside an app bundle gets
//                                           ShellUnavailableException, never an abort); then keeps running to show it survived
//   lifecycle <seconds>                     prints each lifecycle event (pause, resume, session ending, low memory)
//
// ONEPLATFORM_PROOF_LOG names a file that also receives every line.
// Output goes to standard output, one line per fact, flushed at once so a script can wait for it.
var mode = args.Length > 0 ? args[0] : "";
switch (mode)
{
    case "taskbar":
        return Windowed(args, 1, (app, window) =>
        {
            Say($"can-show {window.CanShowTaskbarStatus}");
            window.SetTaskbarProgress(TaskbarProgressState.Normal, 0.4);
            window.SetBadgeCount(3);
            Say($"set progress {window.TaskbarState} {window.TaskbarFraction} badge {window.BadgeCount}");
        });
    case "transparent":
        return Windowed(args, 1, (app, window) => Paint(window));
    case "links":
        return Links(args);
    case "documents":
        return Docs(args);
    case "autostart":
        return await AutostartAsync(args);
    case "permissions":
        using (var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false }))
        {
            foreach (var kind in Enum.GetValues<PermissionKind>())
            {
                Say($"{kind} {await app.GetPermissionStatusAsync(kind)}");
            }
        }

        return 0;
    case "notify":
        return await NotifyAsync();
    case "lifecycle":
        return Windowed(args, 0, (app, window) => { }, transparent: false);
    default:
        Console.Error.WriteLine("modes: taskbar, transparent, links, autostart, permissions, notify, lifecycle");
        return 2;
}

static void Say(string line)
{
    Console.Out.WriteLine(line);
    Console.Out.Flush();

    // A copy for the launches nobody reads the output of (a program the system started for a link).
    if (Environment.GetEnvironmentVariable("ONEPLATFORM_PROOF_LOG") is { Length: > 0 } log)
    {
        File.AppendAllText(log, $"[{Environment.ProcessId}] {line}\n");
    }
}

static int Windowed(string[] args, int idArgument, Action<PlatformApp, Window> setup, bool transparent = true)
{
    var appId = args.Length > idArgument + 0 && idArgument == 1 ? args[1] : "dev.oneplatform.shellproof";
    var seconds = int.Parse(args[^1].All(char.IsDigit) ? args[^1] : "10", System.Globalization.CultureInfo.InvariantCulture);
    var isTransparent = args[0] == "transparent";
    using var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false });
    var window = app.CreateWindow(new WindowOptions
    {
        Title = "ShellProof " + args[0],
        AppId = appId,
        Width = 400,
        Height = 300,
        Transparent = isTransparent && transparent,
        Decorations = isTransparent ? DecorationPreference.None : DecorationPreference.Auto,
    });
    Say($"window {window.Id} backend {app.Backend} transparent {window.IsTransparent}");
    setup(app, window);
    if (!isTransparent && window.CanPresentPixels)
    {
        var plain = new byte[400 * 300 * 4];
        Array.Fill(plain, (byte)0xE0);
        window.PresentPixels(plain, 400, 300);
    }

    Pump(app, seconds, window);
    window.Close();
    return 0;
}

static void Pump(PlatformApp app, int seconds, Window? window)
{
    var end = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < end && !app.QuitRequested)
    {
        app.PumpEvents(100);
        while (app.TryGetEvent(out var e))
        {
            switch (e.Kind)
            {
                case PlatformEventKind.UrlOpened:
                    Say("URL " + e.Text);
                    break;
                case PlatformEventKind.DocumentOpened:
                    using (var d = e.Document!)
                    {
                        Say($"DOC {d.Path ?? d.Uri} {d.Name} {d.MimeType ?? "-"} {Read(d)}");
                    }

                    break;
                case PlatformEventKind.AppLifecycle:
                    Say("LIFECYCLE " + e.Lifecycle);
                    break;
                case PlatformEventKind.WindowCloseRequested:
                    window?.Close();
                    return;
            }
        }
    }
}

// A rounded panel of 80% opaque blue with a clear middle disc and an opaque red stripe; the colour channels are premultiplied.
static void Paint(Window window)
{
    const int W = 400, H = 300;
    var px = new byte[W * H * 4];
    for (var y = 0; y < H; y++)
    {
        for (var x = 0; x < W; x++)
        {
            var dx = Math.Max(Math.Max(40 - x, x - (W - 41)), 0);
            var dy = Math.Max(Math.Max(40 - y, y - (H - 41)), 0);
            var inside = (dx * dx) + (dy * dy) <= 40 * 40;
            var disc = Math.Sqrt(((x - 200.0) * (x - 200.0)) + ((y - 150.0) * (y - 150.0))) < 60;
            byte b = 0, g = 0, r = 0, a = 0;
            if (inside && !disc)
            {
                (b, g, r, a) = ((byte)(0xFF * 0.8), (byte)(0x80 * 0.8), (byte)(0x20 * 0.8), (byte)(0xFF * 0.8));
            }

            if (y is >= 20 and < 30 && x is >= 60 and < 340)
            {
                (b, g, r, a) = (0x20, 0x20, 0xFF, 0xFF);
            }

            var i = ((y * W) + x) * 4;
            (px[i], px[i + 1], px[i + 2], px[i + 3]) = (b, g, r, a);
        }
    }

    if (window.CanPresentPixels)
    {
        window.PresentPixels(px, W, H);
        Say("presented pixels");
    }
    else
    {
        Say("this window cannot present CPU pixels");
    }
}

static int Links(string[] args)
{
    var scheme = args[1];
    var appId = args[2];
    var seconds = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
    var action = args.Length > 4 ? args[4] : "";
    if (action == "register")
    {
        UrlSchemes.Register(new UrlSchemeRegistration { Scheme = scheme, AppId = appId, Name = "Shell proof", Arguments = ["links", scheme, appId, "40", "run"] });
        Say($"registered {scheme} {UrlSchemes.IsRegistered(scheme, appId)}");
        return 0;
    }

    if (action == "unregister")
    {
        UrlSchemes.Unregister(scheme, appId);
        Say($"unregistered {scheme} {UrlSchemes.IsRegistered(scheme, appId)}");
        return 0;
    }

    var launch = Environment.GetCommandLineArgs().Skip(1).ToArray();
    using var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false, UrlSchemes = [scheme] });
    SingleInstance? dbus = null;
    LocalSingleInstance? local = null;
    if (OperatingSystem.IsLinux())
    {
        var c = DBusConnection.ConnectSession();
        dbus = SingleInstance.Acquire(c, appId, launch, r => { Say("HANDOVER " + r.Kind + " " + string.Join(' ', r.Arguments)); app.PostActivation(r); });
        if (!dbus.IsPrimary)
        {
            Say("handed to the running copy");
            return 0;
        }
    }
    else
    {
        local = LocalSingleInstance.Acquire(appId, launch, r => { Say("HANDOVER " + r.Kind + " " + string.Join(' ', r.Arguments)); app.PostActivation(r); });
        if (!local.IsPrimary)
        {
            Say("handed to the running copy");
            return 0;
        }
    }

    var window = app.CreateWindow(new WindowOptions { Title = "ShellProof links", AppId = appId, Width = 400, Height = 200 });
    Say($"primary {app.Backend}; started with {launch.Length} link(s)");
    Pump(app, seconds, window);
    dbus?.Dispose();
    local?.Dispose();
    return 0;
}

static string Read(OpenedDocument d)
{
    try
    {
        using var reader = new StreamReader(d.OpenRead());
        var text = reader.ReadToEnd();
        return "read:" + (text.Length > 40 ? text[..40] : text).Replace('\n', ' ');
    }
    catch (IOException e)
    {
        return "unreadable:" + e.GetType().Name;
    }
}

static int Docs(string[] args)
{
    var appId = args[1];
    var seconds = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
    var action = args.Length > 3 ? args[3] : "";
    switch (action)
    {
        case "register":
            DocumentTypes.Register(new DocumentTypeRegistration
            {
                AppId = appId,
                Name = "Shell proof",
                Arguments = ["documents", appId, "40", "run"],
                Types = [new DocumentType { Extension = args[4], MimeType = args[5], Description = "Shell proof document", DefinesMimeType = true }],
            });
            Say($"registered {DocumentTypes.IsRegistered(appId)}");
            return 0;
        case "unregister":
            DocumentTypes.Unregister(appId);
            Say($"unregistered {!DocumentTypes.IsRegistered(appId)}");
            return 0;
        case "recent-add":
            RecentDocuments.Add(args[4], args.Length > 5 ? args[5] : null, "shellproof");
            Thread.Sleep(2000); // the shell finishes the entry in the background; a program that exits at once can lose it
            Say("recent added");
            return 0;
        case "recent-clear":
            RecentDocuments.Clear("shellproof");
            Say("recent cleared");
            return 0;
    }

    var launch = Environment.GetCommandLineArgs().Skip(1).ToArray();
    // ONEPLATFORM_PROOF_NOWINDOW=1 runs without a window or a Dock icon, for a machine whose screen is in use.
    var noWindow = Environment.GetEnvironmentVariable("ONEPLATFORM_PROOF_NOWINDOW") == "1";
    using var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false, OpenDocuments = true, AccessoryApp = noWindow });
    SingleInstance? dbus = null;
    LocalSingleInstance? local = null;
    void OnLaunch(ActivationRequest r)
    {
        Say("HANDOVER " + r.Kind + " " + string.Join(' ', r.Uris.Concat(r.Arguments)));
        app.PostActivation(r);
    }

    if (OperatingSystem.IsLinux())
    {
        dbus = SingleInstance.Acquire(DBusConnection.ConnectSession(), appId, launch, OnLaunch);
        if (!dbus.IsPrimary)
        {
            Say("handed to the running copy");
            return 0;
        }
    }
    else if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
    {
        local = LocalSingleInstance.Acquire(appId, launch, OnLaunch);
        if (!local.IsPrimary)
        {
            Say("handed to the running copy");
            return 0;
        }
    }

    var window = noWindow ? null : app.CreateWindow(new WindowOptions { Title = "ShellProof documents", AppId = appId, Width = 400, Height = 200 });
    Say($"primary {app.Backend}; started with {launch.Length} argument(s)");
    Pump(app, seconds, window);
    dbus?.Dispose();
    local?.Dispose();
    return 0;
}

static async Task<int> AutostartAsync(string[] args)
{
    var appId = args[2];
    switch (args[1])
    {
        case "enable":
            await Autostart.EnableAsync(new AutostartOptions { AppId = appId, Name = "Shell proof", Arguments = ["--minimized"] });
            break;
        case "disable":
            await Autostart.DisableAsync(appId);
            break;
    }

    Say($"autostart {appId} {Autostart.Query(appId)}");
    return 0;
}

static async Task<int> NotifyAsync()
{
    if (!OperatingSystem.IsMacOS())
    {
        Say("notify: macOS only");
        return 2;
    }

    using var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false });
    using var desktop = new MacDesktop(work => work());
    try
    {
        await desktop.ShowAsync(new DesktopNotification { Id = "proof", Title = "Proof", Body = "Shown" });
        Say("notify: shown");
    }
    catch (ShellUnavailableException e)
    {
        Say($"notify: ShellUnavailableException {e.Service}: {e.Requirement}");
    }

    app.PumpEvents(500);
    Say("notify: still running");
    return 0;
}
