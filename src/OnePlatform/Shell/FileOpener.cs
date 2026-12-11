using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Cocoa;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// Opens files and folders with the user's default program, and shows a file selected in the system's file manager.
/// <list type="table">
/// <item><term>Linux</term><description>Open: the OpenURI portal's <c>OpenFile</c> with a file descriptor (so it also works from a sandbox); a folder goes to <c>org.freedesktop.FileManager1.ShowFolders</c>. Reveal: <c>FileManager1.ShowItems</c>, then the portal's <c>OpenDirectory</c>; in a sandbox the portal goes first. If a call fails with no service to answer it, the next is tried; when none answers the call throws <see cref="ShellUnavailableException"/>.</description></item>
/// <item><term>macOS</term><description><c>NSWorkspace</c> <c>openURL:</c> and <c>activateFileViewerSelectingURLs:</c>.</description></item>
/// <item><term>Windows</term><description><c>ShellExecuteW</c> with the <c>open</c> verb, and <c>SHOpenFolderAndSelectItems</c>.</description></item>
/// <item><term>Android, iOS, browser</term><description>Not available: the systems open a document only through a content provider or a document-interaction controller the app must declare. The calls throw <see cref="ShellUnavailableException"/>.</description></item>
/// </list>
/// The calls return once the system has accepted the request; they do not wait for the program to start. They may be called from any
/// thread, except on macOS where, like the rest of AppKit, they belong to the main thread.
/// </summary>
public static class FileOpener
{
    /// <summary>Whether this operating system has a way to open files and show them in a file manager. False on Android, iOS and in the browser. True does not promise that a handler or file manager is installed.</summary>
    public static bool IsSupported => RunningOn.Desktop;

    /// <summary>Opens a file with its default program, or a folder in the file manager.</summary>
    /// <param name="path">An existing file or folder. A relative path is taken from the current directory.</param>
    /// <param name="cancellation">Cancels waiting for the system's answer.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">There is no file or folder at the path.</exception>
    /// <exception cref="ShellUnavailableException">The system has no way to do it: no portal or file manager on Linux, no program registered for the file type on Windows or macOS, or a platform without it (see <see cref="IsSupported"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled, or on Linux the person dismissed the program chooser the portal showed (nothing was opened).</exception>
    public static Task OpenAsync(string path, CancellationToken cancellation = default)
    {
        var full = Resolve(path, out var isDirectory);
        return Backend.OpenAsync(full, isDirectory, cancellation);
    }

    /// <summary>Shows a file or folder selected in the system's file manager (Explorer, Finder, or the desktop's own).</summary>
    /// <param name="path">An existing file or folder. A relative path is taken from the current directory.</param>
    /// <param name="cancellation">Cancels waiting for the system's answer.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">There is no file or folder at the path.</exception>
    /// <exception cref="ShellUnavailableException">The system has no file manager to ask (see <see cref="IsSupported"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static Task RevealAsync(string path, CancellationToken cancellation = default)
    {
        var full = Resolve(path, out var isDirectory);
        return Backend.RevealAsync(full, isDirectory, cancellation);
    }

    private static string Resolve(string path, out bool isDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path.Contains('\0'))
        {
            throw new ArgumentException("A path must not contain NUL characters.", nameof(path));
        }

        var full = Path.GetFullPath(path);
        isDirectory = Directory.Exists(full);
        if (!isDirectory && !File.Exists(full))
        {
            throw new FileNotFoundException("There is nothing at '" + full + "' to open.", full);
        }

        return full;
    }

    internal static IFileOpenerBackend Backend { get; set; } = CreateBackend();

    private static IFileOpenerBackend CreateBackend()
    {
        if (OperatingSystem.IsLinux() && !RunningOn.Android)
        {
            return new LinuxFileOpener(null);
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsFileOpener();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacFileOpener();
        }

        return new NoFileOpener();
    }
}

internal interface IFileOpenerBackend
{
    Task OpenAsync(string fullPath, bool isDirectory, CancellationToken cancellation);

    Task RevealAsync(string fullPath, bool isDirectory, CancellationToken cancellation);
}

internal sealed class NoFileOpener : IFileOpenerBackend
{
    private static ShellUnavailableException Error() =>
        new("Opening files", "a way to hand a file to another program; Android and iOS open a document only through a content provider or document controller the app declares, and a browser page cannot");

    public Task OpenAsync(string fullPath, bool isDirectory, CancellationToken cancellation) => Task.FromException(Error());

    public Task RevealAsync(string fullPath, bool isDirectory, CancellationToken cancellation) => Task.FromException(Error());
}

/// <summary>Linux: the OpenURI portal and the freedesktop FileManager1 interface.</summary>
internal sealed class LinuxFileOpener : IFileOpenerBackend
{
    private const string Feature = "Opening files";
    private const string OpenUriIface = "org.freedesktop.portal.OpenURI";
    private const string FileManager = "org.freedesktop.FileManager1";
    private const string FileManagerPath = "/org/freedesktop/FileManager1";

    private static readonly TimeSpan FileManagerTimeout = TimeSpan.FromSeconds(10);

