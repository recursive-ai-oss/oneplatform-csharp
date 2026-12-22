using System.Runtime.InteropServices;
using OnePlatform.Printing;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>Calls into Windows that once ended the process: the print dialog outside a single-threaded apartment, and a toast's activation event.</summary>
[Collection("windows desktop")]
public sealed partial class Win32CrashTests
{
    private const uint WmCommand = 0x111, GwOwner = 4;
    private const int IdOk = 1, IdCancel = 2;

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
    [InlineData(ApartmentState.MTA, false)]
    [InlineData(ApartmentState.MTA, true)]
    [InlineData(ApartmentState.STA, false)]
    public void ThePrintDialogOpensFromEitherApartment(ApartmentState apartment, bool print)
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
                ShowAndAnswer(print);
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

    // This thread owns the parent window and calls the dialog, as an app's UI thread does; another presses a button in the dialog.
    private static void ShowAndAnswer(bool print)
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "print dialog owner", Width = 320, Height = 200 });
        Pump.For(app, 100);
        var owner = window.NativeHandle.Window;

        using var finished = new ManualResetEventSlim();
        var pressed = false;
        var presser = new Thread(() =>
        {
            while (!finished.IsSet)
            {
                var dialog = DialogOwnedBy(owner);
                if (dialog != 0)
                {
                    Thread.Sleep(1000); // let the dialog finish setting up
                    var id = print ? IdOk : IdCancel;
                    pressed = PostMessage(dialog, WmCommand, (nuint)id, GetDlgItem(dialog, id)) != 0;
                    return;
                }

                Thread.Sleep(50);
            }
        })
        {
            IsBackground = true,
        };
        presser.Start();

        using var service = new PrintService();
        var options = new PrintDialogOptions { Window = window, PageCount = 1, Initial = new PrintSettings { Printer = "Microsoft Print to PDF" } };
        var shown = service.ShowDialogAsync(options);
        finished.Set();
        presser.Join();
        using var session = shown.GetAwaiter().GetResult().Session;
        Assert.True(pressed, "the dialog was not found");
        if (!print)
        {
            Assert.Null(session);
            return;
        }

        // The session outlives the thread the dialog ran on: its device context still prints.
        Assert.NotNull(session);
        var file = Path.Combine(Directory.CreateTempSubdirectory("oneplatform-print").FullName, "dialog.pdf");
        var document = new PrintDocument
        {
            Title = "OnePlatform dialog test",
            Pdf = OnePlatform.Tests.DBus.TestPdf.Make(1),
            PageCount = 1,
            RenderPage = _ => new PrintPageBitmap(8, 8, new byte[8 * 8 * 4]),
        };
        var result = session!.PrintAsync(document, new PrintJobOptions { OutputFile = file }).GetAwaiter().GetResult();
        Assert.Equal(1, result.PagesSent);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(file), 0, 4));
    }

    // The visible dialog (window class #32770) whose owner is the given window, or 0.
    private static nint DialogOwnedBy(nint owner)
    {
        for (nint h = 0; (h = FindWindowEx(0, h, "#32770", 0)) != 0;)
        {
            if (GetWindow(h, GwOwner) == owner && IsWindowVisible(h) != 0)
            {
                return h;
            }
        }

        return 0;
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string className, nint title);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hwnd, uint command);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetDlgItem(nint dialog, int id);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    private static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);
}
