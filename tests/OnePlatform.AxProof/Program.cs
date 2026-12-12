using OnePlatform;
using OnePlatform.Accessibility;
using OnePlatform.Tests;

// Out-of-process check of the macOS accessibility bridge.
//
//   OnePlatform.AxProof host <stop-file>   opens a window with a small tree and serves it until the file exists (or 90 s)
//   OnePlatform.AxProof client <pid>       reads the host's tree through the AXUIElement API, hit-tests, presses, increments, sets a value,
//                                          moves focus, and prints the notifications the system delivered
//
// The client needs the Accessibility permission for the program that runs it (AXIsProcessTrusted); it touches only the pid it is given.
if (args.Length == 2 && args[0] == "host")
{
    return Host(args[1]);
}

// host-table <rows> <build-ms> <stop-file>: a window with a text area and a table of that many rows, answered by arithmetic (BigTableProvider).
if (args.Length == 4 && args[0] == "host-table")
{
    return HostTable(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture), args[3]);
}

// client-table <pid> [rows-to-walk]: times what a client does to a big table: the first look, the rows and columns, a cell by row and column,
// the visible rows, and a walk of the rows in ranges.
if (args.Length >= 2 && args[0] == "client-table" && int.TryParse(args[1], out var tablePid))
{
    return AxClient.RunTable(tablePid, args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0);
}

if (args.Length == 2 && args[0] == "client" && int.TryParse(args[1], out var pid))
{
    return AxClient.Run(pid);
}

Console.Error.WriteLine("usage: OnePlatform.AxProof host <stop-file> | client <pid>");
return 2;

static int Host(string stop)
{
    if (Environment.GetEnvironmentVariable("ONEPLATFORM_LIVE_DESKTOP") != "1")
    {
        Console.Error.WriteLine("skipped: the host opens a real window; set ONEPLATFORM_LIVE_DESKTOP=1 to run it");
        return 0;
    }

    var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
    var window = app.CreateWindow(new WindowOptions { Title = "AX proof window", Width = 480, Height = 360 });
    window.Accessibility.Provider = new HostProvider(TestTree.Standard(480, 360), window.Accessibility);
    Console.WriteLine("host pid=" + Environment.ProcessId);
    var end = Environment.TickCount64 + 90000;
    while (!File.Exists(stop) && Environment.TickCount64 < end)
    {
        app.PumpEvents(50);
        while (app.TryGetEvent(out _))
        {
        }
    }

    Console.WriteLine("host: stopping");
    window.Close();
    app.Dispose();
    return 0;
}

static int HostTable(int rows, int buildMs, string stop)
{
    if (Environment.GetEnvironmentVariable("ONEPLATFORM_LIVE_DESKTOP") != "1")
    {
        Console.Error.WriteLine("skipped: the host opens a real window; set ONEPLATFORM_LIVE_DESKTOP=1 to run it");
        return 0;
    }

    var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
    var window = app.CreateWindow(new WindowOptions { Title = "AX table window", Width = 480, Height = 360 });
    var provider = new BigTableProvider(rows, buildMs, window.Accessibility, Environment.GetEnvironmentVariable("ONEPLATFORM_PROOF_SHAPED") == "1");
    window.Accessibility.Provider = provider;
    Console.WriteLine("host pid=" + Environment.ProcessId + " rows=" + rows);
    var end = Environment.TickCount64 + 300000;
    while (!File.Exists(stop) && Environment.TickCount64 < end)
    {
        app.PumpEvents(50);
        while (app.TryGetEvent(out _))
        {
        }
    }

    Console.WriteLine("host: stopping, nodes described=" + provider.NodeCalls);
    window.Close();
    app.Dispose();
    return 0;
}

// Answers the actions a client sends and reports what changed through the window, as an app would.
internal sealed class HostProvider(TestTree tree, WindowAccessibility access) : IAccessibilityProvider
{
    public int RootId => tree.RootId;

    public int FocusedId => tree.FocusedId;

    public AccessibleNode? GetNode(int id) => tree.GetNode(id);

    public int HitTest(float x, float y) => tree.HitTest(x, y);

    public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args)
    {
        var arg = args;
        Console.WriteLine($"host: perform {action} on {id} args=({arg.Number}, {arg.Text}, {arg.Start}, {arg.End})");
        tree.Perform(id, action, arg);
        switch (action)
        {
            case AccessibleAction.Press when id == 2:
                tree.Update(2, n => n with { Name = "Saved" });
                access.NotifyNameChanged(2);
                break;
            case AccessibleAction.Increment when id == 4:
                tree.Update(4, n => n with { NumberValue = n.NumberValue + 1 });
                access.NotifyValueChanged(4);
                break;
            case AccessibleAction.SetValue when id == 3:
                tree.Update(3, n => n with { Text = arg.Text, SelectionStart = arg.Text!.Length, SelectionEnd = arg.Text.Length });
                access.NotifyValueChanged(3);
                break;
            case AccessibleAction.Focus:
                access.NotifyFocusChanged(id);
                break;
        }

        access.Flush();
        return true;
    }
}
