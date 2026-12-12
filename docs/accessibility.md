# Accessibility

A window can give assistive technologies (screen readers, switch control, voice control) a tree of accessible nodes and report changes to it.
The API is the same on every platform and knows nothing of any UI engine: the app describes nodes, the platform bridge turns them into the
system's own objects. macOS (NSAccessibility), Windows (UI Automation), iOS (UIAccessibility) and Android (`AccessibilityNodeProvider`, when the app runs in the
platform activity) are bridged; on Linux and in the browser OnePlatform keeps the provider and nothing in it reads it
(`WindowAccessibility.IsSupported` is false).

## The model

`window.Accessibility` (a `WindowAccessibility`) holds an `IAccessibilityProvider`:

| Member | Meaning |
|---|---|
| `RootId` | the node standing for the window's content |
| `GetNode(id)` | an `AccessibleNode` picture of one node, or null when it is gone |
| `FocusedId` | the node with keyboard focus, or 0 |
| `HitTest(x, y)` | the deepest node at a point in window pixels, or 0 |
| `Perform(id, action, args)` | an action an assistive technology asked for |

An `AccessibleNode` has an app-chosen `Id` (positive, stable for as long as the thing exists), `ParentId`, `Role`, `Name`, `Description`,
`Value`, a numeric `NumberValue`/`Minimum`/`Maximum`, `States`, `Actions`, `Bounds` (window pixels, origin top left, as pointer positions
are), `Children`, `Level`, and for text fields `Text` with `SelectionStart`/`SelectionEnd` in UTF-16 units (equal means a caret).
Actions are `Press`, `Focus`, `Increment`, `Decrement`, `SetValue`, `Expand`, `Collapse` and `SetSelection`; only those a node lists in
`Actions` are ever asked for.

Everything runs on the UI thread. The provider owns the tree and answers from its current state; nodes may be fresh objects on every call.

## Pull, not push

Setting `Provider` costs nothing. The platform builds its objects only when an assistive technology asks, and `IsActive` turns true (and
`Activated` fires) at the first request. Until then the `Notify…` methods return at once, so an app can call them on every change. Once active
they queue, and `Flush()` merges the queue and tells the system once: repeats are sent once, a structure change covers the name, value, state
and selection changes of nodes under it, only the last focus change is kept, announcements all stay in order. Nothing runs at idle: no timer,
no thread, no polling.

Notifications: `NotifyFocusChanged`, `NotifyStructureChanged`, `NotifyNameChanged`, `NotifyValueChanged`, `NotifyStatesChanged`,
`NotifySelectionChanged`, `NotifyLiveRegionChanged` for a live region whose content changed, and `Announce(text, priority)` for speech that belongs to no node.

## macOS (NSAccessibility)

The window's content view stands for the root node: it is an accessibility element with the root's role, label and children, and answers
`accessibilityFocusedUIElement` and `accessibilityHitTest:`. Every other node is an `NSAccessibilityElement` subclass instance made the first
time the node is asked for and kept, the same object for that node id, until the node disappears (then `AXUIElementDestroyed` is posted and it
is released). Its properties are read from the provider on each query, so they are never stale. Frames are converted from window pixels to
screen points with AppKit's own view, window and screen conversions.

AppKit decides which actions an element advertises from which of `accessibilityPerformPress`, `…Increment` and `…Decrement` its class
overrides, so there are four element classes (none, press, adjust, both) and a node that gains or loses an action gets an element of the right
class. Values: check boxes, switches and toggle buttons report 0, 1 or 2 (mixed); ranges report numbers with minimum and maximum; text
fields report their text, selection range, selected text and ranges for strings. Setting a value, focus, expansion or a selection range from
a client reaches `Perform` (a range is clamped to the text first, since it comes from outside).

Role mapping (the macOS column of the Core Accessibility API Mappings; names are the values of the `NSAccessibility…Role` and `…Subrole`
constants):

