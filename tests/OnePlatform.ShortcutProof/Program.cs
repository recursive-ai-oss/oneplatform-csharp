using OnePlatform.DBus;
using OnePlatform.Shell;

// Usage: ShortcutProof [--no-register] [--id org.example.shortcutproof] [--no-entry] [--seconds N]
// Binds Ctrl+Alt+D with the desktop portal and prints every activation. By default the application id is declared on the connection
// (DBusConnection.PortalAppId); --no-register leaves it out, which is what a program started directly did before.
var register = !args.Contains("--no-register");
var id = args.Contains("--id") ? args[Array.IndexOf(args, "--id") + 1] : "org.example.shortcutproof";
var seconds = args.Contains("--seconds") ? int.Parse(args[Array.IndexOf(args, "--seconds") + 1], System.Globalization.CultureInfo.InvariantCulture) : 60;

using var bus = DBusConnection.ConnectSession();
if (register)
{
    bus.PortalAppId = id;
    bus.PortalCreateDesktopEntry = !args.Contains("--no-entry");
    bus.PortalAppName = "Shortcut proof";
}

try
{
    using var session = await GlobalShortcutsSession.CreateAsync(bus);
    session.Activated += (shortcut, time) => Console.WriteLine($"ACTIVATED {shortcut} at {time}");
    var bound = await session.BindAsync([new GlobalShortcut { Id = "demo", Description = "Shortcut proof", PreferredTrigger = "CTRL+ALT+d" }]);
    Console.WriteLine($"registration: {bus.PortalRegistration.State} {bus.PortalRegistration.Note}");
    foreach (var s in bound)
    {
        Console.WriteLine($"BOUND {s.Id} {s.TriggerDescription}");
    }

    Console.WriteLine("READY");
    await Task.Delay(TimeSpan.FromSeconds(seconds));
}
catch (DBusException e)
{
    Console.WriteLine($"registration: {bus.PortalRegistration.State} {bus.PortalRegistration.Note}");
    Console.WriteLine($"FAILED {e.GetType().Name}: {e.Message}");
    return 1;
}

return 0;
