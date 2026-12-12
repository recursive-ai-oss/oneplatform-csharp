package dev.oneplatform;

import android.app.NativeActivity;
import android.app.PendingIntent;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.graphics.Rect;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.text.InputType;
import android.view.ActionMode;
import android.view.KeyEvent;
import android.view.Menu;
import android.view.MenuItem;
import android.view.ViewConfiguration;
import android.view.ViewStructure;
import android.view.autofill.AutofillManager;
import android.view.autofill.AutofillValue;
import android.util.SparseArray;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityManager;
import android.view.accessibility.AccessibilityNodeInfo;
import android.view.accessibility.AccessibilityNodeProvider;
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
    // The floating text menu: an item was picked (1 cut, 2 copy, 3 paste, 4 select all, 5 share, 100 and up the app's own), or the system closed it.
    private static native void nativeTextMenuChosen(int id);
    private static native void nativeTextMenuDismissed();
    // A link for one of the app's schemes arrived in an intent (at launch, or later through onNewIntent).
    private static native void nativeUrl(String url);
    // A document the system asked the app to open (ACTION_VIEW or ACTION_SEND with a content or file address): one picker record, then U+001F and the grant letter.
    private static native void nativeDocument(String record);
    // The user answered a permission prompt: the request code given to opRequestPermission and the new state (see opPermissionState).
    private static native void nativePermission(int request, int state);
    // The spell checker's answer to opSpell: see opSpell for the text format.
    private static native void nativeSpellResult(int token, String result);

    // File pickers: the user's answer to opPick (see there for the text), and a notification or one of its buttons chosen (opNotify).
    private static native void nativePicked(int request, String result);
    private static native void nativeNotification(String id, String action);

    // Push (see OnePlatformPushReceiver): the registration answer (token or error text) and a message (JSON of its extras; opened is 1 when
    // the user chose its notification).
    static native void nativePushToken(String token, String error);
    static native void nativePush(String json, int opened);

    // Speech: one event line from the text-to-speech engine (see opSpeech for the lines). Called on any thread.
    private static native void nativeSpeechEvent(String event);

    // Accessibility: the native library answers from the app's accessibility tree (see AxView below). They run on the UI thread.
    /** "root,focused" node ids, or null when the app gives no tree. */
    private static native String nativeAxRoot();
    /** One node described as fields joined by U+001F (see MobileAccessibilityMap.EncodeAndroid), or null for an unknown node. */
    private static native String nativeAxNode(int id);
    /** Asks the app to do an action (0 press, 1 focus, 2 increment, 3 decrement, 4 set value, 5 expand, 6 collapse, 7 set selection). */
    private static native boolean nativeAxPerform(int id, int action, String text, int start, int end);

    // Autofill: the system's autofill service filled a field of the virtual structure (see AfView below): the field id and the value.
    private static native void nativeAutofill(int id, String text);

    private EditorView editor;
    private AxView ax;
    private AfView af;
    private int inputType = InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS;
    private int imeOptions = EditorInfo.IME_ACTION_NONE;
    private boolean keyboardWanted;
    private int lastKeyboard = -1;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        editor = new EditorView(this);
        addContentView(editor, new ViewGroup.LayoutParams(1, 1));
        ax = new AxView(this);
        addContentView(ax, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        af = new AfView(this);
        addContentView(af, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        // The app paints under the bars. Without an explicit colour the system draws its own bar background (black) over the page
        // whenever the window's theme says so, which showed as a black strip over a light page after the window was rebuilt.
        getWindow().setStatusBarColor(android.graphics.Color.TRANSPARENT);
        getWindow().setNavigationBarColor(android.graphics.Color.TRANSPARENT);
        if (Build.VERSION.SDK_INT >= 29) {
            getWindow().setStatusBarContrastEnforced(false);
            getWindow().setNavigationBarContrastEnforced(false);
        }
        // A camera cut-out inside the status bar's strip: with the default mode the system blacks that strip out whenever it decides the
        // window may not use it (seen after the window was rebuilt), so the page showed a black band. Always extending into the cut-out
        // makes it stay part of the window; the app keeps clear of the cut-out through the safe area (the insets include it).
        if (Build.VERSION.SDK_INT >= 30) {
            getWindow().getAttributes().layoutInDisplayCutoutMode = android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS;
        } else if (Build.VERSION.SDK_INT >= 28) {
            getWindow().getAttributes().layoutInDisplayCutoutMode = android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
        }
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
        // A link that started the app. A restored instance (savedInstanceState set) already handled the intent the first time.
        if (savedInstanceState == null) {
            reportLink(getIntent());
            reportNotification(getIntent());
            reportPush(getIntent());
        }
        decor.getViewTreeObserver().addOnGlobalLayoutListener(new android.view.ViewTreeObserver.OnGlobalLayoutListener() {
            @Override
            public void onGlobalLayout() {
                if (Build.VERSION.SDK_INT < 30) {
                    reportKeyboardLegacy();
                }
            }
        });
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        reportLink(intent);
        reportNotification(intent);
        reportPush(intent);
    }

    @Override
    protected void onResume() {
        super.onResume();
        OnePlatformPushReceiver.foreground = true;
        if (shareRequest != 0) {
            // Back from the chooser. A chosen target's broadcast arrives first; if none did within a moment, the user dismissed it.
            final int waiting = shareRequest;
            shareHandler.postDelayed(new Runnable() {
                @Override
                public void run() {
                    if (shareRequest == waiting) {
                        finishShare("");
                    }
                }
            }, 600);
        }
    }

    @Override
    protected void onPause() {
        OnePlatformPushReceiver.foreground = false;
        super.onPause();
    }

    // The user chose a push notification: one the receiver posted while the app was away, or one Firebase Messaging showed (its launch
    // intent carries the message's data and google.message_id).
    private void reportPush(Intent intent) {
        String json = intent == null ? null : intent.getStringExtra("oneplatform.push");
        if (json != null) {
            intent.removeExtra("oneplatform.push");
            OnePlatformPushReceiver.opened(this, json);
        } else if (intent != null && intent.hasExtra("google.message_id")) {
            json = OnePlatformPushReceiver.extrasJson(intent.getExtras());
            intent.removeExtra("google.message_id");
            if (json != null) {
                OnePlatformPushReceiver.opened(this, json);
            }
        }
    }

    /**
     * Asks the push service to register. The argument is the sender id, then (only when the app has the Firebase adapter) the Firebase
     * application id, API key and project id, each after U+001F. An empty string once asked, or <code>!reason</code>.
     */
    public String opPushRegister(String sender) {
        return OnePlatformPushReceiver.register(this, sender);
    }

    /** Asks the push service to drop the registration. An empty string once asked, or <code>!reason</code>. */
    public String opPushUnregister() {
        return OnePlatformPushReceiver.unregister(this);
    }

    /** Push records kept while the native library was not loaded (U+001E between them), emptied by the call. */
    public String opTakePush() {
        return OnePlatformPushReceiver.take(this);
    }

    private void reportLink(Intent intent) {
        if (intent == null) {
            return;
        }
        String action = intent.getAction();
        if (Intent.ACTION_VIEW.equals(action)) {
            Uri data = intent.getData();
            if (data != null && isDocumentAddress(data)) {
                reportDocument(intent, data);
                return;
            }
            String link = intent.getDataString();
            if (link != null && link.length() > 0) {
                nativeUrl(link);
            }
        } else if (Intent.ACTION_SEND.equals(action) || Intent.ACTION_SEND_MULTIPLE.equals(action)) {
            java.util.ArrayList<Uri> streams = new java.util.ArrayList<Uri>();
            try {
                if (Intent.ACTION_SEND.equals(action)) {
                    Uri one = intent.getParcelableExtra(Intent.EXTRA_STREAM);
                    if (one != null) {
                        streams.add(one);
                    }
                } else {
                    java.util.ArrayList<Uri> many = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
                    if (many != null) {
                        streams.addAll(many);
                    }
                }
            } catch (RuntimeException e) {
                // A sender that put something else under EXTRA_STREAM shares nothing the app can open.
            }
            for (int i = 0; i < streams.size() && i < 256; i++) {
                if (streams.get(i) != null && isDocumentAddress(streams.get(i))) {
                    reportDocument(intent, streams.get(i));
                }
            }
        }
    }

    private static boolean isDocumentAddress(Uri uri) {
        String scheme = uri.getScheme();
        return "content".equals(scheme) || "file".equals(scheme);
    }

    // A file the system handed over. A lasting grant is kept only when the app's manifest asks for it
    // (meta-data oneplatform.persistOpenedDocuments) and the sender offered one; p kept, c the cap was reached, u not offered, empty not asked.
    private void reportDocument(Intent intent, Uri uri) {
        String kept = "";
        boolean persist = false;
        try {
            android.content.pm.ApplicationInfo info = getPackageManager().getApplicationInfo(getPackageName(), android.content.pm.PackageManager.GET_META_DATA);
            persist = info.metaData != null && info.metaData.getBoolean("oneplatform.persistOpenedDocuments", false);
        } catch (Exception e) {
            persist = false;
        }
        if (persist && "content".equals(uri.getScheme())) {
            try {
                int grant = intent.getFlags() & (Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
                getContentResolver().takePersistableUriPermission(uri, grant);
                kept = "p";
            } catch (RuntimeException e) {
                int cap = android.os.Build.VERSION.SDK_INT >= 30 ? 512 : 128;
                kept = getContentResolver().getPersistedUriPermissions().size() >= cap ? "c" : "u";
            }
        }
        nativeDocument(describe(uri) + FIELD + kept);
    }

    // ---- runtime permissions ----

    // The platform permission for a kind (0 camera, 1 microphone, 2 notifications, 3 location), or null when the system has none to ask for.
    private static String permissionName(int kind) {
        switch (kind) {
            case 0: return android.Manifest.permission.CAMERA;
            case 1: return android.Manifest.permission.RECORD_AUDIO;
            case 2: return Build.VERSION.SDK_INT >= 33 ? "android.permission.POST_NOTIFICATIONS" : null;
            default: return android.Manifest.permission.ACCESS_FINE_LOCATION;
        }
    }

    /** 0 granted, 1 never asked, 2 refused. Android does not say "never asked", so the app remembers that it has asked. */
    public int opPermissionState(int kind) {
        String name = permissionName(kind);
        if (name == null) {
            android.app.NotificationManager nm = (android.app.NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
            return nm == null || nm.areNotificationsEnabled() ? 0 : 2;
        }
        if (checkSelfPermission(name) == android.content.pm.PackageManager.PERMISSION_GRANTED) {
            return 0;
        }
        boolean asked = getSharedPreferences("oneplatform", Context.MODE_PRIVATE).getBoolean("asked." + name, false);
        return asked ? 2 : 1;
    }

    /** Shows the system prompt for a kind; the answer comes back through nativePermission with the same request code. */
    public void opRequestPermission(final int kind, final int request) {
        onUi(new Runnable() {
            @Override
            public void run() {
                String name = permissionName(kind);
                if (name == null || checkSelfPermission(name) == android.content.pm.PackageManager.PERMISSION_GRANTED) {
                    nativePermission(request, opPermissionState(kind));
                    return;
                }
                getSharedPreferences("oneplatform", Context.MODE_PRIVATE).edit().putBoolean("asked." + name, true).apply();
                requestPermissions(new String[] { name }, request);
            }
        });
    }

    /**
     * Asks the system's spell checker about a run of text. The answer comes back through nativeSpellResult as one line per misspelled
     * word, <code>start TAB length TAB suggestion US suggestion ...</code> (US is U+001F), or as <code>!</code> and a reason when no
     * checker is available. An empty language uses the user's spell checker settings.
     */
    public void opSpell(final int token, final String language, final String text) {
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    android.view.textservice.TextServicesManager tsm = (android.view.textservice.TextServicesManager)
                            getSystemService(Context.TEXT_SERVICES_MANAGER_SERVICE);
                    if (tsm == null) {
                        nativeSpellResult(token, "!the system has no text services");
                        return;
                    }
                    final boolean useSettings = language == null || language.length() == 0;
                    java.util.Locale locale = useSettings ? null : java.util.Locale.forLanguageTag(language);
                    final android.view.textservice.SpellCheckerSession[] holder = new android.view.textservice.SpellCheckerSession[1];
                    android.view.textservice.SpellCheckerSession.SpellCheckerSessionListener listener =
                            new android.view.textservice.SpellCheckerSession.SpellCheckerSessionListener() {
                        @Override
                        public void onGetSuggestions(android.view.textservice.SuggestionsInfo[] results) {
                        }

                        @Override
                        public void onGetSentenceSuggestions(android.view.textservice.SentenceSuggestionsInfo[] results) {
                            StringBuilder out = new StringBuilder();
                            if (results != null && results.length > 0 && results[0] != null) {
                                android.view.textservice.SentenceSuggestionsInfo info = results[0];
                                for (int i = 0; i < info.getSuggestionsCount(); i++) {
                                    android.view.textservice.SuggestionsInfo one = info.getSuggestionsInfoAt(i);
                                    if (one == null || (one.getSuggestionsAttributes()
                                            & android.view.textservice.SuggestionsInfo.RESULT_ATTR_LOOKS_LIKE_TYPO) == 0) {
                                        continue;
                                    }
                                    if (out.length() > 0) {
                                        out.append('\n');
                                    }
                                    out.append(info.getOffsetAt(i)).append('\t').append(info.getLengthAt(i)).append('\t');
                                    for (int k = 0; k < one.getSuggestionsCount(); k++) {
                                        if (k > 0) {
                                            out.append('\u001f');
                                        }
                                        out.append(one.getSuggestionAt(k));
                                    }
                                }
                            }
                            if (holder[0] != null) {
                                holder[0].close();
                            }
                            nativeSpellResult(token, out.toString());
                        }
                    };
                    holder[0] = tsm.newSpellCheckerSession(null, locale, listener, useSettings);
                    if (holder[0] == null) {
                        nativeSpellResult(token, "!the system has no spell checker for " + (useSettings ? "the user's language" : language));
                        return;
                    }
                    holder[0].getSentenceSuggestions(new android.view.textservice.TextInfo[] { new android.view.textservice.TextInfo(text) }, 5);
                } catch (RuntimeException e) {
                    nativeSpellResult(token, "!" + e);
                }
            }
        });
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        Runnable continuation;
        synchronized (afterPermission) {
            continuation = afterPermission.remove(requestCode);
        }
        if (continuation != null) {
            continuation.run();
            return;
        }
        nativePermission(requestCode, grantResults.length > 0 && grantResults[0] == android.content.pm.PackageManager.PERMISSION_GRANTED ? 0 : 2);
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

    /** Whether the system has autofill (AutofillManager.isAutofillSupported): any thread. */
    public boolean opAutofillSupported() {
        return af != null && af.supported();
    }

    /**
     * Gives the autofill service the fields of the focused form. The text is fields joined by U+001E, each field's parts joined by U+001F
     * (see AutofillMaps.EncodeAndroid: id, kind, hint, flags, x, y, width, height, value, label); focusedId is the field with focus or 0.
     */
    public void opAutofill(final String fields, final int focusedId) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (af != null) {
                    af.setFields(fields, focusedId);
                }
            }
        });
    }

    /** Ends the autofill session: commit (the form was submitted, so the service may offer to save) or cancel. */
    public void opAutofillEnd(final boolean commit) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (af != null) {
                    af.end(commit);
                }
            }
        });
    }

    /** Tells accessibility services what changed (kinds: 1 focus, 2 structure, 3 node content, 4 text selection, 5 announcement). */
    public void opAxNotify(final int kind, final int id, final String text) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (ax != null) {
                    ax.notifyChange(kind, id, text);
                }
            }
        });
    }

    /** Keeps the screen on while true (the window flag), so the device does not dim and lock. */
    public void opKeepScreenOn(final boolean on) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (on) {
                    getWindow().addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
                } else {
                    getWindow().clearFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
                }
            }
        });
    }

    /** The power source and charge as "plugged=0|1;percent=n" (the battery's sticky broadcast), or "" when the system says nothing. */
    public String opPower() {
        android.content.Intent battery = registerReceiver(null, new android.content.IntentFilter(android.content.Intent.ACTION_BATTERY_CHANGED));
        if (battery == null) {
            return "";
        }
        int plugged = battery.getIntExtra(android.os.BatteryManager.EXTRA_PLUGGED, 0);
        int level = battery.getIntExtra(android.os.BatteryManager.EXTRA_LEVEL, -1);
        int scale = battery.getIntExtra(android.os.BatteryManager.EXTRA_SCALE, -1);
        int percent = level >= 0 && scale > 0 ? (level * 100) / scale : -1;
        return "plugged=" + (plugged != 0 ? "1" : "0") + ";percent=" + percent;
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

    /** The user's touch-and-hold delay in milliseconds (Settings, Accessibility). */
    public int opLongPressTimeout() {
        return ViewConfiguration.getLongPressTimeout();
    }

    // ---- floating text menu ----

    private ActionMode textMenu;
    private boolean textMenuClosing;
    private int textStandard;
    private String[] textExtras = new String[0];
    private final Rect textAnchor = new Rect();

    /**
     * Shows the floating text-selection menu over a rectangle in window pixels, or moves and updates it when it is already up.
     * standard is a bit set over the ids 1 cut, 2 copy, 3 paste, 4 select all, 5 share; extras is "id US label" records separated by RS.
     */
    public void opShowTextMenu(final int standard, final String extras, final int left, final int top, final int right, final int bottom) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                textStandard = standard;
                textExtras = extras.length() == 0 ? new String[0] : extras.split("\u001E");
                textAnchor.set(left, top, right, bottom);
                if (textMenu != null) {
                    textMenu.invalidate();
                    if (Build.VERSION.SDK_INT >= 23) {
                        textMenu.invalidateContentRect();
                    }
                    return;
                }
                if (Build.VERSION.SDK_INT < 23) {
                    return;
                }
                textMenuClosing = false;
                textMenu = getWindow().getDecorView().startActionMode(new TextMenuCallback(), ActionMode.TYPE_FLOATING);
            }
        });
    }

    public void opHideTextMenu() {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (textMenu != null) {
                    textMenuClosing = true;
                    textMenu.finish();
                    textMenu = null;
                }
            }
        });
    }

    private void fillTextMenu(Menu menu) {
        menu.clear();
        int order = 0;
        if ((textStandard & (1 << 1)) != 0) menu.add(0, 1, order++, android.R.string.cut).setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM);
        if ((textStandard & (1 << 2)) != 0) menu.add(0, 2, order++, android.R.string.copy).setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM);
        if ((textStandard & (1 << 3)) != 0) menu.add(0, 3, order++, android.R.string.paste).setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM);
        if ((textStandard & (1 << 4)) != 0) menu.add(0, 4, order++, android.R.string.selectAll).setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM);
        if ((textStandard & (1 << 5)) != 0) menu.add(0, 5, order++, "Share").setShowAsAction(MenuItem.SHOW_AS_ACTION_NEVER);
        for (String record : textExtras) {
            int sep = record.indexOf('\u001F');
            if (sep > 0) {
                try {
                    menu.add(0, Integer.parseInt(record.substring(0, sep)), order++, record.substring(sep + 1)).setShowAsAction(MenuItem.SHOW_AS_ACTION_NEVER);
                } catch (NumberFormatException e) {
                    // A malformed record from the native side is skipped.
                }
            }
        }
    }

    private final class TextMenuCallback extends ActionMode.Callback2 {
        @Override
        public boolean onCreateActionMode(ActionMode mode, Menu menu) {
            fillTextMenu(menu);
            return true;
        }

        @Override
        public boolean onPrepareActionMode(ActionMode mode, Menu menu) {
            fillTextMenu(menu);
            return true;
        }

        @Override
        public boolean onActionItemClicked(ActionMode mode, MenuItem item) {
            textMenuClosing = true;
            textMenu = null;
            mode.finish();
            nativeTextMenuChosen(item.getItemId());
            return true;
        }

        @Override
        public void onDestroyActionMode(ActionMode mode) {
            boolean byApp = textMenuClosing;
            textMenuClosing = false;
            textMenu = null;
            if (!byApp) {
                nativeTextMenuDismissed();
            }
        }

        @Override
        public void onGetContentRect(ActionMode mode, View view, Rect outRect) {
            outRect.set(textAnchor);
        }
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

    /**
     * The user's appearance settings as <code>key=value</code> pairs separated by semicolons, which the native library reads with a
     * tolerant parser: the night mode, the font scale, the animation scale (0 means the user turned animations off), the contrast level
     * (API 34), the system accent colour (API 31) and the pointing devices that are attached.
     */
    public String opAppearance() {
        StringBuilder sb = new StringBuilder();
        android.content.res.Configuration config = getResources().getConfiguration();
        boolean dark = (config.uiMode & android.content.res.Configuration.UI_MODE_NIGHT_MASK) == android.content.res.Configuration.UI_MODE_NIGHT_YES;
        sb.append("scheme=").append(dark ? "dark" : "light");
        sb.append(";scale=").append(Float.toString(config.fontScale));
        try {
            float animations = android.provider.Settings.Global.getFloat(getContentResolver(),
                android.provider.Settings.Global.ANIMATOR_DURATION_SCALE, 1f);
            sb.append(";motion=").append(animations == 0f ? "reduce" : "none");
        } catch (RuntimeException e) {
            // The setting is unreadable: leave the preference at its default.
        }
        if (Build.VERSION.SDK_INT >= 34) {
            android.app.UiModeManager modes = (android.app.UiModeManager) getSystemService(Context.UI_MODE_SERVICE);
            if (modes != null) {
                float contrast = modes.getContrast();
                sb.append(";contrast=").append(contrast > 0.1f ? "more" : contrast < -0.1f ? "less" : "none");
            }
        }
        if (Build.VERSION.SDK_INT >= 31) {
            try {
                int accent = getResources().getColor(android.R.color.system_accent1_500, getTheme());
                sb.append(";accent=").append(String.format(java.util.Locale.ROOT, "%06x", accent & 0xFFFFFF));
            } catch (RuntimeException e) {
                // No accent colour on this device.
            }
        }
        boolean touch = false;
        boolean mouse = false;
        for (int id : android.view.InputDevice.getDeviceIds()) {
            android.view.InputDevice device = android.view.InputDevice.getDevice(id);
            if (device == null || device.isVirtual()) {
                continue;
            }
            int sources = device.getSources();
            if ((sources & android.view.InputDevice.SOURCE_TOUCHSCREEN) == android.view.InputDevice.SOURCE_TOUCHSCREEN) {
                touch = true;
            }
            if ((sources & android.view.InputDevice.SOURCE_MOUSE) == android.view.InputDevice.SOURCE_MOUSE) {
                mouse = true;
            }
        }
        // A phone with no mouse attached has a coarse primary pointer and cannot hover.
        sb.append(";pointer=").append(mouse ? "fine" : "coarse");
        sb.append(";anypointer=").append(mouse && touch ? "coarse,fine" : mouse ? "fine" : "coarse");
        sb.append(";hover=").append(mouse ? "1" : "0");
        sb.append(";anyhover=").append(mouse ? "1" : "0");
        return sb.toString();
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

    private static final String SECRET_KEY_ALIAS = "oneplatform.secrets";
    private static final String SECRET_PREFS = "oneplatform.secrets";

    /**
     * The app's secret store: values are encrypted with an AES-256-GCM key that lives in the Android Keystore (never exported) and kept in
     * the app's private preferences. The entry's name is bound to its ciphertext as additional authenticated data, so an entry cannot be
     * swapped for another. The name is ASCII (the native side encodes the service and account into it). Operations: 0 store (the value is
     * Base64), 1 read, 2 delete, 3 probe the keystore.
     * Returns "ok", "ok:" plus Base64 for a read, "none" when there is no such entry, or "!" plus the reason it failed. Safe on any thread.
     */
    public String opSecret(int op, String name, String valueBase64) {
        try {
            java.security.KeyStore keyStore = java.security.KeyStore.getInstance("AndroidKeyStore");
            keyStore.load(null);
            if (op == 3) {
                return "ok";
            }
            android.content.SharedPreferences prefs = getSharedPreferences(SECRET_PREFS, Context.MODE_PRIVATE);
            if (op == 2) {
                boolean had = prefs.contains(name);
                prefs.edit().remove(name).commit();
                return had ? "ok" : "none";
            }
            if (op == 1) {
                String stored = prefs.getString(name, null);
                if (stored == null) {
                    return "none";
                }
                int colon = stored.indexOf(':');
                if (colon < 0 || !keyStore.containsAlias(SECRET_KEY_ALIAS)) {
                    return "!the stored secret cannot be decrypted (its key is gone)";
                }
                byte[] iv = android.util.Base64.decode(stored.substring(0, colon), android.util.Base64.NO_WRAP);
                byte[] sealed = android.util.Base64.decode(stored.substring(colon + 1), android.util.Base64.NO_WRAP);
                javax.crypto.Cipher cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(javax.crypto.Cipher.DECRYPT_MODE, (javax.crypto.SecretKey) keyStore.getKey(SECRET_KEY_ALIAS, null),
                        new javax.crypto.spec.GCMParameterSpec(128, iv));
                cipher.updateAAD(name.getBytes("UTF-8"));
                return "ok:" + android.util.Base64.encodeToString(cipher.doFinal(sealed), android.util.Base64.NO_WRAP);
            }
            if (op == 0) {
                if (!keyStore.containsAlias(SECRET_KEY_ALIAS)) {
                    javax.crypto.KeyGenerator generator = javax.crypto.KeyGenerator.getInstance(
                            android.security.keystore.KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
                    generator.init(new android.security.keystore.KeyGenParameterSpec.Builder(SECRET_KEY_ALIAS,
                            android.security.keystore.KeyProperties.PURPOSE_ENCRYPT | android.security.keystore.KeyProperties.PURPOSE_DECRYPT)
                            .setBlockModes(android.security.keystore.KeyProperties.BLOCK_MODE_GCM)
                            .setEncryptionPaddings(android.security.keystore.KeyProperties.ENCRYPTION_PADDING_NONE)
                            .setKeySize(256)
                            .build());
                    generator.generateKey();
                }
                javax.crypto.Cipher cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(javax.crypto.Cipher.ENCRYPT_MODE, (javax.crypto.SecretKey) keyStore.getKey(SECRET_KEY_ALIAS, null));
                cipher.updateAAD(name.getBytes("UTF-8"));
                byte[] sealed = cipher.doFinal(android.util.Base64.decode(valueBase64, android.util.Base64.NO_WRAP));
                String stored = android.util.Base64.encodeToString(cipher.getIV(), android.util.Base64.NO_WRAP) + ":"
                        + android.util.Base64.encodeToString(sealed, android.util.Base64.NO_WRAP);
                return prefs.edit().putString(name, stored).commit() ? "ok" : "!the preferences file could not be written";
            }
            return "!unknown operation";
        } catch (Exception e) {
            return "!" + e;
        }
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

    // ---- sharing text, an address and files ----

    private static final String SHARE_CHOSEN = "dev.oneplatform.SHARE_CHOSEN";
    private int shareRequest;            // the request waiting for the chooser, 0 when none
    private boolean shareReceiverUp;
    private final android.os.Handler shareHandler = new android.os.Handler(android.os.Looper.getMainLooper());

    private final android.content.BroadcastReceiver shareChosen = new android.content.BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            finishShare("ok:");
        }
    };

    private void finishShare(String reply) {
        int request = shareRequest;
        shareRequest = 0;
        if (request != 0) {
            nativePicked(request, reply);
        }
    }

    /**
     * Shows the chooser for text, an address and files; {@code files} holds one line per file, "mime TAB name TAB path". The answer comes
     * through nativePicked: "ok:" when the user chose a target, "" when the chooser was dismissed, "!reason" when it could not be shown.
     * Needs the share provider in the manifest when there are files.
     */
    public void opShareFiles(final int request, final String text, final String title, final String url, final String files) {
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    StringBuilder body = new StringBuilder();
                    if (text != null && text.length() > 0) {
                        body.append(text);
                    }
                    if (url != null && url.length() > 0) {
                        if (body.length() > 0) {
                            body.append('\n');
                        }
                        body.append(url);
                    }
                    java.util.ArrayList<Uri> uris = new java.util.ArrayList<Uri>();
                    java.util.ArrayList<String> types = new java.util.ArrayList<String>();
                    if (files != null && files.length() > 0) {
                        java.io.File folder = OnePlatformShareProvider.begin(OnePlatformActivity.this);
                        for (String line : files.split("\n")) {
                            String[] f = line.split("\t", 3);
                            if (f.length != 3) {
                                continue;
                            }
                            uris.add(OnePlatformShareProvider.add(OnePlatformActivity.this, folder, f[1], f[0], new java.io.File(f[2])));
                            types.add(f[0]);
                        }
                    }
                    Intent send = new Intent(uris.size() > 1 ? Intent.ACTION_SEND_MULTIPLE : Intent.ACTION_SEND);
                    if (body.length() > 0) {
                        send.putExtra(Intent.EXTRA_TEXT, body.toString());
                    }
                    if (title != null) {
                        send.putExtra(Intent.EXTRA_SUBJECT, title);
                    }
                    if (uris.isEmpty()) {
                        send.setType("text/plain");
                    } else {
                        String type = types.get(0);
                        for (String t : types) {
                            if (!t.equals(type)) {
                                type = t.substring(0, t.indexOf('/')).equals(type.substring(0, type.indexOf('/'))) ? type.substring(0, type.indexOf('/')) + "/*" : "*/*";
                            }
                        }
                        send.setType(type);
                        if (uris.size() == 1) {
                            send.putExtra(Intent.EXTRA_STREAM, uris.get(0));
                        } else {
                            send.putParcelableArrayListExtra(Intent.EXTRA_STREAM, uris);
                        }
                        ClipData clip = ClipData.newRawUri("", uris.get(0));
                        for (int i = 1; i < uris.size(); i++) {
                            clip.addItem(new ClipData.Item(uris.get(i)));
                        }
                        send.setClipData(clip);
                        send.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                    }
                    if (!shareReceiverUp) {
                        android.content.IntentFilter filter = new android.content.IntentFilter(SHARE_CHOSEN);
                        if (Build.VERSION.SDK_INT >= 33) {
                            registerReceiver(shareChosen, filter, 4); // RECEIVER_NOT_EXPORTED
                        } else {
                            registerReceiver(shareChosen, filter);
                        }
                        shareReceiverUp = true;
                    }
                    // The system tells this broadcast which target the user picked; a dismissed chooser sends nothing.
                    Intent back = new Intent(SHARE_CHOSEN).setPackage(getPackageName());
                    int flags = PendingIntent.FLAG_UPDATE_CURRENT | (Build.VERSION.SDK_INT >= 31 ? 0x02000000 : 0); // FLAG_MUTABLE
                    PendingIntent pending = PendingIntent.getBroadcast(OnePlatformActivity.this, 0, back, flags);
                    Intent chooser = Intent.createChooser(send, title, pending.getIntentSender());
                    chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                    finishShare("");
                    shareRequest = request;
                    startActivity(chooser);
                } catch (Exception e) {
                    shareRequest = 0;
                    nativePicked(request, "!" + e);
                }
            }
        });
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

    /** Puts text with an HTML alternative on the clipboard. */
    public boolean opClipboardSetHtml(final String text, final String html) {
        final AtomicReference<Boolean> ok = new AtomicReference<Boolean>(Boolean.FALSE);
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                    cm.setPrimaryClip(ClipData.newHtmlText("html", text, html));
                    ok.set(Boolean.TRUE);
                } catch (RuntimeException e) {
                    // Refused for a background app; the caller sees false.
                }
            }
        });
        return ok.get().booleanValue();
    }

    /** The clipboard's HTML, or null when the first item carries none. */
    public String opClipboardGetHtml() {
        final AtomicReference<String> html = new AtomicReference<String>(null);
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                    ClipData clip = cm.getPrimaryClip();
                    if (clip != null && clip.getItemCount() > 0) {
                        html.set(clip.getItemAt(0).getHtmlText());
                    }
                } catch (RuntimeException e) {
                    // Reading is refused for a background app; null says there is nothing to read.
                }
            }
        });
        return html.get();
    }

    // ---- secure http, random bytes and hashes (see OnePlatformHttp and OnePlatformCrypto; every method is safe on any thread) ----

    private final OnePlatformHttp http = new OnePlatformHttp();
    private final OnePlatformCrypto crypto = new OnePlatformCrypto();

    public String opHttpOpen(int id, String method, String url, String headers, int timeoutMs, long bodyLength) {
        return http.open(id, method, url, headers, timeoutMs, bodyLength);
    }

    public String opHttpWrite(int id, byte[] data) {
        return http.write(id, data);
    }

    public String opHttpResponse(int id) {
        return http.response(id);
    }

    public byte[] opHttpRead(int id, int max) {
        return http.read(id, max);
    }

    public String opHttpError(int id) {
        return http.error(id);
    }

    public void opHttpClose(int id) {
        http.close(id);
    }

    public byte[] opRandom(int count) {
        return crypto.random(count);
    }

    public int opHashCreate(String algorithm, byte[] key) {
        return crypto.create(algorithm, key);
    }

    public boolean opHashAppend(int id, byte[] data) {
        return crypto.append(id, data);
    }

    public byte[] opHashFinish(int id) {
        return crypto.finish(id);
    }

    public byte[] opAes(boolean encrypt, String mode, String padding, byte[] key, byte[] iv, byte[] data) {
        return crypto.aes(encrypt, mode, padding, key, iv, data);
    }

    public byte[] opSignature(boolean sign, String keyAlgorithm, String scheme, String hash, byte[] key, byte[] data, byte[] signature) {
        return crypto.signature(sign, keyAlgorithm, scheme, hash, key, data, signature);
    }

    public void opHashDiscard(int id) {
        crypto.discard(id);
    }

    // ---- speech synthesis ----

    private android.speech.tts.TextToSpeech tts;
    private boolean ttsReady;
    private boolean ttsFailed;
    private final java.util.ArrayList<String[]> ttsPending = new java.util.ArrayList<String[]>();

    /**
     * Text to speech through the system's {@code TextToSpeech} engine. One command per call, fields joined by tabs; the reply is an empty
     * string, or {@code !} and a reason, or for {@code voices} one line per voice (name, language tag, 1 when local, 1 when default).
     * {@code init}; {@code voices}; {@code speak id language voice rate pitch volume text}; {@code stop}; {@code shutdown}.
     * Events go to nativeSpeechEvent as lines: {@code ready 1|0}, {@code start id}, {@code range id start end}, {@code done id},
     * {@code stop id} (removed by stop) and {@code error id code} with the engine's error code.
     */
    public String opSpeech(final String command) {
        final AtomicReference<String> result = new AtomicReference<String>("");
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    result.set(speech(command));
                } catch (RuntimeException e) {
                    result.set("!" + e);
                }
            }
        });
        return result.get();
    }

    private void ensureTts() {
        if (tts != null || ttsFailed) {
            return;
        }
        tts = new android.speech.tts.TextToSpeech(this, new android.speech.tts.TextToSpeech.OnInitListener() {
            @Override
            public void onInit(int status) {
                if (status != android.speech.tts.TextToSpeech.SUCCESS) {
                    ttsFailed = true;
                    nativeSpeechEvent("ready\t0");
                    for (String[] f : ttsPending) {
                        nativeSpeechEvent("error\t" + f[1] + "\t-4");
                    }
                    ttsPending.clear();
                    return;
                }
                ttsReady = true;
                nativeSpeechEvent("ready\t1");
                java.util.ArrayList<String[]> waiting = new java.util.ArrayList<String[]>(ttsPending);
                ttsPending.clear();
                for (String[] f : waiting) {
                    String reply = doSpeak(f);
                    if (reply.length() > 0) {
                        nativeSpeechEvent("error\t" + f[1] + "\t-1");
                    }
                }
            }
        });
        tts.setOnUtteranceProgressListener(new android.speech.tts.UtteranceProgressListener() {
            @Override
            public void onStart(String id) {
                nativeSpeechEvent("start\t" + id);
            }

            @Override
            public void onDone(String id) {
                nativeSpeechEvent("done\t" + id);
            }

            @Override
            public void onError(String id) {
                nativeSpeechEvent("error\t" + id + "\t-1");
            }

            @Override
            public void onError(String id, int errorCode) {
                nativeSpeechEvent("error\t" + id + "\t" + errorCode);
            }

            @Override
            public void onStop(String id, boolean interrupted) {
                nativeSpeechEvent("stop\t" + id);
            }

            @Override
            public void onRangeStart(String id, int start, int end, int frame) {
                nativeSpeechEvent("range\t" + id + "\t" + start + "\t" + end);
            }
        });
    }

    private String speech(String command) {
        String[] f = command.split("\t", 8);
        String op = f[0];
        if (op.equals("init")) {
            ensureTts();
            return "";
        }
        if (op.equals("voices")) {
            ensureTts();
            if (ttsFailed) {
                return "!the speech engine failed to start";
            }
            if (!ttsReady) {
                return "!starting";
            }
            StringBuilder out = new StringBuilder();
            android.speech.tts.Voice def = tts.getDefaultVoice();
            java.util.Set<android.speech.tts.Voice> voices = tts.getVoices();
            if (voices != null) {
                for (android.speech.tts.Voice v : voices) {
                    if (out.length() > 0) {
                        out.append('\n');
                    }
                    out.append(v.getName()).append('\t').append(v.getLocale().toLanguageTag()).append('\t')
                            .append(v.isNetworkConnectionRequired() ? '0' : '1').append('\t')
                            .append(def != null && def.getName().equals(v.getName()) ? '1' : '0');
                }
            }
            return out.toString();
        }
        if (op.equals("speak") && f.length == 8) {
            ensureTts();
            if (ttsFailed) {
                return "!the speech engine failed to start";
            }
            if (!ttsReady) {
                ttsPending.add(f);
                return "";
            }
            return doSpeak(f);
        }
        if (op.equals("stop")) {
            for (String[] p : ttsPending) {
                nativeSpeechEvent("stop\t" + p[1]);
            }
            ttsPending.clear();
            if (tts != null && ttsReady) {
                tts.stop();
            }
            return "";
        }
        if (op.equals("shutdown")) {
            ttsPending.clear();
            if (tts != null) {
                tts.shutdown();
                tts = null;
                ttsReady = false;
                ttsFailed = false;
            }
            return "";
        }
        return "!unknown speech command";
    }

    // f: speak, id, language, voice, rate, pitch, volume, text.
    private String doSpeak(String[] f) {
        String id = f[1];
        String language = f[2];
        String voiceName = f[3];
        String text = f[7];
        if (text.length() > android.speech.tts.TextToSpeech.getMaxSpeechInputLength()) {
            return "!toolong";
        }
        android.speech.tts.Voice chosen = null;
        if (voiceName.length() > 0) {
            for (android.speech.tts.Voice v : tts.getVoices()) {
                if (v.getName().equals(voiceName)) {
                    chosen = v;
                }
            }
            if (chosen == null) {
                return "!novoice";
            }
        } else if (language.length() > 0) {
            int r = tts.setLanguage(java.util.Locale.forLanguageTag(language));
            if (r == android.speech.tts.TextToSpeech.LANG_MISSING_DATA || r == android.speech.tts.TextToSpeech.LANG_NOT_SUPPORTED) {
                return "!nolang";
            }
        } else {
            android.speech.tts.Voice def = tts.getDefaultVoice();
            if (def != null) {
                tts.setVoice(def);
            }
        }
        if (chosen != null) {
            tts.setVoice(chosen);
        }
        tts.setSpeechRate(Float.parseFloat(f[4]));
        tts.setPitch(Float.parseFloat(f[5]));
        Bundle params = new Bundle();
        params.putFloat(android.speech.tts.TextToSpeech.Engine.KEY_PARAM_VOLUME, Float.parseFloat(f[6]));
        int r = tts.speak(text, android.speech.tts.TextToSpeech.QUEUE_ADD, params, id);
        return r == android.speech.tts.TextToSpeech.SUCCESS ? "" : "!the engine refused the request";
    }

    /**
     * Puts a PNG on the clipboard as a content URI served by OnePlatformClipProvider. The app declares the provider in its manifest; without it
     * there is no way to hand another app image bytes, and this returns false.
     */
    public boolean opClipboardSetImage(final byte[] png) {
        final AtomicReference<Boolean> ok = new AtomicReference<Boolean>(Boolean.FALSE);
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    String authority = OnePlatformClipProvider.authority(OnePlatformActivity.this);
                    if (getPackageManager().resolveContentProvider(authority, 0) == null) {
                        return;
                    }
                    android.net.Uri uri = OnePlatformClipProvider.publish(OnePlatformActivity.this, png);
                    ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                    cm.setPrimaryClip(ClipData.newUri(getContentResolver(), "image", uri));
                    ok.set(Boolean.TRUE);
                } catch (RuntimeException e) {
                    // Refused for a background app, or the file could not be written; the caller sees false.
                } catch (java.io.IOException e) {
                    // The cache folder is full or unwritable.
                }
            }
        });
        return ok.get().booleanValue();
    }

    /** The clipboard's first image as PNG bytes (JPEG and the like are re-encoded), or null when it holds none or it is over 16 MB. */
    public byte[] opClipboardGetImage() {
        final AtomicReference<byte[]> image = new AtomicReference<byte[]>(null);
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                    ClipData clip = cm.getPrimaryClip();
                    if (clip == null || clip.getItemCount() == 0 || !cm.getPrimaryClipDescription().hasMimeType("image/*")) {
                        return;
                    }
                    android.net.Uri uri = clip.getItemAt(0).getUri();
                    if (uri == null) {
                        return;
                    }
                    java.io.InputStream in = getContentResolver().openInputStream(uri);
                    if (in == null) {
                        return;
                    }
                    java.io.ByteArrayOutputStream all = new java.io.ByteArrayOutputStream();
                    try {
                        byte[] buffer = new byte[16384];
                        int n;
                        while ((n = in.read(buffer)) > 0) {
                            all.write(buffer, 0, n);
                            if (all.size() > 16 * 1024 * 1024) {
                                return;
                            }
                        }
                    } finally {
                        in.close();
                    }
                    byte[] bytes = all.toByteArray();
                    boolean isPng = bytes.length > 8 && (bytes[0] & 0xFF) == 0x89 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G';
                    if (isPng) {
                        image.set(bytes);
                        return;
                    }
                    android.graphics.Bitmap bitmap = android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.length);
                    if (bitmap == null) {
                        return;
                    }
                    java.io.ByteArrayOutputStream png = new java.io.ByteArrayOutputStream();
                    bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, png);
                    image.set(png.toByteArray());
                } catch (RuntimeException e) {
                    // Reading is refused for a background app, or the owner's provider failed; null says there is nothing to read.
                } catch (java.io.IOException e) {
                    // The provider closed early.
                }
            }
        });
        return image.get();
    }

    // ---- camera capture, location and the biometric prompt ----
    //
    // These answer through nativePicked like the pickers do, with the same request numbers. A reply is empty for "the user backed out",
    // "!denied" for a refused permission, "!reason" for anything else that went wrong, and otherwise the text each operation documents.

    private final java.util.HashMap<Integer, Object[]> pendingCaptures = new java.util.HashMap<Integer, Object[]>();
    private final java.util.HashMap<Integer, Runnable> afterPermission = new java.util.HashMap<Integer, Runnable>();
    private final java.util.HashMap<Integer, android.location.LocationListener> locationListeners = new java.util.HashMap<Integer, android.location.LocationListener>();
    private final java.util.HashMap<Integer, android.os.CancellationSignal> biometricSignals = new java.util.HashMap<Integer, android.os.CancellationSignal>();

    // True when the app's manifest asks for the permission, so the system will prompt for it. An app that never declared it needs no grant
    // to use the camera app, and asking would only be refused.
    private boolean declares(String permission) {
        try {
            android.content.pm.PackageInfo info = getPackageManager().getPackageInfo(getPackageName(), android.content.pm.PackageManager.GET_PERMISSIONS);
            if (info.requestedPermissions != null) {
                for (String p : info.requestedPermissions) {
                    if (permission.equals(p)) {
                        return true;
                    }
                }
            }
        } catch (Exception e) {
            return false;
        }
        return false;
    }

    // Runs next now when the permission is granted (or not declared, for the camera), else after the user answers the prompt.
    private void withPermission(final int request, final String permission, boolean needsDeclaration, final Runnable next) {
        if (checkSelfPermission(permission) == android.content.pm.PackageManager.PERMISSION_GRANTED || (needsDeclaration && !declares(permission))) {
            next.run();
            return;
        }
        synchronized (afterPermission) {
            afterPermission.put(request, new Runnable() {
                @Override
                public void run() {
                    if (checkSelfPermission(permission) == android.content.pm.PackageManager.PERMISSION_GRANTED) {
                        next.run();
                    } else {
                        nativePicked(request, "!denied");
                    }
                }
            });
        }
        getSharedPreferences("oneplatform", Context.MODE_PRIVATE).edit().putBoolean("asked." + permission, true).apply();
        requestPermissions(new String[] { permission }, request);
    }

    /**
     * Opens the system camera to take a photo or a video into a new item of the media store (Android 10 and later; no storage permission is
     * needed for an item the app created). The answer is one picker record for the item, or empty when the user backed out. With keep the
     * item stays in the library; otherwise the app deletes it with opDeleteMedia when it is done.
     */
    public void opCapture(final int request, final boolean video, final int maxSeconds, final boolean front, final boolean keep) {
        onUi(new Runnable() {
            @Override
            public void run() {
                if (Build.VERSION.SDK_INT < 29) {
                    nativePicked(request, "!capture needs Android 10 or later");
                    return;
                }
                withPermission(request, android.Manifest.permission.CAMERA, true, new Runnable() {
                    @Override
                    public void run() {
                        Uri target = null;
                        try {
                            android.content.ContentValues v = new android.content.ContentValues();
                            v.put(android.provider.MediaStore.MediaColumns.DISPLAY_NAME, "capture-" + System.currentTimeMillis() + (video ? ".mp4" : ".jpg"));
                            v.put(android.provider.MediaStore.MediaColumns.MIME_TYPE, video ? "video/mp4" : "image/jpeg");
                            v.put(android.provider.MediaStore.MediaColumns.RELATIVE_PATH, (video ? "Movies/" : "Pictures/") + "OnePlatform");
                            target = getContentResolver().insert(video ? android.provider.MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                                    : android.provider.MediaStore.Images.Media.EXTERNAL_CONTENT_URI, v);
                            if (target == null) {
                                nativePicked(request, "!the media store would not make a file for the capture");
                                return;
                            }
                            Intent intent = new Intent(video ? android.provider.MediaStore.ACTION_VIDEO_CAPTURE : android.provider.MediaStore.ACTION_IMAGE_CAPTURE);
                            intent.putExtra(android.provider.MediaStore.EXTRA_OUTPUT, target);
                            intent.setClipData(ClipData.newRawUri("", target));
                            intent.addFlags(Intent.FLAG_GRANT_WRITE_URI_PERMISSION | Intent.FLAG_GRANT_READ_URI_PERMISSION);
                            if (video && maxSeconds > 0) {
                                intent.putExtra(android.provider.MediaStore.EXTRA_DURATION_LIMIT, maxSeconds);
                            }
                            if (front) {
                                intent.putExtra("android.intent.extras.CAMERA_FACING", 1);
                                intent.putExtra("android.intent.extra.USE_FRONT_CAMERA", true);
                            }
                            synchronized (pendingCaptures) {
                                pendingCaptures.put(request, new Object[] { target, Boolean.valueOf(keep) });
                            }
                            startActivityForResult(intent, request);
                        } catch (android.content.ActivityNotFoundException e) {
                            discardCapture(request, target);
                            nativePicked(request, "!this device has no camera app");
                        } catch (SecurityException e) {
                            discardCapture(request, target);
                            nativePicked(request, "!denied");
                        } catch (RuntimeException e) {
                            discardCapture(request, target);
                            nativePicked(request, "!" + e);
                        }
                    }
                });
            }
        });
    }

    private void discardCapture(int request, Uri target) {
        synchronized (pendingCaptures) {
            pendingCaptures.remove(request);
        }
        if (target != null) {
            try {
                getContentResolver().delete(target, null, null);
            } catch (RuntimeException e) {
                // The item is already gone.
            }
        }
    }

    /** Deletes an item the app made with opCapture. Any other address is left alone. */
    public void opDeleteMedia(String uriText) {
        try {
            Uri uri = Uri.parse(uriText);
            if ("content".equals(uri.getScheme()) && "media".equals(uri.getAuthority())) {
                getContentResolver().delete(uri, null, null);
            }
        } catch (RuntimeException e) {
            // Already gone, or not ours to delete.
        }
    }

    // Called from onActivityResult; true when the request was a capture.
    private boolean captureResult(int requestCode, int resultCode, Intent data) {
        Object[] pending;
        synchronized (pendingCaptures) {
            pending = pendingCaptures.remove(requestCode);
        }
        if (pending == null) {
            return false;
        }
        Uri target = (Uri) pending[0];
        if (resultCode != RESULT_OK) {
            discardCapture(requestCode, target);
            nativePicked(requestCode, "");
            return true;
        }
        try {
            Uri result = target;
            if (data != null && data.getData() != null && !data.getData().equals(target)) {
                // Some video apps ignore the output address and answer with their own.
                result = data.getData();
                getContentResolver().delete(target, null, null);
            }
            nativePicked(requestCode, describe(result));
        } catch (RuntimeException e) {
            nativePicked(requestCode, "!" + e);
        }
        return true;
    }

    private static String number(boolean has, double value) {
        return has && !Double.isNaN(value) && !Double.isInfinite(value) ? Double.toString(value) : "";
    }

    // One fix as eight fields joined by U+001F: latitude, longitude, accuracy, altitude, altitude accuracy, heading, speed, Unix time in ms.
    private static String describeFix(android.location.Location l) {
        return Double.toString(l.getLatitude()) + FIELD + Double.toString(l.getLongitude()) + FIELD + number(l.hasAccuracy(), l.getAccuracy()) + FIELD
                + number(l.hasAltitude(), l.getAltitude()) + FIELD + number(Build.VERSION.SDK_INT >= 26 && l.hasVerticalAccuracy(), Build.VERSION.SDK_INT >= 26 ? l.getVerticalAccuracyMeters() : 0)
                + FIELD + number(l.hasBearing(), l.getBearing()) + FIELD + number(l.hasSpeed(), l.getSpeed()) + FIELD + l.getTime();
    }

    /**
     * Starts location updates under a request number. Every fix is one nativePicked call; the stream ends with opLocationStop, or with a
     * reply starting with an exclamation mark. The app must already hold the location permission (the managed side asks).
     */
    public void opLocationStart(final int request, final boolean high) {
        onUi(new Runnable() {
            @Override
            public void run() {
                if (checkSelfPermission(android.Manifest.permission.ACCESS_FINE_LOCATION) != android.content.pm.PackageManager.PERMISSION_GRANTED) {
                    nativePicked(request, "!denied");
                    return;
                }
                try {
                    android.location.LocationManager lm = (android.location.LocationManager) getSystemService(Context.LOCATION_SERVICE);
                    java.util.ArrayList<String> providers = new java.util.ArrayList<String>();
                    if (lm != null) {
                        String[] wanted = high ? new String[] { android.location.LocationManager.GPS_PROVIDER } : new String[] { android.location.LocationManager.GPS_PROVIDER, android.location.LocationManager.NETWORK_PROVIDER };
                        for (String p : wanted) {
                            if (lm.isProviderEnabled(p)) {
                                providers.add(p);
                            }
                        }
                    }
                    if (providers.isEmpty()) {
                        nativePicked(request, "!location services are off or the device has no location provider");
                        return;
                    }
                    android.location.LocationListener listener = new android.location.LocationListener() {
                        @Override
                        public void onLocationChanged(android.location.Location location) {
                            nativePicked(request, describeFix(location));
                        }

                        @Override
                        public void onStatusChanged(String provider, int status, Bundle extras) {
                        }

                        @Override
                        public void onProviderEnabled(String provider) {
                        }

                        @Override
                        public void onProviderDisabled(String provider) {
                        }
                    };
                    synchronized (locationListeners) {
                        locationListeners.put(request, listener);
                    }
                    android.location.Location best = null;
                    for (String p : providers) {
                        android.location.Location last = lm.getLastKnownLocation(p);
                        if (last != null && (best == null || last.getTime() > best.getTime())) {
                            best = last;
                        }
                        lm.requestLocationUpdates(p, 1000L, 0f, listener, android.os.Looper.getMainLooper());
                    }
                    if (best != null) {
                        nativePicked(request, describeFix(best));
                    }
                } catch (SecurityException e) {
                    nativePicked(request, "!denied");
                } catch (RuntimeException e) {
                    nativePicked(request, "!" + e);
                }
            }
        });
    }

    /** Ends the updates of a request. */
    public void opLocationStop(final int request) {
        onUi(new Runnable() {
            @Override
            public void run() {
                android.location.LocationListener l;
                synchronized (locationListeners) {
                    l = locationListeners.remove(request);
                }
                if (l != null) {
                    android.location.LocationManager lm = (android.location.LocationManager) getSystemService(Context.LOCATION_SERVICE);
                    if (lm != null) {
                        lm.removeUpdates(l);
                    }
                }
            }
        });
    }

    private static final int BIOMETRIC_STRONG = 0xF;
    private static final int DEVICE_CREDENTIAL = 0x8000;

    /** Whether a biometric prompt can be shown: success, notenrolled, notavailable or lockedout. */
    public String opBiometricStatus(boolean credential) {
        if (Build.VERSION.SDK_INT < 28) {
            return "notavailable";
        }
        if (Build.VERSION.SDK_INT == 28) {
            return getPackageManager().hasSystemFeature(android.content.pm.PackageManager.FEATURE_FINGERPRINT) ? "success" : "notavailable";
        }
        android.hardware.biometrics.BiometricManager bm = (android.hardware.biometrics.BiometricManager) getSystemService(Context.BIOMETRIC_SERVICE);
        if (bm == null) {
            return "notavailable";
        }
        int code;
        if (Build.VERSION.SDK_INT >= 30) {
            code = bm.canAuthenticate(credential ? (BIOMETRIC_STRONG | DEVICE_CREDENTIAL) : BIOMETRIC_STRONG);
        } else {
            code = bm.canAuthenticate();
        }
        switch (code) {
            case 0: return "success";
            case 11: return "notenrolled";
            default: return "notavailable";
        }
    }

    private static String biometricError(int code) {
        switch (code) {
            case 5: case 10: case 13: return "cancelled";
            case 7: case 9: return "lockedout";
            case 11: case 14: return "notenrolled";
            default: return "notavailable";
        }
    }

    /** Shows the framework's biometric prompt. The answer is success, cancelled, notenrolled, notavailable or lockedout. */
    public void opBiometric(final int request, final String title, final String reason, final String cancelLabel, final boolean credential) {
        onUi(new Runnable() {
            @Override
            public void run() {
                if (Build.VERSION.SDK_INT < 28) {
                    nativePicked(request, "notavailable");
                    return;
                }
                try {
                    final android.os.CancellationSignal signal = new android.os.CancellationSignal();
                    android.hardware.biometrics.BiometricPrompt.AuthenticationCallback callback = new android.hardware.biometrics.BiometricPrompt.AuthenticationCallback() {
                        @Override
                        public void onAuthenticationError(int errorCode, CharSequence errString) {
                            finishBiometric(request, biometricError(errorCode));
                        }

                        @Override
                        public void onAuthenticationSucceeded(android.hardware.biometrics.BiometricPrompt.AuthenticationResult result) {
                            finishBiometric(request, "success");
                        }
                    };
                    android.hardware.biometrics.BiometricPrompt.Builder b = new android.hardware.biometrics.BiometricPrompt.Builder(OnePlatformActivity.this)
                            .setTitle(title).setDescription(reason);
                    if (credential && Build.VERSION.SDK_INT >= 30) {
                        b.setAllowedAuthenticators(BIOMETRIC_STRONG | DEVICE_CREDENTIAL);
                    } else if (credential && Build.VERSION.SDK_INT == 29) {
                        b.setDeviceCredentialAllowed(true);
                    } else {
                        b.setNegativeButton(cancelLabel, getMainExecutor(), new android.content.DialogInterface.OnClickListener() {
                            @Override
                            public void onClick(android.content.DialogInterface dialog, int which) {
                                finishBiometric(request, "cancelled");
                            }
                        });
                    }
                    synchronized (biometricSignals) {
                        biometricSignals.put(request, signal);
                    }
                    b.build().authenticate(signal, getMainExecutor(), callback);
                } catch (RuntimeException e) {
                    finishBiometric(request, "notavailable");
                }
            }
        });
    }

    private void finishBiometric(int request, String result) {
        boolean first;
        synchronized (biometricSignals) {
            first = biometricSignals.remove(request) != null;
        }
        if (first) {
            nativePicked(request, result);
        }
    }

    /** Dismisses a biometric prompt; it then answers cancelled. */
    public void opBiometricCancel(final int request) {
        onUi(new Runnable() {
            @Override
            public void run() {
                android.os.CancellationSignal s;
                synchronized (biometricSignals) {
                    s = biometricSignals.get(request);
                }
                if (s != null) {
                    s.cancel();
                }
            }
        });
    }

    // ---- form pickers: date and time, a list of choices, a colour ----
    // Dialogs of the framework (DatePickerDialog, TimePickerDialog, AlertDialog) over the activity. Each answers through nativePicked: an
    // empty string when the user backed out, "!reason" when it could not show, else "ok:" and the value (a stamp "yyyy-MM-dd HH:mm:ss" in
    // the user's wall clock, comma-separated item indexes, or eight hex digits AARRGGBB).

    private static java.util.Calendar parseStamp(String s) {
        if (s == null || s.length() != 19) {
            return null;
        }
        try {
            java.util.Calendar c = java.util.Calendar.getInstance();
            c.clear();
            c.set(Integer.parseInt(s.substring(0, 4)), Integer.parseInt(s.substring(5, 7)) - 1, Integer.parseInt(s.substring(8, 10)),
                    Integer.parseInt(s.substring(11, 13)), Integer.parseInt(s.substring(14, 16)), Integer.parseInt(s.substring(17, 19)));
            return c;
        } catch (NumberFormatException e) {
            return null;
        }
    }

    private static String stamp(int y, int mo, int d, int h, int mi) {
        return String.format(java.util.Locale.ROOT, "%04d-%02d-%02d %02d:%02d:00", y, mo + 1, d, h, mi);
    }

    /**
     * Shows the date dialog (kind 0), the time dialog (kind 1) or the date dialog and then the time dialog (kind 2) on the stamp
     * <code>initial</code>; <code>min</code> and <code>max</code> are stamps or empty and limit the days. The answer is <code>ok:</code> and a stamp.
     */
    public void opPickDate(final int request, final int kind, final String initial, final String min, final String max, final String title) {
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    final java.util.Calendar start = parseStamp(initial);
                    if (start == null) {
                        nativePicked(request, "!the start value is not a stamp");
                        return;
                    }
                    final java.util.Calendar lo = parseStamp(min);
                    final java.util.Calendar hi = parseStamp(max);
                    final boolean[] answered = new boolean[1];
                    final android.content.DialogInterface.OnCancelListener cancelled = new android.content.DialogInterface.OnCancelListener() {
                        @Override
                        public void onCancel(android.content.DialogInterface d) {
                            if (!answered[0]) {
                                answered[0] = true;
                                nativePicked(request, "");
                            }
                        }
                    };
                    final android.app.TimePickerDialog.OnTimeSetListener timeSet = new android.app.TimePickerDialog.OnTimeSetListener() {
                        @Override
                        public void onTimeSet(android.widget.TimePicker view, int hour, int minute) {
                            if (!answered[0]) {
                                answered[0] = true;
                                nativePicked(request, "ok:" + stamp(start.get(java.util.Calendar.YEAR), start.get(java.util.Calendar.MONTH),
                                        start.get(java.util.Calendar.DAY_OF_MONTH), hour, minute));
                            }
                        }
                    };
                    if (kind == 1) {
                        android.app.TimePickerDialog t = new android.app.TimePickerDialog(OnePlatformActivity.this, timeSet,
                                start.get(java.util.Calendar.HOUR_OF_DAY), start.get(java.util.Calendar.MINUTE), android.text.format.DateFormat.is24HourFormat(OnePlatformActivity.this));
                        if (title != null && title.length() > 0) {
                            t.setTitle(title);
                        }
                        t.setOnCancelListener(cancelled);
                        t.show();
                        return;
                    }
                    android.app.DatePickerDialog d = new android.app.DatePickerDialog(OnePlatformActivity.this, new android.app.DatePickerDialog.OnDateSetListener() {
                        @Override
                        public void onDateSet(android.widget.DatePicker view, int year, int month, int day) {
                            if (answered[0]) {
                                return;
                            }
                            if (kind != 2) {
                                answered[0] = true;
                                nativePicked(request, "ok:" + stamp(year, month, day, start.get(java.util.Calendar.HOUR_OF_DAY), start.get(java.util.Calendar.MINUTE)));
                                return;
                            }
                            // Both: the time follows the day, and backing out of either ends the pick.
                            start.set(year, month, day);
                            android.app.TimePickerDialog t = new android.app.TimePickerDialog(OnePlatformActivity.this, timeSet,
                                    start.get(java.util.Calendar.HOUR_OF_DAY), start.get(java.util.Calendar.MINUTE), android.text.format.DateFormat.is24HourFormat(OnePlatformActivity.this));
                            if (title != null && title.length() > 0) {
                                t.setTitle(title);
                            }
                            t.setOnCancelListener(cancelled);
                            t.show();
                        }
                    }, start.get(java.util.Calendar.YEAR), start.get(java.util.Calendar.MONTH), start.get(java.util.Calendar.DAY_OF_MONTH));
                    if (title != null && title.length() > 0) {
                        d.setTitle(title);
                    }
                    if (lo != null) {
                        d.getDatePicker().setMinDate(lo.getTimeInMillis());
                    }
                    if (hi != null) {
                        d.getDatePicker().setMaxDate(hi.getTimeInMillis());
                    }
                    d.setOnCancelListener(cancelled);
                    d.show();
                } catch (RuntimeException e) {
                    nativePicked(request, "!" + e);
                }
            }
        });
    }

    /**
     * Shows a list dialog. <code>items</code> is records of <code>label US group US disabled US selected</code> joined by U+001E; a heading row
     * is inserted where the group changes. A single pick answers on the first tap; a multiple pick has OK and Cancel. The answer is
     * <code>ok:</code> and the chosen item indexes, comma separated.
     */
    public void opPickOptions(final int request, final String items, final boolean multiple, final String title) {
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    String[] records = items.length() == 0 ? new String[0] : items.split(String.valueOf(RECORD), -1);
                    final java.util.ArrayList<String> labels = new java.util.ArrayList<String>();
                    final java.util.ArrayList<Integer> itemOf = new java.util.ArrayList<Integer>();
                    final java.util.ArrayList<Boolean> off = new java.util.ArrayList<Boolean>();
                    final java.util.ArrayList<Integer> preselected = new java.util.ArrayList<Integer>();
                    String group = "";
                    for (int i = 0; i < records.length; i++) {
                        String[] f = records[i].split(String.valueOf(FIELD), -1);
                        if (f.length < 4) {
                            nativePicked(request, "!the item list is damaged");
                            return;
                        }
                        if (!f[1].equals(group)) {
                            group = f[1];
                            if (group.length() > 0) {
                                labels.add(group);
                                itemOf.add(-1);
                                off.add(true);
                            }
                        }
                        labels.add(f[0]);
                        itemOf.add(i);
                        off.add(f[2].equals("1"));
                        if (f[3].equals("1")) {
                            preselected.add(labels.size() - 1);
                        }
                    }
                    final boolean[] answered = new boolean[1];
                    final android.widget.ArrayAdapter<String> adapter = new android.widget.ArrayAdapter<String>(OnePlatformActivity.this,
                            multiple ? android.R.layout.simple_list_item_multiple_choice : android.R.layout.simple_list_item_single_choice, labels) {
                        @Override
                        public int getViewTypeCount() {
                            return 2;
                        }

                        @Override
                        public int getItemViewType(int position) {
                            return itemOf.get(position) < 0 ? 1 : 0;
                        }

                        @Override
                        public boolean areAllItemsEnabled() {
                            return false;
                        }

                        @Override
                        public boolean isEnabled(int position) {
                            return itemOf.get(position) >= 0 && !off.get(position);
                        }

                        @Override
                        public View getView(int position, View convertView, ViewGroup parent) {
                            if (itemOf.get(position) < 0) {
                                // A heading: plain bold text without a check mark.
                                android.widget.TextView t = convertView instanceof android.widget.TextView ? (android.widget.TextView) convertView
                                        : (android.widget.TextView) android.view.LayoutInflater.from(getContext()).inflate(android.R.layout.simple_list_item_1, parent, false);
                                t.setText(labels.get(position));
                                t.setTypeface(null, android.graphics.Typeface.BOLD);
                                t.setAlpha(0.7f);
                                return t;
                            }
                            View v = super.getView(position, convertView, parent);
                            v.setAlpha(off.get(position) ? 0.4f : 1f);
                            return v;
                        }
                    };
                    final android.app.AlertDialog.Builder b = new android.app.AlertDialog.Builder(OnePlatformActivity.this);
                    if (title != null && title.length() > 0) {
                        b.setTitle(title);
                    }
                    b.setAdapter(adapter, null);
                    b.setNegativeButton(android.R.string.cancel, null);
                    if (multiple) {
                        b.setPositiveButton(android.R.string.ok, null);
                    }
                    final android.app.AlertDialog dialog = b.create();
                    // Cancel, the back key and a tap outside only dismiss this dialog (they do not call cancel), and a chosen answer is already
                    // recorded when it dismisses, so a dismissal with no answer is "backed out".
                    dialog.setOnDismissListener(new android.content.DialogInterface.OnDismissListener() {
                        @Override
                        public void onDismiss(android.content.DialogInterface d) {
                            if (!answered[0]) {
                                answered[0] = true;
                                nativePicked(request, "");
                            }
                        }
                    });
                    dialog.setOnShowListener(new android.content.DialogInterface.OnShowListener() {
                        @Override
                        public void onShow(android.content.DialogInterface d) {
                            final android.widget.ListView lv = dialog.getListView();
                            lv.setChoiceMode(multiple ? android.widget.ListView.CHOICE_MODE_MULTIPLE : android.widget.ListView.CHOICE_MODE_SINGLE);
                            for (int p : preselected) {
                                lv.setItemChecked(p, true);
                            }
                            if (!preselected.isEmpty()) {
                                lv.setSelection(preselected.get(0));
                            }
                            if (!multiple) {
                                lv.setOnItemClickListener(new android.widget.AdapterView.OnItemClickListener() {
                                    @Override
                                    public void onItemClick(android.widget.AdapterView<?> parent, View view, int position, long id) {
                                        if (!answered[0] && itemOf.get(position) >= 0 && !off.get(position)) {
                                            answered[0] = true;
                                            nativePicked(request, "ok:" + itemOf.get(position));
                                            dialog.dismiss();
                                        }
                                    }
                                });
                            } else {
                                // The button would close the dialog before its answer is read, so it is taken over.
                                dialog.getButton(android.app.AlertDialog.BUTTON_POSITIVE).setOnClickListener(new View.OnClickListener() {
                                    @Override
                                    public void onClick(View v) {
                                        if (answered[0]) {
                                            return;
                                        }
                                        answered[0] = true;
                                        StringBuilder sb = new StringBuilder("ok:");
                                        android.util.SparseBooleanArray checked = lv.getCheckedItemPositions();
                                        boolean first = true;
                                        for (int p = 0; p < labels.size(); p++) {
                                            if (checked.get(p) && itemOf.get(p) >= 0 && !off.get(p)) {
                                                if (!first) {
                                                    sb.append(',');
                                                }
                                                sb.append(itemOf.get(p));
                                                first = false;
                                            }
                                        }
                                        nativePicked(request, sb.toString());
                                        dialog.dismiss();
                                    }
                                });
                            }
                        }
                    });
                    dialog.show();
                } catch (RuntimeException e) {
                    nativePicked(request, "!" + e);
                }
            }
        });
    }

    /**
     * Shows a colour dialog of our own (Android has none): a swatch, a slider per channel and the hex value. The answer is <code>ok:</code> and
     * AARRGGBB in hex; <code>alpha</code> adds the opacity slider.
     */
    public void opPickColor(final int request, final int argb, final boolean alpha, final String title) {
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    final float density = getResources().getDisplayMetrics().density;
                    final int pad = (int) (16 * density);
                    final int[] value = new int[] { alpha ? argb : (argb | 0xFF000000) };
                    final android.widget.LinearLayout column = new android.widget.LinearLayout(OnePlatformActivity.this);
                    column.setOrientation(android.widget.LinearLayout.VERTICAL);
                    column.setPadding(pad, pad / 2, pad, 0);
                    final View swatch = new View(OnePlatformActivity.this);
                    column.addView(swatch, new android.widget.LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, (int) (56 * density)));
                    final android.widget.TextView hex = new android.widget.TextView(OnePlatformActivity.this);
                    hex.setTypeface(android.graphics.Typeface.MONOSPACE);
                    hex.setPadding(0, pad / 2, 0, 0);
                    column.addView(hex);
                    final Runnable refresh = new Runnable() {
                        @Override
                        public void run() {
                            swatch.setBackgroundColor(value[0]);
                            hex.setText(alpha ? String.format(java.util.Locale.ROOT, "#%08X", value[0]) : String.format(java.util.Locale.ROOT, "#%06X", value[0] & 0xFFFFFF));
                        }
                    };
                    final String[] names = new String[] { "Red", "Green", "Blue", "Opacity" };
                    final int[] shifts = new int[] { 16, 8, 0, 24 };
                    for (int c = 0; c < (alpha ? 4 : 3); c++) {
                        final int shift = shifts[c];
                        android.widget.TextView label = new android.widget.TextView(OnePlatformActivity.this);
                        label.setText(names[c]);
                        label.setPadding(0, pad / 2, 0, 0);
                        column.addView(label);
                        android.widget.SeekBar bar = new android.widget.SeekBar(OnePlatformActivity.this);
                        bar.setMax(255);
                        bar.setProgress((value[0] >>> shift) & 0xFF);
                        bar.setContentDescription(names[c]);
                        bar.setOnSeekBarChangeListener(new android.widget.SeekBar.OnSeekBarChangeListener() {
                            @Override
                            public void onProgressChanged(android.widget.SeekBar s, int progress, boolean fromUser) {
                                value[0] = (value[0] & ~(0xFF << shift)) | (progress << shift);
                                refresh.run();
                            }

                            @Override
                            public void onStartTrackingTouch(android.widget.SeekBar s) {
                            }

                            @Override
                            public void onStopTrackingTouch(android.widget.SeekBar s) {
                            }
                        });
                        column.addView(bar);
                    }
                    refresh.run();
                    final boolean[] answered = new boolean[1];
                    android.app.AlertDialog.Builder b = new android.app.AlertDialog.Builder(OnePlatformActivity.this);
                    if (title != null && title.length() > 0) {
                        b.setTitle(title);
                    }
                    b.setView(column);
                    b.setPositiveButton(android.R.string.ok, new android.content.DialogInterface.OnClickListener() {
                        @Override
                        public void onClick(android.content.DialogInterface d, int which) {
                            if (!answered[0]) {
                                answered[0] = true;
                                nativePicked(request, "ok:" + String.format(java.util.Locale.ROOT, "%08X", value[0]));
                            }
                        }
                    });
                    b.setNegativeButton(android.R.string.cancel, null);
                    b.setOnDismissListener(new android.content.DialogInterface.OnDismissListener() {
                        @Override
                        public void onDismiss(android.content.DialogInterface d) {
                            if (!answered[0]) {
                                answered[0] = true;
                                nativePicked(request, "");
                            }
                        }
                    });
                    b.show();
                } catch (RuntimeException e) {
                    nativePicked(request, "!" + e);
                }
            }
        });
    }

    // ---- file pickers (Storage Access Framework) and notifications ----

    private static final char FIELD = '\u001f';
    private static final char RECORD = '\u001e';
    private final java.util.HashMap<Integer, Boolean> pendingPicks = new java.util.HashMap<Integer, Boolean>();
    private volatile String lastFileError = "";
    private static volatile String pendingNotification = "";

    /**
     * Shows a system file picker. mode: 0 open files, 1 create a document, 2 choose a folder. types holds one line per filter entry,
     * <code>m:image/png</code> for a MIME type (wildcards allowed) or <code>e:png</code> for an extension, which is mapped to its MIME
     * type here. The answer comes back through nativePicked with the same request code: an empty string when the user cancelled,
     * <code>!reason</code> when the picker could not open, else records joined by U+001E, each <code>uri US name US size US mime US isFolder</code>
     * (size is -1 when unknown; US is U+001F). With persist the grant outlives the process where the provider allows it.
     */
    public void opPick(final int request, final int mode, final String types, final boolean multiple, final String name, final String initial, final boolean persist) {
        onUi(new Runnable() {
            @Override
            public void run() {
                try {
                    java.util.ArrayList<String> mimes = new java.util.ArrayList<String>();
                    for (String line : types.split("\n")) {
                        if (line.startsWith("m:") && line.length() > 2) {
                            mimes.add(line.substring(2));
                        } else if (line.startsWith("e:") && line.length() > 2) {
                            String m = android.webkit.MimeTypeMap.getSingleton().getMimeTypeFromExtension(line.substring(2).toLowerCase(java.util.Locale.ROOT));
                            if (m != null && !mimes.contains(m)) {
                                mimes.add(m);
                            }
                        }
                    }
                    Intent intent;
                    if (mode == 2) {
                        intent = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
                    } else if (mode == 1) {
                        intent = new Intent(Intent.ACTION_CREATE_DOCUMENT);
                        intent.addCategory(Intent.CATEGORY_OPENABLE);
                        intent.setType(mimes.size() > 0 ? mimes.get(0) : "application/octet-stream");
                        if (name != null && name.length() > 0) {
                            intent.putExtra(Intent.EXTRA_TITLE, name);
                        }
                    } else {
                        intent = new Intent(Intent.ACTION_OPEN_DOCUMENT);
                        intent.addCategory(Intent.CATEGORY_OPENABLE);
                        intent.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, multiple);
                        if (mimes.size() == 1) {
                            intent.setType(mimes.get(0));
                        } else {
                            intent.setType("*/*");
                            if (mimes.size() > 1) {
                                intent.putExtra(Intent.EXTRA_MIME_TYPES, mimes.toArray(new String[0]));
                            }
                        }
                    }
                    if (initial != null && initial.startsWith("content://") && Build.VERSION.SDK_INT >= 26) {
                        intent.putExtra(android.provider.DocumentsContract.EXTRA_INITIAL_URI, Uri.parse(initial));
                    }
                    int flags = Intent.FLAG_GRANT_READ_URI_PERMISSION;
                    if (mode != 0) {
                        flags |= Intent.FLAG_GRANT_WRITE_URI_PERMISSION;
                    }
                    if (persist) {
                        flags |= Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION;
                    }
                    intent.addFlags(flags);
                    synchronized (pendingPicks) {
                        pendingPicks.put(request, persist);
                    }
                    startActivityForResult(intent, request);
                } catch (RuntimeException e) {
                    synchronized (pendingPicks) {
                        pendingPicks.remove(request);
                    }
                    nativePicked(request, "!" + e);
                }
            }
        });
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (captureResult(requestCode, resultCode, data)) {
            return;
        }
        Boolean persist;
        synchronized (pendingPicks) {
            persist = pendingPicks.remove(requestCode);
        }
        if (persist == null) {
            return;
        }
        if (resultCode != RESULT_OK || data == null) {
            nativePicked(requestCode, "");
            return;
        }
        try {
            java.util.ArrayList<Uri> uris = new java.util.ArrayList<Uri>();
            if (data.getClipData() != null) {
                for (int i = 0; i < data.getClipData().getItemCount(); i++) {
                    uris.add(data.getClipData().getItemAt(i).getUri());
                }
            } else if (data.getData() != null) {
                uris.add(data.getData());
            }
            StringBuilder sb = new StringBuilder();
            int grant = data.getFlags() & (Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
            for (Uri uri : uris) {
                // p: kept, c: the system's cap on lasting grants was reached, u: the provider offers none, empty: not asked for.
                String kept = "";
                if (persist.booleanValue()) {
                    try {
                        getContentResolver().takePersistableUriPermission(uri, grant);
                        kept = "p";
                    } catch (RuntimeException e) {
                        // The grant then lasts until the app's task ends.
                        int cap = android.os.Build.VERSION.SDK_INT >= 30 ? 512 : 128;
                        kept = getContentResolver().getPersistedUriPermissions().size() >= cap ? "c" : "u";
                    }
                }
                if (sb.length() > 0) {
                    sb.append(RECORD);
                }
                sb.append(describe(uri)).append(FIELD).append(kept);
            }
            nativePicked(requestCode, sb.length() == 0 ? "" : sb.toString());
        } catch (RuntimeException e) {
            nativePicked(requestCode, "!" + e);
        }
    }

    // One record: uri, display name, size, MIME type and whether it is a folder.
    private String describe(Uri uri) {
        String name = "";
        long size = -1;
        String mime = "";
        boolean folder = false;
        Uri document = uri;
        try {
            if (android.provider.DocumentsContract.isTreeUri(uri) && uri.getPathSegments().size() <= 2) {
                document = android.provider.DocumentsContract.buildDocumentUriUsingTree(uri, android.provider.DocumentsContract.getTreeDocumentId(uri));
            }
        } catch (RuntimeException e) {
            document = uri;
        }
        android.database.Cursor c = null;
        try {
            c = getContentResolver().query(document, null, null, null, null);
            if (c != null && c.moveToFirst()) {
                int n = c.getColumnIndex(android.provider.OpenableColumns.DISPLAY_NAME);
                if (n >= 0 && !c.isNull(n)) {
                    name = c.getString(n);
                }
                int sz = c.getColumnIndex(android.provider.OpenableColumns.SIZE);
                if (sz >= 0 && !c.isNull(sz)) {
                    size = c.getLong(sz);
                }
                int m = c.getColumnIndex(android.provider.DocumentsContract.Document.COLUMN_MIME_TYPE);
                if (m >= 0 && !c.isNull(m)) {
                    mime = c.getString(m);
                }
            }
        } catch (RuntimeException e) {
            // A provider that does not answer queries still lets the file be opened; the name falls back to the last path segment.
        } finally {
            if (c != null) {
                c.close();
            }
        }
        if (mime.length() == 0) {
            String t = getContentResolver().getType(uri);
            mime = t == null ? "" : t;
        }
        if (name.length() == 0 && uri.getLastPathSegment() != null) {
            name = uri.getLastPathSegment();
        }
        folder = android.provider.DocumentsContract.Document.MIME_TYPE_DIR.equals(mime);
        return uri.toString() + FIELD + name + FIELD + size + FIELD + mime + FIELD + (folder ? "1" : "0");
    }

    /**
     * Opens a content URI (or a file URI) and returns its file descriptor, detached so the native side owns and closes it. mode is
     * "r", "w" (truncate), "wa" (append) or "rw". A negative result means failure; opFileError says why.
     */
    public int opOpenFd(String uri, String mode) {
        try {
            android.os.ParcelFileDescriptor pfd = getContentResolver().openFileDescriptor(Uri.parse(uri), mode.equals("w") ? "wt" : mode);
            if (pfd == null) {
                lastFileError = "the provider returned no file";
                return -1;
            }
            return pfd.detachFd();
        } catch (Exception e) {
            lastFileError = String.valueOf(e);
            return -1;
        }
    }

    public String opFileError() {
        return lastFileError;
    }

    /** The entries of a folder picked with opPick mode 2 (or one of its sub-folders), in the same record format as the picker's answer. */
    public String opList(String uriText) {
        android.database.Cursor c = null;
        try {
            Uri uri = Uri.parse(uriText);
            String parentId;
            try {
                parentId = android.provider.DocumentsContract.getDocumentId(uri);
            } catch (RuntimeException e) {
                parentId = android.provider.DocumentsContract.getTreeDocumentId(uri);
            }
            Uri children = android.provider.DocumentsContract.buildChildDocumentsUriUsingTree(uri, parentId);
            c = getContentResolver().query(children, new String[] {
                android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                android.provider.DocumentsContract.Document.COLUMN_SIZE,
                android.provider.DocumentsContract.Document.COLUMN_MIME_TYPE }, null, null, null);
            StringBuilder sb = new StringBuilder();
            while (c != null && c.moveToNext() && sb.length() < (4 << 20)) {
                String mime = c.isNull(3) ? "" : c.getString(3);
                if (sb.length() > 0) {
                    sb.append(RECORD);
                }
                sb.append(android.provider.DocumentsContract.buildDocumentUriUsingTree(uri, c.getString(0)).toString()).append(FIELD)
                    .append(c.isNull(1) ? "" : c.getString(1)).append(FIELD).append(c.isNull(2) ? -1 : c.getLong(2)).append(FIELD)
                    .append(mime).append(FIELD).append(android.provider.DocumentsContract.Document.MIME_TYPE_DIR.equals(mime) ? "1" : "0");
            }
            return "+" + sb;
        } catch (Exception e) {
            return "!" + e;
        } finally {
            if (c != null) {
                c.close();
            }
        }
    }

    /**
     * Reopens a saved address: a record when the app still holds a persisted grant for it and the document answers, else
     * <code>!revoked</code> or <code>!gone</code> (with a reason after a colon when the provider gave one).
     */
    public String opReopen(String address) {
        Uri uri;
        try {
            uri = Uri.parse(address);
        } catch (RuntimeException e) {
            return "!invalid";
        }
        boolean held = false;
        for (android.content.UriPermission p : getContentResolver().getPersistedUriPermissions()) {
            if (p.getUri().equals(uri)) {
                held = p.isReadPermission() || p.isWritePermission();
                break;
            }
        }
        if (!held) {
            return "!revoked";
        }
        Uri document = uri;
        try {
            if (android.provider.DocumentsContract.isTreeUri(uri) && uri.getPathSegments().size() <= 2) {
                document = android.provider.DocumentsContract.buildDocumentUriUsingTree(uri, android.provider.DocumentsContract.getTreeDocumentId(uri));
            }
        } catch (RuntimeException e) {
            document = uri;
        }
        android.database.Cursor c = null;
        try {
            c = getContentResolver().query(document, new String[] { android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID }, null, null, null);
            if (c == null || !c.moveToFirst()) {
                return "!gone";
            }
        } catch (SecurityException e) {
            return "!revoked:" + e.getMessage();
        } catch (RuntimeException e) {
            return "!gone:" + e;
        } finally {
            if (c != null) {
                c.close();
            }
        }
        return describe(uri) + FIELD + "p";
    }

    /** Every persisted grant of the app as records, after a leading plus. */
    public String opListPersisted() {
        StringBuilder sb = new StringBuilder();
        for (android.content.UriPermission p : getContentResolver().getPersistedUriPermissions()) {
            if (sb.length() > 0) {
                sb.append(RECORD);
            }
            sb.append(describe(p.getUri())).append(FIELD).append("p");
        }
        return "+" + sb;
    }

    /** Releases a persisted grant. */
    public void opForgetGrant(String uri) {
        try {
            getContentResolver().releasePersistableUriPermission(Uri.parse(uri), Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
        } catch (RuntimeException e) {
            // There was none.
        }
    }

    private static final String[] CHANNELS = { "low", "normal", "high", "urgent" };

    /**
     * Posts a notification. priority: 0 low, 1 normal, 2 high, 3 urgent (each has its own channel, since a channel fixes the importance).
     * buttons: one entry per button, <code>label US action</code>, joined by U+001E. Choosing the notification or a button starts this
     * activity again (single top) and reports (id, action) through nativeNotification. Returns an empty string, or <code>!reason</code>.
     */
    public String opNotify(String id, String title, String body, String defaultAction, String buttons, int priority) {
        try {
            android.app.NotificationManager nm = (android.app.NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm == null) {
                return "!the system has no notification service";
            }
            int level = Math.max(0, Math.min(3, priority));
            String channel = "oneplatform." + CHANNELS[level];
            int importance = level == 0 ? android.app.NotificationManager.IMPORTANCE_LOW : level == 1 ? android.app.NotificationManager.IMPORTANCE_DEFAULT : android.app.NotificationManager.IMPORTANCE_HIGH;
            nm.createNotificationChannel(new android.app.NotificationChannel(channel, level == 0 ? "Low priority" : level == 1 ? "Notifications" : level == 2 ? "Important" : "Urgent", importance));
            int icon = getApplicationInfo().icon != 0 ? getApplicationInfo().icon : android.R.drawable.ic_dialog_info;
            android.app.Notification.Builder b = new android.app.Notification.Builder(this, channel)
                .setSmallIcon(icon).setContentTitle(title).setContentText(body).setAutoCancel(true);
            if (defaultAction != null && defaultAction.length() > 0) {
                b.setContentIntent(notificationIntent(id, defaultAction));
            }
            if (buttons != null && buttons.length() > 0) {
                for (String entry : buttons.split(String.valueOf(RECORD))) {
                    int at = entry.indexOf(FIELD);
                    if (at > 0) {
                        b.addAction(new android.app.Notification.Action.Builder(android.graphics.drawable.Icon.createWithResource(this, icon), entry.substring(0, at), notificationIntent(id, entry.substring(at + 1))).build());
                    }
                }
            }
            nm.notify(id, 1, b.build());
            return "";
        } catch (RuntimeException e) {
            return "!" + e;
        }
    }

    private android.app.PendingIntent notificationIntent(String id, String action) {
        Intent intent = new Intent(this, getClass());
        intent.setAction("dev.oneplatform.NOTIFICATION");
        intent.putExtra("oneplatform.notification", id);
        intent.putExtra("oneplatform.action", action);
        intent.addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return android.app.PendingIntent.getActivity(this, (id + FIELD + action).hashCode(), intent, android.app.PendingIntent.FLAG_UPDATE_CURRENT | android.app.PendingIntent.FLAG_IMMUTABLE);
    }

    /** Withdraws a notification posted with opNotify. */
    public void opCancelNotification(String id) {
        android.app.NotificationManager nm = (android.app.NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        if (nm != null) {
            nm.cancel(id, 1);
        }
    }

    // A notification (or a button) chose this activity: the app hears of it through nativeNotification, or, when the library has not bound
    // its callbacks yet (a cold start), through opTakeNotification.
    private void reportNotification(Intent intent) {
        if (intent == null) {
            return;
        }
        String id = intent.getStringExtra("oneplatform.notification");
        String action = intent.getStringExtra("oneplatform.action");
        if (id == null || action == null) {
            return;
        }
        intent.removeExtra("oneplatform.notification");
        intent.removeExtra("oneplatform.action");
        try {
            nativeNotification(id, action);
        } catch (UnsatisfiedLinkError e) {
            pendingNotification = id + FIELD + action;
        }
    }

    /** The notification choice that arrived before the native callbacks were bound: <code>id US action</code>, or an empty string. */
    public String opTakeNotification() {
        String p = pendingNotification;
        pendingNotification = "";
        return p;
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

    // ---- accessibility ----

    /**
     * A transparent view over the drawing surface that exposes the app's accessibility tree as virtual views (AccessibilityNodeProvider).
     * It takes no touches. The tree itself lives in the native library; each node is fetched when a service asks about it.
     */
    private static final class AxView extends View {
        private static final char SEP = '\u001f';
        private static final int FLAG_CHECKABLE = 1, FLAG_CHECKED = 2, FLAG_FOCUSABLE = 4, FLAG_FOCUSED = 8, FLAG_ENABLED = 16, FLAG_SELECTED = 32,
                FLAG_EDITABLE = 64, FLAG_PASSWORD = 128, FLAG_MULTILINE = 256, FLAG_CLICKABLE = 512, FLAG_HEADING = 1024, FLAG_EXPANDABLE = 2048,
                FLAG_EXPANDED = 4096, FLAG_INVALID = 8192, FLAG_IMPORTANT = 16384, FLAG_REQUIRED = 32768;
        private static final int ACT_CLICK = 1, ACT_FOCUS = 2, ACT_SET_TEXT = 4, ACT_SET_SELECTION = 8, ACT_INCREMENT = 16, ACT_DECREMENT = 32,
                ACT_EXPAND = 64, ACT_COLLAPSE = 128, ACT_SET_PROGRESS = 256;

        private int accessibilityFocused = -2;
        private final AccessibilityManager manager;

        AxView(Context context) {
            super(context);
            manager = (AccessibilityManager) context.getSystemService(Context.ACCESSIBILITY_SERVICE);
            setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_YES);
            setFocusable(false);
        }

        // The parts of a node as sent by the native side.
        private static String[] fields(String encoded) {
            return encoded == null ? null : encoded.split(String.valueOf(SEP), -1);
        }

        private static int num(String s) {
            try {
                return Integer.parseInt(s);
            } catch (NumberFormatException e) {
                return 0;
            }
        }

        private static float real(String s) {
            try {
                return Float.parseFloat(s);
            } catch (NumberFormatException e) {
                return 0f;
            }
        }

        private int rootId() {
            String r = nativeAxRoot();
            if (r == null) {
                return -2;
            }
            String[] p = r.split(",");
            return p.length > 0 ? num(p[0]) : -2;
        }

        void notifyChange(int kind, int id, String text) {
            if (manager == null || !manager.isEnabled()) {
                return;
            }
            int type;
            switch (kind) {
                case 1:
                    type = AccessibilityEvent.TYPE_VIEW_FOCUSED;
                    break;
                case 4:
                    type = AccessibilityEvent.TYPE_VIEW_TEXT_SELECTION_CHANGED;
                    break;
                case 5:
                    type = AccessibilityEvent.TYPE_ANNOUNCEMENT;
                    break;
                default:
                    type = AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED;
                    break;
            }
            AccessibilityEvent e = AccessibilityEvent.obtain(type);
            e.setPackageName(getContext().getPackageName());
            e.setClassName(View.class.getName());
            if (kind == 5) {
                e.getText().add(text == null ? "" : text);
            } else {
                e.setSource(this, id);
                if (kind == 2 || kind == 3) {
                    e.setContentChangeTypes(kind == 2 ? AccessibilityEvent.CONTENT_CHANGE_TYPE_SUBTREE : AccessibilityEvent.CONTENT_CHANGE_TYPE_UNDEFINED);
                }
            }
            if (getParent() != null) {
                getParent().requestSendAccessibilityEvent(this, e);
            }
        }

        @Override
        public AccessibilityNodeProvider getAccessibilityNodeProvider() {
            return provider;
        }

        private final AccessibilityNodeProvider provider = new AccessibilityNodeProvider() {
            @Override
            public AccessibilityNodeInfo createAccessibilityNodeInfo(int virtualViewId) {
                if (virtualViewId == View.NO_ID) {
                    return hostInfo();
                }
                return nodeInfo(virtualViewId);
            }

            @Override
            public boolean performAction(int virtualViewId, int action, Bundle arguments) {
                if (virtualViewId == View.NO_ID) {
                    return AxView.this.performAccessibilityAction(action, arguments);
                }
                return nodeAction(virtualViewId, action, arguments);
            }

            @Override
            public AccessibilityNodeInfo findFocus(int focus) {
                if (focus == AccessibilityNodeInfo.FOCUS_ACCESSIBILITY) {
                    return accessibilityFocused >= 0 ? nodeInfo(accessibilityFocused) : null;
                }
                String r = nativeAxRoot();
                if (r == null) {
                    return null;
                }
                String[] p = r.split(",");
                int f = p.length > 1 ? num(p[1]) : 0;
                return f > 0 ? nodeInfo(f) : null;
            }
        };

        private AccessibilityNodeInfo hostInfo() {
            AccessibilityNodeInfo info = AccessibilityNodeInfo.obtain(this);
            onInitializeAccessibilityNodeInfo(info);
            int root = rootId();
            if (root > 0) {
                info.addChild(this, root);
            }
            return info;
        }

        private AccessibilityNodeInfo nodeInfo(int id) {
            String[] f = fields(nativeAxNode(id));
            if (f == null || f.length < 19) {
                return null;
            }
            int flags = num(f[3]);
            int actions = num(f[4]);
            AccessibilityNodeInfo info = AccessibilityNodeInfo.obtain(this, id);
            info.setPackageName(getContext().getPackageName());
            info.setClassName(f[2]);
            int parent = num(f[1]);
            if (parent > 0) {
                info.setParent(this, parent);
            } else {
                info.setParent(this);
            }
            for (String c : f[18].split(",")) {
                if (c.length() > 0) {
                    info.addChild(this, num(c));
                }
            }
            // The app draws on the window's own surface, so its coordinates start at the window's corner. This view sits inside the
            // content frame, which a system bar can push down, so its own screen position would shift every node by the bar's height.
            int[] loc = new int[2];
            getRootView().getLocationOnScreen(loc);
            info.setBoundsInScreen(new Rect(loc[0] + num(f[5]), loc[1] + num(f[6]), loc[0] + num(f[7]), loc[1] + num(f[8])));
            info.setVisibleToUser(true);
            info.setEnabled((flags & FLAG_ENABLED) != 0);
            info.setCheckable((flags & FLAG_CHECKABLE) != 0);
            info.setChecked((flags & FLAG_CHECKED) != 0);
            info.setFocusable((flags & FLAG_FOCUSABLE) != 0);
            info.setFocused((flags & FLAG_FOCUSED) != 0);
            info.setSelected((flags & FLAG_SELECTED) != 0);
            info.setClickable((flags & FLAG_CLICKABLE) != 0);
            info.setPassword((flags & FLAG_PASSWORD) != 0);
            info.setEditable((flags & FLAG_EDITABLE) != 0);
            info.setMultiLine((flags & FLAG_MULTILINE) != 0);
            info.setAccessibilityFocused(accessibilityFocused == id);
            if (f[9].length() > 0 || (flags & FLAG_EDITABLE) != 0) {
                info.setText(f[9]);
            }
            if (f[10].length() > 0) {
                if ((flags & FLAG_EDITABLE) != 0 && Build.VERSION.SDK_INT >= 26) {
                    info.setHintText(f[10]);
                } else {
                    info.setContentDescription(f[10]);
                }
            }
            if (f[11].length() > 0 && Build.VERSION.SDK_INT >= 30) {
                info.setStateDescription(f[11]);
            }
            if (f[12].length() > 0) {
                info.setRangeInfo(AccessibilityNodeInfo.RangeInfo.obtain(AccessibilityNodeInfo.RangeInfo.RANGE_TYPE_FLOAT, real(f[12]), real(f[14]), real(f[13])));
            }
            if ((flags & FLAG_EDITABLE) != 0) {
                info.setTextSelection(num(f[15]), num(f[16]));
            }
            if ((flags & FLAG_HEADING) != 0 && Build.VERSION.SDK_INT >= 28) {
                info.setHeading(true);
            }
            if ((flags & FLAG_INVALID) != 0) {
                info.setContentInvalid(true);
            }
            if ((flags & FLAG_IMPORTANT) != 0 && Build.VERSION.SDK_INT >= 24) {
                info.setImportantForAccessibility(true);
            }
            if ((actions & ACT_CLICK) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_CLICK);
            }
            if ((actions & ACT_FOCUS) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_FOCUS);
            }
            if ((actions & ACT_SET_TEXT) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_SET_TEXT);
            }
            if ((actions & ACT_SET_SELECTION) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_SET_SELECTION);
            }
            if ((actions & ACT_INCREMENT) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_SCROLL_FORWARD);
            }
            if ((actions & ACT_DECREMENT) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD);
            }
            if ((actions & ACT_EXPAND) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_EXPAND);
            }
            if ((actions & ACT_COLLAPSE) != 0) {
                info.addAction(AccessibilityNodeInfo.ACTION_COLLAPSE);
            }
            if ((actions & ACT_SET_PROGRESS) != 0 && Build.VERSION.SDK_INT >= 24) {
                info.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SET_PROGRESS);
            }
            info.addAction(accessibilityFocused == id ? AccessibilityNodeInfo.ACTION_CLEAR_ACCESSIBILITY_FOCUS : AccessibilityNodeInfo.ACTION_ACCESSIBILITY_FOCUS);
            return info;
        }

        private boolean nodeAction(int id, int action, Bundle args) {
            switch (action) {
                case AccessibilityNodeInfo.ACTION_ACCESSIBILITY_FOCUS:
                    accessibilityFocused = id;
                    notifyAccessibilityFocus(id, AccessibilityEvent.TYPE_VIEW_ACCESSIBILITY_FOCUSED);
                    return true;
                case AccessibilityNodeInfo.ACTION_CLEAR_ACCESSIBILITY_FOCUS:
                    if (accessibilityFocused == id) {
                        accessibilityFocused = -2;
                    }
                    notifyAccessibilityFocus(id, AccessibilityEvent.TYPE_VIEW_ACCESSIBILITY_FOCUS_CLEARED);
                    return true;
                case AccessibilityNodeInfo.ACTION_CLICK:
                    return nativeAxPerform(id, 0, null, 0, 0);
                case AccessibilityNodeInfo.ACTION_FOCUS:
                    return nativeAxPerform(id, 1, null, 0, 0);
                case AccessibilityNodeInfo.ACTION_SCROLL_FORWARD:
                    return nativeAxPerform(id, 2, null, 0, 0);
                case AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD:
                    return nativeAxPerform(id, 3, null, 0, 0);
                case AccessibilityNodeInfo.ACTION_EXPAND:
                    return nativeAxPerform(id, 5, null, 0, 0);
                case AccessibilityNodeInfo.ACTION_COLLAPSE:
                    return nativeAxPerform(id, 6, null, 0, 0);
                case AccessibilityNodeInfo.ACTION_SET_TEXT: {
                    CharSequence t = args == null ? null : args.getCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE);
                    return nativeAxPerform(id, 4, t == null ? "" : t.toString(), 0, 0);
                }
                case AccessibilityNodeInfo.ACTION_SET_SELECTION: {
                    int start = args == null ? 0 : args.getInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, 0);
                    int end = args == null ? start : args.getInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, start);
                    return nativeAxPerform(id, 7, null, start, end);
                }
                default:
                    if (Build.VERSION.SDK_INT >= 24 && action == AccessibilityNodeInfo.AccessibilityAction.ACTION_SET_PROGRESS.getId() && args != null) {
                        float v = args.getFloat(AccessibilityNodeInfo.ACTION_ARGUMENT_PROGRESS_VALUE, 0f);
                        return nativeAxPerform(id, 4, Float.toString(v), 0, 0);
                    }
                    return false;
            }
        }

        private void notifyAccessibilityFocus(int id, int type) {
            if (manager == null || !manager.isEnabled()) {
                return;
            }
            AccessibilityEvent e = AccessibilityEvent.obtain(type);
            e.setPackageName(getContext().getPackageName());
            e.setClassName(View.class.getName());
            e.setSource(this, id);
            if (getParent() != null) {
                getParent().requestSendAccessibilityEvent(this, e);
            }
        }
    }

    // ---- autofill ----

    /**
     * A transparent view over the drawing surface that describes the app's form fields to the autofill framework as a virtual structure
     * (onProvideAutofillVirtualStructure), tells it which field has focus and what was typed, and takes the values the service fills in
     * (autofill). It takes no touches. The fields come from the native library, which gets them from the page.
     */
    private static final class AfView extends View {
        private static final char FIELD_SEP = '\u001e';
        private static final char PART_SEP = '\u001f';
        private static final int KIND_TOGGLE = 1;
        private static final int FLAG_PASSWORD = 1, FLAG_VISIBLE = 2;

        private final AutofillManager manager;
        private String[][] fields = new String[0][];
        private int focusedId = 0;

        AfView(Context context) {
            super(context);
            manager = context.getSystemService(AutofillManager.class);
            setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_YES);
            setFocusable(false);
        }

        boolean supported() {
            return manager != null && manager.isAutofillSupported();
        }

        private static int num(String s) {
            try {
                return Integer.parseInt(s);
            } catch (NumberFormatException e) {
                return 0;
            }
        }

        private static String[][] parse(String encoded) {
            if (encoded == null || encoded.isEmpty()) {
                return new String[0][];
            }
            String[] rows = encoded.split(String.valueOf(FIELD_SEP), -1);
            String[][] result = new String[rows.length][];
            for (int i = 0; i < rows.length; i++) {
                result[i] = rows[i].split(String.valueOf(PART_SEP), -1);
            }
            return result;
        }

        private static String[] find(String[][] list, int id) {
            for (String[] f : list) {
                if (f.length >= 10 && num(f[0]) == id) {
                    return f;
                }
            }
            return null;
        }

        private AutofillValue valueOf(String[] f) {
            return num(f[1]) == KIND_TOGGLE ? AutofillValue.forToggle(Boolean.parseBoolean(f[8])) : AutofillValue.forText(f[8]);
        }

        void setFields(String encoded, int focused) {
            String[][] old = fields;
            fields = parse(encoded);
            if (manager == null || !manager.isEnabled()) {
                focusedId = focused;
                return;
            }
            if (fields.length == 0) {
                if (focusedId != 0) {
                    manager.notifyViewExited(this, focusedId);
                }
                focusedId = 0;
                return;
            }
            // A value that changed since the last call (the user typed, or a fill was applied) is what the framework saves from.
            for (String[] f : fields) {
                String[] before = find(old, num(f[0]));
                if (f.length >= 10 && before != null && !f[8].equals(before[8])) {
                    manager.notifyValueChanged(this, num(f[0]), valueOf(f));
                }
            }
            if (focused != focusedId) {
                if (focusedId != 0) {
                    manager.notifyViewExited(this, focusedId);
                }
                focusedId = focused;
                String[] f = focused == 0 ? null : find(fields, focused);
                if (f != null) {
                    int x = num(f[4]), y = num(f[5]);
                    manager.notifyViewEntered(this, focused, new Rect(x, y, x + num(f[6]), y + num(f[7])));
                }
            }
        }

        void end(boolean commit) {
            if (manager != null) {
                if (commit) {
                    manager.commit();
                } else {
                    manager.cancel();
                }
            }
            focusedId = 0;
        }

        @Override
        public void onProvideAutofillVirtualStructure(ViewStructure structure, int flags) {
            structure.setClassName(getClass().getName());
            int index = structure.addChildCount(fields.length);
            for (String[] f : fields) {
                if (f.length < 10) {
                    continue;
                }
                int id = num(f[0]);
                boolean toggle = num(f[1]) == KIND_TOGGLE;
                int flagBits = num(f[3]);
                ViewStructure child = structure.newChild(index++);
                child.setAutofillId(structure.getAutofillId(), id);
                child.setId(id, getContext().getPackageName(), null, "field" + id);
                child.setClassName(toggle ? "android.widget.CheckBox" : "android.widget.EditText");
                child.setAutofillType(toggle ? View.AUTOFILL_TYPE_TOGGLE : View.AUTOFILL_TYPE_TEXT);
                if (!f[2].isEmpty()) {
                    child.setAutofillHints(new String[] { f[2] });
                }
                child.setAutofillValue(valueOf(f));
                if (!toggle) {
                    child.setInputType(InputType.TYPE_CLASS_TEXT | ((flagBits & FLAG_PASSWORD) != 0 ? InputType.TYPE_TEXT_VARIATION_PASSWORD : 0));
                }
                if (!f[9].isEmpty()) {
                    child.setHint(f[9]);
                }
                child.setVisibility((flagBits & FLAG_VISIBLE) != 0 ? View.VISIBLE : View.INVISIBLE);
                child.setFocused(id == focusedId);
                child.setEnabled(true);
                child.setDimens(num(f[4]), num(f[5]), 0, 0, num(f[6]), num(f[7]));
            }
        }

        @Override
        public void autofill(SparseArray<AutofillValue> values) {
            for (int i = 0; i < values.size(); i++) {
                int id = values.keyAt(i);
                AutofillValue v = values.valueAt(i);
                if (find(fields, id) == null) {
                    continue;
                }
                if (v.isText()) {
                    nativeAutofill(id, v.getTextValue().toString());
                } else if (v.isToggle()) {
                    nativeAutofill(id, v.getToggleValue() ? "true" : "false");
                }
            }
        }
    }
}
