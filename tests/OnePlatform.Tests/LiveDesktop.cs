namespace OnePlatform.Tests;

/// <summary>
/// Gate for tests that put something on a person's screen on macOS: real windows, the application object, overlays, or system-wide input
/// and display capture. Background runs share the logged-in session, so these run only when <c>ONEPLATFORM_LIVE_DESKTOP=1</c> is set.
/// </summary>
internal static class LiveDesktop
{
    /// <summary>The skip reason, naming the variable.</summary>
    public const string Reason = "opens real windows or reads the screen on macOS; set ONEPLATFORM_LIVE_DESKTOP=1 to run";

    /// <summary>Whether this is macOS and the run was asked to use the live desktop.</summary>
    public static bool Enabled => OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("ONEPLATFORM_LIVE_DESKTOP") == "1";
}
