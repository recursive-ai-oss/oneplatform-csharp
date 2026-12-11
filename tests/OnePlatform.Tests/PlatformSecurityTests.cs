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
            for (var i = 0; i < 3; i++)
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
