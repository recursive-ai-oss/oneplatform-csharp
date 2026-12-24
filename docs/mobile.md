# Phones and tablets (Android and iOS)

The Android and iOS backends give an app host what the desktop backends give it, through the same public types: `PlatformApp`, `Window`,
`PlatformEvent`, `InputInjector`. The app draws only when something changed; between events the loop sleeps (idle CPU is zero).

## Hosting

Both hosts are NativeAOT programs. Reference the package and publish for `linux-bionic-arm64` / `linux-bionic-x64` (Android) or
`ios-arm64` / `iossimulator-arm64` (iOS); the package's targets file does the rest: it selects NativeAOT, generates the entry shim that
calls your `Main` (set `OnePlatformMain` if it is not `global::Program.Main`), and on Android points the compiler at the NDK
(`ANDROID_NDK` or `AndroidNdkPath`). Packaging into an APK or an app bundle is the packager's job; `MobileHosting` lists what it must
write.

### The first restore needs a few lines in the app's project file

A package's build files reach a project only after the first restore has finished, so that restore cannot see what this package's targets
say about iOS and Android: `dotnet publish -r ios-arm64` fails with NETSDK1203 (the SDK does not list iOS as a NativeAOT target) and
`-r linux-bionic-arm64` with NETSDK1112 (the runtime pack was not downloaded). Nothing a package ships can change that, because the
package is not there yet. Put the lines for your platform in the app's `.csproj`; once restore has run, the package's own targets take over (a
target of the same name replaces yours, so nothing is downloaded twice).

iOS:

```xml
<PropertyGroup Condition="$(RuntimeIdentifier.StartsWith('ios'))"><PublishAot>true</PublishAot></PropertyGroup>
<Target Name="OnePlatformIosPacks" BeforeTargets="ProcessFrameworkReferences" Condition="$(RuntimeIdentifier.StartsWith('ios'))">
  <ItemGroup>
    <KnownILCompilerPack Update="Microsoft.DotNet.ILCompiler" ILCompilerRuntimeIdentifiers="%(ILCompilerRuntimeIdentifiers);ios-arm64;iossimulator-arm64" />
  </ItemGroup>
</Target>
```

Android:

```xml
<PropertyGroup Condition="$(RuntimeIdentifier.StartsWith('linux-bionic'))"><PublishAot>true</PublishAot></PropertyGroup>
<Target Name="OnePlatformRestoreBionic" BeforeTargets="CollectPackageDownloads" Condition="$(RuntimeIdentifier.StartsWith('linux-bionic'))">
  <!-- The packs' version is that of the compiler for the app's target framework, which can be older than the SDK. -->
  <ItemGroup>
    <_CompilerPack Include="@(KnownILCompilerPack)" Condition="'%(KnownILCompilerPack.TargetFramework)' == 'net$(_TargetFrameworkVersionWithoutV)'" />
  </ItemGroup>
  <PropertyGroup>
    <_CompilerVersion>@(_CompilerPack->'%(ILCompilerPackVersion)')</_CompilerVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageDownload Condition="'$(_IsPublishing)' != 'true'" Include="runtime.$(NETCoreSdkPortableRuntimeIdentifier).Microsoft.DotNet.ILCompiler" Version="[$(_CompilerVersion)]" />
    <PackageDownload Include="Microsoft.NETCore.App.Runtime.NativeAOT.$(RuntimeIdentifier)" Version="[$(_CompilerVersion)]" />
  </ItemGroup>
</Target>
```

A packaging tool that publishes for the app can instead pass the same two things on the command line (`-p:PublishAot=true`) and a targets file
through `CustomAfterMicrosoftCommonTargets`, which restore does evaluate.

### Android

- The activity class is `dev.oneplatform.OnePlatformActivity` (`MobileHosting.AndroidActivityClass`). It carries the input connection, the
  keyboard height, clipboard, open-URL and share hooks. A plain `NativeActivity` still runs the app, but those calls then throw
  `MobileCapabilityException` naming the class.
