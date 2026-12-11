using System.Security.Cryptography;

namespace OnePlatform.Security;

/// <summary>The hash functions <see cref="PlatformCrypto"/> offers.</summary>
public enum PlatformHashAlgorithm
{
    /// <summary>SHA-1 (FIPS 180-4), 20 bytes. Only for formats that require it.</summary>
    Sha1,

    /// <summary>SHA-256 (FIPS 180-4), 32 bytes.</summary>
    Sha256,

    /// <summary>SHA-384 (FIPS 180-4), 48 bytes.</summary>
    Sha384,

    /// <summary>SHA-512 (FIPS 180-4), 64 bytes.</summary>
    Sha512,
}

/// <summary>How AES chains its 16-byte blocks.</summary>
public enum PlatformAesMode
{
    /// <summary>Cipher block chaining (NIST SP 800-38A), with a 16-byte IV.</summary>
    Cbc,

    /// <summary>Electronic codebook: each block alone, no IV. Only for formats that require it.</summary>
    Ecb,
}

/// <summary>How AES fills the last block.</summary>
public enum PlatformAesPadding
{
    /// <summary>None: the data must be a whole number of 16-byte blocks.</summary>
    None,

    /// <summary>PKCS#7 (RFC 5652): 1 to 16 bytes, each holding the count.</summary>
    Pkcs7,
}

/// <summary>
/// Secure random bytes, hashes and HMACs that work on every system the platform layer runs on. A NativeAOT app on Android cannot use
/// <see cref="RandomNumberGenerator"/>, <see cref="SHA256"/> and the other <c>System.Security.Cryptography</c> primitives (they need a
/// native library an Android app does not ship, and the process ends on the first call). Here Android's own providers
/// (<c>SecureRandom</c>, <c>MessageDigest</c>, <c>Mac</c>) do the work through the package's activity class; elsewhere the runtime's types do.
/// Code that must run on Android uses this class instead of those types.
/// </summary>
public static partial class PlatformCrypto
{
    /// <summary>
    /// True when the calls below work: always off Android; on Android when the app runs on the package's activity class built with the
    /// crypto hooks. Safe on any thread.
    /// </summary>
    public static bool IsAvailable => !RunningOn.Android || AndroidActivityHost.Current is { HasCrypto: true };

    /// <summary>Fills <paramref name="destination"/> with cryptographically secure random bytes. Any thread.</summary>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    /// <exception cref="PlatformException">The system's generator failed.</exception>
    public static void Fill(Span<byte> destination)
    {
        if (!RunningOn.Android)
        {
            RandomNumberGenerator.Fill(destination);
            return;
        }

        var host = Host();
        // The Java call returns one array; ask in pieces so a large request does not need a large local array at once.
        while (!destination.IsEmpty)
        {
            var piece = Math.Min(destination.Length, 64 * 1024);
            var bytes = host.RandomBytes(piece);
            if (bytes is null || bytes.Length != piece)
            {
                throw new PlatformException("The system's random generator did not answer.");
            }

            bytes.CopyTo(destination);
            destination = destination[piece..];
        }
    }

