namespace OnePlatform;

/// <summary>Thrown by <see cref="Window.Hide"/> and <see cref="Window.Show"/> where the window system cannot hide this window.</summary>
public sealed class WindowHideUnavailableException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened and what to do instead.</param>
    public WindowHideUnavailableException(string message)
        : base(message)
    {
    }
}

public abstract partial class Window
{
    /// <summary>
    /// Whether <see cref="Hide"/> and <see cref="Show"/> work for this window: true for ordinary windows on Windows, X11, macOS and
    /// Wayland; false for popups and overlays, phones and browsers, where a program closes the window instead.
    /// </summary>
    public virtual bool CanHide => false;

    /// <summary>
    /// False between <see cref="Hide"/> and <see cref="Show"/>; true otherwise, including while the window is minimized or still being
    /// mapped. It follows the program's own calls, not what the user sees on screen.
    /// </summary>
    public bool IsVisible { get; private protected set; } = true;

    /// <summary>
    /// Takes the window off the screen without closing it (no taskbar entry, no Dock tile, no Alt-Tab entry on Windows and X11; on macOS
    /// the Dock tile stays while the app runs). The window keeps its content, size and state and keeps receiving events that need no
    /// pixels. Hiding a hidden window does nothing. Call it on the app's thread.
    /// </summary>
    /// <remarks>
    /// Wayland has no hide request: the window unmaps by attaching no buffer, which makes the compositor forget the title, app id, size
    /// limits and maximized state, and <see cref="Show"/> sets them again. A GPU swapchain that presents while the window is hidden maps it
    /// again; present nothing between the two calls.
    /// </remarks>
    /// <exception cref="WindowHideUnavailableException"><see cref="CanHide"/> is false.</exception>
    /// <exception cref="ObjectDisposedException">The window is closed.</exception>
    public void Hide()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (!IsVisible)
        {
            return;
        }

        if (!CanHide)
        {
            throw new WindowHideUnavailableException("This window cannot be hidden; close it instead.");
        }

        HideCore();
        IsVisible = false;
    }

    /// <summary>
    /// Puts a hidden window back on the screen at its old size and state, without taking the keyboard focus where the system allows that.
    /// On Wayland the window appears once the compositor has answered, a moment later, and the program should draw a new frame after the
    /// <see cref="PlatformEventKind.WindowResized"/> or any event that follows. Showing a visible window does nothing.
    /// </summary>
    /// <exception cref="WindowHideUnavailableException"><see cref="CanHide"/> is false.</exception>
    /// <exception cref="ObjectDisposedException">The window is closed.</exception>
    public void Show()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (IsVisible)
        {
            return;
        }

        if (!CanHide)
        {
            throw new WindowHideUnavailableException("This window cannot be hidden, so it cannot be shown again.");
        }

        ShowCore();
        IsVisible = true;
    }

    private protected virtual void HideCore()
    {
    }

    private protected virtual void ShowCore()
    {
    }
}
