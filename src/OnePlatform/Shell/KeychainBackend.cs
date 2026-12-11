using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>
/// Secret storage in the Keychain, as generic passwords (<c>kSecClassGenericPassword</c>) named by <c>kSecAttrService</c> and
/// <c>kSecAttrAccount</c> (Apple's Keychain Services documentation). Only Core Foundation and the Security framework are called;
/// the strings, data and dictionaries are plain Core Foundation objects, so no Objective-C runtime is involved.
/// </summary>
internal sealed unsafe partial class KeychainBackend : ISecretBackend
{
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";

    private const int ErrSecSuccess = 0, ErrSecItemNotFound = -25300, ErrSecAuthFailed = -25293, ErrSecInteractionNotAllowed = -25308,
        ErrSecUserCanceled = -128, ErrSecMissingEntitlement = -34018, ErrSecNoDefaultKeychain = -25307, ErrSecNotAvailable = -25291;
    private const uint Utf8Encoding = 0x08000100;

    // An optional keychain file to use instead of the default one: tests create a throwaway keychain so the user's own is never touched.
    private readonly nint _keychain;

    public KeychainBackend()
    {
    }

    /// <summary>Uses <paramref name="keychain"/> (a SecKeychainRef) instead of the user's default keychain. macOS only; tests use it.</summary>
    internal KeychainBackend(nint keychain)
    {
        _keychain = keychain;
    }

