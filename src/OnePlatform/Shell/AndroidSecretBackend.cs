using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>
/// Secret storage on Android: the activity encrypts each value with an AES-256-GCM key held in the Android Keystore and keeps the
/// ciphertext in the app's private preferences. Needs the activity class the package ships. The entry name given to the activity is
/// the URL-safe Base64 of the service and account joined by a NUL, which keeps it ASCII.
/// </summary>
internal sealed class AndroidSecretBackend : ISecretBackend
{
    private const int OpStore = 0, OpRead = 1, OpDelete = 2, OpProbe = 3;

    public Task<bool> IsAvailableAsync(CancellationToken cancellation) =>
        Task.Run(() => AndroidActivityHost.Current is { HasSecretHook: true } host && host.SecretOperation(OpProbe, "", "") == "ok", cancellation);

    public Task SetAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var reply = Run(OpStore, service, account, Convert.ToBase64String(secret));
            if (reply != "ok")
            {
                throw Failed(reply);
            }
        }, cancellation);

    public Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation) =>
        Task.Run<byte[]?>(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var reply = Run(OpRead, service, account, "");
            if (reply == "none")
            {
                return null;
            }

            return reply.StartsWith("ok:", StringComparison.Ordinal) ? Convert.FromBase64String(reply[3..]) : throw Failed(reply);
        }, cancellation);

    public Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var reply = Run(OpDelete, service, account, "");
            return reply == "ok" ? true : reply == "none" ? false : throw Failed(reply);
        }, cancellation);

    private static string Run(int op, string service, string account, string value)
    {
        if (AndroidActivityHost.Current is not { HasSecretHook: true } host)
        {
            throw new ShellUnavailableException("Secret storage", "the activity class " + MobileHosting.AndroidActivityClass + " from this version of the package (build/android/OnePlatformActivity.dex), running");
        }

        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(service + "\0" + account)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return host.SecretOperation(op, name, value);
    }

    private static SecretStoreException Failed(string reply) =>
        new(SecretStoreFailure.Failed, "The Android Keystore failed: " + (reply.StartsWith('!') ? reply[1..] : reply));
}
