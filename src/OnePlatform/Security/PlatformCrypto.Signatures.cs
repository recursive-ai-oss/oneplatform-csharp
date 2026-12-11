using System.Security.Cryptography;

namespace OnePlatform.Security;

/// <summary>How an RSA signature is padded.</summary>
public enum PlatformRsaPadding
{
    /// <summary>RSASSA-PKCS1-v1_5 (RFC 8017 section 8.2): deterministic, the same input gives the same signature.</summary>
    Pkcs1,

    /// <summary>RSASSA-PSS (RFC 8017 section 8.1) with MGF1 over the same hash and a salt as long as the digest; every signature differs.</summary>
    Pss,
}

/// <summary>How the two integers of an ECDSA signature are written.</summary>
public enum PlatformEcdsaSignatureFormat
{
    /// <summary>The two integers as fixed-size big-endian numbers one after the other (IEEE P1363; 64 bytes for P-256). Used by JOSE and most protocols.</summary>
    Ieee,

    /// <summary>A DER <c>SEQUENCE { INTEGER r, INTEGER s }</c> (RFC 3279). Used by X.509, CMS and PDF signatures.</summary>
    Der,
}

public static partial class PlatformCrypto
{
    /// <summary>Signs <paramref name="data"/> with ECDSA over NIST P-256 (FIPS 186-5) and the given hash. Any thread.</summary>
    /// <param name="privateKeyPkcs8">The key as PKCS#8 <c>PrivateKeyInfo</c> DER (RFC 5958).</param>
    /// <param name="data">The message; it is hashed here.</param>
    /// <param name="hash">SHA-256, SHA-384 or SHA-512.</param>
    /// <param name="format">How the signature is written. Each signing uses a fresh random nonce, so two signatures of the same data differ.</param>
    /// <exception cref="CryptographicException">The key is not a P-256 PKCS#8 key.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hash"/> or <paramref name="format"/> is not one of the listed values.</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] EcdsaP256Sign(ReadOnlySpan<byte> privateKeyPkcs8, ReadOnlySpan<byte> data, PlatformHashAlgorithm hash = PlatformHashAlgorithm.Sha256,
        PlatformEcdsaSignatureFormat format = PlatformEcdsaSignatureFormat.Ieee)
    {
        var name = SignatureHash(hash);
        CheckFormat(format);
        if (!RunningOn.Android)
        {
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(privateKeyPkcs8, out _);
            if (key.KeySize != 256)
            {
                throw new CryptographicException("The key is not on curve P-256.");
            }

            return key.SignData(data, name, format == PlatformEcdsaSignatureFormat.Der ? DSASignatureFormat.Rfc3279DerSequence : DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        var der = AndroidSignature(true, "EC", "ECDSA", hash, privateKeyPkcs8, data, null);
        return format == PlatformEcdsaSignatureFormat.Der ? der : DerToIeee(der, 32);
    }

    /// <summary>Checks an ECDSA P-256 signature. Any thread.</summary>
    /// <param name="publicKeySpki">The key as SubjectPublicKeyInfo DER (RFC 5280).</param>
    /// <param name="data">The message that was signed.</param>
    /// <param name="signature">The signature in <paramref name="format"/>.</param>
    /// <param name="hash">The hash the signer used.</param>
    /// <param name="format">How <paramref name="signature"/> is written.</param>
    /// <returns>True for a valid signature; false for any signature that does not match, including one that is damaged or of the wrong size.</returns>
    /// <exception cref="CryptographicException">The key is not a P-256 SubjectPublicKeyInfo key.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hash"/> or <paramref name="format"/> is not one of the listed values.</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static bool EcdsaP256Verify(ReadOnlySpan<byte> publicKeySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, PlatformHashAlgorithm hash = PlatformHashAlgorithm.Sha256,
        PlatformEcdsaSignatureFormat format = PlatformEcdsaSignatureFormat.Ieee)
    {
        var name = SignatureHash(hash);
        CheckFormat(format);
        if (!RunningOn.Android)
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKeySpki, out _);
            if (key.KeySize != 256)
            {
                throw new CryptographicException("The key is not on curve P-256.");
            }

            return key.VerifyData(data, signature, name, format == PlatformEcdsaSignatureFormat.Der ? DSASignatureFormat.Rfc3279DerSequence : DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        byte[] der;
        if (format == PlatformEcdsaSignatureFormat.Ieee)
        {
            if (signature.Length != 64)
            {
                return false;
            }

            der = IeeeToDer(signature);
        }
        else
        {
            der = signature.ToArray();
        }

        var answer = AndroidSignature(false, "EC", "ECDSA", hash, publicKeySpki, data, der);
        return answer.Length == 1 && answer[0] == 1;
    }

    /// <summary>Signs <paramref name="data"/> with an RSA private key (RFC 8017). Any thread.</summary>
    /// <param name="privateKeyPkcs8">The key as PKCS#8 <c>PrivateKeyInfo</c> DER (RFC 5958).</param>
    /// <param name="data">The message; it is hashed here.</param>
    /// <param name="padding">PKCS#1 v1.5 or PSS.</param>
    /// <param name="hash">SHA-256, SHA-384 or SHA-512.</param>
    /// <returns>A signature as long as the key's modulus.</returns>
    /// <exception cref="CryptographicException">The key is not an RSA PKCS#8 key, or is too short for the hash with PSS.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hash"/> or <paramref name="padding"/> is not one of the listed values.</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static byte[] RsaSign(ReadOnlySpan<byte> privateKeyPkcs8, ReadOnlySpan<byte> data, PlatformRsaPadding padding = PlatformRsaPadding.Pkcs1, PlatformHashAlgorithm hash = PlatformHashAlgorithm.Sha256)
    {
        var name = SignatureHash(hash);
        var pad = RsaPad(padding);
        if (!RunningOn.Android)
        {
            using var key = RSA.Create();
            key.ImportPkcs8PrivateKey(privateKeyPkcs8, out _);
            return key.SignData(data, name, pad);
        }

        return AndroidSignature(true, "RSA", padding == PlatformRsaPadding.Pss ? "PSS" : "PKCS1", hash, privateKeyPkcs8, data, null);
    }

    /// <summary>Checks an RSA signature. Any thread.</summary>
    /// <param name="publicKeySpki">The key as SubjectPublicKeyInfo DER (RFC 5280).</param>
    /// <param name="data">The message that was signed.</param>
    /// <param name="signature">The signature.</param>
    /// <param name="padding">PKCS#1 v1.5 or PSS.</param>
    /// <param name="hash">The hash the signer used.</param>
    /// <returns>True for a valid signature; false for any that does not match, including a damaged or wrongly sized one.</returns>
    /// <exception cref="CryptographicException">The key is not an RSA SubjectPublicKeyInfo key.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hash"/> or <paramref name="padding"/> is not one of the listed values.</exception>
    /// <exception cref="MobileCapabilityException">On Android, the activity lacks the hooks.</exception>
    public static bool RsaVerify(ReadOnlySpan<byte> publicKeySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, PlatformRsaPadding padding = PlatformRsaPadding.Pkcs1, PlatformHashAlgorithm hash = PlatformHashAlgorithm.Sha256)
    {
        var name = SignatureHash(hash);
        var pad = RsaPad(padding);
        if (!RunningOn.Android)
        {
            using var key = RSA.Create();
            key.ImportSubjectPublicKeyInfo(publicKeySpki, out _);
            return key.VerifyData(data, signature, name, pad);
        }

        var answer = AndroidSignature(false, "RSA", padding == PlatformRsaPadding.Pss ? "PSS" : "PKCS1", hash, publicKeySpki, data, signature.ToArray());
        return answer.Length == 1 && answer[0] == 1;
    }

    private static HashAlgorithmName SignatureHash(PlatformHashAlgorithm hash) => hash switch
    {
        PlatformHashAlgorithm.Sha256 => HashAlgorithmName.SHA256,
        PlatformHashAlgorithm.Sha384 => HashAlgorithmName.SHA384,
        PlatformHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
        _ => throw new ArgumentOutOfRangeException(nameof(hash), "Signatures use SHA-256, SHA-384 or SHA-512."),
    };

    private static void CheckFormat(PlatformEcdsaSignatureFormat format)
    {
        if (format is not (PlatformEcdsaSignatureFormat.Ieee or PlatformEcdsaSignatureFormat.Der))
        {
            throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    private static RSASignaturePadding RsaPad(PlatformRsaPadding padding) => padding switch
    {
        PlatformRsaPadding.Pkcs1 => RSASignaturePadding.Pkcs1,
        PlatformRsaPadding.Pss => RSASignaturePadding.Pss,
        _ => throw new ArgumentOutOfRangeException(nameof(padding)),
    };

    private static byte[] AndroidSignature(bool sign, string keyAlgorithm, string scheme, PlatformHashAlgorithm hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, byte[]? signature)
    {
        var host = Host();
        if (!host.HasSignature)
        {
            throw new MobileCapabilityException("Signatures", "the activity class " + MobileHosting.AndroidActivityClass + " from this version of the package (build/android/OnePlatformActivity.dex), running");
        }

        var java = hash switch
        {
            PlatformHashAlgorithm.Sha256 => "SHA-256",
            PlatformHashAlgorithm.Sha384 => "SHA-384",
            _ => "SHA-512",
        };
        var result = host.Signature(sign, keyAlgorithm, scheme, java, key.ToArray(), data.ToArray(), signature);
        return result ?? throw new CryptographicException("The system refused the key, or the signature scheme with it.");
    }

    // ECDSA signatures from Java are DER; the converters below read untrusted bytes with explicit bounds and never throw on shape alone
    // except through CryptographicException.
    internal static byte[] DerToIeee(ReadOnlySpan<byte> der, int size)
    {
        var pos = 0;
        if (!ReadHeader(der, ref pos, 0x30, out var seqLength) || pos + seqLength != der.Length)
        {
            throw new CryptographicException("The signature is not a DER sequence.");
        }

        var result = new byte[size * 2];
        for (var i = 0; i < 2; i++)
        {
            if (!ReadHeader(der, ref pos, 0x02, out var length) || length == 0 || pos + length > der.Length)
            {
                throw new CryptographicException("The signature holds a bad integer.");
            }

            var value = der.Slice(pos, length);
            pos += length;
            while (value.Length > 1 && value[0] == 0)
            {
                value = value[1..];
            }

            if (value.Length > size)
            {
                throw new CryptographicException("The signature holds an integer too large for the curve.");
            }

            value.CopyTo(result.AsSpan(i * size + size - value.Length));
        }

        return result;
    }

    internal static byte[] IeeeToDer(ReadOnlySpan<byte> ieee)
    {
        var half = ieee.Length / 2;
        var r = Integer(ieee[..half]);
        var s = Integer(ieee[half..]);
        var body = r.Length + s.Length;
        if (body > 127)
        {
            // Two 33-byte integers plus headers is 70 bytes at most for P-256; longer fields would need a long-form length.
            throw new ArgumentException("The signature is too long.", nameof(ieee));
        }

        var der = new byte[body + 2];
        der[0] = 0x30;
        der[1] = (byte)body;
        r.CopyTo(der, 2);
        s.CopyTo(der, 2 + r.Length);
        return der;

        static byte[] Integer(ReadOnlySpan<byte> value)
        {
            while (value.Length > 1 && value[0] == 0)
            {
                value = value[1..];
            }

            var pad = (value[0] & 0x80) != 0 ? 1 : 0;
            var bytes = new byte[2 + pad + value.Length];
            bytes[0] = 0x02;
            bytes[1] = (byte)(pad + value.Length);
            value.CopyTo(bytes.AsSpan(2 + pad));
            return bytes;
        }
    }

    private static bool ReadHeader(ReadOnlySpan<byte> der, ref int pos, byte tag, out int length)
    {
        length = 0;
        if (pos + 2 > der.Length || der[pos] != tag)
        {
            return false;
        }

        var first = der[pos + 1];
        pos += 2;
        if (first < 0x80)
        {
            length = first;
            return true;
        }

        if (first != 0x81 || pos >= der.Length)
        {
            return false;
        }

        length = der[pos++];
        return length >= 0x80;
    }
}
