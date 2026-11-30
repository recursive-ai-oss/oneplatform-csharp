namespace OnePlatform;

/// <summary>Thrown by <see cref="Window.Activate"/> when the window system has no way to bring a window forward.</summary>
public sealed class ActivationUnavailableException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="requirement">The protocol or capability that is missing, such as <c>xdg_activation_v1</c>.</param>
    public ActivationUnavailableException(string message, string requirement)
        : base(message)
    {
        Requirement = requirement;
    }

    /// <summary>The protocol or capability that is missing, such as <c>xdg_activation_v1</c>.</summary>
    public string Requirement { get; }
}

/// <summary>Helpers a program that is about to hand over to its running instance uses so that instance may take the foreground.</summary>
public static class WindowActivation
{
    /// <summary>
    /// Windows only: lets the process <paramref name="processId"/> bring a window to the foreground (<c>AllowSetForegroundWindow</c>).
    /// The second launch calls it for the first before it exits, because Windows lets only the foreground process pass that right on.
    /// </summary>
    /// <param name="processId">The running instance's process id.</param>
    /// <returns>True when the permission was granted; false on other platforms or when Windows refused.</returns>
    public static bool AllowForeground(int processId) =>
        OperatingSystem.IsWindows() && processId > 0 && Win32Native.AllowSetForegroundWindow((uint)processId);
}
