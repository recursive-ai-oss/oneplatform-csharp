# RecursiveAI.OnePlatform.Firebase

Android push tokens and messages for apps built on [RecursiveAI.OnePlatform](https://www.nuget.org/packages/RecursiveAI.OnePlatform).

Google Play services no longer gives a current push token through the plain registration intent: a token comes only from Firebase's own client library. This package adds that library to an Android app and wires it into OnePlatform's `PushService`. The service's API does not change; `RegisterAsync` returns a real token, `TokenChanged` reports refreshes, and `MessageReceived` and `MessageOpened` deliver messages. Without this package, `PushService` on Android reports `PushFailure.NotAvailable`.

Use it only in an Android app. It has no assembly and adds nothing to other targets.

## Use

1. Add the package to the app, and give `PushConfiguration` the values from the app's `google-services.json`:

   ```csharp
   using var push = PushService.Open(new PushConfiguration
   {
       SenderId = "123456789012",                          // project_info.project_number
       FirebaseApplicationId = "1:123456789012:android:abc", // client.client_info.mobilesdk_app_id
       FirebaseApiKey = "...",                             // client.api_key.current_key
       FirebaseProjectId = "my-project",                   // project_info.project_id
   });
   var token = await push.RegisterAsync();
   ```

   The library reads no file; the values come from your own configuration.

2. In the packaging step, ask for the `OnePlatformFirebase` target with `OnePlatformAndroidHome` (an Android SDK with build-tools), `OnePlatformApplicationId` and `OnePlatformBaseManifest` (the app's manifest). It leaves:
   - `@(OnePlatformFirebaseDex)`: add each file to the APK as `classes2.dex`, `classes3.dex`, ... beside the platform activity's `classes.dex`;
   - `@(OnePlatformFirebaseResource)`: pass these to `aapt2 link` as extra inputs;
   - `$(OnePlatformMergedManifest)`: the app's manifest with the services, receivers, providers and permissions Firebase needs. Link this one.

   Do not declare `OnePlatformPushReceiver` for the cloud-messaging intents in the manifest: Firebase's receiver takes them.

The first build fetches Firebase Messaging and its dependencies, each at a pinned version and SHA-256, from Google's Maven repository and Maven Central, and keeps them in the NuGet package folder.

## Licences

The package's own code is `MIT OR Apache-2.0`. Firebase Messaging and its dependencies are Google's and others' libraries under their own licences (Apache-2.0, and the Android Software Development Kit License for the Google Play services libraries); they are fetched when the app builds and are not part of this package. See `THIRD-PARTY-NOTICES.md`. This package is not affiliated with or endorsed by Google.
