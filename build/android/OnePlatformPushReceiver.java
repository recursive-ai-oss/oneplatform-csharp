package dev.oneplatform;

import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.os.Bundle;

/**
 * Push messages through Google Play services, without a vendor library. The device's push service has a public intent contract (the one
 * Android's cloud-to-device messaging documentation describes): the app sends {@code com.google.android.c2dm.intent.REGISTER} to
 * {@code com.google.android.gms} with its sender id and a PendingIntent that names the app, and the answer comes back as a broadcast,
 * {@code com.google.android.c2dm.intent.REGISTRATION}, with {@code registration_id} or {@code error}. Messages arrive as
 * {@code com.google.android.c2dm.intent.RECEIVE} broadcasts whose extras are the message.
 *
 * The app declares this class as a receiver in its manifest (OnePlatform.MobileHosting lists the entry) so a message can start the process.
 * What reaches the managed side goes through the natives of OnePlatformActivity; when the native library is not loaded (the process was
 * started for the broadcast alone) it is kept in the app's preferences and handed over by OnePlatformActivity.opTakePush.
 */
public class OnePlatformPushReceiver extends BroadcastReceiver {
    private static final String GMS = "com.google.android.gms";
    private static final String PREFS = "dev.oneplatform.push";
    private static final String QUEUE = "queue";
    private static final char FIELD = '\u001f';
    private static final char RECORD = '\u001e';
    private static final int MAX_QUEUE = 50;
    private static final int MAX_JSON = 128 * 1024;

    /** True while the activity is in front: a message is then the app's to show, as with any foreground message. */
    static volatile boolean foreground;

    /** The class of the optional Firebase adapter package, present only in an app that added it. */
    private static final String ADAPTER = "dev.oneplatform.OnePlatformFirebase";

    /**
     * Asks for a registration token. With the Firebase adapter in the app the request goes to it (Firebase's own client is the only way to a
     * current token); without it, Play services' plain registration intent is used. The spec is the sender id, then the Firebase application
     * id, API key and project id, each after U+001F. Returns an empty string once asked, or <code>!reason</code>.
     */
    static String register(Context context, String spec) {
        String[] f = spec.split(String.valueOf(FIELD), -1);
        try {
            Class<?> adapter = Class.forName(ADAPTER);
            return (String) adapter.getMethod("register", Context.class, String.class, String.class, String.class, String.class)
                .invoke(null, context, f[0], f.length > 1 ? f[1] : "", f.length > 2 ? f[2] : "", f.length > 3 ? f[3] : "");
        } catch (ClassNotFoundException e) {
            return send(context, "com.google.android.c2dm.intent.REGISTER", f[0]);
        } catch (ReflectiveOperationException | LinkageError e) {
            // A LinkageError means the adapter is there but a library it needs is not: say so instead of ending the app.
            return "!" + e;
        }
    }

    /** Drops the registration (through the adapter when there is one). Returns an empty string once asked, or <code>!reason</code>. */
    static String unregister(Context context) {
        try {
            return (String) Class.forName(ADAPTER).getMethod("unregister", Context.class).invoke(null, context);
        } catch (ClassNotFoundException e) {
            return send(context, "com.google.android.c2dm.intent.UNREGISTER", null);
        } catch (ReflectiveOperationException | LinkageError e) {
            return "!" + e;
        }
    }

    /** The extras of a message or launch intent as JSON text, or null when there is nothing the app can read. */
    static String extrasJson(Bundle extras) {
        return toJson(extras);
    }

    private static String send(Context context, String action, String sender) {
        try {
            Intent intent = new Intent(action);
            intent.setPackage(GMS);
            // The PendingIntent only tells Play services which app is asking; it is never sent.
            intent.putExtra("app", PendingIntent.getBroadcast(context, 0, new Intent(), PendingIntent.FLAG_IMMUTABLE));
            if (sender != null) {
                intent.putExtra("sender", sender);
            }
            ComponentName started = context.startService(intent);
            return started == null ? "!Google Play services is not installed or does not offer its push service to this app" : "";
        } catch (RuntimeException e) {
            return "!" + e;
        }
    }

    /**
     * For an adapter that gets tokens and messages by another route (a library the app brings itself): hands a registration token, or
     * an error word, to the app exactly as a registration broadcast would.
     */
    public static void deliverToken(Context context, String token, String error) {
        deliver(context, "t" + FIELD + (token == null ? "" : token) + FIELD + (error == null ? "" : error));
    }

