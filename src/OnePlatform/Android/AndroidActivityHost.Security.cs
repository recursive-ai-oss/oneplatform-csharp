using System.Threading;

namespace OnePlatform;

// The activity's secure HTTP, random and hash hooks (OnePlatformHttp and OnePlatformCrypto in the activity's dex). Every call is blocking and
// may be made from any thread: a thread other than the app thread attaches to the Java VM for the length of the call.
public sealed unsafe partial class AndroidActivityHost
{
    private nint _httpOpenMethod, _httpWriteMethod, _httpResponseMethod, _httpReadMethod, _httpErrorMethod, _httpCloseMethod;
    private nint _randomMethod, _hashCreateMethod, _hashAppendMethod, _hashFinishMethod, _hashDiscardMethod, _aesMethod, _signatureMethod;

    // Optional like secret storage: an activity built before these hooks lacks them and HasHttp / HasCrypto say so.
    private void BindSecurityHooks(nint cls)
    {
        _httpOpenMethod = _mainJni.GetMethodId(cls, "opHttpOpen", "(ILjava/lang/String;Ljava/lang/String;Ljava/lang/String;IJ)Ljava/lang/String;");
        _httpWriteMethod = _mainJni.GetMethodId(cls, "opHttpWrite", "(I[B)Ljava/lang/String;");
        _httpResponseMethod = _mainJni.GetMethodId(cls, "opHttpResponse", "(I)Ljava/lang/String;");
        _httpReadMethod = _mainJni.GetMethodId(cls, "opHttpRead", "(II)[B");
        _httpErrorMethod = _mainJni.GetMethodId(cls, "opHttpError", "(I)Ljava/lang/String;");
        _httpCloseMethod = _mainJni.GetMethodId(cls, "opHttpClose", "(I)V");
        _randomMethod = _mainJni.GetMethodId(cls, "opRandom", "(I)[B");
        _hashCreateMethod = _mainJni.GetMethodId(cls, "opHashCreate", "(Ljava/lang/String;[B)I");
        _hashAppendMethod = _mainJni.GetMethodId(cls, "opHashAppend", "(I[B)Z");
        _hashFinishMethod = _mainJni.GetMethodId(cls, "opHashFinish", "(I)[B");
        _hashDiscardMethod = _mainJni.GetMethodId(cls, "opHashDiscard", "(I)V");
        _aesMethod = _mainJni.GetMethodId(cls, "opAes", "(ZLjava/lang/String;Ljava/lang/String;[B[B[B)[B");
        _signatureMethod = _mainJni.GetMethodId(cls, "opSignature", "(ZLjava/lang/String;Ljava/lang/String;Ljava/lang/String;[B[B[B)[B");
    }

    /// <summary>True when the activity has the secure HTTP hooks.</summary>
    internal bool HasHttp => HasActivityHooks && _httpOpenMethod != 0 && _httpWriteMethod != 0 && _httpResponseMethod != 0
        && _httpReadMethod != 0 && _httpErrorMethod != 0 && _httpCloseMethod != 0;

    /// <summary>True when the activity has the random and hash hooks.</summary>
    internal bool HasCrypto => HasActivityHooks && _randomMethod != 0 && _hashCreateMethod != 0 && _hashAppendMethod != 0
        && _hashFinishMethod != 0 && _hashDiscardMethod != 0;

    private static int s_nextHttpId;

    /// <summary>A number for a new request or hash object, unique in the process.</summary>
    internal static int NextHttpId() => Interlocked.Increment(ref s_nextHttpId) & 0x3FFFFFFF;

    // Runs body with a JNI environment for this thread, attaching and detaching around it when the thread is not the app thread.
    private T Java<T>(Func<AndroidJni, T> body, T onRefused)
    {
        var jni = GameJni is { } own && own.ThreadId == Environment.CurrentManagedThreadId ? own : AndroidJni.Attach(_activity->Vm);
        if (jni is null)
        {
            return onRefused;
        }

        var attached = !ReferenceEquals(jni, GameJni);
        try
        {
            return body(jni);
        }
        finally
        {
            if (attached)
            {
                jni.Detach();
            }
        }
    }

