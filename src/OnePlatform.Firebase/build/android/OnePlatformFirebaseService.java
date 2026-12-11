package dev.oneplatform;

import android.os.Bundle;
import com.google.firebase.messaging.FirebaseMessagingService;
import com.google.firebase.messaging.RemoteMessage;
import java.util.Map;

/**
 * Receives Firebase Messaging's token refreshes and messages and hands them to {@link OnePlatformPushReceiver} in the shape the managed side
 * reads. Firebase itself shows a notification message while the app is away; one that arrives while the app is in front, and every
 * data message, comes here.
 */
public class OnePlatformFirebaseService extends FirebaseMessagingService {
    @Override
    public void onCreate() {
        super.onCreate();
        // A process started for a message has no registration call behind it, so Firebase starts from the values kept at the last one.
        OnePlatformFirebase.start(this);
    }

    @Override
    public void onNewToken(String token) {
        OnePlatformPushReceiver.deliverToken(this, token, "");
    }

    @Override
    public void onMessageReceived(RemoteMessage message) {
        Bundle extras = new Bundle();
        for (Map.Entry<String, String> e : message.getData().entrySet()) {
            extras.putString(e.getKey(), e.getValue());
        }
        RemoteMessage.Notification n = message.getNotification();
        if (n != null) {
            if (n.getTitle() != null) {
                extras.putString("gcm.notification.title", n.getTitle());
            }
            if (n.getBody() != null) {
                extras.putString("gcm.notification.body", n.getBody());
            }
        }
        if (message.getMessageId() != null) {
            extras.putString("google.message_id", message.getMessageId());
        }
        if (message.getCollapseKey() != null) {
            extras.putString("collapse_key", message.getCollapseKey());
        }
        OnePlatformPushReceiver.deliverMessage(this, extras);
    }
}