| `AccessibleRole` | AX role | AX subrole |
|---|---|---|
| Button | AXButton | |
| ToggleButton | AXCheckBox | AXToggle |
| MenuButton | AXPopUpButton | |
| Link | AXLink | |
| CheckBox | AXCheckBox | |
| Switch | AXCheckBox | AXSwitch |
| RadioButton / RadioGroup | AXRadioButton / AXRadioGroup | |
| TextField (multiline: TextArea) | AXTextField (AXTextArea) | |
| SearchField | AXTextField | AXSearchField |
| ComboBox | AXComboBox | |
| ListBox / Option | AXList / AXStaticText | |
| List / ListItem | AXList / AXGroup | AXContentList / |
| Menu, MenuBar, MenuItem (and its check and radio forms) | AXMenu, AXMenuBar, AXMenuItem | |
| Slider / SpinButton | AXSlider / AXIncrementor | |
| ProgressBar / Meter | AXProgressIndicator / AXLevelIndicator | / AXMeter |
| Tab / TabList / TabPanel | AXRadioButton / AXTabGroup / AXGroup | AXTabButton / / AXTabPanel |
| Table / Row / Cell, ColumnHeader, RowHeader | AXTable / AXRow / AXCell | |
| Tree / TreeItem | AXOutline / AXRow | / AXOutlineRow |
| Toolbar, Separator, ScrollBar | AXToolbar, AXSplitter, AXScrollBar | |
| Image, Heading, StaticText | AXImage, AXHeading, AXStaticText | |
| Group, Generic, Paragraph | AXGroup | AXApplicationGroup (Group only) |
| Document, Article | AXGroup | AXDocument, AXDocumentArticle |
| Dialog, AlertDialog, Alert, Status, Tooltip | AXGroup | AXApplicationDialog, …AlertDialog, …Alert, …Status, AXUserInterfaceTooltip |
| Navigation, Main, Banner, ContentInfo, Complementary, Region, Search, Form | AXGroup | AXLandmarkNavigation, …Main, …Banner, …ContentInfo, …Complementary, …Region, …Search, …Form |

Choices that differ from the table or fill a gap in it:
- The name is exposed as `accessibilityLabel` (AXDescription), not `accessibilityTitle` (the table says AXTitle). Custom AppKit elements
  use the label and VoiceOver reads it the same; giving both would be read twice. A `StaticText` has no label: its text is its value.
- The description is `accessibilityHelp`. The table asks for AXCustomContent (`aria-description`), which is not done.
- `AXIdentifier` is `oneplatform-<id>`, which helps tests and automation find a node.
- Notifications: focus → `AXFocusedUIElementChanged`; structure → `AXLayoutChanged`; name → `AXTitleChanged`; value → `AXValueChanged`;
  text selection → `AXSelectedTextChanged`; a state change → `AXValueChanged` for checkable roles, `AXRowExpanded`/`AXRowCollapsed` for
  expandable nodes and `AXSelectedChildrenChanged` on the parent for selectable ones; announcements → `AXAnnouncementRequested` with the
  priority (polite 50, assertive 90). Notifications are posted only for nodes that already have an element: a client cannot know the others.

## A Windows UI Automation adapter

The provider interface is enough for one. A UIA provider needs, per node, from `AccessibleNode`: `IRawElementProviderSimple` properties
(ControlType from the role per the UIA column of the same mapping tables, Name, HelpText, IsEnabled, HasKeyboardFocus, IsKeyboardFocusable,
BoundingRectangle in screen pixels, AutomationId from the id) and the patterns the node's `Actions` and role imply (Invoke for Press, Value
and RangeValue for `Value`/`NumberValue`, Toggle for Checked/Mixed, ExpandCollapse, SelectionItem, Text for fields with `Text` and the
selection). `IRawElementProviderFragment` navigation (parent, first/last child, siblings) comes from `ParentId` and `Children`; the fragment
root is the root node answering WM_GETOBJECT on the window, with `ElementProviderFromPoint` from `HitTest` and `GetFocus` from `FocusedId`.
Events map one to one: focus → `UiaRaiseAutomationEvent(AutomationFocusChanged)`, structure →
`UiaRaiseStructureChangedEvent`, name/value/state → `UiaRaiseAutomationPropertyChangedEvent`, announcement →
`UiaRaiseNotificationEvent`. Lazy pull fits: UIA only calls the provider once a client has asked, and `IsActive` can be set from the first
WM_GETOBJECT. Two additions would help: a way for the platform to ask the app whether a node is still alive (the provider's `GetNode` null
already says that), and bounds in screen pixels, which the window already converts.