    public Task<bool> IsAvailableAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            // Reading a name nobody has set exercises the store without leaving anything behind.
            var status = Find("oneplatform.probe", "availability", out var data);
            Release(data);
            return status is ErrSecSuccess or ErrSecItemNotFound;
        }, cancellation);

    public Task SetAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var status = Update(service, account, secret);
            if (status == ErrSecItemNotFound)
            {
                status = Add(service, account, secret);
            }

            Check(status, "storing the secret");
        }, cancellation);

    public Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation) =>
        Task.Run<byte[]?>(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var status = Find(service, account, out var data);
            try
            {
                if (status == ErrSecItemNotFound)
                {
                    return null;
                }

                Check(status, "reading the secret");
                var length = (int)CFDataGetLength(data);
                var bytes = new byte[length];
                if (length > 0)
                {
                    Marshal.Copy((nint)CFDataGetBytePtr(data), bytes, 0, length);
                }

                return bytes;
            }
            finally
            {
                Release(data);
            }
        }, cancellation);

    public Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            using var query = new Dict(this, service, account, forAdd: false);
            var status = SecItemDelete(query.Handle);
            if (status == ErrSecItemNotFound)
            {
                return false;
            }

            Check(status, "deleting the secret");
            return true;
        }, cancellation);

    private int Find(string service, string account, out nint data)
    {
        using var query = new Dict(this, service, account, forAdd: false);
        query.Set(Symbol("kSecReturnData"), Symbol("kCFBooleanTrue"));
        query.Set(Symbol("kSecMatchLimit"), Symbol("kSecMatchLimitOne"));
        nint result = 0;
        var status = SecItemCopyMatching(query.Handle, &result);
        data = status == ErrSecSuccess ? result : 0;
        return status;
    }

    private int Update(string service, string account, byte[] secret)
    {
        using var query = new Dict(this, service, account, forAdd: false);
        using var change = new Dict();
        var value = Data(secret);
        try
        {
            change.Set(Symbol("kSecValueData"), value);
            return SecItemUpdate(query.Handle, change.Handle);
        }
        finally
        {
            CFRelease(value);
        }
    }

    private int Add(string service, string account, byte[] secret)
    {
        using var item = new Dict(this, service, account, forAdd: true);
        var value = Data(secret);
        try
        {
            item.Set(Symbol("kSecValueData"), value);
            if (OperatingSystem.IsIOS())
            {
                // Readable in the background after the first unlock, and never copied to another device or a backup.
                item.Set(Symbol("kSecAttrAccessible"), Symbol("kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly"));
            }

            nint unused = 0;
            return SecItemAdd(item.Handle, &unused);
        }
        finally
        {
            CFRelease(value);
        }
    }

    private static void Check(int status, string what)
    {
        switch (status)
        {
            case ErrSecSuccess:
                return;
            case ErrSecUserCanceled or ErrSecAuthFailed:
                throw new SecretStoreException(SecretStoreFailure.Denied, "The user refused the Keychain access while " + what + " (OSStatus " + status + ").");
            case ErrSecInteractionNotAllowed:
                throw new SecretStoreException(SecretStoreFailure.Denied, "The Keychain is locked and cannot ask for the password in this session while " + what + " (OSStatus " + status + ").");
            case ErrSecMissingEntitlement:
                throw new ShellUnavailableException("Secret storage", "the keychain-access-groups entitlement (the app must be signed with an application identifier) (OSStatus " + status + ")");
            case ErrSecNoDefaultKeychain or ErrSecNotAvailable:
                throw new ShellUnavailableException("Secret storage", "a default keychain for the user (OSStatus " + status + ")");
            default:
                throw new SecretStoreException(SecretStoreFailure.Failed, "The Keychain failed while " + what + " (OSStatus " + status + ").");
        }
    }

    private static void Release(nint obj)
    {
        if (obj != 0)
        {
            CFRelease(obj);
        }
    }

    private static nint Data(byte[] bytes)
    {
        fixed (byte* p = bytes)
        {
            // A one-byte buffer stands in for an empty array: a null pointer with length 0 is allowed, but not for every OS release.
            byte zero = 0;
            return CFDataCreate(0, bytes.Length == 0 ? &zero : p, bytes.Length);
        }
    }

    private static nint CfString(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        fixed (byte* p = bytes)
        {
            return CFStringCreateWithBytes(0, p, bytes.Length, Utf8Encoding, 0);
        }
    }

    private static readonly Dictionary<string, nint> Symbols = new();

    // Security's constants (kSecClass and the others) are exported variables holding a CFStringRef; their values are read once.
    private static nint Symbol(string name)
    {
        lock (Symbols)
        {
            if (Symbols.TryGetValue(name, out var v))
            {
                return v;
            }

            var lib = name.StartsWith("kCF", StringComparison.Ordinal) ? NativeLibrary.Load(CoreFoundation) : NativeLibrary.Load(Security);
            v = *(nint*)NativeLibrary.GetExport(lib, name);
            Symbols[name] = v;
            return v;
        }
    }

    /// <summary>A mutable Core Foundation dictionary of the attributes one keychain query or item carries.</summary>
    private sealed class Dict : IDisposable
    {
        private readonly List<nint> _owned = new();

        public Dict()
        {
            Handle = CFDictionaryCreateMutable(0, 0, (nint)NativeLibrary.GetExport(NativeLibrary.Load(CoreFoundation), "kCFTypeDictionaryKeyCallBacks"),
                (nint)NativeLibrary.GetExport(NativeLibrary.Load(CoreFoundation), "kCFTypeDictionaryValueCallBacks"));
        }

        public Dict(KeychainBackend owner, string service, string account, bool forAdd) : this()
        {
            Set(Symbol("kSecClass"), Symbol("kSecClassGenericPassword"));
            Own(Symbol("kSecAttrService"), CfString(service));
            Own(Symbol("kSecAttrAccount"), CfString(account));
            if (owner._keychain != 0)
            {
                if (forAdd)
                {
                    Set(Symbol("kSecUseKeychain"), owner._keychain);
                }
                else
                {
                    var list = stackalloc nint[1] { owner._keychain };
                    var array = CFArrayCreate(0, list, 1, (nint)NativeLibrary.GetExport(NativeLibrary.Load(CoreFoundation), "kCFTypeArrayCallBacks"));
                    Own(Symbol("kSecMatchSearchList"), array);
                }
            }
        }

        public nint Handle { get; }

        public void Set(nint key, nint value) => CFDictionarySetValue(Handle, key, value);

        private void Own(nint key, nint value)
        {
            _owned.Add(value);
            Set(key, value);
        }

        public void Dispose()
        {
            CFRelease(Handle);
            foreach (var o in _owned)
            {
                CFRelease(o);
            }
        }
    }

    // ---- test keychain (macOS) ----

    /// <summary>Creates a keychain file at <paramref name="path"/> that is not in the user's search list, and returns a backend that uses only it.</summary>
    internal static KeychainBackend CreateTestKeychain(string path, out nint keychain)
    {
        var password = Encoding.UTF8.GetBytes("oneplatform-test");
        nint made = 0;
        int status;
        fixed (byte* p = password)
        {
            status = SecKeychainCreate(path, (uint)password.Length, p, 0, 0, &made);
        }

        Check(status, "creating the test keychain");
        keychain = made;
        return new KeychainBackend(made);
    }

    /// <summary>Deletes a keychain made by <see cref="CreateTestKeychain"/> from disk and releases it.</summary>
    internal static void DeleteTestKeychain(nint keychain)
    {
        _ = SecKeychainDelete(keychain);
        CFRelease(keychain);
    }

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint obj);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataGetLength(nint data);

    [LibraryImport(CoreFoundation)]
    private static partial byte* CFDataGetBytePtr(nint data);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFStringCreateWithBytes(nint allocator, byte* bytes, nint length, uint encoding, byte isExternalRepresentation);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallbacks, nint valueCallbacks);

    [LibraryImport(CoreFoundation)]
    private static partial void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayCreate(nint allocator, nint* values, nint count, nint callbacks);

    [LibraryImport(Security)]
    private static partial int SecItemAdd(nint attributes, nint* result);

    [LibraryImport(Security)]
    private static partial int SecItemCopyMatching(nint query, nint* result);

    [LibraryImport(Security)]
    private static partial int SecItemUpdate(nint query, nint attributesToUpdate);

    [LibraryImport(Security)]
    private static partial int SecItemDelete(nint query);

    [LibraryImport(Security, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SecKeychainCreate(string path, uint passwordLength, byte* password, byte promptUser, nint initialAccess, nint* keychain);

    [LibraryImport(Security)]
    private static partial int SecKeychainDelete(nint keychain);
}
