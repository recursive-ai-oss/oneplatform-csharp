package dev.oneplatform;

import android.app.NativeActivity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.graphics.Rect;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.text.InputType;
import android.view.KeyEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.view.inputmethod.BaseInputConnection;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputConnection;
import android.view.inputmethod.InputMethodManager;

import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;

/**
 * The activity OnePlatform runs in when an app needs more than the platform's own NativeActivity offers: an input connection for the
 * soft keyboard (keyboard types, the action key, composition), the keyboard's height, the clipboard, opening a web address and the share
 * sheet. The drawing surface, touch and key input still come through the native activity's own queue; this class adds a one-pixel
 * focusable view for the keyboard to talk to and forwards what the system tells it to the native library, which registers the
 * {@code native} methods below when the activity starts.
 *
 * Name it as the launcher activity in the manifest (with the {@code android.app.lib_name} meta-data as for NativeActivity).
 */
public class OnePlatformActivity extends NativeActivity {
    // Called by the native library on the UI thread (they are registered with RegisterNatives).
    private static native void nativeCommit(String text);
    private static native void nativeComposition(String text, int cursorStart, int cursorEnd);
    private static native void nativeEditorAction(int action);
    private static native void nativeKeyboardHeight(int pixels);
    private static native void nativeInsetsChanged();