    // The portal may show a program chooser and waits for the person; this bounds a request nobody answers (no backend to show it, nobody at the screen).
    internal static TimeSpan PortalAnswerTimeout { get; set; } = TimeSpan.FromMinutes(5);

    private readonly string? _busAddress;
    private readonly bool? _sandboxed;

    /// <param name="busAddress">A bus to use instead of the session bus (tests).</param>
    /// <param name="sandboxed">Overrides sandbox detection (tests).</param>
    public LinuxFileOpener(string? busAddress, bool? sandboxed = null)
    {
        _busAddress = busAddress;
        _sandboxed = sandboxed;
    }

    private bool Sandboxed => _sandboxed ?? (File.Exists("/.flatpak-info") || Environment.GetEnvironmentVariable("SNAP") is { Length: > 0 });

    public Task OpenAsync(string fullPath, bool isDirectory, CancellationToken cancellation) =>
        RunAsync(isDirectory
            ? Order(c => ShowAsync(c, "ShowFolders", fullPath, cancellation), c => PortalAsync(c, "OpenFile", fullPath, cancellation))
            : Order(c => PortalAsync(c, "OpenFile", fullPath, cancellation)));

    public Task RevealAsync(string fullPath, bool isDirectory, CancellationToken cancellation) =>
        RunAsync(Order(c => ShowAsync(c, "ShowItems", fullPath, cancellation), c => PortalAsync(c, "OpenDirectory", fullPath, cancellation)));

    // Outside a sandbox the file manager's own interface is the direct route; inside one it is not reachable and the portal is the way.
    private Func<DBusConnection, Task>[] Order(params Func<DBusConnection, Task>[] routes) =>
        Sandboxed ? Enumerable.Reverse(routes).ToArray() : routes;

    private async Task RunAsync(Func<DBusConnection, Task>[] routes)
    {
        DBusConnection connection;
        try
        {
            connection = _busAddress is null ? DBusConnection.ConnectSessionWithUnixFds() : DBusConnection.ConnectWithUnixFds(_busAddress);
        }
        catch (DBusException e)
        {
            throw new ShellUnavailableException(Feature, "a session bus with the XDG Desktop Portal or a file manager (" + e.Message + ")", e);
        }

        using (connection)
        {
            var reasons = new List<string>();
            foreach (var route in routes)
            {
                try
                {
                    await route(connection).ConfigureAwait(false);
                    return;
                }
                catch (ShellUnavailableException e)
                {
                    reasons.Add(e.Requirement);
                }
            }

            throw new ShellUnavailableException(Feature, string.Join("; or ", reasons));
        }
    }

    private static async Task ShowAsync(DBusConnection c, string member, string path, CancellationToken ct)
    {
        const string Requirement = "a file manager that serves org.freedesktop.FileManager1 on the session bus (Dolphin, Nautilus, Nemo, Thunar and others do)";
        try
        {
            await c.CallAsync(
                DBusMessage.MethodCall(FileManager, FileManagerPath, FileManager, member,
                    DBusValue.FromStrings(new[] { new Uri(path).AbsoluteUri }), DBusValue.FromString("")),
                FileManagerTimeout, ct).ConfigureAwait(false);
        }
        catch (DBusErrorException e) when (SecretServiceBackend.IsMissing(e.ErrorName) || e.ErrorName is "org.freedesktop.DBus.Error.UnknownMethod" or "org.freedesktop.DBus.Error.UnknownObject")
        {
            throw new ShellUnavailableException(Feature, Requirement, e);
        }
        catch (TimeoutException e)
        {
            throw new ShellUnavailableException(Feature, Requirement + "; the one on the bus did not answer in " + FileManagerTimeout.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds", e);
        }
    }

    private static async Task PortalAsync(DBusConnection c, string member, string path, CancellationToken caller)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(caller);
        bound.CancelAfter(PortalAnswerTimeout);
        var ct = bound.Token;
        if (!c.SupportsUnixFds)
        {
            throw new ShellUnavailableException(Feature, "a session bus that passes file descriptors (the portal takes the file as one)");
        }

        // The portal opens the descriptor itself and so can reach the file from a sandbox; a read-only handle is all it needs.
        using var fd = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
        try
        {
            var (code, _) = await Portal.GuardAsync(Feature, async () =>
            {
                await Portal.RequireAsync(c, OpenUriIface).ConfigureAwait(false);
                return await Portal.RequestAsync(c, OpenUriIface, member, token => new[]
                {
                    Portal.Str(""),
                    DBusValue.FromUnixFd(0),
                    DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("handle_token", Portal.Str(token)) }),
                }, ct, new[] { fd }).ConfigureAwait(false);
            }).ConfigureAwait(false);

            // Response codes of org.freedesktop.portal.Request: 0 success, 1 the user cancelled (here: dismissed the program chooser), 2 anything else.
            if (code == 1)
            {
                throw new OperationCanceledException("The program chooser the portal showed for this file was dismissed; nothing was opened.");
            }

