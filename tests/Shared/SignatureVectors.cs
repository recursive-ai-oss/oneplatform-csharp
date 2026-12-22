using System.Text;

namespace OnePlatform.Tests;

/// <summary>
/// Signature test vectors shared by the desktop tests and the phone probe, which has no runtime crypto to build keys with. The RSA key and
/// its PKCS#1 and PSS signatures of <see cref="Message"/> were made with OpenSSL's command line. The P-256 numbers are RFC 6979 appendix A.2.5.
/// </summary>
internal static class SignatureVectors
{
    internal static readonly byte[] Message = Encoding.ASCII.GetBytes("oneplatform signature vector");

    internal static readonly byte[] RsaPrivate = Convert.FromBase64String(
        "MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQDN/bO1L7Jf2CSwUnuv2EAFHivQ8fw6a4sSIW1D6zEYIgVsWg8e"
        + "k8AUem1iJXOdjVuGb8uj9u4AAdxPbLEwqwLIvDzUbGhELxoMHhfSK93FPo8+GkzbvQSGJhDMUTAu/47Mt3cf8n0jGBmcrk6Puqoa"
        + "ZOoXxR4eJiMrYAANy1M+r113mntrwFNvAqoxZA63S40q6sGefZ4i4C9U6tgjibfHZt8y8qVi5Im9hhSf8XPScBWJRf1cD8rlaPvM"
        + "7YMnoT8hHpUWypy+dYwsykKWZan/GWDYHDs1k5ZBalJL0yMpQj2qqHnWIPAaGU2zxQHTpIGbRrFYIa/GvLnpuj02n5eFAgMBAAEC"
        + "ggEADncnuMxP7CufTfOI5I0c188p2As6QXb+ZehLhka8pJt1AoojgCvzg+yiBE+pehGscPkmVY4YYg8/Y6N4IPkNYb/YTLmNK+ab"
        + "32h4l0WF1h1hzURnC9JPAEWpjdOQvOgs5MLofmmWsJF3cPmLokvDOMXH66HnzsmyVBAyiMVzw9XICKePoxkXpN4ee5yYbBOJ9LLi"
        + "6f9RiRjVDATxQmFjDTzMqqneGFaZJiyHIP8zY3WMx/g0Rmu3qYJAugw9ou6j1huaH43BFUtaK92ZhlhNJniprmvRKnHkikrw/FIf"
        + "/UU7nVxOjJA/AuuHtSkCcODLaFWCHUtUO3Q9anSDHwCDAQKBgQDr4Bg/bGZ5TR+tXNF9lW69YfI3e/8AxvEdBMxaH5K2ChH7Z324"
        + "TQZWXJBWLU4lFk1SbwQeiij3U2tP1L+sv+81walFxlpQiu8vItjJnU7hteeKiuBzaxcye5TIg43LD+nl2Xdw4BnaqM95/4Yg9w/P"
        + "eb/Yrs5SWAkJNHR+z7ErAQKBgQDfkOJS/VJihuovelu/I3M0tAz9SO6yeTbADUlLSA475wfh5EN5nEZjD+Bvx2DM5bgIQdlkofsu"
        + "OfSJQbQCMznJzr1KIea6wNDcb4qET0aQgbhUbTfMZKzP5bxvlQ/bfbGu4QHevClJ+JgDwONiMikhCj0MfLCTuHZQuvM/aNRAhQKB"
        + "gQCdyB6QNnPpynRZJFCiIBaeqmk7Qj+XBnz9O1tzIdGi4eObd2P6p9OIa4zFiLLQTjXU4ZwwzZyPrQaItTiuVwmtvOj9WqzJWdab"
        + "gkTfwNGmXGcRHsr7ifRPealR4+YyomeEsE6ce9vvj6KR6iKP5JR35eo2CODM5kTNGoCe31GVAQKBgFmY/itWXOMhwM8gUY6rzWsM"
        + "0bvcs9URITEc4gfqq9G0CIOucKBXUho3bbI+jHvxgKzGfzKGfF0NWwR7MYJEN1+6nEAOkCK+TbZaeYAHKXeWlWI4l0kx+9Qh9UAe"
        + "1EkZ+dDlWlOCw2Vi3MF8V2SuR693I/pSKo45OimmkwARqiblAoGAbWfjoQQgYtEnfv3+4A8ao91wqBv4pCL95h1BHGg5vrAFXXvF"
        + "AfMQDiQEah/LoRH+Pz8Wl4ncfEzi9UGWvNlLm6KsRhR/2qaXRkuKuGfQ5jbNwsuwRzRV1yS6qpttZfaGpcEvcTMyZn0pOBmcVg0H"
        + "V3BondoZq4E4NqJW37MxOy8=");

