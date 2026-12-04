package dev.oneplatform.axclient;

import android.accessibilityservice.AccessibilityService;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Rect;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityNodeInfo;

/**
 * A minimal accessibility service for checking an app's accessibility tree the way a screen reader reads it. It does nothing by itself;
 * a test sends it commands as broadcasts ({@code am broadcast -a dev.oneplatform.axclient.CMD --es op dump}) and reads the answers
 * from the log tag {@code axclient}. Operations: dump (every node of the active window), click, focus, scrollf, scrollb, settext,
 * find (log whether a node with the text or description exists). Nodes are found by their text or content description.
 */
public class AxClientService extends AccessibilityService {
    private static final String TAG = "axclient";
    private int events;
    /** The package whose window the commands drive; a command can name another with the "pkg" extra. */
    private String targetPackage = "dev.oneplatform.probe";

    private final BroadcastReceiver receiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            String op = intent.getStringExtra("op");
            String text = intent.getStringExtra("text");
            String value = intent.getStringExtra("value");
            if (intent.getStringExtra("pkg") != null) {
                targetPackage = intent.getStringExtra("pkg");
            }
            try {
                run(op == null ? "dump" : op, text, value);
            } catch (RuntimeException e) {
                Log.e(TAG, "error " + e);
            }
        }
    };

    @Override
    protected void onServiceConnected() {
        IntentFilter filter = new IntentFilter("dev.oneplatform.axclient.CMD");
        if (Build.VERSION.SDK_INT >= 33) {
            registerReceiver(receiver, filter, Context.RECEIVER_EXPORTED);
        } else {
            registerReceiver(receiver, filter);
        }
        Log.i(TAG, "connected");
    }

    @Override
    public void onAccessibilityEvent(AccessibilityEvent event) {
        if (event.getEventType() == AccessibilityEvent.TYPE_ANNOUNCEMENT) {
            Log.i(TAG, "event announcement " + event.getText());
        } else if (event.getEventType() == AccessibilityEvent.TYPE_VIEW_FOCUSED || event.getEventType() == AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED) {
            events++;
            Log.i(TAG, "event " + AccessibilityEvent.eventTypeToString(event.getEventType()) + " count=" + events);
        }
    }

    @Override
    public void onInterrupt() {
    }

    private AccessibilityNodeInfo probeRoot() {
        for (android.view.accessibility.AccessibilityWindowInfo w : getWindows()) {
            AccessibilityNodeInfo r = w.getRoot();
            if (r != null && targetPackage.contentEquals(r.getPackageName())) {
                return r;
            }
        }
        return null;
    }

    private void run(String op, String text, String value) {
        AccessibilityNodeInfo root = probeRoot();
        if (root == null) {
            Log.i(TAG, op + " no-window");
            return;
        }
        if (op.equals("dump")) {
            dump(root, 0);
            return;
        }
        AccessibilityNodeInfo node = find(root, text, op.equals("settext"));
        if (node == null) {
            Log.i(TAG, op + " not-found " + text);
            return;
        }
        boolean ok;
        switch (op) {
            case "find":
                ok = true;
                break;
            case "click":
                ok = node.performAction(AccessibilityNodeInfo.ACTION_CLICK);
                break;
            case "focus":
                ok = node.performAction(AccessibilityNodeInfo.ACTION_FOCUS);
                break;
            case "a11yfocus":
                ok = node.performAction(AccessibilityNodeInfo.ACTION_ACCESSIBILITY_FOCUS);
                break;
            case "scrollf":
                ok = node.performAction(AccessibilityNodeInfo.ACTION_SCROLL_FORWARD);
                break;
            case "scrollb":
                ok = node.performAction(AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD);
                break;
            case "settext": {
                Bundle args = new Bundle();
                args.putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, value == null ? "" : value);
                ok = node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args);
                break;
            }
            default:
                ok = false;
        }
        Log.i(TAG, op + " " + ok + " " + text);
    }

    private static boolean matches(AccessibilityNodeInfo n, String text) {
        return text != null && (text.contentEquals(n.getText() == null ? "" : n.getText()) || text.contentEquals(n.getContentDescription() == null ? "" : n.getContentDescription())
                || (n.getHintText() != null && n.getHintText().toString().startsWith(text)));
    }

    // editableOnly: a label and its field can carry the same words; text can only go into the field.
    private AccessibilityNodeInfo find(AccessibilityNodeInfo n, String text, boolean editableOnly) {
        if (matches(n, text) && (!editableOnly || n.isEditable())) {
            return n;
        }
        for (int i = 0; i < n.getChildCount(); i++) {
            AccessibilityNodeInfo c = n.getChild(i);
            if (c != null) {
                AccessibilityNodeInfo r = find(c, text, editableOnly);
                if (r != null) {
                    return r;
                }
            }
        }
        return null;
    }

    private void dump(AccessibilityNodeInfo n, int depth) {
        Rect b = new Rect();
        n.getBoundsInScreen(b);
        StringBuilder acts = new StringBuilder();
        for (AccessibilityNodeInfo.AccessibilityAction a : n.getActionList()) {
            acts.append(a.getId()).append(',');
        }
        Log.i(TAG, "node d=" + depth + " class=" + n.getClassName() + " text=[" + n.getText() + "] desc=[" + n.getContentDescription() + "] hint=[" + n.getHintText()
                + "] bounds=" + b.left + "," + b.top + "," + b.right + "," + b.bottom + " click=" + n.isClickable() + " focusable=" + n.isFocusable()
                + " focused=" + n.isFocused() + " editable=" + n.isEditable() + " enabled=" + n.isEnabled() + " checked=" + n.isChecked() + " actions=" + acts);
        for (int i = 0; i < n.getChildCount(); i++) {
            AccessibilityNodeInfo c = n.getChild(i);
            if (c != null) {
                dump(c, depth + 1);
            }
        }
    }
}