            if (code != 0)
            {
                throw new ShellUnavailableException(Feature, "a program the portal can start for this file (the portal's " + member + " request ended with response code " + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            }
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new ShellUnavailableException(Feature, "a portal backend that answers (the " + member + " request got no response in " + PortalAnswerTimeout.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds, so it was closed)");
        }
        catch (DBusErrorException e) when (e.ErrorName is "org.freedesktop.portal.Error.NotFound" or "org.freedesktop.portal.Error.Failed" or "org.freedesktop.DBus.Error.InvalidArgs")
        {
            throw new ShellUnavailableException(Feature, "a program the portal can start for this file (" + e.ErrorText + ")", e);
        }
    }
}

/// <summary>Windows: the shell's open verb and Explorer's select-item call.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsFileOpener : IFileOpenerBackend
{
    private const string Feature = "Opening files";
    private const int SeErrNoAssoc = 31, SeErrAssocIncomplete = 27;

    public Task OpenAsync(string fullPath, bool isDirectory, CancellationToken cancellation) =>
        RunSta(() =>
        {
            var result = ShellExecute(0, "open", fullPath, null, null, 1);
            if (result <= 32)
            {
                var why = result is SeErrNoAssoc or SeErrAssocIncomplete
                    ? "a program registered for this file type (Settings, Apps, Default apps)"
                    : "a program that can open the file (ShellExecute returned " + result + ")";
                throw new ShellUnavailableException(Feature, why);
            }
        }, cancellation);

    public Task RevealAsync(string fullPath, bool isDirectory, CancellationToken cancellation) =>
        RunSta(() =>
        {
            nint item = 0;
            var hr = SHParseDisplayName(fullPath, 0, &item, 0, null);
            if (hr < 0 || item == 0)
            {
                throw new ShellUnavailableException(Feature, "a shell item for the path (SHParseDisplayName 0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + ")");
            }

            try
            {
                // Selecting the item itself (cidl 0 means the folder pidl is the item) makes Explorer open its parent with it selected.
                hr = SHOpenFolderAndSelectItems(item, 0, null, 0);
                if (hr < 0)
                {
                    throw new ShellUnavailableException(Feature, "Explorer to show the item (SHOpenFolderAndSelectItems 0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + ")");
                }
            }
            finally
            {
                ILFree(item);
            }
        }, cancellation);

    // Shell calls want a single-threaded apartment and a thread of their own; the thread pool's are multithreaded.
    private static Task RunSta(Action work, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            _ = ShellNative.CoInitializeEx(0, 2);
            try
            {
                work();
                done.TrySetResult();
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        })
        { IsBackground = true, Name = "oneplatform-open" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint ShellExecute(nint window, string verb, string file, string? parameters, string? directory, int show);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int SHParseDisplayName(string name, nint bindingContext, nint* pidl, uint attributesIn, uint* attributesOut);

    [LibraryImport("shell32.dll")]
    private static unsafe partial int SHOpenFolderAndSelectItems(nint folder, uint count, nint* items, uint flags);

    [LibraryImport("shell32.dll")]
    private static partial void ILFree(nint pidl);
}

/// <summary>macOS: NSWorkspace, called on the caller's thread (the main thread).</summary>
internal sealed class MacFileOpener : IFileOpenerBackend
{
    private const string Feature = "Opening files";

    public Task OpenAsync(string fullPath, bool isDirectory, CancellationToken cancellation) =>
        Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            using var pool = new Pool();
            var url = FileUrl(fullPath);
            var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
            if (Msg.Flag(workspace, ObjC.Sel("openURL:"), url) == 0)
            {
                throw new ShellUnavailableException(Feature, "an application that opens this file (NSWorkspace refused it)");
            }

            Settle();
        });

    public Task RevealAsync(string fullPath, bool isDirectory, CancellationToken cancellation) =>
        Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            using var pool = new Pool();
            var url = FileUrl(fullPath);
            var urls = Msg.Obj(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), url);
            var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
            Msg.Void(workspace, ObjC.Sel("activateFileViewerSelectingURLs:"), urls);
            Settle();
        });

    // AppKit's workspace calls belong to the main thread, as everything in MacDesktop does, so the work runs on the caller's thread.
    private static Task Run(Action work)
    {
        try
        {
            work();
            return Task.CompletedTask;
        }
        catch (ShellUnavailableException e)
        {
            return Task.FromException(e);
        }
    }

    // NSWorkspace hands the request to Launch Services asynchronously, and the reply and the hand-over are delivered through the calling
    // thread's run loop. A program with no main loop running (a tool, a test) would drop the request on exit, so the loop is run briefly.
    private static void Settle()
    {
        var until = Msg.Obj(ObjC.Class("NSDate"), ObjC.Sel("dateWithTimeIntervalSinceNow:"), 0.5);
        Msg.Void(Msg.Obj(ObjC.Class("NSRunLoop"), ObjC.Sel("currentRunLoop")), ObjC.Sel("runUntilDate:"), until);
    }

    private static nint FileUrl(string path)
    {
        // The classes are looked up by name, and a program that has not started the Cocoa backend has not loaded AppKit yet.
        ObjC.LoadFrameworks();
        return Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NSString(path));
    }
}
