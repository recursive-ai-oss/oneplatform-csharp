using System.Runtime.InteropServices;
using OnePlatform;
using OnePlatform.SystemDesktop;

// Usage: DragProbe target|source [--seconds N] [--backend wayland|x11|win32|cocoa] [--file PATH] [--text TEXT] [--move] [--read-on-enter]
//
// target: a window that accepts drops. It answers copy to every drag and prints one line per event (ENTER, OVER, DROP, LEAVE) and what it read.
// drive X1 Y1 X2 Y2: no window; real pointer input through the system (press at 1, move in steps, release at 2), for desktops with no compositor to inject through.
// source: a window that starts a drag of --file and --text when the pointer is pressed in it and moves. It prints the result when the drag ends.
// Both print "READY <x> <y> <w> <h>" once drawn and "POINTER x y" for pointer moves, so a script can find the window.
// STAThread: OLE drag and drop on Windows needs a single-threaded apartment on the window's thread.
internal static class Probe
{
    [STAThread]
    private static int Main(string[] args)
    {
        string role = args.Length > 0 ? args[0] : "target";
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var seconds = int.Parse(Arg("--seconds", "60"), System.Globalization.CultureInfo.InvariantCulture);
        var backend = Arg("--backend", "auto") switch
        {
            "wayland" => PlatformBackendKind.Wayland,
            "x11" => PlatformBackendKind.X11,
            "win32" => PlatformBackendKind.Win32,
            "cocoa" => PlatformBackendKind.Cocoa,
            _ => PlatformBackendKind.Auto,
        };

        if (role == "drive")
        {
            using var input = SystemInput.Open();
            int[] p = [.. args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).Take(4).Select(a => int.Parse(a, System.Globalization.CultureInfo.InvariantCulture))];
            input.MoveTo(p[0], p[1]);
            Thread.Sleep(300);
            input.Button(MouseButton.Left, true);
            Thread.Sleep(300);
            for (var i = 1; i <= 12; i++)
            {
                input.MoveTo(p[0] + ((p[2] - p[0]) * i / 12), p[1] + ((p[3] - p[1]) * i / 12));
                Thread.Sleep(120);
            }

            Thread.Sleep(600);
            input.Button(MouseButton.Left, false);
            Thread.Sleep(800);
            Console.WriteLine("DRIVEN");
            return 0;
        }

        using var app = PlatformApp.Create(new PlatformOptions { Backend = backend, EnableGamepadDevices = false });
        var at = Arg("--at", "");
        var placement = at.Length > 0 ? new WindowPlacement(int.Parse(at.Split(',')[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(at.Split(',')[1], System.Globalization.CultureInfo.InvariantCulture), 400, 300) : (WindowPlacement?)null;
        var window = app.CreateWindow(new WindowOptions { Title = "Drag probe " + role, AppId = "org.example.dragprobe." + role, Width = 400, Height = 300, Placement = placement });
        Console.WriteLine($"BACKEND {app.Backend} target={window.IsDragTargetSupported} source={window.IsDragSourceSupported}");
        if (role == "target")
        {
            window.AcceptDrops = true;
        }

        var file = Arg("--file", "");
        var text = Arg("--text", "dragged text");
        var allowed = args.Contains("--move") ? DragActions.Copy | DragActions.Move : DragActions.Copy;
        var colour = role == "target" ? 0xFF1F6F3Fu : 0xFF3F3F9Fu;
        Draw();
        Console.WriteLine($"READY {window.Width} {window.Height}");
        var pressed = false;
        var started = false;
        var end = Environment.TickCount64 + (seconds * 1000L);
        var done = false;
        while (Environment.TickCount64 < end && !done)
        {
            app.PumpEvents(200);
            while (app.TryGetEvent(out var e))
            {
                switch (e.Kind)
                {
                    case PlatformEventKind.WindowResized:
                        Draw();
                        break;
                    case PlatformEventKind.PointerMoved:
                        Console.WriteLine($"POINTER {e.X:0} {e.Y:0}");
                        if (role == "source" && pressed && !started)
                        {
                            started = true;
                            var data = new DragData { Text = text };
                            if (file.Length > 0)
                            {
                                data.Files.Add(file);
                            }

                            Console.WriteLine($"STARTING drag allowed={allowed}");
                            _ = Run(data);
                        }

                        break;
                    case PlatformEventKind.PointerButtonDown:
                        pressed = true;
                        started = false;
                        Console.WriteLine($"PRESS {e.Button}");
                        break;
                    case PlatformEventKind.PointerButtonUp:
                        pressed = false;
                        break;
                    case PlatformEventKind.DragEnter:
                        Console.WriteLine($"ENTER {e.X:0},{e.Y:0} formats=[{string.Join(" ", e.Drag!.Formats)}] allowed={e.Drag.AllowedActions}");
                        e.Drag.Accept(DragActions.Copy);
                        if (args.Contains("--read-on-enter"))
                        {
                            _ = ReadOnEnter(e.Drag);
                        }

                        break;
                    case PlatformEventKind.DragOver:
                        Console.WriteLine($"OVER {e.X:0},{e.Y:0} accepted={e.Drag!.Accepted}");
                        break;
                    case PlatformEventKind.DragLeave:
                        Console.WriteLine("LEAVE");
                        break;
                    case PlatformEventKind.Drop:
                        _ = ReadDrop(e.Drag!);
                        break;
                    case PlatformEventKind.WindowCloseRequested:
                        done = true;
                        break;
                }
            }
        }

        async Task Run(DragData data)
        {
            try
            {
                var result = await window.StartDragAsync(data, allowed);
                Console.WriteLine($"DRAG-RESULT {result}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"DRAG-ERROR {ex.GetType().Name}: {ex.Message}");
            }
        }

        // What an app that looks at a drag as it arrives sees, before the drop.
        async Task ReadOnEnter(DragOffer offer)
        {
            try
            {
                var files = await offer.ReadFilesAsync();
                Console.WriteLine($"ENTER-READ files=[{string.Join("|", files)}]");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ENTER-READ-ERROR {ex.GetType().Name}: {ex.Message}");
            }
        }

        async Task ReadDrop(DragOffer offer)
        {
            try
            {
                var files = await offer.ReadFilesAsync();
                var urls = await offer.ReadUrlsAsync();
                var t = await offer.ReadTextAsync();
                var h = await offer.ReadHtmlAsync();
                Console.WriteLine($"DROP files=[{string.Join("|", files)}] urls=[{string.Join("|", urls)}] text={(t is null ? "(none)" : "'" + t + "'")} html={(h is null ? "(none)" : "'" + h + "'")}");
                offer.Finish(DragActions.Copy);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"DROP-ERROR {ex.GetType().Name}: {ex.Message}");
            }
        }

        void Draw()
        {
            if (!window.CanPresentPixels)
            {
                return;
            }

            var pixels = new uint[window.Width * window.Height];
            Array.Fill(pixels, colour);
            window.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), window.Width, window.Height);
        }

        return 0;
    }
}
