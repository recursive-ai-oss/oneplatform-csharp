using System.Security.Cryptography;
using System.Text;
using OnePlatform.Security;

namespace OnePlatform.Tests;

/// <summary>
/// Signatures through <see cref="PlatformCrypto"/> on a desktop, where they are the runtime's own types. The Android path runs the same
/// vectors (<see cref="SignatureVectors"/>) in the probe app (tests/OnePlatform.MobileProbe).
/// </summary>
public sealed class PlatformSignatureTests
{
    private static byte[] Message => SignatureVectors.Message;
    private static byte[] RsaPrivate => SignatureVectors.RsaPrivate;
    private static byte[] RsaPublic => SignatureVectors.RsaPublic;
    private static byte[] RsaPkcs1Signature => SignatureVectors.RsaPkcs1Signature;
    private static byte[] RsaPssSignature => SignatureVectors.RsaPssSignature;
    private const string R = SignatureVectors.R;
    private const string S = SignatureVectors.S;

    private static (byte[] Private, byte[] Public) EcKeys() => (SignatureVectors.EcPrivate(), SignatureVectors.EcPublic());

    [Fact]
    public void EcdsaVerifiesTheRfc6979Vector()
    {
        var (_, pub) = EcKeys();
        var sample = Encoding.ASCII.GetBytes("sample");
        var ieee = Convert.FromHexString(R + S);
        Assert.True(PlatformCrypto.EcdsaP256Verify(pub, sample, ieee));
        Assert.True(PlatformCrypto.EcdsaP256Verify(pub, sample, PlatformCrypto.IeeeToDer(ieee), format: PlatformEcdsaSignatureFormat.Der));
        Assert.False(PlatformCrypto.EcdsaP256Verify(pub, Encoding.ASCII.GetBytes("Sample"), ieee));
    }

    [Theory]
    [InlineData(PlatformEcdsaSignatureFormat.Ieee, 64)]
    [InlineData(PlatformEcdsaSignatureFormat.Der, 0)]
    public void EcdsaSignaturesVerifyAndDiffer(PlatformEcdsaSignatureFormat format, int size)
    {
        var (priv, pub) = EcKeys();
        var a = PlatformCrypto.EcdsaP256Sign(priv, Message, format: format);
        var b = PlatformCrypto.EcdsaP256Sign(priv, Message, format: format);
        if (size != 0)
        {
            Assert.Equal(size, a.Length);
        }

        Assert.NotEqual(a, b);
        Assert.True(PlatformCrypto.EcdsaP256Verify(pub, Message, a, format: format));
        Assert.True(PlatformCrypto.EcdsaP256Verify(pub, Message, b, format: format));
        a[^1] ^= 1;
        Assert.False(PlatformCrypto.EcdsaP256Verify(pub, Message, a, format: format));
    }

    [Theory]
    [InlineData(PlatformHashAlgorithm.Sha256)]
    [InlineData(PlatformHashAlgorithm.Sha384)]
    [InlineData(PlatformHashAlgorithm.Sha512)]
    public void EcdsaSignsWithAKeyThatCarriesNoPublicPoint(PlatformHashAlgorithm hash)
    {
        var signature = PlatformCrypto.EcdsaP256Sign(SignatureVectors.EcPrivateWithoutPublic(), SignatureVectors.Message, hash);
        Assert.True(PlatformCrypto.EcdsaP256Verify(SignatureVectors.EcPublic(), SignatureVectors.Message, signature, hash));
    }

    [Fact]
    public void TheScalarIsReadOnlyFromAP256KeyThatCarriesNoPublicPoint()
    {
        // The path iOS takes, where the system does not import such a key itself.
        var bare = SignatureVectors.EcPrivateWithoutPublic();
        Assert.Equal(bare[^32..], PlatformCrypto.ScalarOfKeyWithoutPublicPoint(bare));
        Assert.Null(PlatformCrypto.ScalarOfKeyWithoutPublicPoint(SignatureVectors.EcPrivate()));
        Assert.Null(PlatformCrypto.ScalarOfKeyWithoutPublicPoint(SignatureVectors.RsaPrivate));
        Assert.Null(PlatformCrypto.ScalarOfKeyWithoutPublicPoint([1, 2, 3]));
        for (var length = 0; length < bare.Length; length++)
        {
            Assert.Null(PlatformCrypto.ScalarOfKeyWithoutPublicPoint(bare.AsSpan(0, length)));
        }
    }

