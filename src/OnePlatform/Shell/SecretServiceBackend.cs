using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// Secret storage over the freedesktop Secret Service API (org.freedesktop.Secret.Service, version 0.2 of the specification). Each
/// operation makes its own connection and session, so nothing is held between calls and a service that restarts is picked up again.
/// </summary>
internal sealed class SecretServiceBackend : ISecretBackend
{
    private const string ServiceName = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceIface = "org.freedesktop.Secret.Service";
    private const string CollectionIface = "org.freedesktop.Secret.Collection";
    private const string ItemIface = "org.freedesktop.Secret.Item";
    private const string PromptIface = "org.freedesktop.Secret.Prompt";
    private const string LabelProperty = "org.freedesktop.Secret.Item.Label";
    private const string AttributesProperty = "org.freedesktop.Secret.Item.Attributes";
    private const string Schema = "org.recursiveai.OnePlatform.Secret";
    private const string DhAlgorithm = "dh-ietf1024-sha256-aes128-cbc-pkcs7";

    /// <summary>The longest a secret may be; a service holds tokens and keys, not documents, and a message is capped at 32 MiB.</summary>
    private const int MaxSecretBytes = 1 << 20;

    /// <summary>How long a call to the service may take without a prompt on screen. Activating a keyring daemon takes a moment.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private readonly string? _busAddress;

    /// <param name="busAddress">A bus to use instead of the session bus (tests).</param>
    public SecretServiceBackend(string? busAddress)
    {
        _busAddress = busAddress;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellation)
    {
        try
        {
            using var session = await OpenAsync(cancellation).ConfigureAwait(false);
            return true;
        }
        catch (ShellUnavailableException)
        {
            return false;
        }
    }

