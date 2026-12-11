using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>How a "confirm it's you" request ended, or whether one could be made.</summary>
public enum UserPresenceResult
{
    /// <summary>The user proved who they are (fingerprint, face, or the device PIN when allowed).</summary>
    Success,

    /// <summary>The user dismissed the prompt, the app cancelled it, or chose Cancel after a face or finger did not match (the system prompt stays open for another try).</summary>
    Cancelled,

    /// <summary>The device has the hardware but nothing is set up: no fingerprint or face enrolled, no screen lock.</summary>
    NotEnrolled,

    /// <summary>This device or system has no way to ask (no sensor, an unsupported platform, the app is not allowed, or the sensor is busy).</summary>
    NotAvailable,

    /// <summary>Too many failed tries: the sensor is locked until the user unlocks the device another way.</summary>
    LockedOut,
}

/// <summary>What the confirmation prompt shows and accepts.</summary>
public sealed class UserPresenceOptions
{
    /// <summary>The prompt's title where the system has one (Android). Default: the reason.</summary>
    public string? Title { get; init; }

    /// <summary>Also accept the device PIN, pattern or password when the biometric fails or is not set up. Default false.</summary>
    public bool AllowDeviceCredential { get; init; }

    /// <summary>The text of the cancel button where the system lets the app name it (Android). Default <c>Cancel</c>.</summary>
    public string? CancelLabel { get; init; }
}

/// <summary>The platform half of <see cref="UserPresence"/>.</summary>
internal abstract class UserPresenceBackend
{
    /// <summary>Whether a prompt could be shown now, without showing one: <see cref="UserPresenceResult.Success"/> when it can.</summary>
    public abstract UserPresenceResult Check(UserPresenceOptions options);

    /// <summary>Shows the prompt and waits for the user. A cancelled token dismisses it.</summary>
    public abstract Task<UserPresenceResult> Confirm(string reason, UserPresenceOptions options, CancellationToken cancellation);

    public static UserPresenceBackend Create()
    {
        if (OperatingSystem.IsIOS() || OperatingSystem.IsMacOS())
        {
            return new AppleUserPresence();
        }

        if (RunningOn.Android && AndroidActivityHost.Current is { } host)
        {
            return new AndroidUserPresence(host);
        }

        return new NoUserPresence();
    }
}

/// <summary>Linux, Windows and anything else: no prompt we reach.</summary>
internal sealed class NoUserPresence : UserPresenceBackend
{
    public override UserPresenceResult Check(UserPresenceOptions options) => UserPresenceResult.NotAvailable;

    public override Task<UserPresenceResult> Confirm(string reason, UserPresenceOptions options, CancellationToken cancellation) =>
        Task.FromResult(UserPresenceResult.NotAvailable);
}

/// <summary>
/// "Confirm it's you": the system's biometric prompt with a reason. Android uses <c>BiometricPrompt</c> (the framework class; API 28 and
/// later, and the <c>USE_BIOMETRIC</c> permission in the manifest), iOS and macOS <c>LAContext</c> (<c>NSFaceIDUsageDescription</c> in the
/// Info.plist for Face ID). Linux and Windows answer <see cref="UserPresenceResult.NotAvailable"/> in this version.
/// </summary>
/// <remarks>The answer is a result, not an exception, because every outcome is a normal one for the user. Call from the app thread on phones; elsewhere any thread.</remarks>
public static class UserPresence
{
    private static UserPresenceBackend? s_backend;

    // Tests give their own backend.
    internal static UserPresenceBackend Backend
    {
        get => s_backend ??= UserPresenceBackend.Create();
        set => s_backend = value;
    }

    /// <summary>Whether <see cref="ConfirmAsync"/> could show a prompt now, without showing one.</summary>
    /// <param name="options">The same options the prompt would use; null for the defaults.</param>
    /// <returns><see cref="UserPresenceResult.Success"/> when a prompt can be shown, otherwise <see cref="UserPresenceResult.NotEnrolled"/>, <see cref="UserPresenceResult.NotAvailable"/> or <see cref="UserPresenceResult.LockedOut"/>.</returns>
    public static UserPresenceResult CanConfirm(UserPresenceOptions? options = null) => Backend.Check(options ?? new UserPresenceOptions());

    /// <summary>Asks the user to prove who they are.</summary>
    /// <param name="reason">Why, in a sentence the user reads in the prompt, such as <c>Unlock your saved sessions</c>. Not empty.</param>
    /// <param name="options">Title, device-credential fallback and button text; null for the defaults.</param>
    /// <param name="cancellation">Dismisses the prompt, which then ends as <see cref="UserPresenceResult.Cancelled"/>.</param>
    /// <returns>How it ended.</returns>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is empty.</exception>
    public static Task<UserPresenceResult> ConfirmAsync(string reason, UserPresenceOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return Backend.Confirm(reason, options ?? new UserPresenceOptions(), cancellation);
    }
}

/// <summary>What the system camera is asked to record.</summary>
public enum CaptureKind
{
    /// <summary>A still picture.</summary>
    Photo,

    /// <summary>A short video.</summary>
    Video,
}

/// <summary>Options for <see cref="MobileShell.CaptureAsync"/>.</summary>
public sealed class CaptureOptions
{
    /// <summary>A photo or a video. Default photo.</summary>
    public CaptureKind Kind { get; init; }

    /// <summary>Stop a video at this length where the camera app honours it. Null leaves the camera's own limit.</summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>Open the camera facing the user (selfie) where the camera app honours it. Default false: the rear camera.</summary>
    public bool FrontCamera { get; init; }

    /// <summary>
    /// Keep the picture in the device's photo library. Default false: the file is the app's alone and is deleted when the returned
    /// <see cref="PickedFile"/> is disposed.
    /// </summary>
    public bool SaveToLibrary { get; init; }
}
