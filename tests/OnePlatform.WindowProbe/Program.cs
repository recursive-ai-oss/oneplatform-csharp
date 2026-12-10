using System.Runtime.InteropServices;
using OnePlatform;

// Usage: WindowProbe [--seconds N] [--framed] [--auto]
//
// A resizable window (frameless unless --framed) that prints "STATE" lines (size, maximized, fullscreen, visible) and one
// "KEY" line per key press. Keys: M maximize, R restore, F fullscreen, H hide (a Dock click, which posts AppReopened, shows it again),
// G grow by 100 px, Q quit. --modal (implies --framed) moves a bar across the window every 100 ms and prints a TICK line each time, from the
// normal loop and from PlatformApp.ModalLoopTick, so a title-bar drag, an edge drag or an open system menu can be seen to keep running. --auto runs M, R, F, F, G in turn, three seconds apart.
internal static class Probe
{
    [STAThread]
    private static int Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var seconds = int.Parse(Arg("--seconds", "60"), System.Globalization.CultureInfo.InvariantCulture);
        var modal = args.Contains("--modal");
        var framed = args.Contains("--framed") || modal;
        var ticks = 0;
        var nextTick = 0L;
        using var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions
        {
            Title = "Window probe",
            AppId = "org.example.windowprobe",
            Width = 560,
            Height = 380,
            MinWidth = 320,
            MinHeight = 200,
            Decorations = framed ? DecorationPreference.Auto : DecorationPreference.None,
        });
        Console.WriteLine($"BACKEND {app.Backend} decoration={window.Decoration}");
        Draw();
        State("start");
        var steps = new Queue<char>(args.Contains("--auto") ? "MRFFG" : "");
        var nextStep = Environment.TickCount64 + 4000;
        var end = Environment.TickCount64 + (seconds * 1000L);
        var done = false;
        if (modal)
        {
            app.ModalLoopTick = () =>
            {
                Drain();
                Tick("modal");
            };
        }

        while (Environment.TickCount64 < end && !done)
        {
            app.PumpEvents(modal ? 50 : 200);
            Tick("loop");
            if (steps.Count > 0 && Environment.TickCount64 >= nextStep)
            {
                Do(steps.Dequeue());
                nextStep = Environment.TickCount64 + 3000;
            }

            Drain();
        }

        void Drain()
        {
            while (app.TryGetEvent(out var e))
            {
                switch (e.Kind)
                {
                    case PlatformEventKind.PointerMoved or PlatformEventKind.PointerInside or PlatformEventKind.PointerButtonUp:
                        break;
                    case PlatformEventKind.KeyDown:
                        Console.WriteLine($"KEY {e.Key} mods={e.Modifiers}");
                        if (e.Modifiers == KeyModifiers.None)
                        {
                            Do(e.Key.ToString().ToUpperInvariant() is { Length: 1 } k ? k[0] : ' ');
                        }

                        break;
                    case PlatformEventKind.WindowResized:
                        Draw();
                        State("resized");
                        break;
                    case PlatformEventKind.AppReopened:
                        Console.WriteLine($"REOPEN hasVisible={e.Focused}");
                        if (!window.IsVisible)
                        {
                            window.Show();
                        }

                        State("reopened");
                        break;
                    case PlatformEventKind.WindowCloseRequested:
                        done = true;
                        break;
                    default:
                        Console.WriteLine($"EVENT {e.Kind}");
                        break;
                }
            }
        }

        void Tick(string where)
        {
            if (!modal || Environment.TickCount64 < nextTick)
            {
                return;
            }

            nextTick = Environment.TickCount64 + 100;
            ticks++;
            Console.WriteLine($"TICK {ticks} {where} t={Environment.TickCount64}");
            Draw();
        }

        void Do(char c)
        {
            switch (c)
            {
                case 'M': window.Maximize(); break;
                case 'R': window.Restore(); break;
                case 'F': window.SetFullscreen(!window.IsFullscreen); break;
                case 'H': window.Hide(); break;
                case 'G': window.RequestSize(window.Width + 100, window.Height + 100); break;
                case 'Q': done = true; break;
                default: return;
            }

            Console.WriteLine($"DO {c}");
            app.PumpEvents(2500);
            State("after " + c);
        }

        void State(string why)
        {
            Console.WriteLine($"STATE {why}: size={window.Width}x{window.Height} maximized={window.IsMaximized} fullscreen={window.IsFullscreen} visible={window.IsVisible}");
        }

        void Draw()
        {
            if (!window.CanPresentPixels)
            {
                return;
            }

            var pixels = new uint[window.Width * window.Height];
            for (var i = 0; i < pixels.Length; i++)
            {
                var px = i % window.Width;
                var py = i / window.Width;
                var edge = px < 6 || py < 6 || px >= window.Width - 6 || py >= window.Height - 6;
                var bar = modal && py >= 40 && py < 90 && px >= 20 + ((ticks * 12) % Math.Max(1, window.Width - 140)) && px < 120 + ((ticks * 12) % Math.Max(1, window.Width - 140));
                pixels[i] = bar ? 0xFFFFFFFFu : edge ? 0xFFE0A030u : 0xFF1F4F8Fu;
            }

            window.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), window.Width, window.Height);
        }

        return 0;
    }
}