    private const string Refused = "!the Java VM refused to attach the thread";

    // Calls a method that takes (int, ...) and returns a string; the reply is "!" and a reason when the call itself failed.
    private string CallString(AndroidJni jni, nint method, params ReadOnlySpan<long> args)
    {
        var reply = jni.CallObject(_activity->Clazz, method, args);
        try
        {
            return reply == 0 ? "!the activity returned nothing" : jni.GetString(reply) ?? "!the activity returned nothing";
        }
        finally
        {
            jni.DeleteLocal(reply);
        }
    }

    /// <summary>Starts a request (see <c>OnePlatformHttp.open</c>). Returns an empty string or <c>!</c> and a reason.</summary>
    internal string HttpOpen(int id, string method, string url, string headers, int timeoutMs, long bodyLength) =>
        Java(jni =>
        {
            nint m = jni.NewString(method), u = jni.NewString(url), h = jni.NewString(headers);
            try
            {
                return CallString(jni, _httpOpenMethod, id, m, u, h, timeoutMs, bodyLength);
            }
            finally
            {
                jni.DeleteLocal(h);
                jni.DeleteLocal(u);
                jni.DeleteLocal(m);
            }
        }, Refused);

    /// <summary>Appends to the request body. Returns an empty string or <c>!</c> and a reason.</summary>
    internal string HttpWrite(int id, ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        return Java(jni =>
        {
            var array = jni.NewByteArray(copy);
            try
            {
                return array == 0 ? "!the Java VM could not allocate the buffer" : CallString(jni, _httpWriteMethod, id, array);
            }
            finally
            {
                jni.DeleteLocal(array);
            }
        }, Refused);
    }

    /// <summary>Ends the body and returns the response head: the status code and one <c>Name: value</c> line per header value, or <c>!</c> and a reason.</summary>
    internal string HttpResponse(int id) => Java(jni => CallString(jni, _httpResponseMethod, id), Refused);

    /// <summary>Reads up to <paramref name="max"/> bytes of the response body: empty at the end, null on failure (see <see cref="HttpError"/>).</summary>
    internal byte[]? HttpRead(int id, int max) =>
        Java(jni =>
        {
            var array = jni.CallObject(_activity->Clazz, _httpReadMethod, id, max);
            try
            {
                return array == 0 ? null : jni.GetByteArrayBounded(array, max);
            }
            finally
            {
                jni.DeleteLocal(array);
            }
        }, (byte[]?)null);

    /// <summary>Why the last read failed.</summary>
    internal string HttpError(int id) => Java(jni => CallString(jni, _httpErrorMethod, id), Refused);

    /// <summary>Ends a request and frees it; from any thread, and a call blocked on it fails.</summary>
    internal void HttpClose(int id) =>
        Java(jni =>
        {
            jni.CallVoid(_activity->Clazz, _httpCloseMethod, id);
            return 0;
        }, 0);

    /// <summary>Bytes from the system's secure random generator, or null when the hook is missing or the call failed.</summary>
    internal byte[]? RandomBytes(int count) =>
        Java(jni =>
        {
            var array = jni.CallObject(_activity->Clazz, _randomMethod, count);
            try
            {
                return array == 0 ? null : jni.GetByteArrayBounded(array, count);
            }
            finally
            {
                jni.DeleteLocal(array);
            }
        }, (byte[]?)null);

    /// <summary>Creates a hash (or, with a key, an HMAC) object by Java algorithm name; 0 when the system has none.</summary>
    internal int HashCreate(string algorithm, byte[]? key) =>
        Java(jni =>
        {
            var name = jni.NewString(algorithm);
            var k = key is null ? 0 : jni.NewByteArray(key);
            try
            {
                return jni.CallInt(_activity->Clazz, _hashCreateMethod, name, k);
            }
            finally
            {
                jni.DeleteLocal(k);
                jni.DeleteLocal(name);
            }
        }, 0);