    [Fact]
    public void EcdsaTreatsTheWrongSizeAsABadSignatureAndABadKeyAsAnError()
    {
        var (_, pub) = EcKeys();
        Assert.False(PlatformCrypto.EcdsaP256Verify(pub, Message, new byte[10]));
        Assert.Throws<CryptographicException>(() => PlatformCrypto.EcdsaP256Verify(new byte[] { 1, 2, 3 }, Message, new byte[64]));
        Assert.Throws<CryptographicException>(() => PlatformCrypto.EcdsaP256Sign(new byte[] { 1, 2, 3 }, Message));
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<CryptographicException>(() => PlatformCrypto.EcdsaP256Sign(p384.ExportPkcs8PrivateKey(), Message));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformCrypto.EcdsaP256Sign(p384.ExportPkcs8PrivateKey(), Message, PlatformHashAlgorithm.Sha1));
    }

    [Fact]
    public void DerAndIeeeFormsConvertBothWays()
    {
        // High bits set and a leading zero byte exercise the sign padding and the stripped zeros of DER integers.
        var ieee = new byte[64];
        ieee[0] = 0x80;
        ieee[31] = 0x01;
        ieee[32] = 0x00;
        ieee[33] = 0x7F;
        ieee[63] = 0xFF;
        var der = PlatformCrypto.IeeeToDer(ieee);
        Assert.Equal(ieee, PlatformCrypto.DerToIeee(der, 32));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        for (var i = 0; i < 50; i++)
        {
            var s = key.SignData(Message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            Assert.Equal(key.SignData(Message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation).Length, PlatformCrypto.DerToIeee(s, 32).Length);
            Assert.True(key.VerifyData(Message, PlatformCrypto.DerToIeee(s, 32), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            Assert.True(key.VerifyData(Message, PlatformCrypto.IeeeToDer(PlatformCrypto.DerToIeee(s, 32)), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        }
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x30 })]
    [InlineData(new byte[] { 0x30, 0x05, 0x02, 0x01, 0x01, 0x02, 0x00 })]
    [InlineData(new byte[] { 0x30, 0x06, 0x02, 0x01, 0x01, 0x02, 0x05, 0x01 })]
    [InlineData(new byte[] { 0x30, 0x84, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0x31, 0x06, 0x02, 0x01, 0x01, 0x02, 0x01, 0x01 })]
    public void MalformedDerIsRefusedWithATypedError(byte[] der)
    {
        Assert.Throws<CryptographicException>(() => PlatformCrypto.DerToIeee(der, 32));
    }

    [Fact]
    public void RsaPkcs1MatchesOpenSsl()
    {
        Assert.Equal(RsaPkcs1Signature, PlatformCrypto.RsaSign(RsaPrivate, Message));
        Assert.True(PlatformCrypto.RsaVerify(RsaPublic, Message, RsaPkcs1Signature));
    }

    [Fact]
    public void RsaPssVerifiesOpenSslAndRoundTrips()
    {
        Assert.True(PlatformCrypto.RsaVerify(RsaPublic, Message, RsaPssSignature, PlatformRsaPadding.Pss));
        var a = PlatformCrypto.RsaSign(RsaPrivate, Message, PlatformRsaPadding.Pss);
        var b = PlatformCrypto.RsaSign(RsaPrivate, Message, PlatformRsaPadding.Pss);
        Assert.Equal(256, a.Length);
        Assert.NotEqual(a, b);
        Assert.True(PlatformCrypto.RsaVerify(RsaPublic, Message, a, PlatformRsaPadding.Pss));
        Assert.True(PlatformCrypto.RsaVerify(RsaPublic, Message, b, PlatformRsaPadding.Pss));
    }

    [Fact]
    public void RsaRejectsTheWrongPaddingMessageHashOrSize()
    {
        Assert.False(PlatformCrypto.RsaVerify(RsaPublic, Message, RsaPkcs1Signature, PlatformRsaPadding.Pss));
        Assert.False(PlatformCrypto.RsaVerify(RsaPublic, Message, RsaPssSignature));
        Assert.False(PlatformCrypto.RsaVerify(RsaPublic, Encoding.ASCII.GetBytes("other"), RsaPkcs1Signature));
        Assert.False(PlatformCrypto.RsaVerify(RsaPublic, Message, RsaPkcs1Signature, hash: PlatformHashAlgorithm.Sha512));
        Assert.False(PlatformCrypto.RsaVerify(RsaPublic, Message, RsaPkcs1Signature.AsSpan(0, 100)));
        Assert.Throws<CryptographicException>(() => PlatformCrypto.RsaVerify(new byte[] { 1, 2, 3 }, Message, RsaPkcs1Signature));
        Assert.Throws<CryptographicException>(() => PlatformCrypto.RsaSign(new byte[] { 1, 2, 3 }, Message));
    }

    [Theory]
    [InlineData(PlatformHashAlgorithm.Sha384)]
    [InlineData(PlatformHashAlgorithm.Sha512)]
    public void RsaSupportsTheLargerHashes(PlatformHashAlgorithm hash)
    {
        foreach (var padding in new[] { PlatformRsaPadding.Pkcs1, PlatformRsaPadding.Pss })
        {
            var sig = PlatformCrypto.RsaSign(RsaPrivate, Message, padding, hash);
            Assert.True(PlatformCrypto.RsaVerify(RsaPublic, Message, sig, padding, hash));
        }
    }
}