    /// <summary>Returns <paramref name="count"/> secure random bytes. Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] GetBytes(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var bytes = new byte[count];
        Fill(bytes);
        return bytes;
    }

    /// <summary>The hash of <paramref name="data"/>. Any thread.</summary>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] Hash(PlatformHashAlgorithm algorithm, ReadOnlySpan<byte> data)
    {
        using var hash = new PlatformHash(algorithm, null);
        hash.Append(data);
        return hash.Finish();
    }

    /// <summary>The HMAC (RFC 2104) of <paramref name="data"/> under <paramref name="key"/>, with any key length. Any thread.</summary>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] Hmac(PlatformHashAlgorithm algorithm, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        using var hash = new PlatformHash(algorithm, key.ToArray());
        hash.Append(data);
        return hash.Finish();
    }

    /// <summary>Encrypts <paramref name="data"/> with AES. Any thread.</summary>
    /// <param name="mode">The chaining mode.</param>
    /// <param name="padding">How the last block is filled; with <see cref="PlatformAesPadding.None"/> the length must be a multiple of 16.</param>
    /// <param name="key">16 or 32 bytes (AES-128 or AES-256).</param>
    /// <param name="iv">16 bytes for CBC; ignored for ECB.</param>
    /// <param name="data">The plain text.</param>
    /// <exception cref="ArgumentException">A key, IV or data length the mode cannot use.</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] AesEncrypt(PlatformAesMode mode, PlatformAesPadding padding, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data) =>
        Aes(true, mode, padding, key, iv, data);

    /// <summary>Decrypts <paramref name="data"/> with AES. Same parameters as <see cref="AesEncrypt"/>; <paramref name="data"/> must be a multiple of 16 bytes.</summary>
    /// <exception cref="ArgumentException">A key, IV or data length the mode cannot use.</exception>
    /// <exception cref="CryptographicException">With PKCS#7, the padding is not valid (a wrong key or damaged data).</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] AesDecrypt(PlatformAesMode mode, PlatformAesPadding padding, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data) =>
        Aes(false, mode, padding, key, iv, data);

    private static byte[] Aes(bool encrypt, PlatformAesMode mode, PlatformAesPadding padding, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        if (key.Length is not (16 or 32))
        {
            throw new ArgumentException("An AES key is 16 or 32 bytes.", nameof(key));
        }

        if (mode == PlatformAesMode.Cbc && iv.Length != 16)
        {
            throw new ArgumentException("A CBC IV is 16 bytes.", nameof(iv));
        }

        if ((!encrypt || padding == PlatformAesPadding.None) && data.Length % 16 != 0)
        {
            throw new ArgumentException("The data must be a whole number of 16-byte blocks.", nameof(data));
        }

        if (!encrypt && padding == PlatformAesPadding.Pkcs7 && data.Length == 0)
        {
            throw new CryptographicException("Padded data cannot be empty.");
        }

        if (!RunningOn.Android)
        {
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key.ToArray();
            var cipherMode = mode == PlatformAesMode.Cbc ? CipherMode.CBC : CipherMode.ECB;
            var paddingMode = padding == PlatformAesPadding.Pkcs7 ? PaddingMode.PKCS7 : PaddingMode.None;
            return mode == PlatformAesMode.Cbc
                ? (encrypt ? aes.EncryptCbc(data, iv, paddingMode) : aes.DecryptCbc(data, iv, paddingMode))
                : (encrypt ? aes.EncryptEcb(data, paddingMode) : aes.DecryptEcb(data, paddingMode));
        }

        var host = Host();
        if (!host.HasAes)
        {
            throw new MobileCapabilityException("AES", "the activity class " + MobileHosting.AndroidActivityClass + " from this version of the package (build/android/OnePlatformActivity.dex), running");
        }

        var result = host.Aes(encrypt, mode == PlatformAesMode.Cbc ? "CBC" : "ECB", padding == PlatformAesPadding.Pkcs7 ? "PKCS5Padding" : "NoPadding",
            key.ToArray(), mode == PlatformAesMode.Cbc ? iv.ToArray() : null, data.ToArray());
        return result ?? (encrypt ? throw new PlatformException("The system's AES refused the request.") : throw new CryptographicException("The data could not be decrypted (wrong key or invalid padding)."));
    }

    /// <summary>Starts a hash that data is appended to in pieces. Dispose it (or call <see cref="PlatformHash.Finish"/>) when done.</summary>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static PlatformHash CreateHash(PlatformHashAlgorithm algorithm) => new(algorithm, null);

    /// <summary>Starts an HMAC that data is appended to in pieces.</summary>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static PlatformHash CreateHmac(PlatformHashAlgorithm algorithm, ReadOnlySpan<byte> key) => new(algorithm, key.ToArray());

    internal static AndroidActivityHost Host() =>
        AndroidActivityHost.Current is { HasCrypto: true } host
            ? host
            : throw new MobileCapabilityException("Secure random bytes and hashes", "the activity class " + MobileHosting.AndroidActivityClass + " from this version of the package (build/android/OnePlatformActivity.dex), running");
}

/// <summary>An incremental hash or HMAC from <see cref="PlatformCrypto"/>. One thread at a time.</summary>
public sealed class PlatformHash : IDisposable
{
    private readonly IncrementalHash? _managed;
    private readonly AndroidActivityHost? _host;
    private int _id;
    private bool _done;

    internal PlatformHash(PlatformHashAlgorithm algorithm, byte[]? key)
    {
        if (!RunningOn.Android)
        {
            var name = algorithm switch
            {
                PlatformHashAlgorithm.Sha1 => HashAlgorithmName.SHA1,
                PlatformHashAlgorithm.Sha256 => HashAlgorithmName.SHA256,
                PlatformHashAlgorithm.Sha384 => HashAlgorithmName.SHA384,
                PlatformHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
            };
            _managed = key is null ? IncrementalHash.CreateHash(name) : IncrementalHash.CreateHMAC(name, key);
            return;
        }

        _host = PlatformCrypto.Host();
        var java = algorithm switch
        {
            PlatformHashAlgorithm.Sha1 => "SHA-1",
            PlatformHashAlgorithm.Sha256 => "SHA-256",
            PlatformHashAlgorithm.Sha384 => "SHA-384",
            PlatformHashAlgorithm.Sha512 => "SHA-512",
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };
        _id = _host.HashCreate(java, key);
        if (_id == 0)
        {
            throw new PlatformException("The system has no " + java + (key is null ? "" : " HMAC") + ".");
        }
    }

    /// <summary>Feeds bytes to the hash.</summary>
    /// <exception cref="ObjectDisposedException">The hash was finished or disposed.</exception>
    public void Append(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_done, this);
        if (_managed is not null)
        {
            _managed.AppendData(data);
            return;
        }

        // Pieces keep the copy handed to Java small for a large input.
        while (!data.IsEmpty)
        {
            var piece = data[..Math.Min(data.Length, 256 * 1024)];
            if (!_host!.HashAppend(_id, piece))
            {
                throw new PlatformException("The system's hash did not accept the data.");
            }

            data = data[piece.Length..];
        }
    }

    /// <summary>Ends the hash and returns its value. The object cannot be used afterwards.</summary>
    /// <exception cref="ObjectDisposedException">The hash was finished or disposed.</exception>
    public byte[] Finish()
    {
        ObjectDisposedException.ThrowIf(_done, this);
        _done = true;
        if (_managed is not null)
        {
            var value = _managed.GetHashAndReset();
            _managed.Dispose();
            return value;
        }

        var id = _id;
        _id = 0;
        return _host!.HashFinish(id) ?? throw new PlatformException("The system's hash did not answer.");
    }

    /// <summary>Frees the hash if it was not finished.</summary>
    public void Dispose()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        _managed?.Dispose();
        if (_id != 0)
        {
            _host!.HashDiscard(_id);
            _id = 0;
        }
    }
}