    public async Task SetAsync(string service, string account, byte[] secret, string contentType, CancellationToken cancellation)
    {
        if (secret.Length > MaxSecretBytes)
        {
            throw new SecretStoreException(SecretStoreFailure.TooLarge, "A secret may be at most " + MaxSecretBytes + " bytes.");
        }

        using var s = await OpenAsync(cancellation).ConfigureAwait(false);
        await Session.GuardAsync(async () =>
        {
            var collection = await s.DefaultCollectionAsync(true, cancellation).ConfigureAwait(false)
                ?? throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service has no default collection.");
            var (iv, value) = s.Encrypt(secret);
            try
            {
                var properties = DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
                {
                    new(LabelProperty, DBusValue.FromString(service + ":" + account)),
                    new(AttributesProperty, Attributes(service, account)),
                });
                var secretValue = DBusValue.FromStruct(
                    DBusValue.FromObjectPath(s.SessionPath), DBusValue.FromBytes(iv), DBusValue.FromBytes(value), DBusValue.FromString(contentType));
                var reply = await s.CallAsync(collection, CollectionIface, "CreateItem", cancellation, properties, secretValue, DBusValue.FromBoolean(true)).ConfigureAwait(false);
                await s.RunPromptAsync(reply.Body[1].GetString(), cancellation).ConfigureAwait(false);
            }
            finally
            {
                Array.Clear(value);
            }

            return true;
        }).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellation)
    {
        using var s = await OpenAsync(cancellation).ConfigureAwait(false);
        return await Session.GuardAsync<byte[]?>(async () =>
        {
            var collection = await s.DefaultCollectionAsync(false, cancellation).ConfigureAwait(false);
            if (collection is null)
            {
                return null;
            }

            var items = await s.FindAsync(collection, service, account, cancellation).ConfigureAwait(false);
            if (items.Length == 0)
            {
                return null;
            }

            var reply = await s.CallAsync(items[0], ItemIface, "GetSecret", cancellation, DBusValue.FromObjectPath(s.SessionPath)).ConfigureAwait(false);
            return s.Decrypt(reply.Body[0]);
        }).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string service, string account, CancellationToken cancellation)
    {
        using var s = await OpenAsync(cancellation).ConfigureAwait(false);
        return await Session.GuardAsync(async () =>
        {
            var collection = await s.DefaultCollectionAsync(false, cancellation).ConfigureAwait(false);
            if (collection is null)
            {
                return false;
            }

            var items = await s.FindAsync(collection, service, account, cancellation).ConfigureAwait(false);
            foreach (var item in items)
            {
                var reply = await s.CallAsync(item, ItemIface, "Delete", cancellation).ConfigureAwait(false);
                await s.RunPromptAsync(reply.Body[0].GetString(), cancellation).ConfigureAwait(false);
            }

            return items.Length > 0;
        }).ConfigureAwait(false);
    }

    private static DBusValue Attributes(string service, string account) =>
        DBusValue.FromDictionary("s", "s", new KeyValuePair<DBusValue, DBusValue>[]
        {
            new(DBusValue.FromString("xdg:schema"), DBusValue.FromString(Schema)),
            new(DBusValue.FromString("service"), DBusValue.FromString(service)),
            new(DBusValue.FromString("account"), DBusValue.FromString(account)),
        });

    private async Task<Session> OpenAsync(CancellationToken cancellation)
    {
        DBusConnection? connection = null;
        try
        {
            connection = _busAddress is null ? DBusConnection.ConnectSession() : DBusConnection.Connect(_busAddress);
            var session = new Session(connection);
            await session.OpenAsync(cancellation).ConfigureAwait(false);
            connection = null;
            return session;
        }
        catch (DBusServiceUnavailableException e)
        {
            throw NoService(e);
        }
        catch (DBusErrorException e) when (IsMissing(e.ErrorName))
        {
            throw NoService(e);
        }
        catch (TimeoutException e)
        {
            throw new ShellUnavailableException("Secret storage", "an answer from the Secret Service (org.freedesktop.secrets) on the session bus within "
                + CallTimeout.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds", e);
        }
        catch (DBusErrorException e)
        {
            throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service refused to open a session: " + e.Message, e);
        }
        catch (DBusException e)
        {
            throw new ShellUnavailableException("Secret storage", "a session bus with a Secret Service (" + e.Message + ")", e);
        }
        catch (DBusProtocolException e)
        {
            throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service answered against its specification: " + e.Message, e);
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private static ShellUnavailableException NoService(Exception cause) =>
        new("Secret storage", "a Secret Service (org.freedesktop.secrets) on the session bus; run GNOME Keyring, KWallet or KeePassXC with Secret Service integration enabled", cause);

    internal static bool IsMissing(string errorName) =>
        errorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner" or "org.freedesktop.DBus.Error.NoReply"
            or "org.freedesktop.DBus.Error.Spawn.ServiceNotFound" or "org.freedesktop.DBus.Error.Spawn.ChildExited" or "org.freedesktop.DBus.Error.Spawn.Failed"
            or "org.freedesktop.DBus.Error.Spawn.ExecFailed" or "org.freedesktop.DBus.Error.TimedOut";

    /// <summary>One connection with its negotiated session.</summary>
    private sealed class Session : IDisposable
    {
        private readonly DBusConnection _c;
        private byte[]? _key;

        public Session(DBusConnection c)
        {
            _c = c;
        }

        public string SessionPath { get; private set; } = "";

        public async Task OpenAsync(CancellationToken ct)
        {
            // The Diffie-Hellman session keeps secrets encrypted on the bus; "plain" is the specification's fallback for services without it.
            using var dh = new DhKeyPair();
            try
            {
                var reply = await CallAsync(ServicePath, ServiceIface, "OpenSession", ct,
                    DBusValue.FromString(DhAlgorithm), DBusValue.FromVariant(DBusValue.FromBytes(dh.PublicKey))).ConfigureAwait(false);
                _key = dh.DeriveKey(reply.Body[0].GetVariant().GetBytes());
                SessionPath = reply.Body[1].GetString();
                return;
            }
            catch (DBusErrorException e) when (e.ErrorName is "org.freedesktop.DBus.Error.NotSupported" or "org.freedesktop.DBus.Error.InvalidArgs")
            {
            }

            var plain = await CallAsync(ServicePath, ServiceIface, "OpenSession", ct,
                DBusValue.FromString("plain"), DBusValue.FromVariant(DBusValue.FromString(""))).ConfigureAwait(false);
            SessionPath = plain.Body[1].GetString();
        }

        public Task<DBusMessage> CallAsync(string path, string iface, string member, CancellationToken ct, params DBusValue[] body) =>
            _c.CallAsync(DBusMessage.MethodCall(ServiceName, path, iface, member, body), CallTimeout, ct);

        /// <summary>Runs a service exchange, turning the service's own errors into <see cref="SecretStoreException"/>.</summary>
        public static async Task<T> GuardAsync<T>(Func<Task<T>> body)
        {
            try
            {
                return await body().ConfigureAwait(false);
            }
            catch (DBusErrorException e) when (e.ErrorName == "org.freedesktop.Secret.Error.IsLocked")
            {
                throw new SecretStoreException(SecretStoreFailure.Denied, "The secret store is locked and was not unlocked.", e);
            }
            catch (DBusErrorException e) when (e.ErrorName is "org.freedesktop.DBus.Error.AccessDenied" or "org.freedesktop.Secret.Error.NotAllowed")
            {
                throw new SecretStoreException(SecretStoreFailure.Denied, "The secret store denied access: " + e.ErrorText, e);
            }
            catch (DBusErrorException e) when (IsMissing(e.ErrorName))
            {
                throw NoService(e);
            }
            catch (DBusServiceUnavailableException e)
            {
                throw NoService(e);
            }
            catch (TimeoutException e)
            {
                throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service did not answer in time.", e);
            }
            catch (DBusException e)
            {
                throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service failed: " + e.Message, e);
            }
            catch (DBusProtocolException e)
            {
                throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service answered against its specification: " + e.Message, e);
            }
        }

        /// <summary>The default collection, unlocked. Null when there is none and <paramref name="create"/> is false.</summary>
        public async Task<string?> DefaultCollectionAsync(bool create, CancellationToken ct)
        {
            var alias = await CallAsync(ServicePath, ServiceIface, "ReadAlias", ct, DBusValue.FromString("default")).ConfigureAwait(false);
            var path = alias.Body[0].GetString();
            if (path == "/")
            {
                // A keyring that was never set up has no default collection; one is made only when a secret is to be stored.
                if (!create)
                {
                    return null;
                }

                var made = await CallAsync(ServicePath, ServiceIface, "CreateCollection", ct,
                    DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("org.freedesktop.Secret.Collection.Label", DBusValue.FromString("Login")) }),
                    DBusValue.FromString("default")).ConfigureAwait(false);
                var result = await RunPromptAsync(made.Body[1].GetString(), ct).ConfigureAwait(false);
                path = made.Body[0].GetString();
                if (path == "/" && result is { Signature: "o" })
                {
                    path = result.GetString();
                }

                if (path == "/")
                {
                    throw new SecretStoreException(SecretStoreFailure.Failed, "The Secret Service did not create a default collection.");
                }
            }

            await UnlockAsync(path, ct).ConfigureAwait(false);
            return path;
        }

        private async Task UnlockAsync(string path, CancellationToken ct)
        {
            var reply = await CallAsync(ServicePath, ServiceIface, "Unlock", ct, DBusValue.FromArray("o", new[] { DBusValue.FromObjectPath(path) })).ConfigureAwait(false);
            var result = await RunPromptAsync(reply.Body[1].GetString(), ct).ConfigureAwait(false);
            var unlocked = result is { Signature: "ao" } ? result.GetStrings() : reply.Body[0].GetStrings();
            if (Array.IndexOf(unlocked, path) < 0)
            {
                throw new SecretStoreException(SecretStoreFailure.Denied, "The secret store is locked and was not unlocked.");
            }
        }

        public async Task<string[]> FindAsync(string collection, string service, string account, CancellationToken ct)
        {
            var reply = await CallAsync(collection, CollectionIface, "SearchItems", ct, Attributes(service, account)).ConfigureAwait(false);
            return reply.Body[0].GetStrings();
        }

        /// <summary>
        /// Shows the service's prompt for a long-running step and waits for its <c>Completed</c> signal, which arrives when the user has
        /// answered. The path "/" means no prompt is needed. Returns the prompt's result value, or null when none was needed.
        /// </summary>
        public async Task<DBusValue?> RunPromptAsync(string prompt, CancellationToken ct)
        {
            if (prompt == "/")
            {
                return null;
            }

            var done = new TaskCompletionSource<(bool Dismissed, DBusValue Result)>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Subscribed before Prompt is called: the service may answer at once.
            using var sub = await _c.SubscribeAsync(new DBusMatchRule { Interface = PromptIface, Member = "Completed", Path = prompt }, m =>
            {
                if (m.BodySignature == "bv")
                {
                    done.TrySetResult((m.Body[0].GetBoolean(), m.Body[1].GetVariant()));
                }
                else
                {
                    done.TrySetException(new DBusProtocolException("Prompt.Completed had signature '" + m.BodySignature + "', expected 'bv'."));
                }
            }).ConfigureAwait(false);
            // Registered before Prompt is sent: a cancellation that lands while the call is in flight must still dismiss the
            // prompt, since the service may already be showing it.
            using var reg = ct.Register(() =>
            {
                try
                {
                    _c.Send(DBusMessage.MethodCall(ServiceName, prompt, PromptIface, "Dismiss"));
                }
                catch (DBusException)
                {
                }

                done.TrySetCanceled(ct);
            });
            await CallAsync(prompt, PromptIface, "Prompt", ct, DBusValue.FromString("")).ConfigureAwait(false);
            var (dismissed, result) = await done.Task.ConfigureAwait(false);
            if (dismissed)
            {
                throw new SecretStoreException(SecretStoreFailure.Denied, "The prompt of the secret store was dismissed.");
            }

            return result;
        }

        public (byte[] Parameters, byte[] Value) Encrypt(byte[] secret)
        {
            if (_key is null)
            {
                return (Array.Empty<byte>(), (byte[])secret.Clone());
            }

            using var aes = Aes.Create();
            aes.Key = _key;
            aes.GenerateIV();
            return (aes.IV, aes.EncryptCbc(secret, aes.IV, PaddingMode.PKCS7));
        }

        /// <summary>Reads a <c>(oayays)</c> secret structure.</summary>
        public byte[] Decrypt(DBusValue secret)
        {
            if (secret.Signature != "(oayays)")
            {
                throw new DBusProtocolException("GetSecret answered '" + secret.Signature + "', expected '(oayays)'.");
            }

            var fields = secret.Items;
            var parameters = fields[1].GetBytes();
            var value = fields[2].GetBytes();
            if (_key is null)
            {
                return value.ToArray();
            }

            if (parameters.Length != 16)
            {
                throw new DBusProtocolException("The secret's initialization vector has " + parameters.Length + " bytes, expected 16.");
            }

            try
            {
                using var aes = Aes.Create();
                aes.Key = _key;
                return aes.DecryptCbc(value, parameters, PaddingMode.PKCS7);
            }
            catch (CryptographicException e)
            {
                throw new DBusProtocolException("The secret could not be decrypted with the session key: " + e.Message);
            }
        }

        public void Dispose()
        {
            if (_key is not null)
            {
                Array.Clear(_key);
            }

            // Closing the connection ends the session on the service's side.
            _c.Dispose();
        }
    }

    /// <summary>
    /// The client half of the specification's key exchange: Diffie-Hellman in the 1024-bit group of RFC 2409 (the "Second Oakley Group",
    /// generator 2), then HKDF-SHA256 without salt or info to a 128-bit AES key.
    /// </summary>
    internal sealed class DhKeyPair : IDisposable
    {
        internal static readonly BigInteger Prime = BigInteger.Parse(
            "0FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381FFFFFFFFFFFFFFFF",
            System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);

        private const int Size = 128;
        private BigInteger _private;

        public DhKeyPair()
        {
            Span<byte> random = stackalloc byte[Size];
            BigInteger x;
            do
            {
                RandomNumberGenerator.Fill(random);
                x = new BigInteger(random, isUnsigned: true, isBigEndian: true) % Prime;
            }
            while (x < 2);
            _private = x;
            PublicKey = Pad(BigInteger.ModPow(2, x, Prime));
        }

        /// <summary>The public value, 128 bytes, big-endian.</summary>
        public byte[] PublicKey { get; }

        /// <summary>Derives the AES key from the service's public value. A value outside 2..p-2 (a small-subgroup trick) is refused.</summary>
        public byte[] DeriveKey(ReadOnlySpan<byte> serverPublic)
        {
            if (serverPublic.Length is 0 or > Size)
            {
                throw new DBusProtocolException("The service's public key has " + serverPublic.Length + " bytes, expected at most " + Size + ".");
            }

            var y = new BigInteger(serverPublic, isUnsigned: true, isBigEndian: true);
            if (y < 2 || y > Prime - 2)
            {
                throw new DBusProtocolException("The service's public key is out of range.");
            }

            var shared = Pad(BigInteger.ModPow(y, _private, Prime));
            try
            {
                return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 16);
            }
            finally
            {
                Array.Clear(shared);
            }
        }

        public void Dispose() => _private = BigInteger.Zero;

        private static byte[] Pad(BigInteger v)
        {
            var bytes = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (bytes.Length >= Size)
            {
                return bytes;
            }

            var padded = new byte[Size];
            bytes.CopyTo(padded, Size - bytes.Length);
            return padded;
        }
    }
}
