# Network and cryptography

An Android app built as NativeAOT for `linux-bionic` runs the Linux build of the .NET libraries, whose TLS, hashing and random numbers bind to OpenSSL at their first use. An Android app has no OpenSSL, so `HttpClient` over https, `SHA256`, `HMACSHA256`, `Aes` and `RandomNumberGenerator` end the process. (Plain `http:` through `HttpClient`, `Guid.NewGuid` and `CryptographicOperations.FixedTimeEquals` work.) The runtime's Android crypto library cannot stand in: it belongs to the managed libraries built for the Android runtime, which a `linux-bionic` app does not use, and the Linux libraries do not call it.

So OnePlatform gives code that must run on Android its own entry points, served by the system's providers through the package's activity class. They work the same on every other system, where they are thin wrappers over the runtime's types. **App code that can run on Android uses these instead of `HttpClient`'s default handler, `SHA*`, `HMAC*` and `RandomNumberGenerator`.**

## https

```csharp
using OnePlatform.Network;

using var client = new HttpClient(PlatformHttp.CreateHandler());
using var response = await client.GetAsync("https://example.com/");
```

`PlatformHttp.IsAvailable` is true off Android, and on Android when the app runs on the package's `OnePlatformActivity` (the build that has the `opHttp*` methods). `CreateHandler(PlatformHttpOptions?)` throws `MobileCapabilityException` otherwise. The options are `AllowAutoRedirect` (default true), `MaxAutomaticRedirections` (10) and `Timeout` (100 s: the longest a connection may take to open, and the longest the response may stay silent).

On Android each request is a `HttpURLConnection`, so the system's certificate store, network security configuration and proxy apply, and a bad certificate fails the request with `HttpRequestException`. What the handler does:

- Request headers and the body go through; the length of a `HttpContent` that knows it is sent as such, otherwise the body is sent chunked. It is written in 64 KiB pieces while `CopyToAsync` runs, never held whole.
- The response head arrives with the first read of the answer; the body is a stream read in up to 256 KiB pieces, so `HttpCompletionOption.ResponseHeadersRead` streams a large download in constant memory.
- Redirects (301, 302, 303, 307, 308) are followed in the handler: 301 and 302 turn a POST into a GET, 303 turns anything but HEAD into a GET, 307 and 308 send the method and body again, `Authorization` and `Cookie` do not go to another host, and https never redirects to http. Past the limit the last redirect answer is returned, as the runtime's handler does.
- Cancelling the token, `HttpClient.Timeout`, or disposing the response disconnects the request, which also ends a call blocked on the network.
- Differences from `SocketsHttpHandler`: the system decodes gzip itself and then drops `Content-Encoding` and `Content-Length`; methods `HttpURLConnection` refuses (such as `PATCH` on some Android versions) fail with `HttpRequestException`; GET and HEAD cannot carry a body; the reported version is HTTP/1.1; there is no cookie jar; `Host`, `Connection`, `Content-Length` and `Transfer-Encoding` are set by the system; a header name or value with a line break is refused.
- The app needs the `INTERNET` permission in its manifest. Cleartext `http:` also depends on the app's network security configuration from API 28.

## Random bytes and hashes

```csharp
using OnePlatform.Security;

var key = PlatformCrypto.GetBytes(32);                                   // SecureRandom
var digest = PlatformCrypto.Hash(PlatformHashAlgorithm.Sha256, data);    // MessageDigest
var tag = PlatformCrypto.Hmac(PlatformHashAlgorithm.Sha256, key, data);  // Mac, any key length
using var h = PlatformCrypto.CreateHash(PlatformHashAlgorithm.Sha512);   // data in pieces
h.Append(piece1); h.Append(piece2);
var all = h.Finish();
```

```csharp
var sealedBytes = PlatformCrypto.AesEncrypt(PlatformAesMode.Cbc, PlatformAesPadding.Pkcs7, key, iv, data);   // key 16 or 32 bytes, iv 16 bytes
var plain = PlatformCrypto.AesDecrypt(PlatformAesMode.Cbc, PlatformAesPadding.Pkcs7, key, iv, sealedBytes);
```

AES takes the whole message in one call, in CBC (IV of 16 bytes) or ECB (no IV), with no padding (data a multiple of 16 bytes) or PKCS#7. A wrong key or damaged data under PKCS#7 throws `CryptographicException`.

`Fill(Span<byte>)`, `GetBytes`, `Hash`, `Hmac`, `CreateHash` and `CreateHmac` may be called from any thread; a `PlatformHash` is for one thread at a time. SHA-1 is there for formats that need it. GCM, RSA, ECDSA and certificates are not covered: an app that needs them on Android calls the system's providers through its own activity.

Each call crosses into Java, so hash large data with a few big `Append` calls (up to 256 KiB each) rather than many tiny ones.

## Threading

The calls block the calling thread for the length of the Java call (the handler runs them on pool threads). A thread other than the app thread attaches to the Java VM for each call and detaches after it.

## Checking it

`tests/OnePlatform.MobileProbe` with `--network` (launch extra `oneplatform.args`) runs random bytes, the FIPS 180-4 and RFC 4231 vectors, https GET and POST, a chunked upload, redirects, a bad certificate, a 64 MiB streamed download and cancellation against public test servers, and prints one `probe: net` line for each. The same vectors run on every desktop in `OnePlatform.Tests`.
