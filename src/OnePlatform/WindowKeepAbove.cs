namespace OnePlatform;

/// <summary>Thrown by <see cref="Window.SetKeepAbove"/> when the window system has no way to keep this window above the others.</summary>
public sealed class KeepAboveUnavailableException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="requirement">The capability that is missing, such as <c>KWin</c> or <c>_NET_WM_STATE_ABOVE</c>.</param>
    public KeepAboveUnavailableException(string message, string requirement)
        : base(message)
    {
        Requirement = requirement;
    }

    /// <summary>The capability that is missing, such as <c>KWin</c> or <c>_NET_WM_STATE_ABOVE</c>.</summary>
    public string Requirement { get; }
}
