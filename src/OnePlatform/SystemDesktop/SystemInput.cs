using System.Threading.Tasks;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>How <see cref="SystemInput"/> reaches the desktop.</summary>
public enum SystemInputBackend : byte
{
    /// <summary>The best one for this system: <c>SendInput</c> on Windows, Quartz events on macOS; on Linux the remote-desktop portal when a Wayland session is running, otherwise XTEST.</summary>
    Auto,

    /// <summary>Windows <c>SendInput</c>.</summary>
    Windows,

    /// <summary>macOS Quartz event services (<c>CGEventPost</c>). Needs the Accessibility permission.</summary>
    Quartz,

    /// <summary>The X11 XTEST extension, on the X server named by <see cref="SystemInputOptions.DisplayName"/> or <c>DISPLAY</c>. Under Xwayland this reaches X windows only.</summary>
    XTest,

    /// <summary>The XDG <c>RemoteDesktop</c> portal, which reaches every window on a Wayland desktop after the user consents in the portal's dialog.</summary>
    RemoteDesktopPortal,
}

/// <summary>Options for <see cref="SystemInput.OpenAsync"/>.</summary>
public sealed record SystemInputOptions
{
    /// <summary>The way to deliver input. <see cref="SystemInputBackend.Auto"/> picks for the running system.</summary>
    public SystemInputBackend Backend { get; init; } = SystemInputBackend.Auto;

    /// <summary>XTEST: the X display name such as <c>:1</c>; null reads <c>DISPLAY</c>.</summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// Portal: the session bus connection to use. When null a new connection is made and owned by the <see cref="SystemInput"/>. A shared
    /// connection should have <see cref="DBusConnection.PortalAppId"/> set, as portals identify the caller by it.
    /// </summary>
    public DBusConnection? Connection { get; init; }

    /// <summary>Portal: also ask for the monitors, which absolute pointer positions (<see cref="SystemInput.MoveTo"/>) need. Without it only relative movement works. The desktop's dialog may then ask which monitors to share, though no video is read.</summary>
    public bool AbsolutePointer { get; init; } = true;

    /// <summary>Portal: the parent window identifier for the consent dialog (<c>x11:&lt;hex id&gt;</c> or <c>wayland:&lt;handle&gt;</c>), or empty.</summary>
    public string ParentWindow { get; init; } = "";
}

/// <summary>
/// Input sent to the whole desktop: the pointer, clicks, wheel, keys and text reach whichever window is under the pointer or has the
/// keyboard focus, whatever program owns it. This is separate from <see cref="InputInjector"/>, which feeds only the app's own event queue,
/// and it is opt-in: nothing here runs unless the program opens one.
/// <para>
/// Pointer positions are in the desktop's pixel coordinates, the same ones <see cref="ScreenCapture.GetDisplays"/> reports: the origin is
/// the top-left of the desktop, a second monitor to the left has negative x. On macOS they are points (what the system calls global display
/// coordinates), not pixels.
/// </para>
/// <para>
/// Every OS gates this: macOS needs the Accessibility permission (<see cref="OsPermissionException"/>), a Wayland desktop needs the user
/// to accept the portal's dialog, Windows refuses to send input into windows of a higher integrity level (the call succeeds but the
/// window never sees it). A missing capability throws a <see cref="ShellUnavailableException"/> that names it.
/// </para>
/// <para>Threading: members may be called from any thread, one at a time. Calls return when the event was handed to the system, not when the target window handled it.</para>
/// </summary>
public sealed class SystemInput : IDisposable
{
    private readonly ISystemInputBackend _backend;
    private readonly object _gate = new();
    private bool _disposed;

    private SystemInput(ISystemInputBackend backend) => _backend = backend;

    /// <summary>The way this instance delivers input.</summary>
    public SystemInputBackend Backend => _backend.Kind;

    /// <summary>
    /// Opens system-wide input. On Windows, X11 and macOS (with permission) it completes at once; on a Wayland desktop it waits for the
    /// user to answer the portal's dialog.
    /// </summary>
    /// <param name="options">Options, or null for the defaults.</param>
    /// <param name="cancellation">Cancels the wait for the user's consent.</param>
    /// <returns>The opened input.</returns>
    /// <exception cref="OsPermissionException">The user has not granted the permission, or declined the dialog.</exception>
    /// <exception cref="ShellUnavailableException">This system has no way to send input, or the requested <see cref="SystemInputOptions.Backend"/> is not available here.</exception>
    /// <exception cref="OperationCanceledException">Cancelled while waiting for consent.</exception>
    public static async Task<SystemInput> OpenAsync(SystemInputOptions? options = null, CancellationToken cancellation = default)
    {
        options ??= new SystemInputOptions();
        var kind = options.Backend == SystemInputBackend.Auto ? Detect() : options.Backend;
        ISystemInputBackend backend = kind switch
        {
            SystemInputBackend.Windows => WindowsSystemInput.Open(),
            SystemInputBackend.Quartz => QuartzSystemInput.Open(),
            SystemInputBackend.XTest => XTestSystemInput.Open(options.DisplayName),
            SystemInputBackend.RemoteDesktopPortal => await PortalSystemInput.OpenAsync(options, cancellation).ConfigureAwait(false),
            _ => throw new ShellUnavailableException("System-wide input", "no way to send input to other programs is known for this system"),
        };
        return new SystemInput(backend);
    }

