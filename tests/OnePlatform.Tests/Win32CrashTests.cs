using System.Diagnostics;
using System.Runtime.InteropServices;
using OnePlatform.Printing;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>Calls into Windows that once ended the process: the print dialog outside a single-threaded apartment, and a toast's activation event.</summary>
[Collection("windows desktop")]
public sealed partial class Win32CrashTests
{
    private const uint WmClose = 0x10, GwOwner = 4;

    [Fact]
    public void AToastIsListenedToAndLetGo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        var entry = WindowsToast.Create(new DesktopNotification { Id = "n", Title = "t", Buttons = [new NotificationButton("Go", "go")] }, (_, _) => { });

        // Windows writes a token only when the handler was really added; without one, clicks are lost and letting go crashes.
        Assert.NotEqual(0, entry.Token);
        entry.Detach();
        Assert.Equal(0, entry.Toast);
    }

    [Theory]
    [InlineData(ApartmentState.MTA)]
    [InlineData(ApartmentState.STA)]
    public void ThePrintDialogOpensFromEitherApartment(ApartmentState apartment)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows only");
        }

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                ShowAndClose();
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        {
            IsBackground = true,
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(apartment);
        }

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the dialog call did not return");
        Assert.Null(failure);
    }

    // This thread owns the parent window and calls the dialog, as an app's UI thread does; another closes the dialog.
    private static void ShowAndClose()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "print dialog owner", Width = 320, Height = 200 });
        Pump.For(app, 100);
        var owner = window.NativeHandle.Window;
        var before = Dialogs(owner);

        using var finished = new ManualResetEventSlim();
        var closed = false;
        var closer = new Thread(() =>
        {
            while (!finished.IsSet)
            {
                foreach (var dialog in Dialogs(owner))
                {
                    if (before.Contains(dialog))
                    {
                        continue;
                    }

                    Thread.Sleep(2000); // let the dialog finish setting up
                    closed = PostMessage(dialog, WmClose, 0, 0) != 0;
                    return;
                }

                Thread.Sleep(50);
            }
        })
        {
            IsBackground = true,
        };
        closer.Start();

        using var service = new PrintService();
        var shown = service.ShowDialogAsync(new PrintDialogOptions { Window = window, PageCount = 1 });
        finished.Set();
        closer.Join();
        using var session = shown.GetAwaiter().GetResult().Session;
        Assert.True(closed, "the dialog was not found");
        Assert.Null(session);
    }

    // The print dialogs on screen for this process: the classic one is a dialog box owned by the parent window; the one of Windows 11
    // belongs to another process and names this one in its title.
    private static List<nint> Dialogs(nint owner)
    {
        var found = new List<nint>();
        for (nint h = 0; (h = FindWindowEx(0, h, "#32770", 0)) != 0;)
        {
            if (GetWindow(h, GwOwner) == owner && IsWindowVisible(h) != 0)
            {
                found.Add(h);
            }
        }

        var title = new char[256];
        var name = Process.GetCurrentProcess().ProcessName;
        for (nint h = 0; (h = FindWindowEx(0, h, "ApplicationFrameWindow", 0)) != 0;)
        {
            var length = InternalGetWindowText(h, title, title.Length);
            if (IsWindowVisible(h) != 0 && new string(title, 0, length).StartsWith(name, StringComparison.Ordinal))
            {
                found.Add(h);
            }
        }

        return found;
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string className, nint title);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hwnd, uint command);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int InternalGetWindowText(nint hwnd, [Out] char[] text, int capacity);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    private static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);
}