    private EditorView editor;
    private int inputType = InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS;
    private int imeOptions = EditorInfo.IME_ACTION_NONE;
    private boolean keyboardWanted;
    private int lastKeyboard = -1;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        editor = new EditorView(this);
        addContentView(editor, new ViewGroup.LayoutParams(1, 1));
        final View decor = getWindow().getDecorView();
        decor.setOnApplyWindowInsetsListener(new View.OnApplyWindowInsetsListener() {
            @Override
            public WindowInsets onApplyWindowInsets(View v, WindowInsets insets) {
                reportKeyboard(insets);
                // The bars or the cut-out changed (hidden, shown, rotated): the app reads the safe area again.
                nativeInsetsChanged();
                return v.onApplyWindowInsets(insets);
            }
        });
        decor.getViewTreeObserver().addOnGlobalLayoutListener(new android.view.ViewTreeObserver.OnGlobalLayoutListener() {
            @Override
            public void onGlobalLayout() {
                if (Build.VERSION.SDK_INT < 30) {
                    reportKeyboardLegacy();
                }
            }
        });
    }

    // API 30 and later report the keyboard as a window inset.
    private void reportKeyboard(WindowInsets insets) {
        if (Build.VERSION.SDK_INT >= 30) {
            // The input-method inset reads non-zero in places while the keyboard is hidden (during a rotation it can carry the system bar's
            // size), so it counts only while the window says the keyboard is visible.
            int height = insets.isVisible(WindowInsets.Type.ime()) ? insets.getInsets(WindowInsets.Type.ime()).bottom : 0;
            push(height);
        }
    }

    // Before API 30 the keyboard shows only as a smaller visible frame.
    private void reportKeyboardLegacy() {
        View root = getWindow().getDecorView();
        Rect frame = new Rect();
        root.getWindowVisibleDisplayFrame(frame);
        int covered = root.getRootView().getHeight() - frame.bottom;
        push(covered > root.getRootView().getHeight() / 5 ? covered : 0);
    }

    private void push(int height) {
        if (height != lastKeyboard) {
            lastKeyboard = height;
            nativeKeyboardHeight(height);
        }
    }

    // ---- hooks the native library calls from its own thread; each moves to the UI thread ----

    /** Shows the keyboard for a field, or restarts it with other settings when it is already up. */
    public void opShowKeyboard(final int type, final int options) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                boolean changed = type != inputType || options != imeOptions;
                inputType = type;
                imeOptions = options;
                keyboardWanted = true;
                editor.requestFocus();
                InputMethodManager imm = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
                if (changed) {
                    imm.restartInput(editor);
                }
                imm.showSoftInput(editor, 0);
            }
        });
    }

    /** Hides or shows the status and navigation bars (a swipe from the edge shows hidden bars for a moment). */
    public void opSetSystemBars(final boolean hide) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                View decor = getWindow().getDecorView();
                if (Build.VERSION.SDK_INT >= 30) {
                    android.view.WindowInsetsController c = decor.getWindowInsetsController();
                    if (c != null) {
                        if (hide) {
                            c.setSystemBarsBehavior(android.view.WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                            c.hide(WindowInsets.Type.systemBars());
                        } else {
                            c.show(WindowInsets.Type.systemBars());
                        }
                    }
                } else {
                    int flags = View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                            | View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION;
                    decor.setSystemUiVisibility(hide ? flags : View.SYSTEM_UI_FLAG_VISIBLE);
                }
            }
        });
    }

    /** Sets the colour of the status and navigation bar icons: 0 leaves the system's choice, 1 is light icons, 2 is dark icons. */
    public void opSetBarStyle(final int style) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (style == 0) {
                    return;
                }
                View decor = getWindow().getDecorView();
                boolean dark = style == 2;
                if (Build.VERSION.SDK_INT >= 30) {
                    android.view.WindowInsetsController c = decor.getWindowInsetsController();
                    if (c != null) {
                        int mask = android.view.WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS
                                | android.view.WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
                        c.setSystemBarsAppearance(dark ? mask : 0, mask);
                    }
                } else {
                    int flags = decor.getSystemUiVisibility();
                    int bit = View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                    if (Build.VERSION.SDK_INT >= 26) {
                        bit |= View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR;
                    }
                    decor.setSystemUiVisibility(dark ? (flags | bit) : (flags & ~bit));
                }
            }
        });
    }

    public void opHideKeyboard() {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                keyboardWanted = false;
                InputMethodManager imm = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
                imm.hideSoftInputFromWindow(editor.getWindowToken(), 0);
            }
        });
    }

    /** Opens an address with the system's handler; returns an empty string, or the reason it failed. */
    public String opOpenUrl(final String url) {
        final AtomicReference<String> result = new AtomicReference<String>("");
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    Intent intent = new Intent(Intent.ACTION_VIEW, Uri.parse(url));
                    intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                    startActivity(intent);
                } catch (RuntimeException e) {
                    result.set(String.valueOf(e.getMessage()));
                }
            }
        });
        return result.get();
    }

    /** Shows the share sheet; returns an empty string, or the reason it failed. */
    public String opShare(final String text, final String title) {
        final AtomicReference<String> result = new AtomicReference<String>("");
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    Intent send = new Intent(Intent.ACTION_SEND);
                    send.setType("text/plain");
                    send.putExtra(Intent.EXTRA_TEXT, text);
                    if (title != null) {
                        send.putExtra(Intent.EXTRA_SUBJECT, title);
                    }
                    Intent chooser = Intent.createChooser(send, title);
                    chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                    startActivity(chooser);
                } catch (RuntimeException e) {
                    result.set(String.valueOf(e.getMessage()));
                }
            }
        });
        return result.get();
    }

    /** Puts text on the clipboard; returns whether the system took it. */
    public boolean opClipboardSet(final String text) {
        final AtomicReference<Boolean> ok = new AtomicReference<Boolean>(Boolean.FALSE);
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                    cm.setPrimaryClip(ClipData.newPlainText("text", text));
                    ok.set(Boolean.TRUE);
                } catch (RuntimeException e) {
                    // The system refused (a background app cannot write the clipboard); the caller sees false.
                }
            }
        });
        return ok.get().booleanValue();
    }

    /** The clipboard's text, or null when it holds none or the system would not say. */
    public String opClipboardGet() {
        final AtomicReference<String> text = new AtomicReference<String>(null);
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                    ClipData clip = cm.getPrimaryClip();
                    if (clip != null && clip.getItemCount() > 0) {
                        CharSequence t = clip.getItemAt(0).coerceToText(OnePlatformActivity.this);
                        text.set(t == null ? null : t.toString());
                    }
                } catch (RuntimeException e) {
                    // Reading is refused for a background app; null says there is nothing to read.
                }
            }
        });
        return text.get();
    }

    // Runs on the UI thread and waits (briefly) for it, so a hook can return what the call gave.
    private void onUi(Runnable work) {
        if (android.os.Looper.myLooper() == android.os.Looper.getMainLooper()) {
            work.run();
            return;
        }
        final CountDownLatch done = new CountDownLatch(1);
        final Runnable inner = work;
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                try {
                    inner.run();
                } finally {
                    done.countDown();
                }
            }
        });
        try {
            done.await(3, TimeUnit.SECONDS);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
    }

    // ---- the view the keyboard talks to ----

    private final class EditorView extends View {
        EditorView(Context context) {
            super(context);
            setFocusable(true);
            setFocusableInTouchMode(true);
        }

        @Override
        public boolean onCheckIsTextEditor() {
            return keyboardWanted;
        }

        @Override
        public InputConnection onCreateInputConnection(EditorInfo outAttrs) {
            outAttrs.inputType = inputType;
            outAttrs.imeOptions = imeOptions | EditorInfo.IME_FLAG_NO_EXTRACT_UI | EditorInfo.IME_FLAG_NO_FULLSCREEN;
            outAttrs.initialSelStart = 0;
            outAttrs.initialSelEnd = 0;
            return new Connection(this);
        }
    }

    // Keeps only the text being composed: committed text leaves at once and the app's own field holds the real content.
    private static final class Connection extends BaseInputConnection {
        private String composing = "";

        Connection(View target) {
            super(target, true);
        }

        @Override
        public boolean setComposingText(CharSequence text, int newCursorPosition) {
            composing = text.toString();
            int cursor = newCursorPosition > 0 ? composing.length() : 0;
            nativeComposition(composing, cursor, cursor);
            return true;
        }

        @Override
        public boolean commitText(CharSequence text, int newCursorPosition) {
            composing = "";
            String s = text.toString();
            if (s.equals("\n")) {
                nativeComposition("", -1, -1);
                nativeEditorAction(EditorInfo.IME_ACTION_NONE);
            } else {
                nativeCommit(s);
            }
            return true;
        }

        @Override
        public boolean finishComposingText() {
            if (composing.length() > 0) {
                String s = composing;
                composing = "";
                nativeCommit(s);
            }
            return true;
        }

        @Override
        public boolean deleteSurroundingText(int before, int after) {
            if (composing.length() > 0) {
                int cut = Math.min(before, composing.length());
                composing = composing.substring(0, composing.length() - cut);
                nativeComposition(composing, composing.length() == 0 ? -1 : composing.length(), composing.length() == 0 ? -1 : composing.length());
                return true;
            }
            for (int i = 0; i < before; i++) {
                sendKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_DEL));
                sendKeyEvent(new KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_DEL));
            }
            return true;
        }

        @Override
        public boolean performEditorAction(int editorAction) {
            nativeEditorAction(editorAction);
            return true;
        }

        @Override
        public boolean setComposingRegion(int start, int end) {
            return true;
        }

        @Override
        public boolean setSelection(int start, int end) {
            return true;
        }

        @Override
        public CharSequence getTextBeforeCursor(int n, int flags) {
            return composing.length() <= n ? composing : composing.substring(composing.length() - n);
        }

        @Override
        public CharSequence getTextAfterCursor(int n, int flags) {
            return "";
        }

        @Override
        public CharSequence getSelectedText(int flags) {
            return null;
        }
    }
}
