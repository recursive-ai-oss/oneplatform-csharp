using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>Why a secret could not be stored, read or deleted although the secret store is there.</summary>
public enum SecretStoreFailure
{
    /// <summary>The user refused: the unlock prompt was dismissed, or the store denied access to the app.</summary>
    Denied,

    /// <summary>The secret is larger than the store keeps (Windows Credential Manager holds 2560 bytes).</summary>
    TooLarge,

    /// <summary>The store answered with an error the app can do nothing about, or with an answer that does not follow its specification.</summary>
    Failed,
}

/// <summary>A secret store that is present refused or failed an operation. When there is no store at all, <see cref="ShellUnavailableException"/> is thrown instead.</summary>
public sealed class SecretStoreException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failure">What went wrong.</param>
    /// <param name="message">What happened and what to do about it.</param>
    /// <param name="inner">The failure behind it, such as the bus error.</param>
    public SecretStoreException(SecretStoreFailure failure, string message, Exception? inner = null)
        : base(message, inner!)
    {
        Failure = failure;
    }

    /// <summary>What went wrong.</summary>
    public SecretStoreFailure Failure { get; }
}

/// <summary>
/// Keeps small secrets, such as a login token, for the current user, encrypted at rest by the operating system. A secret is named by a
/// service (the app or the account provider) and an account (the user's name there). Nothing is ever written to a plain file: with no
/// store the calls throw <see cref="ShellUnavailableException"/>.
/// <list type="table">
/// <item><term>Linux</term><description>The freedesktop Secret Service API on the session bus (GNOME Keyring, KWallet, KeePassXC and others), in the default collection; the service asks the user to unlock it when needed. The transfer is encrypted with the specification's Diffie-Hellman session where the service offers it.</description></item>
/// <item><term>macOS</term><description>Keychain generic passwords (the user's default keychain).</description></item>
/// <item><term>iOS</term><description>Keychain generic passwords, available after the first unlock, never moved to another device.</description></item>
/// <item><term>Windows</term><description>Credential Manager generic credentials, kept per user and encrypted with the user's DPAPI key. At most 2560 bytes each.</description></item>
/// <item><term>Android</term><description>An AES-GCM key in the Android Keystore encrypts the value in the app's private storage. Needs the package's activity class.</description></item>
/// <item><term>Browser</term><description>Not available.</description></item>
/// </list>
/// All methods may be called from any thread. Calls that can wait for the user (the Linux unlock prompt) are cancellable.
/// </summary>
public static class SecretStore
{
    /// <summary>Whether this operating system has a secret store the library knows how to reach. False in the browser. True does not mean one is running: ask <see cref="IsAvailableAsync"/>.</summary>
    public static bool IsSupported => !OperatingSystem.IsBrowser();

    /// <summary>
    /// Whether a secret store answers right now: a Secret Service on the session bus, a Keychain, Credential Manager, or the Android Keystore.
    /// Never throws for a missing store.
    /// </summary>
    /// <param name="cancellation">Cancels the check.</param>
    /// <returns>True when <see cref="SetAsync(string, string, string, CancellationToken)"/> can be tried.</returns>
    public static async Task<bool> IsAvailableAsync(CancellationToken cancellation = default)
    {
        try
        {
            return await Backend.IsAvailableAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ShellUnavailableException or SecretStoreException or DBus.DBusException)
        {
            return false;
        }
    }

