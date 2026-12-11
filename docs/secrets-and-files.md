# Secret storage, and opening files with the system

Both live in `OnePlatform.Shell` and need no window or `PlatformApp`. Every call is asynchronous and may be made from any thread, except `FileOpener` on macOS, which like the rest of AppKit belongs to the main thread.

## `SecretStore`: a login token's home

```csharp
await SecretStore.SetAsync("example.org", "alice", token);
string? token = await SecretStore.GetStringAsync("example.org", "alice");   // null when nothing is stored
bool removed = await SecretStore.DeleteAsync("example.org", "alice");
```

A secret is named by a *service* (the app, or the host it logs in to) and an *account*; neither may be empty or contain NUL. Text is kept
as UTF-8; `SetAsync`/`GetAsync` take and return bytes too. Setting the same name again replaces the secret. The store is per user and
the operating system encrypts it at rest. There is never a plain-file fallback: with no store the calls throw
`ShellUnavailableException` (`Service` is `Secret storage`); ask first with `SecretStore.IsAvailableAsync()` when the app wants to
offer "remember me" only where it works. `SecretStore.IsSupported` is false only where the platform has no store at all (the browser).

A store that is there but refuses throws `SecretStoreException` with a `SecretStoreFailure`: `Denied` (the user dismissed the unlock
prompt, or access was refused), `TooLarge`, `Failed`.

| System | Where it goes | Notes |
|---|---|---|
| Linux | The freedesktop Secret Service on the session bus (GNOME Keyring, KWallet, KeePassXC), in the *default* collection | Items carry `service` and `account` attributes and the schema `org.recursiveai.OnePlatform.Secret`. The session uses the specification's `dh-ietf1024-sha256-aes128-cbc-pkcs7` key exchange (System.Security.Cryptography only), so secrets are not clear on the bus; a service without it gets `plain`. A locked collection is unlocked through the service's own prompt, which `cancellation` dismisses. With no default collection one is created, but only when storing. |
| macOS | Keychain generic password, `kSecAttrService` and `kSecAttrAccount` | The user's default (login) keychain. Items are readable by the app that made them; a re-signed app may get the Keychain's access prompt. A locked keychain in a session that cannot prompt is `Denied`. |
| iOS | Keychain generic password | `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`: usable in the background after the first unlock, never copied to another device or a backup. |
| Windows | Credential Manager generic credential, persisted for the local machine | The blob is encrypted with the user's DPAPI key, and the entry shows in Credential Manager (`OnePlatform:<service>/<account>`) where the user can remove it. At most 2560 bytes (`CRED_MAX_CREDENTIAL_BLOB_SIZE`). Chosen over raw DPAPI because it needs no file of the app's own for the ciphertext. |
| Android | An AES-256-GCM key in the Android Keystore encrypts the value; the ciphertext is in the app's private preferences | The entry name is bound to the ciphertext as authenticated data. Needs the package's `OnePlatformActivity` of this version (`build/android/OnePlatformActivity.dex`); an older one is a `MobileCapabilityException`. |
| Browser | Not available | Keep the token in an `HttpOnly` cookie the server sets. |

**iOS requirement.** The Keychain refuses an app that carries no application identifier (`errSecMissingEntitlement`, -34018), and the store then reports `ShellUnavailableException`. An app signed with a provisioning profile has one. An app for the simulator that is signed ad hoc with no entitlements does not, and the system also refuses to launch it when the entitlements are passed to `codesign --entitlements`. What works on the simulator is linking the entitlements into the executable as a `__TEXT,__entitlements` section (`-Wl,-sectcreate,__TEXT,__entitlements,<plist>` with `application-identifier` and `keychain-access-groups` set to the bundle id) and signing ad hoc as before.

## `FileOpener`: open, and show in the file manager

```csharp
await FileOpener.OpenAsync("/srv/docs/report.pdf");   // the default program; a folder opens in the file manager
await FileOpener.RevealAsync("/srv/docs/report.pdf"); // the file manager, with the file selected
```

The path must exist (`FileNotFoundException` otherwise). The calls return when the system has accepted the request, not when the
program has started. `ShellUnavailableException` (`Service` is `Opening files`) names what is missing.

| System | Open | Reveal |
|---|---|---|
| Linux | OpenURI portal `OpenFile`, with the file as a descriptor (reaches the file from a sandbox). A folder: `org.freedesktop.FileManager1.ShowFolders`, then the portal | `FileManager1.ShowItems`, then the portal's `OpenDirectory`. In a Flatpak or Snap sandbox the portal is tried first. A route that finds no service answering falls to the next; the error lists what each wanted. If the portal shows a program chooser and the user dismisses it, the call throws `OperationCanceledException` (nothing was opened); a response code other than success or cancelled is a `ShellUnavailableException` naming the code, and a request the portal leaves unanswered for five minutes is closed and ends the same way. |
| macOS | `NSWorkspace openURL:` | `activateFileViewerSelectingURLs:`. Both on the main thread; the call then runs the thread's run loop for half a second so the request is handed to Launch Services even in a program whose main loop is not running |
| Windows | `ShellExecuteW` with `open` | `SHOpenFolderAndSelectItems` |
| Android, iOS, browser | `ShellUnavailableException`: both systems open a document only through a content provider or document controller the app declares itself | same |

## Tests

`SecretStoreTests` run the client against a Secret Service written from the specification (both session kinds, a locked collection and
its prompt, a dismissed prompt, a prompt left open and cancelled, a missing default collection, an out-of-range server key) on a
private bus, and `RealKeyringTests` runs it against `gnome-keyring-daemon` with its own home and runtime folders when that is
installed. `FileOpenerTests` use fake `FileManager1` and OpenURI services. `SystemSecretAndOpenTests` run against Credential
Manager and a throwaway keychain file on Windows and macOS; the two that open a file manager window need
`ONEPLATFORM_LIVE_DESKTOP=1`.
