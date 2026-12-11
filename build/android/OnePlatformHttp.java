package dev.oneplatform;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Secure HTTP for the managed side, over {@code HttpURLConnection} (developer.android.com, java.net), so the system's certificate store,
 * network security configuration and proxy settings apply. A request is a numbered call: open it, write the body in pieces, ask for the
 * response, read the response body in pieces, close it. Every method blocks and may run on any thread; {@link #close} from another thread
 * ends a blocked call (the blocked one then fails). Redirects are left to the caller, so it can apply its own rules for the method, the
 * body and credentials.
 */
final class OnePlatformHttp {
    private static final class Call {
        HttpURLConnection connection;
        OutputStream out;
        InputStream in;
        String error = "";
        long bodyLength;
    }

    private final ConcurrentHashMap<Integer, Call> calls = new ConcurrentHashMap<Integer, Call>();

    /**
     * Starts a request. {@code headers} is one {@code Name: value} per line. {@code bodyLength} is -2 for no body, -1 for a body of unknown
     * length (sent chunked) and otherwise the exact byte count. Returns an empty string or {@code !} and a reason.
     */
    String open(int id, String method, String url, String headers, int timeoutMs, long bodyLength) {
        try {
            URL u = new URL(url);
            String scheme = u.getProtocol();
            if (!"https".equals(scheme) && !"http".equals(scheme)) {
                return "!only http and https addresses are supported";
            }
            HttpURLConnection c = (HttpURLConnection) u.openConnection();
            Call call = new Call();
            call.connection = c;
            call.bodyLength = bodyLength;
            calls.put(id, call);
            c.setInstanceFollowRedirects(false);
            c.setConnectTimeout(timeoutMs);
            c.setReadTimeout(timeoutMs);
            c.setRequestMethod(method);
            c.setUseCaches(false);
            if (headers.length() > 0) {
                for (String line : headers.split("\n")) {
                    int colon = line.indexOf(':');
                    if (colon > 0) {
                        c.addRequestProperty(line.substring(0, colon).trim(), line.substring(colon + 1).trim());
                    }
                }
            }
            if (bodyLength >= -1) {
                c.setDoOutput(true);
                if (bodyLength >= 0) {
                    c.setFixedLengthStreamingMode(bodyLength);
                } else {
                    c.setChunkedStreamingMode(0);
                }
                call.out = c.getOutputStream();
            }
            return "";
        } catch (Exception e) {
            return "!" + describe(e);
        }
    }

    /** Appends bytes to the request body. */
    String write(int id, byte[] data) {
        Call call = calls.get(id);
        if (call == null || call.out == null) {
            return "!no such request body";
        }
        try {
            call.out.write(data);
            return "";
        } catch (Exception e) {
            return "!" + describe(e);
        }
    }

    /**
     * Ends the body, waits for the response head and returns it: the status code, then one {@code Name: value} line per header value.
     * Or {@code !} and a reason.
     */
    String response(int id) {
        Call call = calls.get(id);
        if (call == null) {
            return "!no such request";
        }
        try {
            if (call.out != null) {
                call.out.close();
                call.out = null;
            }
            HttpURLConnection c = call.connection;
            int code = c.getResponseCode();
            StringBuilder head = new StringBuilder();
            head.append(code);
            for (Map.Entry<String, List<String>> entry : c.getHeaderFields().entrySet()) {
                if (entry.getKey() == null) {
                    continue;
                }
                for (String v : entry.getValue()) {
                    head.append('\n').append(entry.getKey()).append(": ").append(v);
                }
            }
            try {
                call.in = code >= 400 ? c.getErrorStream() : c.getInputStream();
            } catch (IOException e) {
                call.in = c.getErrorStream();
            }
            return head.toString();
        } catch (Exception e) {
            return "!" + describe(e);
        }
    }

    /**
     * Reads up to {@code max} bytes of the response body. An empty array is the end of the body; null is a failure, whose reason
     * {@link #error} returns.
     */
    byte[] read(int id, int max) {
        Call call = calls.get(id);
        if (call == null) {
            return fail(call, "no such request");
        }
        if (call.in == null) {
            return new byte[0];
        }
        try {
            byte[] buffer = new byte[Math.max(1, Math.min(max, 1 << 20))];
            int n = call.in.read(buffer, 0, buffer.length);
            if (n < 0) {
                return new byte[0];
            }
            if (n == buffer.length) {
                return buffer;
            }
            byte[] cut = new byte[n];
            System.arraycopy(buffer, 0, cut, 0, n);
            return cut;
        } catch (Exception e) {
            return fail(call, describe(e));
        }
    }

    /** The reason the last {@link #read} failed. */
    String error(int id) {
        Call call = calls.get(id);
        return call == null ? "closed" : call.error;
    }

    /** Ends the request and frees it, from any thread; a call blocked on it fails. */
    void close(int id) {
        Call call = calls.remove(id);
        if (call != null && call.connection != null) {
            try {
                call.connection.disconnect();
            } catch (RuntimeException e) {
                // Nothing left to release.
            }
        }
    }

    private static byte[] fail(Call call, String reason) {
        if (call != null) {
            call.error = reason;
        }
        return null;
    }

    private static String describe(Exception e) {
        String m = e.getMessage();
        return e.getClass().getSimpleName() + (m == null ? "" : ": " + m);
    }
}