- It ships prebuilt: `build/android/OnePlatformActivity.dex` in the package (MSBuild property `OnePlatformActivityDex`). Add the file to the
  APK as `classes.dex`, or as the next `classesN.dex` beside the app's own. The app developer needs no JDK. The Java source,
  `build/android/OnePlatformActivity.java`, ships beside it. The dex is built when OnePlatform is packed, by `tools/build-activity-dex.sh`
  (`javac --release 8` and the Android SDK's `d8`); the same source and tool versions give the same bytes.
- Manifest values: `MobileHosting.AndroidConfigChanges` (`android:configChanges`, so rotation and size changes arrive as events instead of
  recreating the activity), `AndroidWindowSoftInputMode` (`adjustNothing`: the app lays itself out around `Window.KeyboardHeight`),
  `AndroidEnableOnBackInvokedCallback` (`false`: Back arrives as `BackRequested`), the `android.app.lib_name` meta-data naming your library,
  minimum API `MobileHosting.AndroidMinSdk` (26).
- A NativeAOT app has no OpenSSL on Android, so `HttpClient` over https, `SHA256` and `RandomNumberGenerator` end the process: use `PlatformHttp.CreateHandler()` and `PlatformCrypto` instead (`docs/network-and-crypto.md`). The manifest needs the `INTERNET` permission.
- With target SDK 35 the window is edge-to-edge: `Window.SafeArea` is how the app keeps clear of the system bars.

### iOS

- `MobileHosting.IosInfoPlistKeys()` gives the Info.plist keys (scene manifest naming `OnePlatformSceneDelegate`, orientations, full
  screen, status-bar appearance). The executable's `Main` is the generated `OnePlatformIosEntry`, which runs `IosAppHost.Run`; your `Main`
  runs on its own thread once the window exists.
- The scale is `UIScreen.nativeScale`, so `Window.Scale` is 2 or 3 on current devices.

## Input

- **Touch** arrives as pointer events with `PointerType` `Touch`, a stable per-finger `PointerId` and `IsPrimary` (the first finger down is
  primary, as in the Pointer Events specification); down, move, up and cancel. Pen and mouse (iPad pointer, Android mouse) arrive with their own
  `PointerKind`, and `Pressure` where the system reports it.
- **Soft keyboard**: `Window.SetTextInput(true, options, x, y, width, height)` shows it for the field at that rectangle and
  `SetTextInput(false)` hides it. `TextInputOptions` carries `KeyboardType` (text, email, number, url, password), `ReturnKey` and
  `Autocorrect` (off by default: an app field wants what was typed). Composition arrives as `TextComposition` (preedit text and cursor)
  followed by `TextInput` (commit). Hardware keyboards arrive as ordinary key events.
- **Keyboard and insets**: `KeyboardChanged` carries the height the keyboard covers from the bottom edge; `Window.KeyboardHeight`,
  `ContentInsets` (safe area plus keyboard) and `VisibleArea` give the layout. `SafeAreaChanged` reports notches, bars and the home
  indicator. On iOS a floating or undocked keyboard covers nothing, so `KeyboardHeight` is 0 for it. `WindowInsets` holds the arithmetic (`Combine`, `Remaining`, `ScrollToReveal`). Below Android 11 the keyboard height comes from the
  window's visible frame, an approximation that includes any system bar changes.
- **System bars**: visible by default. `WindowOptions.SystemBars` and `Window.SetSystemBars(SystemBars.Hidden)` hide the status and navigation
  bars (Android) or the status bar, home indicator and edge gestures (iOS). On Android `SafeArea` follows; on an iPhone with a camera cut-out it keeps the cut-out's inset (top 62 pt on an iPhone 17) and the home indicator's, whether or not the bars are shown.
- **Status-bar style**: `WindowOptions.SystemBarStyle` and `Window.SetSystemBarStyle(SystemBarStyle.LightContent | DarkContent | Auto)` pick the
  colour of the status bar's icons and text (and Android's navigation bar) to contrast with what the app draws behind them. `Auto` leaves
  the system's choice. Android uses the activity (`WindowInsetsController` appearance, `systemUiVisibility` before API 30; an activity
  from before this call throws `MobileCapabilityException` for a style other than `Auto`); iOS sets `preferredStatusBarStyle`. Desktop
  windows ignore it without error.

