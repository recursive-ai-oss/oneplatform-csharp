# Autofill and password managers

A window draws its own fields, so the system's autofill and the user's password manager know only what the app tells them. OnePlatform has one typed surface for that; each system gets what it understands, and `Window.Autofill` says exactly what that is, so an app can tell "no suggestion appeared" from "this system cannot make one".

## The API

| | |
|---|---|
| `Window.Autofill` | `AutofillCapabilities`: `Support` flags (`Hints`, `Fill`, `Save`, `Accessibility`), `Supports(AutofillHint)` and a `Note` saying what the system does instead where it does little. |
| `Window.SetAutofillFields(fields, focusedId)` | Describes the focused form: each `AutofillField` has an id, kind, `AutofillHint`, bounds in window pixels, value, label and whether it is secret. Call it when the set, a value or the focus changes. An empty list ends the session. |
| `Window.CompleteAutofill()` / `CancelAutofill()` | The form was submitted (the system may offer to save) or dropped. |
| `PlatformEventKind.AutofillFill` | The system wrote a value: `FieldId` and `Text`. Set it as if typed. |
| `TextInputOptions.Autofill` | The hint of the field being edited, for the keyboard's own suggestions (iOS, macOS). |
| `AutofillToken.Parse(string)` | The HTML `autocomplete` grammar (section 4.10.18.7.1): section, shipping or billing, contact, field name, `webauthn`. Invalid text gives `IsValid = false`, never an exception. |

`InputInjector.Autofill(windowId, fieldId, text)` and `Window.TestHooks.AutofillEnds` stand in for a system on the headless backend, which reports every capability.

## Per system

| System | Support | How |
|---|---|---|
| Android 8.0+ | Hints, Fill, Save | The activity's autofill view describes the fields as a virtual structure (`onProvideAutofillVirtualStructure`): hints, a text or toggle value, bounds, an input type that marks a password. The focused field is announced with `notifyViewEntered`, edits with `notifyValueChanged`, `CompleteAutofill` is `commit()` and `CancelAutofill` is `cancel()`. The service's fills (`autofill(SparseArray)`) arrive as `AutofillFill`. Hint words are the `View.AUTOFILL_HINT_*` and AndroidX `HintConstants` strings (`username`, `password`, `newPassword`, `smsOTPCode`, `emailAddress`, the card, address, name and phone ones). List and date fields are described as text. |
| iOS | Hints, Fill | The text input reports `textContentType` from `TextInputOptions.Autofill`; a password keyboard with no hint reports a current password, which brings the AutoFill bar over a secure field. The Passwords key opens the credential sheet over the window and a suggestion chip fills in place. What the system types into the focused field arrives as `TextInput`. Each other described field gets an invisible UIKit text field with its content type at its bounds, so the system finds the whole form: what it writes there arrives as `AutofillFill` for that field. While the sheet is up the keyboard leaves and the window does not report a height of 0 for it, so the page keeps its field. The constants are read from UIKit by name (`UITextContentTypeUsername`…), so a constant the installed iOS lacks is reported unsupported. iOS does not offer to save a password typed into an app's own text input: no `Save`. In the Simulator the sheet needs an enrolled Face ID (Features menu, or `notifyutil` `com.apple.BiometricKit.enrollmentChanged` and `com.apple.BiometricKit_Sim.pearl.match`), as it does in any app. |
| macOS | Hints, Accessibility | The content view reports `contentType` (`NSTextContentType…`, read by name) for the focused field. A password field is an `AXTextField` with subrole `AXSecureTextField`; its value and string-for-range read as bullets, its selected text is empty, and a set arrives as `AccessibleAction.SetValue`. |
| Windows | Accessibility | UI Automation: a password field has `IsPassword`, its Value pattern reads as empty and takes a set (`AccessibleAction.SetValue`). No hint vocabulary exists. |
| Linux (Wayland, X11) | None | No autofill protocol. A password manager reaches the page through the host's AT-SPI bridge (the password-text role and EditableText set); that bridge is not in this package. |
| Browser | None | The browser autofills real `<input>` elements, which the bridge in the host package owns. |

Values the system writes through accessibility are not `AutofillFill` events: they come back through the window's accessibility provider, as every other assistive technology's actions do.

## Limits

At most 500 fields per window; a value is cut at 4096 UTF-16 units and a label at 256 on the way to the system; bounds must be finite and not negative. A list that breaks a rule throws `AutofillFieldException` naming the field and changes nothing. A fill for a field id the app no longer has is dropped.
