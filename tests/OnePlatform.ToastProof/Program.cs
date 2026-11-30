using OnePlatform;
using OnePlatform.Shell;

// Shows one notification and prints the outcome on standard output, then keeps pumping so the toast stays up.
//
//   OnePlatform.ToastProof [seconds to stay open, default 8]
// The outcome also goes to toastproof.txt in the local application data folder.
var stay = args.Length > 0 && int.TryParse(args[0], out var s) ? s : 8;
var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
using var desk = new WindowsDesktop(a => a());
var report = new List<string>();
var task = desk.ShowAsync(new DesktopNotification { Id = "proof", Title = "Toast proof", Body = "OnePlatform raised this notification.", DefaultAction = "open" });
try
{
    await task;
    report.Add("RESULT sent");
}
catch (NotificationsDisabledException e)
{
    report.Add($"RESULT NotificationsDisabledException Setting={e.Setting}");
    report.Add("MESSAGE " + e.Message);
}
catch (ShellUnavailableException e)
{
    report.Add($"RESULT ShellUnavailableException Service={e.Service}");
    report.Add("MESSAGE " + e.Message);
}

// A packaged app launched from the Start menu has no console; its LocalApplicationData is the package's own folder.
foreach (var line in report)
{
    Console.WriteLine(line);
}

File.WriteAllLines(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "toastproof.txt"), report);

var end = Environment.TickCount64 + (stay * 1000L);
while (Environment.TickCount64 < end)
{
    app.PumpEvents(50);
    while (app.TryGetEvent(out _))
    {
    }
}

app.Dispose();
return 0;
