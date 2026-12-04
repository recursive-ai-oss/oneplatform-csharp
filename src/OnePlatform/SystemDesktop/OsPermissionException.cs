using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>
/// The operating system will not let the program do this until the user grants a permission: Accessibility to control other programs'
/// input and Screen Recording to read the screen on macOS, or consent in the desktop portal's dialog on Wayland. The message says where
/// to grant it. Nothing is skipped silently and no fake result is returned.
/// </summary>
public sealed class OsPermissionException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="service">What was asked for, such as <c>System-wide input</c>.</param>
    /// <param name="permission">The permission's name as the user sees it, such as <c>Accessibility</c>.</param>
    /// <param name="howToGrant">What the user does to grant it.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public OsPermissionException(string service, string permission, string howToGrant)
        : base(service, "the '" + permission + "' permission is not granted (" + howToGrant + ")")
    {
        Permission = permission;
    }

    /// <summary>The permission that is missing, as the operating system names it.</summary>
    public string Permission { get; }
}