    /// <summary>Stores a text secret, replacing the one with the same service and account.</summary>
    /// <param name="service">What the secret is for, such as the app's name or a host name. Not empty, no NUL characters.</param>
    /// <param name="account">The user or key within the service. Not empty, no NUL characters.</param>
    /// <param name="secret">The text, kept as UTF-8.</param>
    /// <param name="cancellation">Cancels waiting for the user (the Linux unlock prompt).</param>
    /// <exception cref="ArgumentException">A name is empty or contains NUL.</exception>
    /// <exception cref="ShellUnavailableException">There is no secret store (see <see cref="IsAvailableAsync"/>).</exception>
    /// <exception cref="SecretStoreException">The user or the store refused, or the secret is too large.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static Task SetAsync(string service, string account, string secret, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return SetCoreAsync(service, account, System.Text.Encoding.UTF8.GetBytes(secret), "text/plain; charset=utf8", cancellation);
    }

    /// <summary>Stores a binary secret, replacing the one with the same service and account.</summary>
    /// <param name="service">What the secret is for. Not empty, no NUL characters.</param>
    /// <param name="account">The user or key within the service. Not empty, no NUL characters.</param>
    /// <param name="secret">The bytes. The caller's copy is not cleared.</param>
    /// <param name="cancellation">Cancels waiting for the user.</param>
    /// <exception cref="ArgumentException">A name is empty or contains NUL.</exception>
    /// <exception cref="ShellUnavailableException">There is no secret store.</exception>
    /// <exception cref="SecretStoreException">The user or the store refused, or the secret is too large.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static Task SetAsync(string service, string account, ReadOnlyMemory<byte> secret, CancellationToken cancellation = default) =>
        SetCoreAsync(service, account, secret.ToArray(), "application/octet-stream", cancellation);

    /// <summary>Reads a secret as text.</summary>
    /// <param name="service">The service the secret was stored under.</param>
    /// <param name="account">The account the secret was stored under.</param>
    /// <param name="cancellation">Cancels waiting for the user.</param>
    /// <returns>The text, or null when nothing is stored under this service and account.</returns>
    /// <exception cref="ArgumentException">A name is empty or contains NUL.</exception>
    /// <exception cref="ShellUnavailableException">There is no secret store.</exception>
    /// <exception cref="SecretStoreException">The user or the store refused, or the stored bytes are not UTF-8 text.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static async Task<string?> GetStringAsync(string service, string account, CancellationToken cancellation = default)
    {
        var bytes = await GetAsync(service, account, cancellation).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            return new System.Text.UTF8Encoding(false, true).GetString(bytes);
        }
        catch (System.Text.DecoderFallbackException e)
        {
            throw new SecretStoreException(SecretStoreFailure.Failed, "The stored secret is not UTF-8 text; read it with GetAsync.", e);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    /// <summary>Reads a secret as bytes.</summary>
    /// <param name="service">The service the secret was stored under.</param>
    /// <param name="account">The account the secret was stored under.</param>
    /// <param name="cancellation">Cancels waiting for the user.</param>
    /// <returns>A new array the caller may clear after use, or null when nothing is stored under this service and account.</returns>
    /// <exception cref="ArgumentException">A name is empty or contains NUL.</exception>
    /// <exception cref="ShellUnavailableException">There is no secret store.</exception>
    /// <exception cref="SecretStoreException">The user or the store refused.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation = default)
    {
        CheckNames(service, account);
        return Backend.GetAsync(service, account, cancellation);
    }

    /// <summary>Deletes a secret.</summary>
    /// <param name="service">The service the secret was stored under.</param>
    /// <param name="account">The account the secret was stored under.</param>
    /// <param name="cancellation">Cancels waiting for the user.</param>
    /// <returns>True if a secret was deleted, false if there was none.</returns>
    /// <exception cref="ArgumentException">A name is empty or contains NUL.</exception>
    /// <exception cref="ShellUnavailableException">There is no secret store.</exception>
    /// <exception cref="SecretStoreException">The user or the store refused.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation = default)
    {
        CheckNames(service, account);
        return Backend.DeleteAsync(service, account, cancellation);
    }

    private static Task SetCoreAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation)
    {
        CheckNames(service, account);
        return Backend.SetAsync(service, account, secret, contentType, cancellation);
    }

    internal static void CheckNames(string service, string account)
    {
        CheckName(service, nameof(service));
        CheckName(account, nameof(account));
    }

    private static void CheckName(string name, string parameter)
    {
        ArgumentNullException.ThrowIfNull(name, parameter);
        if (name.Length == 0 || name.Contains('\0'))
        {
            throw new ArgumentException("A secret's " + parameter + " name must not be empty or contain NUL characters.", parameter);
        }
    }

    /// <summary>The backend for this operating system. Tests replace it.</summary>
    internal static ISecretBackend Backend { get; set; } = CreateBackend();

    private static ISecretBackend CreateBackend()
    {
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            return new SecretServiceBackend(null);
        }

        if (OperatingSystem.IsWindows())
        {
            return new CredentialManagerBackend();
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            return new KeychainBackend();
        }

        if (OperatingSystem.IsAndroid())
        {
            return new AndroidSecretBackend();
        }

        return new UnavailableSecretBackend();
    }
}

/// <summary>One operating system's secret store.</summary>
internal interface ISecretBackend
{
    Task<bool> IsAvailableAsync(CancellationToken cancellation);

    Task SetAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation);

    Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation);

    Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation);
}

/// <summary>The backend of a platform with no secret store: every call says so.</summary>
internal sealed class UnavailableSecretBackend : ISecretBackend
{
    private static ShellUnavailableException Error() =>
        new("Secret storage", "this platform has no operating-system secret store (a browser page has none; keep the token in a cookie the server sets with HttpOnly)");

    public Task<bool> IsAvailableAsync(CancellationToken cancellation) => Task.FromResult(false);

    public Task SetAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation) => Task.FromException(Error());

    public Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation) => Task.FromException<byte[]?>(Error());

    public Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation) => Task.FromException<bool>(Error());
}