## Testing

`CocoaAccessibilityTests` open a window and send the NSAccessibility messages to the content view and its elements from inside the process, so
no Accessibility permission is involved. `tests/OnePlatform.AxProof` is the out-of-process check: `host <stop-file>` opens a window with a
small tree and `client <pid>` reads and operates it through the AXUIElement API as a screen reader would, and prints the notifications the
system delivered. The client needs the Accessibility permission for whatever runs it (`AXIsProcessTrusted`), and exits with a message when it
has none. Notifications cannot be observed in-process: macOS delivers them to out-of-process observers only, so the in-process tests record
what the bridge hands to AppKit.

## Windows (UI Automation)

A Win32 window answers `WM_GETOBJECT` for `UiaRootObjectId` with the provider's root node (`UiaReturnRawElementProvider`). Setting a provider
still costs nothing: the first request is what makes `IsActive` true, every other element is made the first time UI Automation navigates to
it (and is the same object for that node id until the node goes away), and events are raised only while `UiaClientsAreListening` says a client
listens. The COM interfaces are source-generated (`[GeneratedComInterface]`/`[GeneratedComClass]`), so the bridge is NativeAOT- and
trim-clean; the only native calls are `UIAutomationCore.dll`, `oleaut32.dll` and `user32.dll`.

- **Threads.** UI Automation calls providers on threads of its own. Each call is carried to the window's thread with a sent message
  (`SendMessageTimeout`, 5 s), so `IAccessibilityProvider` is only ever used on the UI thread; a call that cannot get there in time fails with
  an error HRESULT, and so does one whose provider throws. The app's loop must pump messages (any `PumpEvents` does).
- **The root is the window.** UI Automation merges the provider's root with the window's own element: it stays a Window and keeps the
  window's title unless the root node has a `Name` (the root's role and control type are not used), and the app's nodes are its children.
- **Coordinates.** `Bounds` (window pixels) become screen pixels through `ClientToScreen`; `ElementProviderFromPoint` converts the other way and
  asks `HitTest`. `IsOffscreen` is true for an empty rectangle or one outside the client area.
