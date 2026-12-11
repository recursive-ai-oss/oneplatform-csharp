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
import java.io.FileOutputStream;
import java.io.IOException;

/**
 * Serves the image the app last put on the clipboard. ClipData carries a content URI rather than bytes, so another app reads the picture by
 * opening this provider's URI. Declare it in the manifest:
 * {@code <provider android:name="dev.oneplatform.OnePlatformClipProvider" android:authorities="${applicationId}.oneplatform.clip"
 * android:exported="false" android:grantUriPermissions="true" />}. It serves one file at a time, from the app's cache folder.
 */
public final class OnePlatformClipProvider extends ContentProvider {
    private static final String FILE = "oneplatform-clip.png";

    /** The authority the manifest entry must use for this app. */
    public static String authority(Context context) {
        return context.getPackageName() + ".oneplatform.clip";
    }

    /** Writes the PNG and returns the URI to put on the clipboard; each call gets a new URI so a reader never sees a stale picture. */
    public static Uri publish(Context context, byte[] png) throws IOException {
        File file = new File(context.getCacheDir(), FILE);
        FileOutputStream out = new FileOutputStream(file);
        try {
            out.write(png);
        } finally {
            out.close();
        }
        return Uri.parse("content://" + authority(context) + "/image.png?v=" + System.nanoTime());
    }

    @Override
    public boolean onCreate() {
        return true;
    }

    @Override
    public String getType(Uri uri) {
        return "image/png";
    }

    @Override
    public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (!"r".equals(mode)) {
            throw new FileNotFoundException("read only");
        }
        return ParcelFileDescriptor.open(new File(getContext().getCacheDir(), FILE), ParcelFileDescriptor.MODE_READ_ONLY);
    }

    @Override
    public Cursor query(Uri uri, String[] projection, String selection, String[] selectionArgs, String sortOrder) {
        File file = new File(getContext().getCacheDir(), FILE);
        MatrixCursor cursor = new MatrixCursor(new String[] { OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE });
        cursor.addRow(new Object[] { "image.png", Long.valueOf(file.length()) });
        return cursor;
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
