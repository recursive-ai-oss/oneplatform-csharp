using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>
/// Secret storage in Windows Credential Manager as generic credentials (<c>CRED_TYPE_GENERIC</c>), persisted for the local machine
/// (<c>CRED_PERSIST_LOCAL_MACHINE</c>): the blob is encrypted with the user's DPAPI key and shows in Control Panel's Credential Manager
/// where the user can inspect or remove it. Chosen over raw DPAPI because it needs no file of the app's own to keep the ciphertext in.
/// The target name is the service and account joined by a slash with slashes inside either escaped, so two different pairs never collide.
/// </summary>
internal sealed unsafe partial class CredentialManagerBackend : ISecretBackend
{
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE (wincred.h, 5 * 512).</summary>
    internal const int MaxBlobBytes = 2560;

    private const uint CredTypeGeneric = 1, CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168, ErrorNoSuchLogonSession = 1312, ErrorBadUsername = 2202, ErrorInvalidParameter = 87;

    /// <summary>A prefix on every target name, so the app's entries sort together in the Credential Manager and do not clash with other programs'.</summary>
    internal const string Prefix = "OnePlatform:";

    public Task<bool> IsAvailableAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            var target = Marshal.StringToCoTaskMemUni(TargetName("oneplatform.probe", "availability"));
            try
            {
                nint cred = 0;
                if (CredRead(target, CredTypeGeneric, 0, &cred))
                {
                    CredFree(cred);
                    return true;
                }

                return Marshal.GetLastPInvokeError() is ErrorNotFound;
            }
            finally
            {
                Marshal.FreeCoTaskMem(target);
            }
        }, cancellation);

    public Task SetAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation)
    {
        if (secret.Length > MaxBlobBytes)
        {
            return Task.FromException(new SecretStoreException(SecretStoreFailure.TooLarge,
                "Windows Credential Manager keeps at most " + MaxBlobBytes + " bytes per secret; this one has " + secret.Length + "."));
        }

        return Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var target = Marshal.StringToCoTaskMemUni(TargetName(service, account));
            var user = Marshal.StringToCoTaskMemUni(account);
            try
            {
                fixed (byte* blob = secret)
                {
                    byte empty = 0;
                    var cred = new Credential
                    {
                        Type = CredTypeGeneric,
                        TargetName = target,
                        UserName = user,
                        CredentialBlobSize = (uint)secret.Length,
                        CredentialBlob = secret.Length == 0 ? &empty : blob,
                        Persist = CredPersistLocalMachine,
                    };
                    if (!CredWrite(&cred, 0))
                    {
                        throw Failure(Marshal.GetLastPInvokeError(), "storing the secret");
                    }
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(target);
                Marshal.FreeCoTaskMem(user);
            }
        }, cancellation);
    }

    public Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation) =>
        Task.Run<byte[]?>(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var target = Marshal.StringToCoTaskMemUni(TargetName(service, account));
            try
            {
                nint found = 0;
                if (!CredRead(target, CredTypeGeneric, 0, &found))
                {
                    var error = Marshal.GetLastPInvokeError();
                    return error == ErrorNotFound ? null : throw Failure(error, "reading the secret");
                }

                try
                {
                    var cred = (Credential*)found;
                    var bytes = new byte[cred->CredentialBlobSize];
                    if (bytes.Length > 0)
                    {
                        new ReadOnlySpan<byte>(cred->CredentialBlob, bytes.Length).CopyTo(bytes);
                    }

                    return bytes;
                }
                finally
                {
                    CredFree(found);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(target);
            }
        }, cancellation);

    public Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var target = Marshal.StringToCoTaskMemUni(TargetName(service, account));
            try
            {
                if (CredDelete(target, CredTypeGeneric, 0))
                {
                    return true;
                }

                var error = Marshal.GetLastPInvokeError();
                return error == ErrorNotFound ? false : throw Failure(error, "deleting the secret");
            }
            finally
            {
                Marshal.FreeCoTaskMem(target);
            }
        }, cancellation);

    internal static string TargetName(string service, string account) => Prefix + Escape(service) + "/" + Escape(account);

    private static string Escape(string s) => s.Replace("%", "%25", StringComparison.Ordinal).Replace("/", "%2F", StringComparison.Ordinal);

    private static Exception Failure(int error, string what) => error switch
    {
        ErrorNoSuchLogonSession => new ShellUnavailableException("Secret storage", "a logon session with a credential store (Credential Manager answered ERROR_NO_SUCH_LOGON_SESSION; services and remote sessions without a profile have none)"),
        ErrorBadUsername or ErrorInvalidParameter => new SecretStoreException(SecretStoreFailure.Failed, "Credential Manager refused the names while " + what + " (Win32 error " + error + ")."),
        _ => new SecretStoreException(SecretStoreFailure.Failed, "Credential Manager failed while " + what + " (Win32 error " + error + ")."),
    };

    // CREDENTIALW (wincred.h). The FILETIME is two DWORDs, as there.
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public uint LastWrittenLow, LastWrittenHigh;
        public uint CredentialBlobSize;
        public byte* CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(nint targetName, uint type, uint flags, nint* credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(Credential* credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(nint targetName, uint type, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredFree")]
    private static partial void CredFree(nint buffer);
}
