using OnePlatform;
using OnePlatform.MobileProbe;

internal static class Program
{
    // The entry point on Android (through the package's shim), on iOS, and on a desktop for a headless check. "--headless" uses the in-memory
    // backend; "--exit-after-back N" quits after N back requests (the default is 3, as Android's back button would leave the app).
    public static int Main(string[] args)
    {
        var headless = args.Contains("--headless");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = headless ? PlatformBackendKind.Headless : PlatformBackendKind.Auto, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "oneplatform probe", Width = 1080, Height = 2400 });
        Console.WriteLine($"probe: started backend={app.Backend} window={window.Width}x{window.Height} scale={window.Scale} canPresentPixels={window.CanPresentPixels}");
        var ui = new ProbeUi(app, window);
        if (!headless)
        {
            // Stores, reads, replaces and deletes a secret in the system's store and says so; the entry is removed at the end.
            _ = Task.Run(SecretSelfTest);
            if (Array.IndexOf(args, "--media") is var media and >= 0 && media + 1 < args.Length)
            {
                // Decodes the clips in a folder with the system's decoders; one "probe: media" line each.
                var dir = args[media + 1];
                _ = Task.Run(() => MediaSelfTest.Run(dir));
            }

            if (args.Contains("--network"))
            {
                // Random bytes, hashes, https GET and POST with headers, redirects, a large streamed download and cancellation; one "probe: net" line each.
                _ = Task.Run(NetworkSelfTest.RunAsync);
            }
        }

        if (headless && Array.IndexOf(args, "--dump") is var at and >= 0 && at + 1 < args.Length)
        {
            // A look at the layout without a device: a few injected events, one picture written as raw BGRA.
            app.Injector.SafeAreaChanged(window.Id, new EdgeInsets(0, 120, 0, 60));
            app.Injector.KeyboardChanged(window.Id, 900);
            app.Injector.TouchDown(window.Id, 0, 300, 700);
            app.Injector.TouchDown(window.Id, 1, 700, 900, 0.5f, PointerKind.Pen);
            app.Injector.Text(window.Id, "hello");
            app.Injector.Composition(window.Id, "wor");
            while (app.TryGetEvent(out var e))
            {
                ui.Handle(e);
            }

            ui.Draw();
            File.WriteAllBytes(args[at + 1], ui.Pixels);
            return 0;
        }

        // "--script-ios": a timed run for a simulator, which cannot rotate or tap by itself: report the window, turn to landscape, report, turn back.
        var scripted = args.Contains("--script-ios") || args.Contains("--script-autofill");
        // "--script-autofill": focus the user name field and then the password field, as taps would, so the keyboard's AutoFill bar can be captured.
        string[] plan = args.Contains("--script-autofill")
            ? ["press:USER", "describe", "press:PASS", "describe", "describe", "describe", "describe", "describe", "done"]
            : ["describe", "press:STYLE", "describe", "press:STYLE", "describe", "orientation:landscape-left", "describe", "orientation:portrait", "describe", "press:EMAIL", "describe", "press:NUMBER", "describe", "press:HIDE", "describe", "press:BARS", "describe", "describe", "describe", "press:BARS", "press:MENU", "edit_menu:state", "edit_menu:choose:2", "edit_menu:state", "press:URL", "press:SHARE", "press:COPY", "press:PASTE", "done"];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var step = 0;
        window.Accessibility.Provider = ui;
        var leaveAfter = 3;

        // "--watch-appearance": print the system appearance now and again each time it changes, for checking the platform's change path.
        var watching = args.Contains("--watch-appearance");
        if (watching)
        {
            Console.WriteLine("probe: appearance " + app.Appearance + " source " + app.AppearanceSource);
        }

        var dirty = true;
        var systemChecked = headless;

        // "--speech": speak through the system's engine at volume 0, a step per turn of the loop, and report as "probe: speech" lines.
        var speech = args.Contains("--speech") || app.Backend == PlatformBackendKind.Android ? new SpeechSelfTest() : null;
        // "--shell <mode> [id]": one run of the phone file pickers or notifications (see ShellSelfTest), reported as "probe: shell" lines.
        var shellAt = Array.IndexOf(args, "--shell");
        var shell = shellAt >= 0 && shellAt + 1 < args.Length ? new ShellSelfTest(args[shellAt + 1], shellAt + 2 < args.Length ? args[shellAt + 2] : "probe-1")
            : shellAt < 0 && File.Exists(ShellSelfTest.MarkerPath) ? new ShellSelfTest("listen", "probe-1") : null;
        // "--push register [senderId [appId apiKey projectId]]" (the last three are the Firebase values) or "--push listen": push registration and delivery (see PushSelfTest), reported as "probe: push" lines.
        var pushAt = Array.IndexOf(args, "--push");
        // Started from a tapped push notification the app has no arguments, so on a phone it listens unless told otherwise.
        var push = pushAt >= 0 && pushAt + 1 < args.Length
            ? new PushSelfTest(args[pushAt + 1], pushAt + 2 < args.Length ? args[pushAt + 2] : null, args.Skip(pushAt + 3).Take(3).ToArray())
            : shellAt < 0 && (app.Backend == PlatformBackendKind.Android || app.Backend == PlatformBackendKind.Ios) ? new PushSelfTest("listen", null) : null;
        while (!app.QuitRequested)
        {
            if (push is { Done: false } && clock.Elapsed.TotalSeconds >= 3)
            {
                push.Step();
            }

            if (shell is { Done: false } && clock.Elapsed.TotalSeconds >= 3)
            {
                shell.Step();
            }

            if (speech is { Done: false } && clock.Elapsed.TotalSeconds >= 3)
            {
                speech.Step();
            }

            if (!systemChecked && clock.Elapsed.TotalSeconds >= 3)
            {
                // Once, on the loop's thread, after the window has been up long enough to own the clipboard.
                systemChecked = true;
                SystemSelfTest(app);
            }

            if (dirty && !window.IsClosed)
            {
                try
                {
                    ui.Draw();
                }
                catch (PlatformException ex)
                {
                    // No surface to draw into (the app is in the background, or a swapchain owns it): the next event draws again.
                    Console.WriteLine("probe: draw skipped: " + ex.Message);
                }

                dirty = false;
                window.Accessibility.NotifyStructureChanged(1);
                window.Accessibility.Flush();
            }

            if (scripted && step < plan.Length && clock.Elapsed.TotalSeconds >= 3 + (step * 2))
            {
                var item = plan[step++];
                var colon = item.IndexOf(':', StringComparison.Ordinal);
                var verb = colon < 0 ? item : item[..colon];
                Console.WriteLine("probe: scripted " + item + " -> " + (verb switch
                {
                    "press" => ui.Press(item[(colon + 1)..]).ToString(),
                    "done" => "",
                    _ => app.NativeCommand(verb, colon < 0 ? null : item[(colon + 1)..]),
                }));
                dirty = true;
            }

            app.PumpEvents(speech is { Done: false } || shell is { Done: false } || push is { Done: false } ? 50 : scripted ? 500 : 1000);
            while (app.TryGetEvent(out var e))
            {
                if (watching && e.Kind == PlatformEventKind.AppearanceChanged)
                {
                    Console.WriteLine("probe: appearance changed " + app.Appearance);
                }

                dirty |= ui.Handle(e);
            }

            dirty |= ui.TakeChanged();

            if (ui.Backs >= leaveAfter)
            {
                app.RequestQuit();
            }
        }

        Console.WriteLine("probe: leaving");
        return 0;
    }

    // A 1x1 PNG, the smallest image a clipboard round trip can prove.
    private const string TinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    // Puts an image on the clipboard and reads it back, then reports what power the system tells about and holds the screen on and off.
    private static void SystemSelfTest(PlatformApp app)
    {
        try
        {
            var png = Convert.FromBase64String(TinyPng);
            var set = app.Clipboard.SetImage(png);
            var has = app.Clipboard.HasImage();
            var back = app.Clipboard.GetImage();
            var same = back is not null && back.AsSpan().SequenceEqual(png);
            Console.WriteLine("probe: clipboard image " + (set && has && same ? "ok" : "FAILED") + $" set={set} has={has} back={back?.Length} same={same}");
        }
        catch (Exception e)
        {
            Console.WriteLine("probe: clipboard image FAILED " + e.GetType().Name + ": " + e.Message);
        }

        try
        {
            var power = app.Power;
            var status = power.Status;
            string hold;
            try
            {
                using var h = power.PreventSleep(PowerInhibit.Idle, "probe");
                hold = "held";
            }
            catch (PlatformException e)
            {
                hold = "refused: " + e.Message;
            }

            Console.WriteLine($"probe: power caps={power.Capabilities} source={status.Source} battery={status.BatteryPercent} idleHold={hold}");
        }
        catch (Exception e)
        {
            Console.WriteLine("probe: power FAILED " + e.GetType().Name + ": " + e.Message);
        }
    }

    private static async Task SecretSelfTest()
    {
        const string Service = "dev.oneplatform.probe";
        try
        {
            var available = await OnePlatform.Shell.SecretStore.IsAvailableAsync();
            await OnePlatform.Shell.SecretStore.SetAsync(Service, "tester", "token-1 \u2713");
            var first = await OnePlatform.Shell.SecretStore.GetStringAsync(Service, "tester");
            await OnePlatform.Shell.SecretStore.SetAsync(Service, "tester", new byte[] { 0, 1, 2, 255 });
            var second = await OnePlatform.Shell.SecretStore.GetAsync(Service, "tester");
            var deleted = await OnePlatform.Shell.SecretStore.DeleteAsync(Service, "tester");
            var gone = await OnePlatform.Shell.SecretStore.GetAsync(Service, "tester");
            var ok = available && first == "token-1 \u2713" && second is [0, 1, 2, 255] && deleted && gone is null;
            Console.WriteLine("probe: secret round trip " + (ok ? "ok" : "FAILED") + $" available={available} first={first} second={second?.Length} deleted={deleted} gone={gone is null}");
        }
        catch (Exception e)
        {
            Console.WriteLine("probe: secret round trip FAILED " + e.GetType().Name + ": " + e.Message);
        }
    }
}
