package dev.oneplatform.testautofill;

import android.app.assist.AssistStructure;
import android.os.CancellationSignal;
import android.service.autofill.AutofillService;
import android.service.autofill.Dataset;
import android.service.autofill.FillCallback;
import android.service.autofill.FillContext;
import android.service.autofill.FillRequest;
import android.service.autofill.FillResponse;
import android.service.autofill.SaveCallback;
import android.service.autofill.SaveInfo;
import android.service.autofill.SaveRequest;
import android.util.Log;
import android.view.autofill.AutofillId;
import android.view.autofill.AutofillValue;
import android.widget.RemoteViews;
import java.util.ArrayList;
import java.util.List;

/**
 * A stand-in for a password manager, for checking an app's autofill by hand: it holds one made-up credential, offers it for any field
 * hinted "username" and "password", and logs what it was asked and what it was asked to save (never the values). Holds nothing else.
 */
public class TestAutofillService extends AutofillService {
    private static final String TAG = "testautofill";
    private static final String USER = "tester@example.test";
    private static final String PASSWORD = "correct horse battery";

    @Override
    public void onFillRequest(FillRequest request, CancellationSignal cancel, FillCallback callback) {
        List<FillContext> contexts = request.getFillContexts();
        AssistStructure structure = contexts.get(contexts.size() - 1).getStructure();
        List<AutofillId> users = new ArrayList<>();
        List<AutofillId> passwords = new ArrayList<>();
        for (int i = 0; i < structure.getWindowNodeCount(); i++) {
            walk(structure.getWindowNodeAt(i).getRootViewNode(), users, passwords);
        }
        Log.i(TAG, "fill request: usernames=" + users.size() + " passwords=" + passwords.size());
        if (users.isEmpty() && passwords.isEmpty()) {
            callback.onSuccess(null);
            return;
        }
        RemoteViews view = new RemoteViews(getPackageName(), android.R.layout.simple_list_item_1);
        view.setTextViewText(android.R.id.text1, "Test credential " + USER);
        Dataset.Builder dataset = new Dataset.Builder(view);
        for (AutofillId id : users) {
            dataset.setValue(id, AutofillValue.forText(USER));
        }
        for (AutofillId id : passwords) {
            dataset.setValue(id, AutofillValue.forText(PASSWORD));
        }
        FillResponse.Builder response = new FillResponse.Builder().addDataset(dataset.build());
        List<AutofillId> required = new ArrayList<>(passwords);
        if (!required.isEmpty()) {
            SaveInfo.Builder save = new SaveInfo.Builder(SaveInfo.SAVE_DATA_TYPE_USERNAME | SaveInfo.SAVE_DATA_TYPE_PASSWORD, required.toArray(new AutofillId[0]));
            if (!users.isEmpty()) {
                save.setOptionalIds(users.toArray(new AutofillId[0]));
            }
            response.setSaveInfo(save.build());
        }
        callback.onSuccess(response.build());
    }

    private static void walk(AssistStructure.ViewNode node, List<AutofillId> users, List<AutofillId> passwords) {
        String[] hints = node.getAutofillHints();
        if (hints != null && node.getAutofillId() != null) {
            for (String h : hints) {
                if ("username".equals(h) || "emailAddress".equals(h)) {
                    users.add(node.getAutofillId());
                } else if ("password".equals(h)) {
                    passwords.add(node.getAutofillId());
                }
            }
        }
        for (int i = 0; i < node.getChildCount(); i++) {
            walk(node.getChildAt(i), users, passwords);
        }
    }

    @Override
    public void onSaveRequest(SaveRequest request, SaveCallback callback) {
        List<FillContext> contexts = request.getFillContexts();
        AssistStructure structure = contexts.get(contexts.size() - 1).getStructure();
        int[] counts = new int[2];
        for (int i = 0; i < structure.getWindowNodeCount(); i++) {
            count(structure.getWindowNodeAt(i).getRootViewNode(), counts);
        }
        Log.i(TAG, "save request: fields with text=" + counts[0] + " password fields with text=" + counts[1]);
        callback.onSuccess();
    }

    private static void count(AssistStructure.ViewNode node, int[] counts) {
        AutofillValue v = node.getAutofillValue();
        if (v != null && v.isText() && v.getTextValue().length() > 0) {
            counts[0]++;
            String[] hints = node.getAutofillHints();
            if (hints != null && java.util.Arrays.asList(hints).contains("password")) {
                counts[1]++;
            }
        }
        for (int i = 0; i < node.getChildCount(); i++) {
            count(node.getChildAt(i), counts);
        }
    }
}