    /**
     * For an adapter: hands a message to the app as a receive broadcast would. The keys are those of the broadcast's extras
     * ({@code gcm.notification.title}, {@code gcm.notification.body}, {@code google.message_id}, {@code collapse_key}, and the app's own data keys).
     */
    public static void deliverMessage(Context context, Bundle extras) {
        String json = toJson(extras);
        if (json == null) {
            return;
        }
        if (!foreground && hasNotification(extras)) {
            post(context, json, extras);
        } else {
            deliver(context, "m" + FIELD + json);
        }
    }

    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null || intent.getAction() == null) {
            return;
        }
        String action = intent.getAction();
        if ("com.google.android.c2dm.intent.REGISTRATION".equals(action)) {
            String token = intent.getStringExtra("registration_id");
            String error = intent.getStringExtra("error");
            if (intent.getStringExtra("unregistered") != null) {
                token = "";
                error = "";
            }
            deliver(context, "t" + FIELD + (token == null ? "" : token) + FIELD + (error == null ? "" : error));
        } else if ("com.google.android.c2dm.intent.RECEIVE".equals(action)) {
            // A notification message while the app is away goes to the shade; choosing it brings the app up with the message.
            deliverMessage(context, intent.getExtras());
        }
    }

    /** The activity was started from a push notification: hand the message to the app as an opened one. */
    static void opened(Context context, String json) {
        deliver(context, "o" + FIELD + json);
    }

    private static void deliver(Context context, String record) {
        try {
            int at = record.indexOf(FIELD);
            String kind = record.substring(0, at);
            String rest = record.substring(at + 1);
            if (kind.equals("t")) {
                int split = rest.indexOf(FIELD);
                OnePlatformActivity.nativePushToken(rest.substring(0, split), rest.substring(split + 1));
            } else {
                OnePlatformActivity.nativePush(rest, kind.equals("o") ? 1 : 0);
            }
        } catch (UnsatisfiedLinkError e) {
            enqueue(context, record);
        }
    }

    private static synchronized void enqueue(Context context, String record) {
        SharedPreferences prefs = context.getApplicationContext().getSharedPreferences(PREFS, Context.MODE_PRIVATE);
        String old = prefs.getString(QUEUE, "");
        String[] entries = old.length() == 0 ? new String[0] : old.split(String.valueOf(RECORD));
        StringBuilder all = new StringBuilder();
        for (int i = Math.max(0, entries.length - (MAX_QUEUE - 1)); i < entries.length; i++) {
            all.append(entries[i]).append(RECORD);
        }
        all.append(record);
        prefs.edit().putString(QUEUE, all.toString()).commit();
    }

    /** Everything kept while the native library was not there, as records joined by U+001E, and empties the queue. */
    static synchronized String take(Context context) {
        SharedPreferences prefs = context.getApplicationContext().getSharedPreferences(PREFS, Context.MODE_PRIVATE);
        String all = prefs.getString(QUEUE, "");
        if (all.length() > 0) {
            prefs.edit().remove(QUEUE).commit();
        }
        return all;
    }

    private static boolean hasNotification(Bundle extras) {
        return extras != null && (extras.containsKey("gcm.notification.title") || extras.containsKey("gcm.notification.body"));
    }

    private static String toJson(Bundle extras) {
        if (extras == null) {
            return null;
        }
        try {
            org.json.JSONObject o = new org.json.JSONObject();
            for (String key : extras.keySet()) {
                Object v = extras.get(key);
                if (v instanceof String || v instanceof Number || v instanceof Boolean) {
                    o.put(key, v);
                }
            }
            String s = o.toString();
            return s.length() > MAX_JSON ? null : s;
        } catch (org.json.JSONException e) {
            return null;
        }
    }

    private static void post(Context context, String json, Bundle extras) {
        try {
            android.app.NotificationManager nm = (android.app.NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
            Intent launch = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
            if (nm == null || launch == null) {
                return;
            }
            nm.createNotificationChannel(new android.app.NotificationChannel("oneplatform.push", "Notifications", android.app.NotificationManager.IMPORTANCE_DEFAULT));
            launch.putExtra("oneplatform.push", json);
            int icon = context.getApplicationInfo().icon != 0 ? context.getApplicationInfo().icon : android.R.drawable.ic_dialog_info;
            String id = extras.getString("google.message_id", String.valueOf(System.nanoTime()));
            android.app.Notification n = new android.app.Notification.Builder(context, "oneplatform.push")
                .setSmallIcon(icon)
                .setContentTitle(extras.getString("gcm.notification.title"))
                .setContentText(extras.getString("gcm.notification.body"))
                .setAutoCancel(true)
                .setContentIntent(PendingIntent.getActivity(context, id.hashCode(), launch, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE))
                .build();
            nm.notify(id, 2, n);
        } catch (RuntimeException e) {
            // A notification the system will not show is not worth failing the broadcast.
        }
    }
}
