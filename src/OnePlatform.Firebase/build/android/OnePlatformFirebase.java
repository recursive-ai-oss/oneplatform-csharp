package dev.oneplatform;

import android.content.Context;
import android.content.SharedPreferences;
import com.google.android.gms.tasks.OnCompleteListener;
import com.google.android.gms.tasks.Task;
import com.google.firebase.FirebaseApp;
import com.google.firebase.FirebaseOptions;
import com.google.firebase.messaging.FirebaseMessaging;

/**
 * The Firebase half of push on Android, present only in an app that added the RecursiveAI.OnePlatform.Firebase package.
 * {@link OnePlatformPushReceiver} finds this class by name and asks it for registrations; tokens and messages go back through
 * the receiver's public entry points, so the managed side is the same with or without it.
 *
 * Firebase is started from values the app passes (the ones in its google-services.json) instead of from a generated resource file, and the
 * values are kept in the app's preferences so a process started by a message can start Firebase the same way.
 */
public final class OnePlatformFirebase {
    private static final String PREFS = "dev.oneplatform.firebase";

    private OnePlatformFirebase() {
    }

    /** Starts Firebase with the given values (once per process) and asks for the token. Returns an empty string once asked, or <code>!reason</code>. */
    public static String register(final Context context, String sender, String applicationId, String apiKey, String projectId) {
        final Context app = context.getApplicationContext();
        android.util.Log.i("OnePlatformFirebase", "register requested");
        boolean given = !(isEmpty(applicationId) || isEmpty(apiKey) || isEmpty(projectId));
        // Values given at build time reach Firebase as the app's string resources, and Firebase has started from them before this runs.
        if (!given && !start(app)) {
            OnePlatformPushReceiver.deliverToken(app, null, "FIREBASE_NOT_CONFIGURED");
            return "";
        }
        try {
            if (given) {
                app.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
                    .putString("sender", sender).putString("appId", applicationId).putString("apiKey", apiKey).putString("projectId", projectId).apply();
            }
            if (!start(app)) {
                return "!Firebase did not start";
            }
            FirebaseMessaging.getInstance().getToken().addOnCompleteListener(new OnCompleteListener<String>() {
                @Override
                public void onComplete(Task<String> task) {
                    if (task.isSuccessful() && task.getResult() != null) {
                        OnePlatformPushReceiver.deliverToken(app, task.getResult(), "");
                    } else {
                        android.util.Log.w("OnePlatformFirebase", "token request failed: " + task.getException());
                        OnePlatformPushReceiver.deliverToken(app, null, errorWord(task.getException()));
                    }
                }
            });
            return "";
        } catch (RuntimeException e) {
            return "!" + e;
        }
    }

    /** Deletes the token. Returns an empty string once asked, or <code>!reason</code>. */
    public static String unregister(Context context) {
        final Context app = context.getApplicationContext();
        try {
            if (!start(app)) {
                // Nothing was ever registered in this install.
                OnePlatformPushReceiver.deliverToken(app, "", "");
                return "";
            }
            FirebaseMessaging.getInstance().deleteToken().addOnCompleteListener(new OnCompleteListener<Void>() {
                @Override
                public void onComplete(Task<Void> task) {
                    OnePlatformPushReceiver.deliverToken(app, "", task.isSuccessful() ? "" : errorWord(task.getException()));
                }
            });
            return "";
        } catch (RuntimeException e) {
            return "!" + e;
        }
    }

    /** Starts Firebase from the kept values when this process has not yet. False when there are none. */
    static boolean start(Context context) {
        Context app = context.getApplicationContext();
        try {
            FirebaseApp.getInstance();
            return true;
        } catch (IllegalStateException notStarted) {
            SharedPreferences p = app.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
            String id = p.getString("appId", "");
            String key = p.getString("apiKey", "");
            String project = p.getString("projectId", "");
            if (isEmpty(id) || isEmpty(key) || isEmpty(project)) {
                return false;
            }
            FirebaseOptions options = new FirebaseOptions.Builder()
                .setApplicationId(id).setApiKey(key).setProjectId(project).setGcmSenderId(p.getString("sender", "")).build();
            return FirebaseApp.initializeApp(app, options) != null;
        }
    }

    private static boolean isEmpty(String s) {
        return s == null || s.length() == 0;
    }

    // The failure as one word or short phrase: Firebase's own message (SERVICE_NOT_AVAILABLE, TOO_MANY_REGISTRATIONS, ...) with no separators.
    private static String errorWord(Exception e) {
        String m = e == null || e.getMessage() == null ? "UNKNOWN" : e.getMessage();
        m = m.replace('\u001f', ' ').replace('\u001e', ' ').replace('\n', ' ');
        return m.length() > 200 ? m.substring(0, 200) : m;
    }
}
