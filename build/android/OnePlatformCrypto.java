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

    /**
     * AES in one call. {@code mode} is "CBC" or "ECB", {@code padding} "NoPadding" or "PKCS5Padding" (the same as PKCS#7 for AES's
     * 16-byte block). Returns the result, or null when the system refuses it (bad key, IV or length, or bad padding on decrypt).
     */
    byte[] aes(boolean encrypt, String mode, String padding, byte[] key, byte[] iv, byte[] data) {
        try {
            javax.crypto.Cipher cipher = javax.crypto.Cipher.getInstance("AES/" + mode + "/" + padding);
            SecretKeySpec spec = new SecretKeySpec(key, "AES");
            int op = encrypt ? javax.crypto.Cipher.ENCRYPT_MODE : javax.crypto.Cipher.DECRYPT_MODE;
            if ("ECB".equals(mode)) {
                cipher.init(op, spec);
            } else {
                cipher.init(op, spec, new javax.crypto.spec.IvParameterSpec(iv));
            }
            return cipher.doFinal(data);
        } catch (Exception e) {
            return null;
        }
    }

    /**
     * A signature in one call through {@code java.security.Signature}. {@code scheme} is "ECDSA" (DER output), "PKCS1" (RSASSA-PKCS1-v1_5) or
     * "PSS" (RSASSA-PSS with MGF1 of the same hash and a salt as long as the digest); {@code hash} is a MessageDigest name such as "SHA-256".
     * {@code key} is PKCS#8 to sign and SubjectPublicKeyInfo to verify. Signing returns the signature; verifying returns one byte,
     * 1 for a good signature and 0 for a bad one. Null when the system refuses the key, scheme or hash.
     */
    byte[] signature(boolean sign, String keyAlgorithm, String scheme, String hash, byte[] key, byte[] data, byte[] signature) {
        try {
            java.security.KeyFactory factory = java.security.KeyFactory.getInstance(keyAlgorithm);
            java.security.Signature engine;
            java.security.spec.AlgorithmParameterSpec pss = null;
            String digest = hash.replace("-", "");
            if ("ECDSA".equals(scheme)) {
                engine = java.security.Signature.getInstance(digest + "withECDSA");
            } else if ("PKCS1".equals(scheme)) {
                engine = java.security.Signature.getInstance(digest + "withRSA");
            } else if ("PSS".equals(scheme)) {
                java.security.Signature found;
                try {
                    found = java.security.Signature.getInstance("RSASSA-PSS");
                    int salt = MessageDigest.getInstance(hash).getDigestLength();
                    pss = new java.security.spec.PSSParameterSpec(hash, "MGF1", new java.security.spec.MGF1ParameterSpec(hash), salt, 1);
                } catch (java.security.NoSuchAlgorithmException e) {
                    // Android's own provider names the scheme by hash instead: MGF1 over the same hash, salt as long as the digest.
                    found = java.security.Signature.getInstance(digest + "withRSA/PSS");
                    pss = null;
                }
                engine = found;
            } else {
                return null;
            }
            if (sign) {
                engine.initSign(factory.generatePrivate(new java.security.spec.PKCS8EncodedKeySpec(key)));
            } else {
                engine.initVerify(factory.generatePublic(new java.security.spec.X509EncodedKeySpec(key)));
            }
            if (pss != null) {
                engine.setParameter(pss);
            }
            engine.update(data);
            if (sign) {
                return engine.sign();
            }
            boolean ok;
            try {
                ok = engine.verify(signature);
            } catch (java.security.SignatureException e) {
                ok = false; // a damaged encoding is a bad signature, not a bad key
            }
            return new byte[] { (byte) (ok ? 1 : 0) };
        } catch (Exception e) {
            android.util.Log.w("oneplatform", "signature " + scheme + " " + keyAlgorithm + " " + hash + ": " + e);
            return null;
        }
    }

    void discard(int id) {
        hashes.remove(id);
    }
}
