namespace OnePlatform.Shell;

/// <summary>
/// A desktop service the operating system will not give the app as it is: a permission the user has not granted, or a requirement the
/// app's packaging does not meet (for example notifications on macOS from a program that is not in an app bundle). The message says what
/// to do; nothing is skipped silently.
/// </summary>
public class ShellUnavailableException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="service">The service that is not available, such as <c>Notifications</c>.</param>
    /// <param name="requirement">What is missing, such as <c>permission to show notifications (System Settings, Notifications)</c>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public ShellUnavailableException(string service, string requirement)
        : base(Describe(service, requirement))
    {
        Service = service;
        Requirement = requirement;
    }

    /// <summary>Creates the exception with the failure that caused it.</summary>
    /// <param name="service">The service that is not available.</param>
    /// <param name="requirement">What is missing.</param>
    /// <param name="inner">The failure behind it, such as the bus error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="service"/> or <paramref name="requirement"/> is null.</exception>
    public ShellUnavailableException(string service, string requirement, Exception? inner)
        : base(Describe(service, requirement), inner!)
    {
        Service = service;
        Requirement = requirement;
    }

    /// <summary>The service that is not available.</summary>
    public string Service { get; }

    /// <summary>What is missing.</summary>
    public string Requirement { get; }

    private static string Describe(string service, string requirement)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(requirement);
        return $"{service} is not available: {requirement}.";
    }
}
