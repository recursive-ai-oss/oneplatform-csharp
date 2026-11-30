using System.Runtime.InteropServices;
using OnePlatform;
using OnePlatform.DBus;
using OnePlatform.Shell;

// Usage: IconProof [--icon] [--seconds N] [--name themed-name]
// Opens a window (app id org.example.iconproof, which has no desktop entry anywhere) and a tray icon. With --icon both get a picture
// of the application's own; without it they get only what the system would take from an installed entry, which here is nothing.
var withIcon = args.Contains("--icon");
var seconds = args.Contains("--seconds") ? int.Parse(args[Array.IndexOf(args, "--seconds") + 1], System.Globalization.CultureInfo.InvariantCulture) : 60;
string? themed = args.Contains("--name") ? args[Array.IndexOf(args, "--name") + 1] : null;

using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, EnableGamepadDevices = false });
var window = app.CreateWindow(new WindowOptions { Title = "Icon proof", AppId = "org.example.iconproof", Width = 420, Height = 260 });

var picture = MakeIcon(128);
Console.WriteLine($"window icon set: {(withIcon ? window.SetIcon([picture], themed) : "skipped")}");

using var bus = DBusConnection.ConnectSession();
TrayIcon tray;
if (withIcon)
{
    tray = await TrayIcon.CreateAsync(bus, "iconproof", "Icon proof", [picture], themed);
}
else
{
    tray = await TrayIcon.CreateAsync(bus, "iconproof", "Icon proof", "org.example.iconproof");
}

Console.WriteLine($"tray registered with {tray.Watcher}; icon pictures: {withIcon}");
Draw(window);
var end = Environment.TickCount64 + (seconds * 1000L);
while (Environment.TickCount64 < end)
{
    app.PumpEvents(500);
    var redraw = false;
    while (app.TryGetEvent(out var e))
    {
        redraw |= e.Kind == PlatformEventKind.WindowResized;
    }

    if (redraw)
    {
        Draw(window);
    }
}

tray.Dispose();

// An orange rounded square with a white diagonal stripe and a blue dot: easy to tell from the placeholder at 16 to 64 pixels.
static IconImage MakeIcon(int size)
{
    var px = new byte[size * size * 4];
    for (var y = 0; y < size; y++)
    {
        for (var x = 0; x < size; x++)
        {
            var inset = size / 16;
            var radius = size / 4;
            var cx = Math.Clamp(x, inset + radius, size - inset - radius - 1);
            var cy = Math.Clamp(y, inset + radius, size - inset - radius - 1);
            var inside = x >= inset && y >= inset && x < size - inset && y < size - inset && ((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) <= radius * radius;
            byte r = 0, g = 0, b = 0, a = 0;
            if (inside)
            {
                (r, g, b, a) = (255, 140, 0, 255);
                if (Math.Abs(x - y) < size / 8)
                {
                    (r, g, b) = (255, 255, 255);
                }

                var dx = x - (size * 3 / 4);
                var dy = y - (size / 4);
                if ((dx * dx) + (dy * dy) < (size / 8) * (size / 8))
                {
                    (r, g, b) = (20, 60, 220);
                }
            }

            var i = ((y * size) + x) * 4;
            (px[i], px[i + 1], px[i + 2], px[i + 3]) = (r, g, b, a);
        }
    }

    return new IconImage(size, size, px);
}

static void Draw(Window w)
{
    var pixels = new uint[w.Width * w.Height];
    Array.Fill(pixels, 0xFF1F2937u);
    w.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), w.Width, w.Height);
}
