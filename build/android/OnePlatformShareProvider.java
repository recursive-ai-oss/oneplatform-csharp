package dev.oneplatform;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;
import java.io.File;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.io.InputStream;
import java.io.FileOutputStream;
import java.util.HashMap;
import java.util.Map;

/**
 * Serves the files the app is sharing, read only, from a folder in its cache. A share hands the receiving app a content URI and a read grant
 * for it; the receiver opens the URI here. Declare it in the manifest:
 * {@code <provider android:name="dev.oneplatform.OnePlatformShareProvider" android:authorities="${applicationId}.oneplatform.share"
 * android:exported="false" android:grantUriPermissions="true" />}. Each share gets its own numbered folder, and a new share removes the
 * folders of earlier ones.
 */
public final class OnePlatformShareProvider extends ContentProvider {
    private static final String DIR = "oneplatform-share";
    private static final Map<String, String> TYPES = new HashMap<String, String>();
    private static int next;

    /** The authority the manifest entry must use for this app. */
    public static String authority(Context context) {
        return context.getPackageName() + ".oneplatform.share";
    }

    /** Starts a share: removes the folders of earlier ones and returns a fresh one. */
    public static synchronized File begin(Context context) throws IOException {
        File root = new File(context.getCacheDir(), DIR);
        deleteTree(root);
        TYPES.clear();
        File folder = new File(root, Integer.toString(++next));
        if (!folder.mkdirs()) {
            throw new IOException("cannot make " + folder);
        }
        return folder;
    }

    /** Copies one file into the share's folder and returns its content URI. */
    public static synchronized Uri add(Context context, File folder, String name, String mime, File source) throws IOException {
        File target = new File(folder, name);
        InputStream in = new java.io.FileInputStream(source);
        try {
            FileOutputStream out = new FileOutputStream(target);
            try {
                byte[] buffer = new byte[64 * 1024];
                int n;
                while ((n = in.read(buffer)) > 0) {
                    out.write(buffer, 0, n);
                }
            } finally {
                out.close();
            }
        } finally {
            in.close();
        }
        String key = folder.getName() + "/" + name;
        TYPES.put(key, mime);
        return new Uri.Builder().scheme("content").authority(authority(context)).appendPath(folder.getName()).appendPath(name).build();
    }

    private static void deleteTree(File f) {
        File[] kids = f.listFiles();
        if (kids != null) {
            for (File k : kids) {
                deleteTree(k);
            }
        }
        f.delete();
    }

    // The path is "<share number>/<name>"; anything that leaves the share folder is refused.
    private File resolve(Uri uri) throws FileNotFoundException {
        java.util.List<String> parts = uri.getPathSegments();
        if (parts.size() != 2 || parts.get(1).indexOf('/') >= 0 || parts.get(1).equals("..") || parts.get(0).equals("..")) {
            throw new FileNotFoundException(String.valueOf(uri));
        }
        File file = new File(new File(new File(getContext().getCacheDir(), DIR), parts.get(0)), parts.get(1));
        if (!file.isFile()) {
            throw new FileNotFoundException(String.valueOf(uri));
        }
        return file;
    }

    @Override
    public boolean onCreate() {
        return true;
    }

    @Override
    public String getType(Uri uri) {
        synchronized (OnePlatformShareProvider.class) {
            java.util.List<String> parts = uri.getPathSegments();
            String type = parts.size() == 2 ? TYPES.get(parts.get(0) + "/" + parts.get(1)) : null;
            return type == null ? "application/octet-stream" : type;
        }
    }

    @Override
    public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (!"r".equals(mode)) {
            throw new FileNotFoundException("read only");
        }
        return ParcelFileDescriptor.open(resolve(uri), ParcelFileDescriptor.MODE_READ_ONLY);
    }

    @Override
    public Cursor query(Uri uri, String[] projection, String selection, String[] selectionArgs, String sortOrder) {
        try {
            File file = resolve(uri);
            MatrixCursor cursor = new MatrixCursor(new String[] { OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE });
            cursor.addRow(new Object[] { file.getName(), Long.valueOf(file.length()) });
            return cursor;
        } catch (FileNotFoundException e) {
            return null;
        }
    }

    @Override
    public Uri insert(Uri uri, ContentValues values) {
        throw new UnsupportedOperationException();
    }

    @Override
    public int delete(Uri uri, String selection, String[] selectionArgs) {
        return 0;
    }

    @Override
    public int update(Uri uri, ContentValues values, String selection, String[] selectionArgs) {
        return 0;
    }
}
