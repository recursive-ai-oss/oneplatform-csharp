# Context menus and the text edit menu

Two services show the operating system's own menus, so they look and behave native. Ask first whether the platform has them; where it does not, the app draws its own menu and opens it from the same events.

## Popup menu (desktop)

```csharp
if (window.IsContextMenuSupported)
{
    var result = await window.ShowContextMenuAsync(
    [
        new NativeMenuItem(1, "Cut") { Accelerator = "Ctrl+X" },
        new NativeMenuItem(2, "Copy") { Accelerator = "Ctrl+C" },
        new NativeMenuItem(3, "Paste") { Enabled = false },
        NativeMenuItem.Separator,
        new NativeMenuItem("Arrange", [new NativeMenuItem(10, "Left") { Checked = true }, new NativeMenuItem(11, "Right")]),
    ], x, y);                       // window pixels, as in pointer events
    if (result.IsChosen) Run(result.Id);
}
```

- `ShowContextMenuAsync` returns a task at once and completes with `ContextMenuResult`: `Chosen` with the item's id, or `Dismissed` (Escape, a click elsewhere, the window closing, or the `CancellationToken` being cancelled).
- Ids are above 0 and unique in the whole menu. A separator has no id; a submenu parent is made with `new NativeMenuItem(label, items)` and has none. Submenus nest 8 deep at most. A bad menu throws `ArgumentException` before anything opens.
- One menu at a time per window; a second call throws `InvalidOperationException`.
- `Accelerator` is display text only; the menu does not listen for the keys.
- Position and the pointer: `x` and `y` are in the same window pixels as pointer event positions. The menu's top-left corner is placed there and kept on screen by the system.

| System | How | `IsContextMenuSupported` |
|---|---|---|
| Windows | `TrackPopupMenuEx` on the window, opened from a message posted to it, so the call returns at once. While the menu is open the system's menu loop runs inside the window's message dispatch: input events still arrive, but the app does not draw. | true |
| macOS | `NSMenu popUpMenuPositioningItem:atLocation:inView:` from the backend's pump, after the call returned. Same remark: the tracking loop runs inside the pump. | true |
| X11, Wayland, browser, Android, iOS | No menu service for apps to call. `ShowContextMenuAsync` throws `ContextMenuUnavailableException`; draw the menu in the app. | false |

## Asking for a menu: `PlatformEventKind.ContextMenuRequested`

Every backend raises it for the same user gestures, so one handler opens the menu (the native one where supported, the app's own elsewhere):

- the keyboard's Menu key, or Shift+F10 (no `IsRepeat`): `X` and `Y` are `NaN`: open the menu at the caret or the focused item;
- a right click: `X`, `Y` are the pointer's place. Windows raises it when the button is released, macOS (also for a control-click) and the others when it goes down, which is each system's own convention;
- the `KeyDown` or `PointerButtonDown` that caused it still arrives first, unchanged.

A long press is the app's to recognise: touch events carry `PlatformEvent.TimestampMs` (a monotonic clock in milliseconds), `PlatformInput.LongPressTimeout` is the system's delay (Android's touch-and-hold setting, 500 ms elsewhere), and `Haptics.Play(HapticKind.SelectionChanged)` is the system's selection feedback (iOS `UISelectionFeedbackGenerator`, Android text-handle feedback).

## Floating text edit menu (phones)

The menu that appears over a selected word: Cut, Copy, Paste, Select All, and optionally Share and Look Up, plus items of the app's own.

```csharp
if (window.IsTextEditMenuSupported)
{
    window.TextEditMenuChosen += choice => Apply(choice.Action, choice.CustomId);
    window.TextEditMenuDismissed += () => ClearSelectionHandles();
    window.ShowTextEditMenu(
        new TextEditMenu(TextEditActions.Cut | TextEditActions.Copy | TextEditActions.Paste | TextEditActions.SelectAll | TextEditActions.Share,
                         [new TextEditMenuItem(100, "Translate")]),
        selectionBounds);           // ScreenRect in window pixels, the same space as pointer positions
}
```

- Call `ShowTextEditMenu` again while it is up to move it (the anchor changed) or change the offered actions; `HideTextEditMenu` closes it without raising `TextEditMenuDismissed`.
- The events run on the app thread. A pick closes the menu. The app does the work: `Copy` and `Cut` write `Clipboard`, `Paste` reads it, `Share` can call `PlatformApp.Share`, and `LookUp` is the app's to carry out (iOS has no public call that takes the text, so the app shows its own dictionary view or hands the word to a web search).
- Standard actions a platform does not have are left out without an error: Look Up on Android. `IsTextEditMenuSupported` is a separate check; where it is false `ShowTextEditMenu` throws `TextEditMenuUnavailableException`.
- Custom item ids are 100 or more and unique.

| System | How |
|---|---|
| Android | A floating `ActionMode` (`View.startActionMode(callback, ActionMode.TYPE_FLOATING)`), `onGetContentRect` giving the anchor and `invalidateContentRect` when it moves. Needs the package's activity (`OnePlatformActivity`); a plain `NativeActivity` makes `IsTextEditMenuSupported` false. |
| iOS 16 and later | A `UIEditMenuInteraction` on the app's view; the standard items use UIKit's own localised words. |
| Everything else | Not available. |

## Testing menus

`Window.TestHooks` (a `WindowTestHooks`) lists what a window has open and picks without a click or a touch, for automated tests and an app's test harness: `OpenContextMenu`, `ChooseContextMenuItem(id)`, `DismissContextMenu()`, `OpenTextEditMenu`, `ChooseTextEditAction(choice)`, `DismissTextEditMenu()`. A choice runs through the real menu where there is one (on Windows and macOS the menu loop is ended from a message to the window, so the hooks may be called from any thread), and a disabled or absent item is refused with `false`.

The headless backend has no menu service, so by default both services report not available. With `ONEPLATFORM_HEADLESS_MENUS=1` a headless window acts as if both existed and keeps the menu open until a hook picks, so an app's menu logic can be driven without a window system.

On iOS the control command `edit_menu` (`PlatformApp.NativeCommand`) reports the floating menu (`state`) or runs a visible action the way a tap does (`choose:<id>`; ids 1 to 6 are Cut, Copy, Paste, Select All, Share, Look Up), for a simulator that cannot tap.