- **Properties:** control type, Name, HelpText (the node's `Description`), AutomationId (the node id), IsEnabled, IsKeyboardFocusable,
  HasKeyboardFocus, IsOffscreen, IsPassword, IsRequiredForForm, IsControlElement/IsContentElement (anonymous generic nodes are neither),
  FrameworkId (`OnePlatform`), landmark type and localized landmark type for the landmark roles, heading level. A localized control type is
  given only where the role is more specific than its control type (switch, heading, dialog, landmarks...), in English; for the rest UI
  Automation names the control type in the user's language.
- **Roles** follow the UIA column of Core-AAM 1.2. The localized control type is set only where the table names one; a blank is UI
  Automation's own word for the control type, in the user's language.

  | Role | Control type | Localized control type | Also |
  |---|---|---|---|
  | Button, MenuButton | Button | | |
  | ToggleButton | Button | toggle button | Toggle pattern |
  | Switch | Button | toggleswitch | Toggle pattern |
  | CheckBox | CheckBox | | Toggle pattern |
  | RadioButton | RadioButton | | SelectionItem pattern |
  | Link | Hyperlink | | |
  | Image | Image | | |
  | TextField, TextArea | Edit | | Value pattern |
  | SearchField | Edit | search box | Value pattern |
  | ComboBox | ComboBox | | |
  | ListBox, List, RadioGroup | List | | |
  | Option, ListItem | ListItem | | SelectionItem pattern when selectable |
  | Menu, MenuBar | Menu, MenuBar | | |
  | MenuItem, MenuItemCheckBox, MenuItemRadio | MenuItem | | |
  | Slider, SpinButton | Slider, Spinner | | RangeValue pattern |
  | ProgressBar | ProgressBar | | RangeValue pattern |
  | Meter | ProgressBar | meter | RangeValue pattern |
  | Tab, TabList, TabPanel | TabItem, Tab, Pane | | |
  | Table | Table | | |
  | Row | DataItem | row | |
  | Cell | DataItem | item | |
  | ColumnHeader | DataItem | column header | |
  | RowHeader | HeaderItem | | |
  | Tree, TreeItem | Tree, TreeItem | | |
  | Toolbar, Separator, ScrollBar, Tooltip | ToolBar, Separator, ScrollBar, ToolTip | | |
  | Dialog | Pane | dialog | |
  | AlertDialog | Pane | alert dialog | |
  | Alert | Group | alert | LiveSetting assertive (2) |
  | Status | Group | status | LiveSetting polite (1) |
  | StaticText, Paragraph | Text | | |
  | Heading | Text | heading | heading level |
  | Document | Document | | |
  | Article | Group | article | |
  | Navigation, Main, Search, Form | Group | the role's own name | LandmarkType Navigation (80003), Main (80002), Search (80004), Form (80001) |
  | Banner, ContentInfo, Complementary, Region | Group | the role's own name | LandmarkType Custom (80000) with the same text as LocalizedLandmarkType |
  | Group, Generic | Group | | |

  A form or region with no `Name` is no landmark: it has no landmark type. The managed `System.Windows.Automation` client cannot read the
  landmark and live-setting properties (it does not know their ids); read them through `IUIAutomation` with `GetCurrentPropertyValue`.
- **Patterns**, chosen from the role, states and actions: Invoke (`Press`, when no more specific pattern applies), Toggle (check box, switch,
  toggle button, check menu item; `Press` toggles), Value (text roles, or any node with `SetValue`; a password reads as empty), RangeValue
  (nodes with a number; small step is a hundredth and large step a tenth of the range, a write outside the range is refused),
  ExpandCollapse (`Expandable` or `Expand`/`Collapse`), SelectionItem (radio button, tab, option, radio menu item, and selectable list items,
  tree items, rows and cells; `Select` performs `Press`, else `SetSelection`, and selection is single). Disabled nodes refuse actions
  (`UIA_E_ELEMENTNOTENABLED`). The containers offer no Selection pattern, and there are no Text, Scroll, Grid or Table patterns yet.
- **Events** from `Flush()`: focus (`AutomationFocusChanged`), structure (`ChildrenInvalidated`), property changes (Name; Value or RangeValue
  value; for a state change every state-derived property the node has, as the batch cannot say which moved: IsEnabled, IsKeyboardFocusable,
  ToggleState, ExpandCollapseState, IsSelected, Value.IsReadOnly), the SelectionItem `ElementSelected` event, and announcements as
  `UiaRaiseNotificationEvent` (polite speech is queued in order; assertive speech is important and replaces what is queued).
- UI Automation asks a provider to focus an element before it runs a pattern on it, so a client's `Invoke` arrives as `Focus` then `Press`.

**Live regions.** `AccessibleNode.Live` says whether a node is a live region and how urgently it speaks (`aria-live`, per Core-AAM: `Default` leaves it to the role, where an alert is assertive and a status message polite; `Off` turns a role's liveness off; a `log` is a group with `Polite`). On Windows it is the UIA `LiveSetting` property (`UIA_LiveSettingPropertyId`, 30135; 0 off, 1 polite, 2 assertive), and `NotifyLiveRegionChanged(id)` raises `UIA_LiveRegionChangedEventId` (20024) on that node. An app that reports live regions this way can also `Announce` the new text, for readers that follow notifications instead. macOS has no live-region attribute in Apple's NSAccessibility documentation, so a live region there is spoken through `Announce` only; iOS likewise; Android sends a content-changed event for the node.

`tests/OnePlatform.UiaProof` serves a window with a button, a check box, a text field, a slider and a list; `tools/uia/client.ps1` is a
black-box UI Automation client (the framework's own `UIAutomationClient`) that walks it, hit-tests it, acts through the patterns and checks
the events, `tools/uia/listen.ps1` (run by `run-listen.ps1`, with the host's `--changes` switch) is a client that only listens, as a screen reader does before it has asked the app anything, and checks that the app's own name, selection and expand changes arrive as events, and `tools/uia/run-guest.ps1` runs the first client in a Windows desktop session and saves a screenshot, `live.ps1` (run by `run-live.ps1`, with the host's `--live` switch) reads the `LiveSetting` of live regions through the `IUIAutomation` COM interface and listens for `LiveRegionChanged` while the host changes them, `aot-guest.ps1` runs the NativeAOT smoke app, and `narrator-guest.ps1` runs Narrator beside the window (`-Repo` names the checkout and `-Out` the folder for logs and captures).

## iOS (UIAccessibility) and Android (AccessibilityNodeProvider)

Both bridges work the same way: the system asks on its UI thread, the provider belongs to the app thread, so the bridge keeps a snapshot of the tree. The first question after a provider is set makes the app thread build it (the UI thread waits at most 1.5 s, and the app's event loop wakes for it); every `WindowAccessibility.Flush` rebuilds it and tells the system what changed. Actions are carried out on the app thread and answered to the system. Nothing runs at idle.

- **iOS.** The app's view is the accessibility container. Elements are the nodes with something to say or do (controls, text, headings, images), in reading order; a control's own parts are not separate elements. A container is left out when an element sits somewhere below it (that element carries the content, so nothing is read twice); a container with a name or text and no element below it is an element itself, so a named paragraph with no children is read. Android exposes every node with its own text, so it has no such gap. Roles become `UIAccessibilityTrait`s (button, link, image, header, static text, search field, adjustable, selected, not enabled, toggle button); a checkable's value is `1` or `0`, a field's is its text (bullets for a password). Frames are in points. Activating a text field focuses it. The focused text field is represented by the view the keyboard types into, because UI tests and assistive technologies look for the element that has keyboard focus. Notifications: layout changed (structure, focus) and announcements.
- **Android.** `OnePlatformActivity` adds a transparent full-size view whose `AccessibilityNodeProvider` serves the tree as virtual views (the view itself is the host, the provider's root is its only child). Roles become widget class names (`Button`, `CheckBox`, `Switch`, `EditText`, `SeekBar`, `TextView`…), with checkable, checked, focusable, editable, password, heading and range information; a field's name is its hint text and its text is what was typed. Actions: click, focus, set text, set selection, scroll forward and backward (increment and decrement), expand, collapse, set progress, accessibility focus. Events: content changed, view focused, text selection changed, announcement. The bridge exists only when the app runs in `OnePlatformActivity`; a plain `NativeActivity` reports `IsSupported` false.

### iOS: states and actions with no UIKit trait

UIKit has traits for button, link, image, header, selected, not enabled and so on, and nothing for the rest. Each provider state and action reaches UIKit like this (the words are fixed, lower case, English):

| Provider | UIKit |
|---|---|
| `Focused` | `accessibilityElementIsFocused` answers true for the node the provider reports as focused (`FocusedId` or the `Focused` state). A change of focus posts `UIAccessibilityLayoutChangedNotification` with the element, which moves VoiceOver's cursor to it. |
| `Focusable` | **Not exposed, on purpose.** Every node with something to say or do is served as an element (`isAccessibilityElement`), and VoiceOver has no notion of a focusable element apart from that: it moves through all of them. The state stays visible in `Focus` among the custom actions. |
| `Modal` | The last modal node with elements below it holds the screen reader: only the elements inside it are served, and the app's view (the container) sets `accessibilityViewIsModal`, so VoiceOver ignores what is outside. A modal node with nothing to read below it is ignored. |
| `Mixed` (not a checkable) | `accessibilityValue` word `mixed` (a checkable already reads `mixed`). |
| `ReadOnly`, `Required`, `Invalid`, `Multiline` (not a text area), `Selectable` | `accessibilityValue` words `read only`, `required`, `invalid`, `multiline`, `selectable`. |
| value of a slider or spin button | `accessibilityValue` is its `NumberValue` (or its `Value` text when it has one). A node with neither has no value to read. |

State words are appended to the value the bridge already sets (a field's text, a checkable's `1`/`0`, `expanded`/`collapsed`, a number), separated by commas: `abc, read only, required`. They go in the value rather than the hint because VoiceOver always reads the value after the name, while users can turn hints off; the hint stays the node's `Description`.

Actions beyond activate, increment and decrement are `UIAccessibilityCustomAction`s in `accessibilityCustomActions` (VoiceOver's actions rotor), each handled by the element and sent to `Perform`. Press is the activate gesture, Increment and Decrement are the adjustable gestures. iOS passes no argument with a custom action, so those that need one have a fixed argument:

| Provider action | Custom action name | `Perform` |
|---|---|---|
| `Focus` | Focus | `Focus` |
| `SetValue` on a ranged node | Set value to minimum, Set value to maximum | `SetValue`, `Number` = `Minimum` or `Maximum` |
| `SetValue` on any other node | Set value to empty | `SetValue`, `Text` = `""` |
| `Expand` | Expand | `Expand` |
| `Collapse` | Collapse | `Collapse` |
| `SetSelection` | Set selection to all text | `SetSelection`, `Start` = 0, `End` = text length |

Typing a value and moving the caret are done by focusing the field (activating it) and using the keyboard and VoiceOver's text navigation. The one field that has keyboard focus is UIKit's own text view and carries no custom actions.

`tests/OnePlatform.MobileProbe` exposes its controls through a provider; `ios/AxProof` is an XCUITest that finds them by label and role and types into the field, and `android/accessibility.sh` reads the tree with `uiautomator` and with a small accessibility service (`android/axclient`) that clicks, sets text and moves accessibility focus.

## Big pages and tables

A window's provider can be asked three things without describing any node: `GetChildCount(id)`, `GetChildId(id, index)` and `GetIndexInParent(id)`
(default interface members, so an existing provider keeps working: they read `AccessibleNode.Children`). The bridges use them for every step through the tree, so
walking a table of a hundred thousand rows costs a few lookups per step and no list of its rows is ever made. A provider that can answer from its own
structure, without building a node and its child list, should override them; `AccessibleNode.Children` may then be a lazy view.

Tables are read from the structure: a `Table`'s rows are its children, a row's cells are its children, and a cell's position is its index in its row and
its row's index in the table. `RowCount`, `ColumnCount`, `RowIndex`, `ColumnIndex`, `RowSpan` and `ColumnSpan` on `AccessibleNode` say otherwise where the
page does (ARIA `aria-rowcount`, `aria-colcount`, `aria-rowindex`, `aria-colindex`, `aria-rowspan`, `aria-colspan`); -1 means "work it out".

- **Windows.** A table offers the Grid and Table patterns (counts, `GetItem(row, column)` with spans, row-major, column and row headers: the header cells of
  its first row and the row header cells of its rows, at most 2000 of them), and a cell offers GridItem and TableItem (row, column, spans, containing grid, the
  column header over it and the row headers beside it). An editable text field that tells its text offers the Text pattern: the whole text as the document
  range, the caret or selection as the selection (single), and ranges that move and expand by character, word, line, paragraph, page and document
  (`TextUnits`), search, compare, select and read `IsReadOnly`. A line ends at a line feed, since the platform is not told where the app wraps; a range's
  bounding rectangle is the field's. A value change raises `TextChanged` and a selection change `TextSelectionChanged`, besides the Value property.
  The first call of a client can make the app work out a big page; a send to the window waits up to twenty seconds for a question and a minute for an
  action instead of failing once the window has been busy for five.
- **macOS.** The array attributes are answered in ranges (`accessibilityArrayAttributeCount:` and `accessibilityArrayAttributeValues:index:maxCount:`, what
  `AXUIElementCopyAttributeValues` asks), so a client reads `AXChildren` or `AXRows` of a hundred thousand rows a range at a time; the whole-array answer
  is cut at 1000 elements. A table also answers `AXRows`, `AXVisibleRows` (found by searching the rows' positions), `AXColumns` (column elements whose
  children are the column's cells), `AXRowCount` and `AXColumnCount`, a row `AXIndex`, and a cell `AXRowIndexRange` and `AXColumnIndexRange`.

`tests/OnePlatform.UiaProof --table N` and `tests/OnePlatform.AxProof host-table N` serve a table of any size by arithmetic; `tools/uia/table-guest.ps1` and
`tools/ax-table.sh` time a client's first look, cell reads by row and column, a walk of the rows and (Windows) the Text pattern and its events against it.

## Gaps

No relations (labelled-by, controls), no outline row/column information, no custom content for descriptions, no text
attributes or per-range bounds, no rotor, and no AT-SPI bridge in this package (OneApp has its own AT-SPI bridge). On
Windows there is no Scroll or Selection (container) pattern, no per-character bounds in the Text pattern, no text attributes besides IsReadOnly, no relations (labelled-by) and no localized strings.
