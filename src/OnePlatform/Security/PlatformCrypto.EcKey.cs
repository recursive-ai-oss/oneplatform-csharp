using System.Formats.Asn1;
using System.Security.Cryptography;

namespace OnePlatform.Security;

public static partial class PlatformCrypto
{
    private static void ImportSigningKey(ECDsa key, ReadOnlySpan<byte> pkcs8)
    {
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out _);
        }
        catch (PlatformNotSupportedException) when (RunningOn.IOS)
        {
            // iOS only imports a private key that comes with its public point, which RFC 5915 lets a key leave out.
            var d = ScalarOfKeyWithoutPublicPoint(pkcs8);
            if (d is null)
            {
                throw;
            }

            try
            {
                // A signature is computed from the private number alone. The point only has to be on the curve for the system to take the
                // key, so the curve's base point (SEC 2 section 2.4.2) stands in; this key is used to sign and for nothing else.
                key.ImportParameters(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    D = d,
                    Q = new ECPoint
                    {
                        X = Convert.FromHexString("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296"),
                        Y = Convert.FromHexString("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5"),
                    },
                });
            }
            finally
            {
                CryptographicOperations.ZeroMemory(d);
            }
        }
    }

    /// <summary>
    /// The private number (32 bytes) of a PKCS#8 P-256 key (RFC 5958 around RFC 5915) that carries no public key; null for every other input,
    /// malformed ones included.
    /// </summary>
    internal static byte[]? ScalarOfKeyWithoutPublicPoint(ReadOnlySpan<byte> pkcs8)
    {
        const string EcPublicKey = "1.2.840.10045.2.1";
        const string P256 = "1.2.840.10045.3.1.7";
        var publicPoint = new Asn1Tag(TagClass.ContextSpecific, 1, true);
        var parameters = new Asn1Tag(TagClass.ContextSpecific, 0, true);
        var copy = pkcs8.ToArray();
        byte[] inner = [];
        try
        {
            var info = new AsnReader(copy, AsnEncodingRules.BER).ReadSequence();
            info.ReadInteger();
            var algorithm = info.ReadSequence();
            if (algorithm.ReadObjectIdentifier() != EcPublicKey || algorithm.ReadObjectIdentifier() != P256)
            {
                return null;
            }

            inner = info.ReadOctetString();
            var ec = new AsnReader(inner, AsnEncodingRules.BER).ReadSequence();
            ec.ReadInteger();
            var scalar = ec.ReadOctetString();
            if (ec.HasData && ec.PeekTag().HasSameClassAndValue(parameters))
            {
                ec.ReadEncodedValue();
            }

            if (scalar.Length is 0 or > 32 || (ec.HasData && ec.PeekTag().HasSameClassAndValue(publicPoint)))
            {
                CryptographicOperations.ZeroMemory(scalar);
                return null;
            }

            var d = new byte[32];
            scalar.CopyTo(d, 32 - scalar.Length);
            CryptographicOperations.ZeroMemory(scalar);
            return d;
        }
        catch (AsnContentException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
            CryptographicOperations.ZeroMemory(inner);
        }
    }
}
