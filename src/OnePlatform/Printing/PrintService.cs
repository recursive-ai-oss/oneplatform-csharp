using System.Threading.Tasks;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Printing;

/// <summary>
/// Shows the system's print dialog and prints a document the app has already laid out. Linux goes through the XDG Print portal,
/// Windows through the common print dialog and the spooler, macOS through <c>NSPrintPanel</c> and <c>NSPrintOperation</c>. iOS, Android
/// and the browser have no printing here yet and say so with <see cref="ShellUnavailableException"/>.
/// </summary>
/// <remarks>
/// Thread-safety: members may be called from any thread. The dialog itself runs where the system needs it: on the UI thread through the
/// <c>post</c> delegate given to the constructor on Windows and macOS (without one, on the calling thread, which must be the UI thread),
/// and as a portal request on Linux. Missing services throw <see cref="ShellUnavailableException"/> (on Linux the
/// <see cref="PortalUnavailableException"/> subclass naming what to install); jobs the system rejects throw <see cref="PrintException"/>.
/// </remarks>
public sealed class PrintService : IDisposable
{
    private readonly Action<Action>? _post;
    private readonly DBusConnection? _given;
    private readonly object _lock = new();
    private DBusConnection? _own;
    private bool _disposed;

    /// <summary>Creates the service. Nothing is contacted until a method is called.</summary>
    /// <param name="post">Runs a delegate on the UI thread, for the system dialogs of Windows and macOS (for example <c>PlatformApp.Post</c>); null runs them on the calling thread.</param>
    /// <param name="bus">Linux only: the session bus connection the app already uses for portals, whose <see cref="DBusConnection.PortalAppId"/> is then kept. Null connects to the session bus on first use.</param>
    public PrintService(Action<Action>? post = null, DBusConnection? bus = null)
    {
        _post = post;
        _given = bus;
    }

    /// <summary>True on systems this library can print on (Linux, Windows, macOS). On Linux the portal can still be missing: ask <see cref="IsAvailableAsync"/>.</summary>
    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Whether the system can show a print dialog now: always on Windows and macOS, on Linux when the session bus has the Print portal.</summary>
    /// <returns>False when printing is not available; never throws for a missing portal.</returns>
    public async Task<bool> IsAvailableAsync()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return await PortalPrint.IsAvailableAsync(Bus()).ConfigureAwait(false);
            }
            catch (DBusException)
            {
                return false;
            }
        }

        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    }

    /// <summary>Shows the system print dialog.</summary>
    /// <param name="options">Title, parent window, page count and starting choices.</param>
    /// <param name="cancellation">Closes the dialog (Linux) or stops waiting for it.</param>
    /// <returns>The user's choices, or a cancelled result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The service was disposed.</exception>
    /// <exception cref="ShellUnavailableException">Printing is missing on this system (no portal; iOS, Android, browser), </exception>
    /// <exception cref="PrintException">The dialog or the system failed, or on Windows no usable <see cref="PrintDialogOptions.ParentWindow"/> was given (<see cref="PrintFailure.InvalidSettings"/>).</exception>
    public Task<PrintDialogResult> ShowDialogAsync(PrintDialogOptions options, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(options.ParentWindow) && options.Window is { } owner)
        {
            options = new PrintDialogOptions
            {
                Title = options.Title,
                ParentWindow = owner.GetPortalParent(),
                Window = owner,
                PageCount = options.PageCount,
                Initial = options.Initial,
            };
        }

        try
        {
            if (OperatingSystem.IsLinux())
            {
                return PortalPrint.ShowDialogAsync(Bus(), options, cancellation);
            }

            if (OperatingSystem.IsWindows())
            {
                return OnUiThread(() => WindowsPrint.ShowDialog(options));
            }

            if (OperatingSystem.IsMacOS())
            {
                return OnUiThread(() => MacPrint.ShowDialog(options, _post));
            }
        }
        catch (DBusException e) when (e is not DBusErrorException)
        {
            return Task.FromException<PrintDialogResult>(new ShellUnavailableException("Printing", "the session bus is not reachable: " + e.Message, e));
        }

        return Task.FromException<PrintDialogResult>(Unsupported());
    }

    /// <summary>Starts a session on a printer without asking the user: Windows and macOS only.</summary>
    /// <param name="settings">The printer by name (null for the default) and the rest of the choices.</param>
    /// <returns>A session to print with; the caller disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The service was disposed.</exception>
    /// <exception cref="ShellUnavailableException">Linux (the portal prints without its dialog only with a token the dialog gave), or a system without printing.</exception>
    /// <exception cref="PrintException">The printer is unknown or cannot be opened (<see cref="PrintFailure.InvalidSettings"/>).</exception>
    public PrintSession OpenSession(PrintSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (OperatingSystem.IsWindows())
        {
            return WindowsPrint.Open(settings);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacPrint.Open(settings, _post);
        }

        throw OperatingSystem.IsLinux()
            ? new ShellUnavailableException("Printing", "printing without the dialog is not available through the print portal; call ShowDialogAsync, which returns a session")
            : Unsupported();
    }

    /// <summary>Closes the connection this service opened for itself, if any.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _own?.Dispose();
            _own = null;
        }
    }

    private static ShellUnavailableException Unsupported() =>
        new("Printing", "printing is not available on this system (OnePlatform prints on Linux, Windows and macOS; iOS and Android are not supported yet)");

    // Descriptors travel over the bus only on a connection that negotiated them, so a connection handed in without that is not used
    // for the job: the service opens its own to the same address and declares the same portal app id.
    private DBusConnection Bus()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_given is { SupportsUnixFds: true })
            {
                return _given;
            }

            if (_own is null)
            {
                _own = _given is null ? DBusConnection.ConnectSessionWithUnixFds() : DBusConnection.ConnectWithUnixFds(_given.Address, _given.Dispatcher);
                if (_given is not null)
                {
                    _own.PortalAppId = _given.PortalAppId;
                    _own.PortalAppName = _given.PortalAppName;
                    _own.PortalCreateDesktopEntry = _given.PortalCreateDesktopEntry;
                }
            }

            return _own;
        }
    }

    private Task<T> OnUiThread<T>(Func<T> work)
    {
        if (_post is null)
        {
            try
            {
                return Task.FromResult(work());
            }
            catch (Exception e)
            {
                return Task.FromException<T>(e);
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _post(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception e)
            {
                tcs.SetException(e);
            }
        });
        return tcs.Task;
    }
}