    /// <summary>Opens system-wide input and waits for it; see <see cref="OpenAsync"/>. Do not call on a thread the portal's reply needs.</summary>
    /// <param name="options">Options, or null for the defaults.</param>
    /// <exception cref="OsPermissionException">The user has not granted the permission, or declined the dialog.</exception>
    /// <exception cref="ShellUnavailableException">This system has no way to send input.</exception>
    public static SystemInput Open(SystemInputOptions? options = null) => OpenAsync(options).GetAwaiter().GetResult();

    /// <summary>Whether this process can name a way to send system-wide input on this OS. It does not check permissions.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    private static SystemInputBackend Detect()
    {
        if (OperatingSystem.IsWindows())
        {
            return SystemInputBackend.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return SystemInputBackend.Quartz;
        }

        if (OperatingSystem.IsLinux())
        {
            var wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            var x = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
            return wayland || !x ? SystemInputBackend.RemoteDesktopPortal : SystemInputBackend.XTest;
        }

        return SystemInputBackend.Auto;
    }

    /// <summary>Moves the pointer to a desktop position.</summary>
    /// <param name="x">Horizontal position in desktop pixels (points on macOS).</param>
    /// <param name="y">Vertical position, downwards.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    /// <exception cref="ShellUnavailableException">The backend cannot place the pointer absolutely.</exception>
    public void MoveTo(int x, int y) => Run(b => b.MoveTo(x, y));

    /// <summary>Moves the pointer relative to where it is.</summary>
    /// <param name="dx">Pixels to the right (negative: left).</param>
    /// <param name="dy">Pixels down (negative: up).</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    public void MoveBy(int dx, int dy) => Run(b => b.MoveBy(dx, dy));

    /// <summary>Presses or releases a pointer button at the pointer's position.</summary>
    /// <param name="button">The button.</param>
    /// <param name="down">True to press, false to release.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The button is not one of the five <see cref="MouseButton"/> values.</exception>
    public void Button(MouseButton button, bool down)
    {
        if (button > MouseButton.Forward)
        {
            throw new ArgumentOutOfRangeException(nameof(button));
        }

        Run(b => b.Button(button, down));
    }

    /// <summary>Presses and releases a button.</summary>
    /// <param name="button">The button; the left one by default.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    public void Click(MouseButton button = MouseButton.Left)
    {
        Button(button, true);
        Button(button, false);
    }

    /// <summary>Moves the pointer and clicks.</summary>
    /// <param name="x">Desktop x, as for <see cref="MoveTo"/>.</param>
    /// <param name="y">Desktop y.</param>
    /// <param name="button">The button.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    public void ClickAt(int x, int y, MouseButton button = MouseButton.Left)
    {
        MoveTo(x, y);
        Click(button);
    }

    /// <summary>Turns the wheel.</summary>
    /// <param name="dx">Notches to the right (negative: left).</param>
    /// <param name="dy">Notches down: positive scrolls the content down, as a wheel rolled towards the user does (negative: up).</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    public void Scroll(int dx, int dy) => Run(b => b.Scroll(dx, dy));

    /// <summary>Presses or releases a physical key (named by position on a US keyboard, as <see cref="Key"/> says).</summary>
    /// <param name="key">The key.</param>
    /// <param name="down">True to press, false to release.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    /// <exception cref="ArgumentException">The key is <see cref="Key.Unknown"/> or has no code on this system.</exception>
    public void Key(Key key, bool down)
    {
        if (key == OnePlatform.Key.Unknown)
        {
            throw new ArgumentException("There is no such key to press.", nameof(key));
        }

        Run(b => b.Key(key, down));
    }

    /// <summary>Presses and releases a key.</summary>
    /// <param name="key">The key.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    /// <exception cref="ArgumentException">The key is <see cref="Key.Unknown"/> or has no code on this system.</exception>
    public void KeyPress(Key key)
    {
        Key(key, true);
        Key(key, false);
    }

    /// <summary>
    /// Types text into the focused window as characters, whatever the keyboard layout, so any Unicode text works. The target sees text
    /// input, not the physical keys that would produce it; use <see cref="Key(OnePlatform.Key, bool)"/> for shortcuts.
    /// </summary>
    /// <param name="text">The text; not empty. Lone surrogates are rejected.</param>
    /// <exception cref="ObjectDisposedException">Disposed.</exception>
    /// <exception cref="ArgumentException">The text is empty or has an unpaired surrogate.</exception>
    public void TypeText(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                throw new ArgumentException("The text has an unpaired surrogate.", nameof(text));
            }
        }

        Run(b => b.Text(text));
    }

    private void Run(Action<ISystemInputBackend> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            action(_backend);
        }
    }

    /// <summary>Releases the connection (and the portal session, which ends the permission the user gave).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _backend.Dispose();
        }
    }
}

/// <summary>What each way of sending input implements. Coordinates and units are as <see cref="SystemInput"/> documents.</summary>
internal interface ISystemInputBackend : IDisposable
{
    SystemInputBackend Kind { get; }

    void MoveTo(int x, int y);

    void MoveBy(int dx, int dy);

    void Button(MouseButton button, bool down);

    void Scroll(int dx, int dy);

    void Key(Key key, bool down);

    void Text(string text);
}
