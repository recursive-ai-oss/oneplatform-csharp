package dev.oneplatform;

import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicInteger;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/**
 * Secure random bytes and hashes from the platform's providers ({@code SecureRandom}, {@code MessageDigest}, {@code Mac}), for the
 * managed side, whose own implementations need a native library an Android app does not have. A hash is a numbered object: create it,
 * append in pieces, finish (which frees it) or discard.
 */
final class OnePlatformCrypto {
    private static final SecureRandom RANDOM = new SecureRandom();
    private final ConcurrentHashMap<Integer, Object> hashes = new ConcurrentHashMap<Integer, Object>();
    private final AtomicInteger next = new AtomicInteger();

    /** {@code count} bytes from the system's secure random generator. */
    byte[] random(int count) {
        byte[] bytes = new byte[Math.max(0, count)];
        RANDOM.nextBytes(bytes);
        return bytes;
    }

    /**
     * A new hash object. {@code algorithm} is SHA-1, SHA-256, SHA-384 or SHA-512; with a non-null {@code key} it is an HMAC of that hash.
     * Returns its number (above 0), or 0 when the system has no such algorithm.
     */
    int create(String algorithm, byte[] key) {
        try {
            Object h;
            if (key == null) {
                h = MessageDigest.getInstance(algorithm);
            } else {
                Mac mac = Mac.getInstance("Hmac" + algorithm.replace("-", ""));
                // An HMAC key is padded with zero bytes to the block size, so no key is the same as one zero byte; the key classes refuse an empty array.
                mac.init(new SecretKeySpec(key.length == 0 ? new byte[1] : key, "RAW"));
                h = mac;
            }
            int id = next.incrementAndGet() & 0x7FFFFFFF;
            if (id == 0) {
                id = next.incrementAndGet() & 0x7FFFFFFF;
            }
            hashes.put(id, h);
            return id;
        } catch (Exception e) {
            return 0;
        }
    }

    boolean append(int id, byte[] data) {
        Object h = hashes.get(id);
        if (h instanceof MessageDigest) {
            ((MessageDigest) h).update(data);
            return true;
        }
        if (h instanceof Mac) {
            ((Mac) h).update(data);
            return true;
        }
        return false;
    }

    /** The result; the object is freed. Null for an unknown number. */
    byte[] finish(int id) {
        Object h = hashes.remove(id);
        if (h instanceof MessageDigest) {
            return ((MessageDigest) h).digest();
        }
        if (h instanceof Mac) {
            return ((Mac) h).doFinal();
        }
        return null;
    }

    void discard(int id) {
        hashes.remove(id);
    }
}