## Lifecycle

`AppLifecycle` (`Paused`, `Resumed`, `LowMemory`), `SurfaceLost` and `SurfaceCreated` (the app must stop drawing between them; Android also
destroys the surface when the app goes to the background), `WindowResized`, `WindowScaleChanged`, `OrientationChanged` (`ScreenOrientation`),
`BackRequested` (Android's Back button and gesture). Nothing is drawn while in the background.

Back follows Android's navigation guidance: `BackRequested` goes to the app first. When the app has nothing to go back to and closes its last window, the activity finishes and the task leaves the foreground (the launcher or the previous app shows). The process can stay cached for a while; a later launch starts the app anew.

The window extends into the display cut-out (`layoutInDisplayCutoutMode` always, or short edges before Android 11) and the bar colours are transparent, so the page is never covered by a black status-bar strip; `Window.SafeArea` includes the cut-out, so content keeps clear of it. The accessibility bridge reports node bounds from the window's corner, the origin of the surface the app draws on.

## Presenting pixels

`Window.PresentPixels` draws a BGRA image on Android (`ANativeWindow_lock`) and iOS (a layer over the Metal layer), so a device without a
usable GPU path still shows the app. `CanPresentPixels` says whether it will work. The overload with dirty rectangles locks only that region on Android; iOS takes the whole image.

## Open an address and share

- `PlatformApp.OpenUrl(url)` opens an `http`, `https`, `mailto` or `tel` address in the system's handler: an `ACTION_VIEW` intent on
  Android, `UIApplication.open` on iOS. It also works on desktops: the XDG OpenURI portal on Linux, `ShellExecute` on Windows,
  `NSWorkspace` on macOS (`ShellUnavailableException` when the portal or a handler is missing).
- `PlatformApp.Share(new ShareRequest(text, title))` shows the share sheet (Android chooser, iOS activity sheet) for text. Desktops have none
  and throw `MobileCapabilityException`. `PlatformApp.ShareAsync` also takes an address and files and says how the share ended; see
  [share.md](share.md).
- A missing capability is always a typed exception naming what was expected, never a silent no-op.

## File pickers and notifications

`MobileShell.Open()` (namespace `OnePlatform.Shell`) is the phone's counterpart of the desktop dialogs and notification services, with the same option and result types: `FileChooserOptions`, `FileChooserResult`, `DesktopNotification` and `ActionInvoked(id, action)`. Call it from the app thread. It throws `MobileCapabilityException` on a desktop, or on Android when the activity was built before these hooks.

| | Android | iOS |
|---|---|---|
| Open files | `ACTION_OPEN_DOCUMENT` (`CATEGORY_OPENABLE`, `EXTRA_ALLOW_MULTIPLE`, `EXTRA_MIME_TYPES`) | `UIDocumentPickerViewController` opening content types, not as a copy; images and videos only go to `PHPickerViewController` |
| Save | `ACTION_CREATE_DOCUMENT` with `EXTRA_TITLE` | an empty file of the suggested name is made, then `UIDocumentPickerViewController` exports a copy of it to where the user chooses |
| Folder | `ACTION_OPEN_DOCUMENT_TREE` | the document picker with `public.folder` |
| Access | `ContentResolver.openFileDescriptor`, detached into a seekable `FileStream`; `persist: true` takes the persistable grant | the file URL; `startAccessingSecurityScopedResource` when picked, stopped by `PickedFile.Dispose` (a folder's scope covers what `List` returns); photo-picker copies live in the temporary folder |
| Notifications | `NotificationManager`, one channel per priority; the notification and each button are `PendingIntent`s to the activity (single top) | `UNUserNotificationCenter`; the action names travel in the notification's `userInfo`, so a tap that starts the app is still understood; shown also while the app is in front |
| Permission | `POST_NOTIFICATIONS` on API 33+ (declare it in the manifest), asked once | `requestAuthorization`, asked once |

A `PickedFile` is not a path. Android documents have none (`PickedFile.Path` is null); read and write through `OpenRead`/`OpenWrite`. Its name never contains a separator, and the picker's reply is bounded and malformed records are dropped, since a document provider is another app.

**Filters.** A phone's picker takes types, not patterns. `*.ext` globs and MIME types (with `image/*` style wildcards) are used; when `CurrentFilter` is set only it applies, otherwise the union of all filters. `*`, `*.*` and `*/*` lift the restriction; any other glob throws `ArgumentException`. Filter names, title, accept label, `Modal` and parent windows have no place in the system sheets and are ignored; `CurrentFolder` is the picker's starting point only where the system takes one (a `content://` address on Android, a path on iOS). Android lets a provider show non-matching files greyed out, and a save's first filter entry types the new file. iOS Save names a file without an extension after the first filter extension.

**Reopening after a restart.** Pick with `persist: true` and keep `PickedFile.PersistentAddress` (a string safe to store anywhere). In a later run, `MobileShell.ReopenAsync(address)` gives the item back with its current name, size and type, readable and writable as before; no picker is shown. `ForgetAsync(address)` gives the grant back, and `ListPersistedAsync()` lists what the system still holds, to find forgotten grants or stay under the cap.

| | Android | iOS |
|---|---|---|
| Address | the document's `content://` address | `bookmark:` and a security-scoped bookmark (`bookmarkData`) as base64 |
| Kept by | `takePersistableUriPermission`; the system's list (`getPersistedUriPermissions`) holds it across restarts | the app: the bookmark is only data, so the app stores the address |
| Reopen | checks the grant is still held, then the document answers a query | `URLByResolvingBookmarkData`, then `startAccessingSecurityScopedResource` until the item is disposed; a stale bookmark is replaced and the new address is in `PersistentAddress` |
| List | every persisted grant of the app | empty (nothing to list) |
| Forget | `releasePersistableUriPermission` | nothing to release; drop the stored address |
| Cap | 512 grants per app (128 before Android 11): past it a pick still works but has no address and `PersistProblem` is `LimitReached` | none |

A failure to reopen is `PersistedAccessException` with `Problem`: `Revoked` (the grant is gone: given back, revoked by the user, app data cleared, or evicted from the cap), `NotFound` (the grant holds but the file or folder is gone), `Invalid` (not an address this platform made). `PersistProblem` on a fresh pick says why no address came back: `LimitReached`, or `NotSupported` for a provider that offers no lasting grants (and for iOS photo-picker copies, which are temporary). Addresses and the provider's error text are bounded before use. Desktops need nothing: a path stays valid, and sandboxed macOS apps are not covered yet.

**Notifications.** `IconName` has no meaning on a phone (the app's icon is used); `Priority` picks the Android channel (a channel fixes the importance, so the user can change it in settings) and iOS has no counterpart. Showing asks for permission once; a refusal, or a policy that forbids it, throws `NotificationPermissionException` with the `PermissionStatus`. A notification chosen while the app was not running is delivered to `ActionInvoked` right after `Open`. Android needs a launch mode that delivers the intent to a running activity: the notification's intent carries `FLAG_ACTIVITY_SINGLE_TOP | FLAG_ACTIVITY_CLEAR_TOP`, which is enough for the default and `singleTask`.

Checks: `tests/OnePlatform.MobileProbe/android/shell-check.sh` drives the system pickers and the notification shade on an emulator; `ios/shell-check.sh` does the same on a simulator.

## Form pickers: dates, times, choices and colours

What a phone user expects from `<input type=date>`, `<select>` and `<input type=color>`: the system's own picker, not a popup the size of a desktop one. `SystemPickers` (in `OnePlatform.Shell`) and `ColorChooser` give them; call them from the app thread. Every one completes with `null` (or a cancelled `ColorChooserResult`) when the user backs out; a system that has none throws `ShellUnavailableException` through the task, and `SystemPickers.IsAvailable` and `ColorChooser.IsAvailable` say beforehand. One pick at a time per kind of sheet (`InvalidOperationException` otherwise).

```csharp
var day = await SystemPickers.PickDateTimeAsync(new DateTimePickerOptions { Kind = DateTimePickerKind.DateTime, Initial = DateTime.Now, Min = DateTime.Today });
var one = await SystemPickers.PickOptionAsync(["Small", "Medium", "Large"], selected: 1);
var some = await SystemPickers.PickOptionsAsync(new OptionPickerOptions { Items = [new("Red"), new("Green", Disabled: true), new("Pine", Group: "Trees")], Multiple = true });
var colour = await ColorChooser.PickAsync(new ColorChooserOptions { Initial = new ColorRgba(255, 0, 0) });
```

| | Android | iOS | Desktops |
|---|---|---|---|
| Date | `DatePickerDialog` | `UIDatePicker` (inline calendar) in a sheet with Cancel and Done | not available |
| Time | `TimePickerDialog` (clock; 12 or 24 hour as the user's setting) | `UIDatePicker` wheels | not available |
| Date and time | the date dialog, then the time dialog; backing out of either cancels | one sheet with the calendar and a time control | not available |
| Month, week | the day dialog; the answer is the first of the month, or the Monday of the ISO week, at 00:00 | the same | not available |
| One choice | `AlertDialog` list, the first tap on an enabled row answers | a sheet with a table, the first tap answers | not available |
| Several | `AlertDialog` list with check boxes, OK or Cancel | the table with check marks, Done or Cancel | not available |
| Groups, disabled items | heading rows; disabled rows are grey and cannot be chosen | table sections; disabled rows are grey and refuse selection | not available |
| Colour | a dialog of the package's activity (a swatch and a slider per channel and, with `AllowAlpha`, opacity; Android has no colour dialog of its own) | `UIColorPickerViewController`; closing without a change is cancelled | `ColorChooser`: Windows, macOS; Linux has none |
| Popover anchor | ignored | on an iPad a popover pointing at `Anchor` (window pixels); phones show a sheet | |

Details: `DateTimePickerOptions.Initial`, `Min` and `Max` are wall-clock times and the answer has `DateTimeKind.Unspecified`: iOS pickers run in GMT so the reading comes back unchanged in any time zone. `StepSeconds` sets the minute granularity: iOS offers divisors of an hour up to 30 minutes, Android's clock has no step, so the answer is rounded to the nearest step on both. A `Date` answer keeps the time of `Initial`, a `Time` answer its date. `Min` and `Max` limit the days in the picker and clamp the answer. Items and answers are bounded (`SystemPickers.MaxOptions`) and an answer the system could not have given (an index out of range, a disabled item) is `ShellUnavailableException`, never a wrong value. Cancelling the token takes an iOS sheet down; an Android dialog stays until the user closes it and its answer is dropped.

Desktops have no system date or option sheet that suits a window (portals offer none, Win32 has only the date control that lives inside a window, macOS's `NSDatePicker` is an embedded control), so apps keep their own popup there; `SystemPickers.IsAvailable` is the switch. The Android picks need the package's `OnePlatformActivity.dex` of this version (`MobileCapabilityException` otherwise).

Checks: `tests/OnePlatform.MobileProbe/android/picker-check.sh` (emulator) and `ios/picker-check.sh` (simulator) open each picker through the probe's `--shell date|time|datetime|month|week|option|optionsmany|color`, work it through uiautomator or XCUITest, and read the answer back, including Cancel, the back key and a swipe down.

## Camera, position and "confirm it's you"

Three services with typed errors, in `OnePlatform.Shell`. A refusal is never a silent empty result: it is a `PermissionDeniedException` (camera, location) or a `UserPresenceResult` (the prompt).

| | Android | iOS | macOS | Linux | Windows |
|---|---|---|---|---|---|
| Photo or video: `MobileShell.CaptureAsync(CaptureOptions?)` | `ACTION_IMAGE_CAPTURE` / `ACTION_VIDEO_CAPTURE` into a new media-store item (API 29+; no storage permission) | `UIImagePickerController`, camera source | not offered | not offered | not offered |
| Position: `Geolocation.GetCurrentAsync`, `Geolocation.Watch` | `LocationManager`, GPS and network providers (no Google services) | `CLLocationManager`, when-in-use | `CLLocationManager` | GeoClue2 on the system bus | typed "not available" |
| Confirm it's you: `UserPresence.ConfirmAsync` | `android.hardware.biometrics.BiometricPrompt` (API 28+; `USE_BIOMETRIC`) | `LAContext` (`NSFaceIDUsageDescription`) | `LAContext` | `NotAvailable` | `NotAvailable` |

**Camera.** The camera screen is the system's; there is no live preview inside the app. `CaptureAsync` returns a `PickedFile` (name, size, `image/jpeg` or a video type, `OpenRead`) or null when the user backed out. Unless `CaptureOptions.SaveToLibrary` is set the file is the app's alone and is deleted when the `PickedFile` is disposed. Duration limit and camera side are requests the camera app may ignore. A device with no camera (the iOS simulator) or no camera app throws `ShellUnavailableException` saying so; `OpenFileAsync` with an image filter is the photo-library alternative. The Android manifest declares `CAMERA` only if the app wants the prompt (an app that does not declare it needs no grant to use the camera app); iOS needs `NSCameraUsageDescription` and, with `SaveToLibrary`, `NSPhotoLibraryAddUsageDescription`.

**Position.** The members of `GeoPosition` are those of the W3C `GeolocationCoordinates` plus the timestamp (accuracy in metres, altitude, heading in degrees from north, speed in metres per second; null where the system does not know), and `GeolocationOptions` has `EnableHighAccuracy`, `Timeout` and `MaximumAge`, so a browser host maps one to one: `GetCurrentAsync` is `getCurrentPosition`, `Watch` plus disposing the `GeoWatch` is `watchPosition` and `clearWatch`. The first prompt is the system's; a refusal is a `PermissionDeniedException`. Android needs `ACCESS_FINE_LOCATION` in the manifest, iOS `NSLocationWhenInUseUsageDescription`. Callbacks of a watch run on a thread the platform picks (the main thread on Apple systems, the app thread on Android, a worker on Linux): post to your own loop. On Linux the service is GeoClue2; `GeolocationOptions.DesktopId` names the app to it (default: the executable's name), and its agent asks the user. Without GeoClue the answer is `ShellUnavailableException` ("the GeoClue2 location service is not running"), with no service on Windows the same.

**Confirm it's you.** `UserPresence.ConfirmAsync(reason, options)` shows the system prompt with the reason and ends as `Success`, `Cancelled`, `NotEnrolled`, `NotAvailable` or `LockedOut`. A face or finger that does not match is not a result: Android keeps the prompt open until the user cancels or the sensor locks out (`LockedOut`); iOS shows "Face Not Recognized" with Try Again and Cancel, and answers `Cancelled` when the user chooses Cancel. `CanConfirm` asks without showing anything. `UserPresenceOptions.AllowDeviceCredential` also accepts the device PIN. Call it from the app thread on phones.

Checks: `tests/OnePlatform.MobileProbe/android/` and `ios/sensors-check.sh` (probe modes `capture`, `locate`, `watch`, `bio`).

## Push notifications

`PushService` registers the device for push, hands the app its token and delivers what the app's server sends. Create it once on the app thread with `PushService.Open(new PushConfiguration { SenderId = "..." })`; every event is raised on the app thread.

```csharp
using var push = PushService.Open(new PushConfiguration { SenderId = "123456789012" }); // iOS ignores the sender id
push.TokenChanged += t => Upload(t.Provider, t.Value);      // a refresh later arrives here too
push.MessageReceived += m => Show(m.Title, m.Body, m.Data); // the app is running
push.MessageOpened += m => Route(m.Data);                   // the user chose the notification (also the one that started the app)
var token = await push.RegisterAsync();                    // asks for the notification permission the first time
```

`PushMessage` has the same shape on both phones: `Title`, `Body`, the app's own `Data` (values that are not text are their JSON), `Badge` and `Sound` (iOS), `CollapseKey`, `MessageId`, `IsSilent` for a message with no title and body, and `RawJson`, the message as the system delivered it. Bookkeeping keys of the push networks are not in `Data`.

| | In front | Away | Not running |
|---|---|---|---|
| Message with a title or body | `MessageReceived`; iOS shows the banner and Android nothing, unless `ShowInForeground` says otherwise | the system shows it; choosing it raises `MessageOpened` | the same, and the choice starts the app: `MessageOpened` arrives right after `Open` |
| Data only | `MessageReceived` | `MessageReceived` while the process lives | Android keeps it and delivers it at the next start. iOS starts the app only for a message with `content-available` and the `remote-notification` background mode, and delivers it then |

`PushService.ShowInForeground` is the app's choice for a message with a title or body that arrives in front: a `Func<PushMessage, bool>` called on the app thread, per message, just before `MessageReceived`. True shows it (iOS: banner and list; Android: an ordinary notification of the app, whose tap brings the app up without raising `MessageOpened`), false keeps it to `MessageReceived` (iOS answers the notification centre with no presentation). Unset leaves the platform's default. `DesktopNotification.ShowWhileAppInFront` is the same choice for the app's own notifications on iOS and macOS.

Failures: `NotificationPermissionException` when the user refused notifications (pass `requestPermission: false` to register for data-only messages without asking), and `PushException` whose `Failure` says what to do: `NotAvailable` (no Google Play services or no Google account on the device; an iOS app signed without the push capability), `NotConfigured` (no or unknown sender id), `Temporary` (the push service did not answer; try later), `Rejected` (`Code` holds the system's word).

### iOS

The app author's part is the Push Notifications capability: the signed entitlements must carry `aps-environment`, `development` for builds run from Xcode and `production` for TestFlight and the App Store. Without it the system answers `NSCocoaErrorDomain` 3000 and `RegisterAsync` throws `PushException` (`NotAvailable`). Add `remote-notification` to `UIBackgroundModes` in the Info.plist to receive `content-available` messages in the background. The token is the lower-case hex of the device token, which is what an APNs sender takes. The notification centre's delegate is set while the app launches, so a notification that starts the app is delivered; the application delegate's token, failure and remote-notification callbacks are part of the class `IosAppHost` registers.

### Android

**A current token comes only from Firebase's own client library.** Google Play services answers the plain registration route (the `com.google.android.c2dm.intent.REGISTER` intent of the old cloud-to-device messaging) with `DEPRECATED_ENDPOINT`, and Firebase's client protocol is documented only as the library. So Android push has two modes:

- **With the `RecursiveAI.OnePlatform.Firebase` package** (the usual choice): its build step adds Google's Firebase Messaging library to the APK, and `RegisterAsync` returns a real FCM token. Give `PushConfiguration` the values from `google-services.json`: `SenderId` (`project_number`), `FirebaseApplicationId` (`mobilesdk_app_id`), `FirebaseApiKey` (`current_key`; it names the project and is not a secret) and `FirebaseProjectId` (`project_id`). The library reads no file; a packager can instead write them as the string resources `google_app_id`, `google_api_key`, `gcm_defaultSenderId` and `project_id`, which Firebase starts from at process start (needed for a notification message to start a stopped app; `PushConfiguration` may then leave them out). Missing Firebase values, in both places, are `PushFailure.NotConfigured` with the code `FIREBASE_NOT_CONFIGURED`. The package's `PACKAGE.md` says how a packager adds its dex files, resources and merged manifest. In this mode **do not declare `OnePlatformPushReceiver` for the cloud-messaging intents**: Firebase's receiver takes them and the package's `OnePlatformFirebaseService` hands tokens and messages to `PushService`. A notification message that arrives while the app is away is shown by Firebase (the app's icon, Firebase's default channel); choosing it opens the launcher activity and raises `MessageOpened` with the message's data (the title and body are not in the launch intent, so they are null there). A message that arrives while the app is in front, and every data message, is `MessageReceived`; a data message for a process that is not running is kept and delivered at the next start.
- **Without it**, `RegisterAsync` reports `PushException` with `PushFailure.NotAvailable` (code `DEPRECATED_ENDPOINT`). The receiving side below still works for an app that brings Firebase's library itself: it feeds the service through two public entry points of `OnePlatformPushReceiver`, `deliverToken(context, token, error)` from its token callback and `deliverMessage(context, extras)` from its message callback (the extras use the receive broadcast's keys: `gcm.notification.title`, `gcm.notification.body`, `google.message_id`, `collapse_key`, plus the app's own data keys).

The app author's part for the receiving side without the Firebase package:

```xml
<uses-permission android:name="com.google.android.c2dm.permission.RECEIVE" />
<uses-permission android:name="android.permission.POST_NOTIFICATIONS" />
<queries><package android:name="com.google.android.gms" /></queries>
<receiver android:name="dev.oneplatform.OnePlatformPushReceiver" android:exported="true"
          android:permission="com.google.android.c2dm.permission.SEND">
  <intent-filter>
    <action android:name="com.google.android.c2dm.intent.RECEIVE" />
    <action android:name="com.google.android.c2dm.intent.REGISTRATION" />
    <category android:name="your.package.name" />
  </intent-filter>
</receiver>
```

`SenderId` is the Firebase project number (`project_number` in `google-services.json`); the library reads no file. The receiver shows a message with a title or body in the shade while the app is away (channel `oneplatform.push`, the app's icon; choosing it opens the launcher activity) and passes everything else to the app. Registration errors map to `PushFailure`: `SERVICE_NOT_AVAILABLE` is `Temporary`, `INVALID_SENDER` and `FIREBASE_NOT_CONFIGURED` `NotConfigured`, `DEPRECATED_ENDPOINT`, `ACCOUNT_MISSING` and `AUTHENTICATION_FAILED` `NotAvailable`, the rest `Rejected`.

## Testing: input injection

`InputInjector` (`PlatformApp.Injector`) posts through the same path real input takes inside the app: `TouchDown/Move/Up/Cancel`, `Tap`,
`Swipe`, `Pinch`, `Text`, `Composition`, `KeyboardChanged`, `OrientationChanged`, `SafeAreaChanged`. With the headless backend these run
on any machine, so touch tracking, insets and composition logic are tested without a device. `PlatformApp.NativeCommand` carries a few
iOS-only test commands (`describe`, `orientation`, `text_insert`, `text_mark`, `text_unmark`, `text_delete`). `orientation` takes UIKit's names (`landscape-left` is UIKit's `landscapeLeft`, which `Window.Orientation` reports as `ScreenOrientation.LandscapeRight`, because `ScreenOrientation` names the side the top of the portrait screen turns towards, as on Android).

`tests/OnePlatform.MobileProbe` is a small app that logs every event as a `probe:` line (logcat on Android, stdout on iOS) and has buttons for
each keyboard type, the clipboard, open-URL, share, composition and system bars. `android/` and `ios/` hold the scripts that build it into an
APK or an app bundle and, on Android, drive it on an emulator.

## Console output on iOS

The runtime's console on iOS goes to the system log. The host also writes standard output and error to file descriptor 1, so a launcher
that gives the app a stdout (`simctl launch --console`, or a debugger) sees it, and to `Documents/oneplatform-stdout.txt`. (On the current simulator, `simctl launch --stdout=<file>` creates no file for any app, so use `--console` or read the Documents copy.)
