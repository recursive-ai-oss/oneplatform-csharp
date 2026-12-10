using System.Runtime.InteropServices;
using OnePlatform;

// Usage: WindowProbe [--seconds N] [--framed] [--auto]
//
// A resizable window (frameless unless --framed) that prints "STATE" lines (size, maximized, fullscreen, visible) and one
// "KEY" line per key press. Keys: M maximize, R restore, F fullscreen, H hide (a Dock click, which posts AppReopened, shows it again),
// G grow by 100 px, Q quit. --auto runs M, R, F, F, G in turn, three seconds apart.
internal static class Probe
{
    [STAThread]
    private static int Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var seconds = int.Parse(Arg("--seconds", "60"), System.Globalization.CultureInfo.InvariantCulture);
        var framed = args.Contains("--framed");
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
        while (Environment.TickCount64 < end && !done)
        {
            app.PumpEvents(200);
            if (steps.Count > 0 && Environment.TickCount64 >= nextStep)
            {
                Do(steps.Dequeue());
                nextStep = Environment.TickCount64 + 3000;
            }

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
                pixels[i] = edge ? 0xFFE0A030u : 0xFF1F4F8Fu;
            }

            window.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), window.Width, window.Height);
        }

        return 0;
    }
}
