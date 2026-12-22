using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using OnePlatform.Network;
using OnePlatform.Security;
using OnePlatform.Tests;

namespace OnePlatform.MobileProbe;

/// <summary>
/// What an app on a phone needs from the network and from cryptography, run against public test servers: the platform's random bytes and
/// hashes (FIPS 180-4 and RFC 4231 vectors), https requests with headers, a body and redirects, a large streamed download, a bad
/// certificate, and cancellation. Each check prints one "probe: net NAME ok|FAILED detail" line.
/// </summary>
internal static class NetworkSelfTest
{
    private const string Echo = "https://httpbin.org";
    private const string Big = "https://speed.cloudflare.com/__down?bytes=";

    public static async Task RunAsync()
    {
        Console.WriteLine($"probe: net start crypto={PlatformCrypto.IsAvailable} http={PlatformHttp.IsAvailable}");
        Check("random", () =>
        {
            var a = PlatformCrypto.GetBytes(1 << 20);
            var b = PlatformCrypto.GetBytes(32);
            var c = PlatformCrypto.GetBytes(32);
            return (a.Distinct().Count() > 250 && !b.AsSpan().SequenceEqual(c), $"1 MiB distinct byte values={a.Distinct().Count()}");
        });
        Check("sha", () =>
        {
            var abc = "abc"u8.ToArray();
            var ok = Hex(PlatformCrypto.Hash(PlatformHashAlgorithm.Sha1, abc)) == "a9993e364706816aba3e25717850c26c9cd0d89d"
                && Hex(PlatformCrypto.Hash(PlatformHashAlgorithm.Sha256, abc)) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
                && Hex(PlatformCrypto.Hash(PlatformHashAlgorithm.Sha384, abc)) == "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7"
                && Hex(PlatformCrypto.Hash(PlatformHashAlgorithm.Sha512, abc)) == "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f";
            // FIPS 180-4's long example: one million repetitions of "a", appended in pieces.
            using var h = PlatformCrypto.CreateHash(PlatformHashAlgorithm.Sha256);
            var piece = new byte[1000];
            Array.Fill(piece, (byte)'a');
            for (var i = 0; i < 1000; i++)
            {
                h.Append(piece);
            }

            var million = Hex(h.Finish());
            return (ok && million == "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0", "sha1/256/384/512 of abc, sha256 of a x 1,000,000 = " + million);
        });
        Check("hmac", () =>
        {
            var key = Enumerable.Repeat((byte)0x0b, 20).ToArray();
            var mac = Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, key, "Hi There"u8));
            var jefe = Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, "Jefe"u8, "what do ya want for nothing?"u8));
            var empty = Hex(PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, [], []));
            return (mac == "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7"
                && jefe == "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
                && empty == "b613679a0814d9ec772f95d778c35fc5ff1697c493715653c6c712144292c5ad", "rfc 4231 cases 1 and 2, empty key " + mac);
        });

        Check("aes", () =>
        {
            // NIST SP 800-38A appendix F: CBC and ECB, AES-128 and AES-256, four blocks; then PKCS#7 round trips and a wrong key.
            var plain = Convert.FromHexString("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710");
            var k128 = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
            var k256 = Convert.FromHexString("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4");
            var iv = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
            var ok = Hex(PlatformCrypto.AesEncrypt(PlatformAesMode.Ecb, PlatformAesPadding.None, k128, [], plain)).StartsWith("3ad77bb40d7a3660a89ecaf32466ef97", StringComparison.Ordinal)
                && Hex(PlatformCrypto.AesEncrypt(PlatformAesMode.Ecb, PlatformAesPadding.None, k256, [], plain)).StartsWith("f3eed1bdb5d2a03c064b5a7e3db181f8", StringComparison.Ordinal)
                && Hex(PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.None, k128, iv, plain)).EndsWith("3ff1caa1681fac09120eca307586e1a7", StringComparison.Ordinal)
                && Hex(PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.None, k256, iv, plain)).EndsWith("b2eb05e2c39be9fcda6c19078c6a9d1b", StringComparison.Ordinal)
                && PlatformCrypto.AesDecrypt(PlatformAesMode.Cbc, PlatformAesPadding.None, k256, iv, PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.None, k256, iv, plain)).AsSpan().SequenceEqual(plain);
            var odd = plain.AsSpan(0, 21).ToArray();
            var padded = PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.Pkcs7, k128, iv, odd);
            ok &= padded.Length == 32 && PlatformCrypto.AesDecrypt(PlatformAesMode.Cbc, PlatformAesPadding.Pkcs7, k128, iv, padded).AsSpan().SequenceEqual(odd);
            var refused = false;
            try
            {
                PlatformCrypto.AesDecrypt(PlatformAesMode.Cbc, PlatformAesPadding.Pkcs7, k256, iv, padded);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                refused = true;
            }

            return (ok && refused, "SP 800-38A ECB/CBC x 128/256, PKCS#7 round trip, wrong key refused=" + refused);
        });

        Check("signatures", () =>
        {
            // RFC 6979 A.2.5 (P-256, SHA-256, "sample"), an OpenSSL RSA key with PKCS#1 and PSS signatures, then signing round trips.
            var sample = "sample"u8.ToArray();
            var ieee = Convert.FromHexString(SignatureVectors.R + SignatureVectors.S);
            var ecPub = SignatureVectors.EcPublic();
            var ecPriv = SignatureVectors.EcPrivate();
            var ok = PlatformCrypto.EcdsaP256Verify(ecPub, sample, ieee)
                && !PlatformCrypto.EcdsaP256Verify(ecPub, "Sample"u8, ieee)
                && !PlatformCrypto.EcdsaP256Verify(ecPub, sample, new byte[10]);
            var message = SignatureVectors.Message;
            var bare = SignatureVectors.EcPrivateWithoutPublic();
            foreach (var hash in new[] { PlatformHashAlgorithm.Sha256, PlatformHashAlgorithm.Sha384, PlatformHashAlgorithm.Sha512 })
            {
                ok &= PlatformCrypto.EcdsaP256Verify(ecPub, message, PlatformCrypto.EcdsaP256Sign(bare, message, hash), hash);
            }

            foreach (var format in new[] { PlatformEcdsaSignatureFormat.Ieee, PlatformEcdsaSignatureFormat.Der })
            {
                var a = PlatformCrypto.EcdsaP256Sign(ecPriv, message, format: format);
                var b = PlatformCrypto.EcdsaP256Sign(ecPriv, message, format: format);
                ok &= PlatformCrypto.EcdsaP256Verify(ecPub, message, a, format: format) && PlatformCrypto.EcdsaP256Verify(ecPub, message, b, format: format)
                    && !a.AsSpan().SequenceEqual(b) && (format != PlatformEcdsaSignatureFormat.Ieee || a.Length == 64);
            }

            var pub = SignatureVectors.RsaPublic;
            var priv = SignatureVectors.RsaPrivate;
            ok &= PlatformCrypto.RsaSign(priv, message).AsSpan().SequenceEqual(SignatureVectors.RsaPkcs1Signature)
                && PlatformCrypto.RsaVerify(pub, message, SignatureVectors.RsaPkcs1Signature)
                && PlatformCrypto.RsaVerify(pub, message, SignatureVectors.RsaPssSignature, PlatformRsaPadding.Pss)
                && !PlatformCrypto.RsaVerify(pub, message, SignatureVectors.RsaPkcs1Signature, PlatformRsaPadding.Pss)
                && !PlatformCrypto.RsaVerify(pub, "other"u8, SignatureVectors.RsaPkcs1Signature)
                && !PlatformCrypto.RsaVerify(pub, message, SignatureVectors.RsaPkcs1Signature.AsSpan(0, 100));
            var p1 = PlatformCrypto.RsaSign(priv, message, PlatformRsaPadding.Pss);
            var p2 = PlatformCrypto.RsaSign(priv, message, PlatformRsaPadding.Pss);
            ok &= p1.Length == 256 && !p1.AsSpan().SequenceEqual(p2) && PlatformCrypto.RsaVerify(pub, message, p1, PlatformRsaPadding.Pss)
                && PlatformCrypto.RsaVerify(pub, message, p2, PlatformRsaPadding.Pss);
            foreach (var hash in new[] { PlatformHashAlgorithm.Sha384, PlatformHashAlgorithm.Sha512 })
            {
                foreach (var padding in new[] { PlatformRsaPadding.Pkcs1, PlatformRsaPadding.Pss })
                {
                    ok &= PlatformCrypto.RsaVerify(pub, message, PlatformCrypto.RsaSign(priv, message, padding, hash), padding, hash);
                }
            }

            var refused = 0;
            try
            {
                PlatformCrypto.RsaVerify([1, 2, 3], message, SignatureVectors.RsaPkcs1Signature);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                refused++;
            }

            try
            {
                PlatformCrypto.EcdsaP256Sign([1, 2, 3], message);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                refused++;
            }

            return (ok && refused == 2, "ecdsa p-256 rfc 6979 + ieee/der round trips, key without public point signs, rsa pkcs1 equals openssl, pss verifies openssl + round trips, sha384/512, bad keys refused=" + refused);
        });

        using var client = new HttpClient(PlatformHttp.CreateHandler());
        await CheckAsync("get", async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Echo + "/get?x=1");
            request.Headers.Add("X-Probe", "echo-check");
            request.Headers.UserAgent.ParseAdd("oneplatform-probe/1");
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode == HttpStatusCode.OK && text.Contains("\"X-Probe\": \"echo-check\"") && text.Contains("oneplatform-probe/1"),
                $"{(int)response.StatusCode} {response.Content.Headers.ContentType} {text.Length} chars, echoed header present={text.Contains("echo-check")}");
        });
        await CheckAsync("post", async () =>
        {
            using var content = new StringContent("{\"hello\":\"\u00e9 world\"}", Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(Echo + "/post", content);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode == HttpStatusCode.OK && text.Contains("application/json") && text.Contains("hello"), $"{(int)response.StatusCode} {text.Length} chars");
        });
        await CheckAsync("post-streamed", async () =>
        {
            // A body of unknown length is sent chunked.
            var size = 400 * 1024; // the echo server refuses much more
            using var content = new StreamContent(new PatternStream(size));
            content.Headers.ContentType = new("application/octet-stream");
            using var response = await client.PostAsync(Echo + "/post", content);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode == HttpStatusCode.OK && text.Length > size, $"{(int)response.StatusCode}, sent {size} bytes, echo {text.Length} chars");
        });
        await CheckAsync("redirect", async () =>
        {
            using var response = await client.GetAsync(Echo + "/redirect-to?url=" + Uri.EscapeDataString(Echo + "/get?via=redirect") + "&status=302");
            return (response.StatusCode == HttpStatusCode.OK && (await response.Content.ReadAsStringAsync()).Contains("via"), $"followed to {(int)response.StatusCode}");
        });
        await CheckAsync("redirect-manual", async () =>
        {
            using var manual = new HttpClient(PlatformHttp.CreateHandler(new PlatformHttpOptions { AllowAutoRedirect = false }));
            using var response = await manual.GetAsync(Echo + "/redirect-to?url=" + Uri.EscapeDataString(Echo + "/get") + "&status=302");
            return (response.StatusCode == HttpStatusCode.Found && response.Headers.Location is not null, $"{(int)response.StatusCode} Location={response.Headers.Location}");
        });
        await CheckAsync("status-404", async () =>
        {
            using var response = await client.GetAsync(Echo + "/status/404");
            return (response.StatusCode == HttpStatusCode.NotFound, $"{(int)response.StatusCode}");
        });
        await CheckAsync("bad-certificate", async () =>
        {
            try
            {
                using var response = await client.GetAsync("https://expired.badssl.com/");
                return (false, "an expired certificate was accepted: " + (int)response.StatusCode);
            }
            catch (HttpRequestException e)
            {
                return (true, "refused: " + e.Message);
            }
        });
        await CheckAsync("download", async () =>
        {
            const long Size = 64L * 1024 * 1024;
            var clock = Stopwatch.StartNew();
            using var response = await client.GetAsync(Big + Size, HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            using var hash = PlatformCrypto.CreateHash(PlatformHashAlgorithm.Sha256);
            var buffer = new byte[128 * 1024];
            long total = 0;
            int n;
            while ((n = await body.ReadAsync(buffer)) > 0)
            {
                hash.Append(buffer.AsSpan(0, n));
                total += n;
            }

            return (response.StatusCode == HttpStatusCode.OK && total == Size, $"{total} bytes in {clock.Elapsed.TotalSeconds:F1} s ({total / 1048576.0 / clock.Elapsed.TotalSeconds:F1} MiB/s), sha256 {Hex(hash.Finish())[..16]}");
        });
        await CheckAsync("cancel-before-response", async () =>
        {
            var clock = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                using var response = await client.GetAsync(Echo + "/delay/10", cts.Token);
                return (false, "completed after " + clock.Elapsed.TotalSeconds.ToString("F1") + " s");
            }
            catch (OperationCanceledException)
            {
                return (clock.Elapsed.TotalSeconds < 5, $"cancelled after {clock.Elapsed.TotalSeconds:F1} s (the answer takes 10)");
            }
        });
        await CheckAsync("cancel-mid-download", async () =>
        {
            var clock = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource();
            using var response = await client.GetAsync(Big + 90_000_000, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await using var body = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[64 * 1024];
            long total = 0;
            try
            {
                while (true)
                {
                    var n = await body.ReadAsync(buffer, cts.Token);
                    if (n == 0)
                    {
                        return (false, $"the 90 MB download finished after {total} bytes, status {(int)response.StatusCode}");
                    }

                    total += n;
                    if (total > 2 * 1024 * 1024 && !cts.IsCancellationRequested)
                    {
                        cts.Cancel();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return (true, $"cancelled after {total} bytes, {clock.Elapsed.TotalSeconds:F1} s");
            }
        });
        await CheckAsync("client-timeout", async () =>
        {
            using var slow = new HttpClient(PlatformHttp.CreateHandler()) { Timeout = TimeSpan.FromSeconds(2) };
            var clock = Stopwatch.StartNew();
            try
            {
                using var response = await slow.GetAsync(Echo + "/delay/10");
                return (false, "completed");
            }
            catch (TaskCanceledException)
            {
                return (clock.Elapsed.TotalSeconds < 6, $"timed out after {clock.Elapsed.TotalSeconds:F1} s");
            }
        });
        Console.WriteLine("probe: net done");
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static void Check(string name, Func<(bool Ok, string Detail)> run)
    {
        try
        {
            var (ok, detail) = run();
            Console.WriteLine($"probe: net {name} {(ok ? "ok" : "FAILED")} {detail}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"probe: net {name} FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private static async Task CheckAsync(string name, Func<Task<(bool Ok, string Detail)>> run)
    {
        try
        {
            var (ok, detail) = await run();
            Console.WriteLine($"probe: net {name} {(ok ? "ok" : "FAILED")} {detail}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"probe: net {name} FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    // A readable stream of a given length with no Length of its own, so the request body's size is unknown.
    private sealed class PatternStream(int size) : Stream
    {
        private int _sent;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, size - _sent);
            Array.Fill(buffer, (byte)'z', offset, n);
            _sent += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