    /// <summary>Feeds bytes to a hash object.</summary>
    internal bool HashAppend(int id, ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        return Java(jni =>
        {
            var array = jni.NewByteArray(copy);
            try
            {
                return array != 0 && jni.CallBool(_activity->Clazz, _hashAppendMethod, id, array);
            }
            finally
            {
                jni.DeleteLocal(array);
            }
        }, false);
    }

    /// <summary>The result of a hash object, which is freed; null for an unknown one.</summary>
    internal byte[]? HashFinish(int id) =>
        Java(jni =>
        {
            var array = jni.CallObject(_activity->Clazz, _hashFinishMethod, id);
            try
            {
                return array == 0 ? null : jni.GetByteArrayBounded(array, 1024);
            }
            finally
            {
                jni.DeleteLocal(array);
            }
        }, (byte[]?)null);

    /// <summary>Frees a hash object that will not be finished.</summary>
    internal void HashDiscard(int id) =>
        Java(jni =>
        {
            jni.CallVoid(_activity->Clazz, _hashDiscardMethod, id);
            return 0;
        }, 0);

    /// <summary>True when the activity has the AES hook (an activity built before it lacks it).</summary>
    internal bool HasAes => HasCrypto && _aesMethod != 0;

    /// <summary>AES in one call through <c>javax.crypto.Cipher</c>; null when the system refuses (bad key, IV, length or padding).</summary>
    internal byte[]? Aes(bool encrypt, string mode, string padding, byte[] key, byte[]? iv, byte[] data) =>
        Java(jni =>
        {
            nint m = jni.NewString(mode), p = jni.NewString(padding), k = jni.NewByteArray(key), v = iv is null ? 0 : jni.NewByteArray(iv), d = jni.NewByteArray(data);
            var result = jni.CallObject(_activity->Clazz, _aesMethod, encrypt ? 1 : 0, m, p, k, v, d);
            try
            {
                return result == 0 ? null : jni.GetByteArrayBounded(result, data.Length + 16);
            }
            finally
            {
                jni.DeleteLocal(result);
                jni.DeleteLocal(d);
                jni.DeleteLocal(v);
                jni.DeleteLocal(k);
                jni.DeleteLocal(p);
                jni.DeleteLocal(m);
            }
        }, (byte[]?)null);

    /// <summary>True when the activity has the signature hook (an activity built before it lacks it).</summary>
    internal bool HasSignature => HasCrypto && _signatureMethod != 0;

    /// <summary>
    /// Signs or verifies in one call through <c>java.security.Signature</c>. Signing returns the signature (DER for ECDSA); verifying returns
    /// one byte, 1 or 0. Null when the system refuses the key, scheme or hash.
    /// </summary>
    internal byte[]? Signature(bool sign, string keyAlgorithm, string scheme, string hash, byte[] key, byte[] data, byte[]? signature) =>
        Java(jni =>
        {
            nint ka = jni.NewString(keyAlgorithm), sc = jni.NewString(scheme), h = jni.NewString(hash);
            nint k = jni.NewByteArray(key), d = jni.NewByteArray(data), sg = signature is null ? 0 : jni.NewByteArray(signature);
            var result = jni.CallObject(_activity->Clazz, _signatureMethod, sign ? 1 : 0, ka, sc, h, k, d, sg);
            try
            {
                return result == 0 ? null : jni.GetByteArrayBounded(result, 16 * 1024);
            }
            finally
            {
                jni.DeleteLocal(result);
                jni.DeleteLocal(sg);
                jni.DeleteLocal(d);
                jni.DeleteLocal(k);
                jni.DeleteLocal(h);
                jni.DeleteLocal(sc);
                jni.DeleteLocal(ka);
            }
        }, (byte[]?)null);
}
