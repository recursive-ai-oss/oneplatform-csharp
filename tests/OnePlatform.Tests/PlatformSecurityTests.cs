using System.Net;
using System.Net.Http;
using System.Text;
using OnePlatform.Network;
using OnePlatform.Security;

namespace OnePlatform.Tests;

/// <summary>
/// The platform crypto calls and the HTTP handler on a desktop, where they are the runtime's own types. The Android path is checked on a
/// device with the probe app (tests/OnePlatform.MobileProbe), against the same vectors.
/// </summary>
public sealed class PlatformSecurityTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    // FIPS 180-4 examples ("abc") and the empty message.
    [Theory]
    [InlineData(PlatformHashAlgorithm.Sha1, "abc", "a9993e364706816aba3e25717850c26c9cd0d89d")]
    [InlineData(PlatformHashAlgorithm.Sha256, "abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData(PlatformHashAlgorithm.Sha256, "", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData(PlatformHashAlgorithm.Sha384, "abc", "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7")]
    [InlineData(PlatformHashAlgorithm.Sha512, "abc", "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f")]
    public void HashesMatchTheStandardVectors(PlatformHashAlgorithm algorithm, string message, string expected)
    {
        Assert.Equal(expected, Hex(PlatformCrypto.Hash(algorithm, Encoding.ASCII.GetBytes(message))));
    }

    [Fact]
    public void AppendingInPiecesGivesTheSameHash()
    {
        var data = new byte[1_000_003];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 31);
        }

        using var h = PlatformCrypto.CreateHash(PlatformHashAlgorithm.Sha256);
        h.Append(data.AsSpan(0, 7));
        h.Append(data.AsSpan(7, 500_000));
        h.Append(data.AsSpan(500_007));
        Assert.Equal(PlatformCrypto.Hash(PlatformHashAlgorithm.Sha256, data), h.Finish());
        Assert.Throws<ObjectDisposedException>(() => h.Append(data));
    }

    // RFC 4231 test cases 1 and 2, plus a key longer than the block size (case 6) and an empty key.
    [Fact]
    public void HmacMatchesRfc4231()
    {
        var key1 = Enumerable.Repeat((byte)0x0b, 20).ToArray();
        Assert.Equal("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7", Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, key1, "Hi There"u8)));
        Assert.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843", Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, "Jefe"u8, "what do ya want for nothing?"u8)));
        var key6 = Enumerable.Repeat((byte)0xaa, 131).ToArray();
        Assert.Equal("60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54", Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, key6, "Test Using Larger Than Block-Size Key - Hash Key First"u8)));
        Assert.Equal("b613679a0814d9ec772f95d778c35fc5ff1697c493715653c6c712144292c5ad", Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, [], []))); // RFC 2104 pads an empty key with zeros
    }

    // NIST SP 800-38A, appendix F: the four-block plain text with the AES-128 and AES-256 keys, CBC and ECB.
    private const string Plain = "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710";
    private const string Key128 = "2b7e151628aed2a6abf7158809cf4f3c";
    private const string Key256 = "603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4";
    private const string Iv = "000102030405060708090a0b0c0d0e0f";

    [Theory]
    [InlineData(PlatformAesMode.Ecb, Key128, "3ad77bb40d7a3660a89ecaf32466ef97f5d3d58503b9699de785895a96fdbaaf43b1cd7f598ece23881b00e3ed0306887b0c785e27e8ad3f8223207104725dd4")]
    [InlineData(PlatformAesMode.Ecb, Key256, "f3eed1bdb5d2a03c064b5a7e3db181f8591ccb10d410ed26dc5ba74a31362870b6ed21b99ca6f4f9f153e7b1beafed1d23304b7a39f9f3ff067d8d8f9e24ecc7")]
    [InlineData(PlatformAesMode.Cbc, Key128, "7649abac8119b246cee98e9b12e9197d5086cb9b507219ee95db113a917678b273bed6b8e3c1743b7116e69e222295163ff1caa1681fac09120eca307586e1a7")]
    [InlineData(PlatformAesMode.Cbc, Key256, "f58c4c04d6e5f1ba779eabfb5f7bfbd69cfc4e967edb808d679f777bc6702c7d39f23369a9d9bacfa530e26304231461b2eb05e2c39be9fcda6c19078c6a9d1b")]
    public void AesMatchesNistSp80038A(PlatformAesMode mode, string key, string expected)
    {
        var k = Convert.FromHexString(key);
        var iv = Convert.FromHexString(Iv);
        var plain = Convert.FromHexString(Plain);
        var sealedBytes = PlatformCrypto.AesEncrypt(mode, PlatformAesPadding.None, k, iv, plain);
        Assert.Equal(expected, Hex(sealedBytes));
        Assert.Equal(Plain, Hex(PlatformCrypto.AesDecrypt(mode, PlatformAesPadding.None, k, iv, sealedBytes)));
    }

    [Theory]
    [InlineData(PlatformAesMode.Cbc, 0)]
    [InlineData(PlatformAesMode.Cbc, 15)]
    [InlineData(PlatformAesMode.Cbc, 16)]
    [InlineData(PlatformAesMode.Ecb, 33)]
    public void Pkcs7PadsAndUnpadsAndRejectsBadPadding(PlatformAesMode mode, int length)
    {
        var k = Convert.FromHexString(Key256);
        var iv = Convert.FromHexString(Iv);
        var data = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        var sealedBytes = PlatformCrypto.AesEncrypt(mode, PlatformAesPadding.Pkcs7, k, iv, data);
        Assert.Equal((length / 16 + 1) * 16, sealedBytes.Length);
        Assert.Equal(data, PlatformCrypto.AesDecrypt(mode, PlatformAesPadding.Pkcs7, k, iv, sealedBytes));
        var wrong = Convert.FromHexString(Key128.Replace('2', '3') + Key128);
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => PlatformCrypto.AesDecrypt(mode, PlatformAesPadding.Pkcs7, wrong, iv, sealedBytes.Length == 16 ? [.. sealedBytes, .. new byte[16]] : sealedBytes));
    }

    [Fact]
    public void AesChecksItsArguments()
    {
        var iv = new byte[16];
        Assert.Throws<ArgumentException>(() => PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.None, new byte[24], iv, new byte[16]));
        Assert.Throws<ArgumentException>(() => PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.None, new byte[16], new byte[8], new byte[16]));
        Assert.Throws<ArgumentException>(() => PlatformCrypto.AesEncrypt(PlatformAesMode.Ecb, PlatformAesPadding.None, new byte[16], iv, new byte[17]));
        Assert.Throws<ArgumentException>(() => PlatformCrypto.AesDecrypt(PlatformAesMode.Ecb, PlatformAesPadding.Pkcs7, new byte[16], iv, new byte[17]));
    }

    [Fact]
    public void RandomBytesFillTheBufferAndDiffer()
    {
        Assert.True(PlatformCrypto.IsAvailable);
        var a = PlatformCrypto.GetBytes(64);
        var b = PlatformCrypto.GetBytes(64);
        Assert.Equal(64, a.Length);
        Assert.NotEqual(a, b);
        Assert.Empty(PlatformCrypto.GetBytes(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformCrypto.GetBytes(-1));
    }

    [Fact]
    public async Task TheHandlerServesGetPostAndRedirect()
    {
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(TestContext.Current.CancellationToken);
                if (ctx.Request.Url!.AbsolutePath == "/go")
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/echo";
                }
                else
                {
                    using var reader = new StreamReader(ctx.Request.InputStream);
                    var body = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
                    ctx.Response.Headers["X-Seen"] = ctx.Request.Headers["X-Test"];
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(ctx.Request.HttpMethod + ":" + body), TestContext.Current.CancellationToken);
                }

                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        Assert.True(PlatformHttp.IsAvailable);
        using var client = new HttpClient(PlatformHttp.CreateHandler());
        client.DefaultRequestHeaders.Add("X-Test", "yes");
        var get = await client.GetAsync($"http://127.0.0.1:{port}/echo", TestContext.Current.CancellationToken);
        Assert.Equal("GET:", await get.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("yes", get.Headers.GetValues("X-Seen").Single());
        var post = await client.PostAsync($"http://127.0.0.1:{port}/echo", new StringContent("hello"), TestContext.Current.CancellationToken);
        Assert.Equal("POST:hello", await post.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var redirected = await client.PostAsync($"http://127.0.0.1:{port}/go", new StringContent("dropped"), TestContext.Current.CancellationToken);
        Assert.Equal("GET:", await redirected.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        await serving;
        listener.Stop();
    }

    [Fact]
    public void OptionsAreChecked()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformHttp.CreateHandler(new PlatformHttpOptions { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformHttp.CreateHandler(new PlatformHttpOptions { MaxAutomaticRedirections = -1 }));
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
