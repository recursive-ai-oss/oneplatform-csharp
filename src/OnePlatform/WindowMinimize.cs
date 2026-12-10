namespace OnePlatform;

/// <summary>Thrown by <see cref="Window.Minimize"/> when the window system has told the program it cannot minimize the window.</summary>
public sealed class MinimizeUnavailableException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="requirement">The capability that is missing, such as <c>xdg_toplevel.wm_capabilities: minimize</c>.</param>
    public MinimizeUnavailableException(string message, string requirement)
        : base(message)
    {
        Requirement = requirement;
    }

    /// <summary>The capability that is missing, such as <c>xdg_toplevel.wm_capabilities: minimize</c>.</summary>
    public string Requirement { get; }
}
