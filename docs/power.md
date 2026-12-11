# Power and presence

`PlatformApp.Power` (`PlatformPower`) reports sleep and wake, the lock screen, the user going idle and coming back, and mains or battery, and
holds the machine awake while an app records or transfers. Nothing is watched, and no event arrives, until the first read of `Power`.

```csharp
var power = app.Power;
power.SetIdleThreshold(TimeSpan.FromMinutes(5));
using var awake = power.PreventSleep(PowerInhibit.Sleep, "Recording a meeting");
// in the event loop:
if (e.Kind == PlatformEventKind.Power && e.PowerKind == PowerEventKind.Resumed) Reconnect();
```

## Events

`PlatformEventKind.Power` carries `PlatformEvent.PowerKind`: `Suspending`, `Resumed`, `ScreenLocked`, `ScreenUnlocked`, `UserIdle`,
`UserActive` and `PowerSourceChanged` (with `PlatformEvent.PowerSource`). Repeats are dropped, so each is a change of state. `UserIdle` and
`UserActive` come only after `SetIdleThreshold` (one second to 24 hours); `null` turns them off.

`Capabilities` says what the system reports; a flag that is off means that event never arrives and the matching call is unsupported:
`SuspendResume`, `ScreenLock`, `UserIdle`, `PowerSourceEvents`, `PowerSourceQuery` (`Status`), `IdleTimeQuery` (`IdleTime`), `PreventSleep`, `PreventIdle`.

| System | Sleep and wake | Lock | Idle | Mains or battery | Hold |
|---|---|---|---|---|---|
| Linux | logind `PrepareForSleep` (system bus) | the session's `Lock` and `Unlock` (logind) and `ScreenSaver.ActiveChanged` (KDE, GNOME) | Wayland: `ext-idle-notify-v1`; X11: the MIT-SCREEN-SAVER extension (polled once a second while on) | UPower `OnBattery`, charge from the display device | sleep: logind `Inhibit` (`sleep`, `block`); idle: `org.freedesktop.ScreenSaver.Inhibit`, else logind `idle` |
| Windows | `WM_POWERBROADCAST` | `WM_WTSSESSION_CHANGE` | `GetLastInputInfo`, polled once a second while on | `GetSystemPowerStatus` and `PBT_APMPOWERSTATUSCHANGE` | `SetThreadExecutionState` on a thread of its own |
| macOS | `NSWorkspaceWillSleep` and `DidWake` | the login window's `com.apple.screenIsLocked` and `Unlocked` | `CGEventSourceSecondsSinceLastEventType`, polled once a second while on | IOKit power sources (run-loop notification) | IOKit power assertions (`PreventUserIdleSystemSleep`, `PreventUserIdleDisplaySleep`) |
| Android | none | none | none | the battery's sticky broadcast, read on demand | the window's keep-screen-on flag (`Idle` only) |
| iOS | none | none | none | `UIDevice` battery state and level, read on demand | `idleTimerDisabled` (`Idle` only) |
| Headless | `Power.Simulate` | `Power.Simulate` | `Power.Simulate` (after a threshold) | `Power.Simulate` | none |

A Wayland compositor without `ext-idle-notify-v1` and an X11 server without the screen saver extension leave `UserIdle` off, and
`SetIdleThreshold` then throws `ShellUnavailableException`. A system bus that is missing (a container) leaves sleep, lock and battery off without
an error.

## Holds

`PreventSleep(what, reason)` returns an `IDisposable`; dispose it to release (twice is fine, from any thread). A process that ends releases it on
every system. `PowerInhibit.Sleep` stops the machine suspending on its own (a lid close or the power button still does);
`PowerInhibit.Idle` keeps the display on and the idle action from running. A system with no way to hold what was asked throws
`ShellUnavailableException` naming what is missing.

## Testing

On the headless backend `Power.Simulate(kind, source)` queues the event a real system would send, so a program's handling of sleep, lock and idle
can be driven without touching the machine.
