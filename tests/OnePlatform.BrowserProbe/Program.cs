using System.Runtime.InteropServices.JavaScript;
using System.Text;

namespace OnePlatform.BrowserProbe;

/// <summary>A page-driven window: the page calls <see cref="Step"/> to let the backend read what the script queued, and <see cref="Do"/> to call the window.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("browser")]
public static partial class Probe
{
    private static PlatformApp? s_app;
    private static Window? s_window;
    private static readonly List<string> s_events = [];

    public static void Main()
    {
        s_app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Browser });
        s_window = s_app.CreateWindow(new WindowOptions { Title = "probe" });
    }

    /// <summary>Commands: <c>lock</c>, <c>unlock</c>, <c>fullscreen on|off</c>, <c>text keyboard returnKey autocorrect</c>, <c>textoff</c>.</summary>
    [JSExport]
    public static void Do(string command)
    {
        var p = command.Split(' ');
        switch (p[0])
        {
            case "lock": s_window!.SetCursorLocked(true); break;
            case "unlock": s_window!.SetCursorLocked(false); break;
            case "fullscreen": s_window!.SetFullscreen(p[1] == "on"); break;
            case "text":
                s_window!.SetTextInput(true, new TextInputOptions { Keyboard = Enum.Parse<KeyboardType>(p[1]), ReturnKey = Enum.Parse<ReturnKey>(p[2]), Autocorrect = p[3] == "1" }, 10, 20, 2, 16);
                break;
            case "textoff": s_window!.SetTextInput(false); break;
        }
    }

    /// <summary>Pumps the backend and returns the window's state and the events since the last step as JSON text.</summary>
    [JSExport]
    public static string Step()
    {
        var app = s_app!;
        var w = s_window!;
        app.PumpEvents(0);
        while (app.TryGetEvent(out var e))
        {
            var text = e.Kind switch
            {
                PlatformEventKind.PointerMoved or PlatformEventKind.PointerButtonDown or PlatformEventKind.PointerButtonUp => $"{e.Kind} {e.X:0.##} {e.Y:0.##}",
                PlatformEventKind.PointerRelativeMotion => $"{e.Kind} {e.DeltaX:0.##} {e.DeltaY:0.##}",
                PlatformEventKind.WindowResized => $"{e.Kind} {w.Width} {w.Height}",
                PlatformEventKind.GamepadButtonDown or PlatformEventKind.GamepadButtonUp => $"{e.Kind} {e.GamepadId} {e.GamepadButton}",
                _ => e.Kind.ToString(),
            };
            s_events.Add(text);
        }

        string PadState(int id) => app.Input.GetGamepad(id) is { } g ? (g.IsMapped ? "\"mapped\"" : "\"unmapped\"") : "null";
        var sb = new StringBuilder("{");
        sb.Append($"\"width\":{w.Width},\"height\":{w.Height},\"scale\":{w.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture)},");
        sb.Append($"\"fullscreen\":{(w.IsFullscreen ? "true" : "false")},\"locked\":{(w.CursorLocked ? "true" : "false")},\"hidden\":{(w.CursorHidden ? "true" : "false")},");
        sb.Append($"\"pads\":[{PadState(2000)},{PadState(2001)}],\"events\":[");
        sb.Append(string.Join(",", s_events.Select(x => "\"" + x + "\"")));
        sb.Append("]}");
        s_events.Clear();
        return sb.ToString();
    }
}