    internal static readonly byte[] RsaPublic = Convert.FromBase64String(
        "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAzf2ztS+yX9gksFJ7r9hABR4r0PH8OmuLEiFtQ+sxGCIFbFoPHpPAFHpt"
        + "YiVznY1bhm/Lo/buAAHcT2yxMKsCyLw81GxoRC8aDB4X0ivdxT6PPhpM270EhiYQzFEwLv+OzLd3H/J9IxgZnK5Oj7qqGmTqF8Ue"
        + "HiYjK2AADctTPq9dd5p7a8BTbwKqMWQOt0uNKurBnn2eIuAvVOrYI4m3x2bfMvKlYuSJvYYUn/Fz0nAViUX9XA/K5Wj7zO2DJ6E/"
        + "IR6VFsqcvnWMLMpClmWp/xlg2Bw7NZOWQWpSS9MjKUI9qqh51iDwGhlNs8UB06SBm0axWCGvxry56bo9Np+XhQIDAQAB");

    internal static readonly byte[] RsaPkcs1Signature = Convert.FromBase64String(
        "CelUQts6fKztcw3o/wU0ykCGtGZRSGb2ybQStpFwuZJymMc32nk9XYjqRft3vUTBBkGIkOw+49kK87fkGZ/8jMfPUMB5buwjajmO"
        + "KDi4lmSUshAkNPMwjuF0i2n4Dj+8EHlI60nzWBH4wyOhK84lsExKrjnLj8yvvuawi7Hqrvn3KpUiP3+TeBTe+07QrplAzfZBFlYw"
        + "+pEBTuCqhGwgMr4AKmlhwMHr7JoTglIjPQtbEP2LVHEh847PjBlNVfcvAdgKuGToJWIAGyCa/X0Qlyzy2oMogDIh3Wbw24F9sdSz"
        + "5D+IhVDJOx9ykLCnIe+kS0SFxxjlMtEaHh4+L0oR4w==");

    internal static readonly byte[] RsaPssSignature = Convert.FromBase64String(
        "oI0gMNsLrtUY4ON3LxyPpeaWX9L1Sx2X4213M770TOPsWnep4r9PKUOjT/TDVWI1GAd+ihsbtyCZVnwq+u7kEmfbC++pO3ogswfk"
        + "FDzSjby3xI+KFjkQzSQAyXJ2PZ7z0G5V6EiLKReHlLqNJ6XrBK/2+5VXA0Uz1jZnh6fpbQy4/JjkvNSqfXid8+YBZaua+T8+XR3r"
        + "rTy9wla7W3qtDAQYUn778DQuiIsEaru0zoUUnFeo4s9HTHFpKKs09vfrCuuD6ZqFRyAc8eH0V+QwmD9S85DLET/O7jvPGZKAnl2f"
        + "KtICiaSgMXl70KCV7vceYqLfLbRoBjbPE4yCUrIAYQ==");

    // RFC 6979 appendix A.2.5: P-256, SHA-256, message "sample". The private key d and the public point (x, y), and the signature (r, s).
    internal const string D = "C9AFA9D845BA75166B5C215767B1D6934E50C3DB36E89B127B8A622B120F6721";
    internal const string X = "60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6";
    internal const string Y = "7903FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299";
    internal const string R = "EFD48B2AACB6A8FD1140DD9CD45E81D69D2C877B56AAF991C34D0EA84EAF3716";
    internal const string S = "F7CB1C942D657C41D436C7A1B6E29F65F3E900DBB9AFF4064DC4AB2F843ACDA8";

    /// <summary>The RFC 6979 key as SubjectPublicKeyInfo DER.</summary>
    internal static byte[] EcPublic() =>
        [.. Convert.FromHexString("3059301306072A8648CE3D020106082A8648CE3D030107034200"), 0x04, .. Convert.FromHexString(X), .. Convert.FromHexString(Y)];

    /// <summary>The same key as PKCS#8 DER without the public point, which RFC 5915 makes optional.</summary>
    internal static byte[] EcPrivateWithoutPublic() =>
        Convert.FromHexString("3041020100301306072A8648CE3D020106082A8648CE3D030107042730250201010420C9AFA9D845BA75166B5C215767B1D6934E50C3DB36E89B127B8A622B120F6721");

    /// <summary>The RFC 6979 key as PKCS#8 DER with its public point (RFC 5915 inside RFC 5958).</summary>
    internal static byte[] EcPrivate() =>
        [.. Convert.FromHexString("308187020100301306072A8648CE3D020106082A8648CE3D030107046D306B0201010420"), .. Convert.FromHexString(D),
         .. Convert.FromHexString("A144034200"), 0x04, .. Convert.FromHexString(X), .. Convert.FromHexString(Y)];
}
