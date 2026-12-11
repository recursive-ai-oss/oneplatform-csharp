using System.Runtime.InteropServices;
using OnePlatform.Cocoa;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Power on macOS: NSWorkspace's will-sleep and did-wake notifications, the screen-lock notices the login window posts to the distributed
/// notification center, IOKit's power-source run-loop notification, <c>CGEventSourceSecondsSinceLastEventType</c> for idle time (polled once a
/// second while detection is on), and IOKit power assertions for the hold that keeps the Mac awake. Create it on the thread that runs the
/// application, which is the main thread on macOS.
/// </summary>
internal sealed unsafe partial class MacPower : PowerProvider
{
    private const string IoKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventSourceSecondsSinceLastEventType")]
    private static partial double SecondsSinceLastEvent(int stateId, uint eventType);

    [LibraryImport(IoKit, EntryPoint = "IOPSCopyPowerSourcesInfo")]
    private static partial nint CopyPowerSourcesInfo();

    [LibraryImport(IoKit, EntryPoint = "IOPSGetProvidingPowerSourceType")]
    private static partial nint ProvidingPowerSourceType(nint info);

    [LibraryImport(IoKit, EntryPoint = "IOPSCopyPowerSourcesList")]
    private static partial nint CopyPowerSourcesList(nint info);

    [LibraryImport(IoKit, EntryPoint = "IOPSGetPowerSourceDescription")]
    private static partial nint PowerSourceDescription(nint info, nint source);

    [LibraryImport(IoKit, EntryPoint = "IOPSNotificationCreateRunLoopSource")]
    private static partial nint NotificationCreateRunLoopSource(delegate* unmanaged<nint, void> callback, nint context);

    [LibraryImport(IoKit, EntryPoint = "IOPMAssertionCreateWithName")]
    private static partial int AssertionCreate(nint type, uint level, nint name, uint* id);

    [LibraryImport(IoKit, EntryPoint = "IOPMAssertionRelease")]
    private static partial int AssertionRelease(uint id);

    [LibraryImport(CoreFoundation, EntryPoint = "CFRunLoopGetCurrent")]
    private static partial nint RunLoopGetCurrent();

    [LibraryImport(CoreFoundation, EntryPoint = "CFRunLoopAddSource")]
    private static partial void RunLoopAddSource(nint loop, nint source, nint mode);

    [LibraryImport(CoreFoundation, EntryPoint = "CFRunLoopRemoveSource")]
    private static partial void RunLoopRemoveSource(nint loop, nint source, nint mode);

    [LibraryImport(CoreFoundation, EntryPoint = "CFRelease")]
    private static partial void CFRelease(nint obj);

    private static MacPower? s_current;
    private static nint s_observerClass;

    private readonly object _gate = new();
    private nint _observer, _source, _loop;
    private Timer? _timer;
    private TimeSpan _threshold;
    private bool _idle;

    public MacPower(PlatformApp app)
        : base(app)
    {
        s_current = this;
        SeedSource(ReadStatus().Source);
        Watch();
    }

    public override PowerCapabilities Capabilities =>
        PowerCapabilities.SuspendResume | PowerCapabilities.ScreenLock | PowerCapabilities.UserIdle | PowerCapabilities.PowerSourceEvents
        | PowerCapabilities.PowerSourceQuery | PowerCapabilities.IdleTimeQuery | PowerCapabilities.PreventSleep | PowerCapabilities.PreventIdle;

    private void Watch()
    {
        s_observerClass = ObjC.DefineClass("OnePlatformPowerObserver", "NSObject", [("powerNotification:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Notified, "v@:@")]);
        _observer = Msg.Obj(Msg.Obj(s_observerClass, ObjC.Sel("alloc")), ObjC.Sel("init"));
        var add = ObjC.Sel("addObserver:selector:name:object:");
        var selector = ObjC.Sel("powerNotification:");
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        var center = ObjC.Send(workspace, "notificationCenter");
        foreach (var name in new[] { "NSWorkspaceWillSleepNotification", "NSWorkspaceDidWakeNotification" })
        {
            Msg.Void(center, add, _observer, selector, ObjC.NSString(name), (nint)0);
        }

        // The login window posts these when the screen locks and unlocks.
        var distributed = ObjC.Send(ObjC.Class("NSDistributedNotificationCenter"), "defaultCenter");
        if (distributed != 0)
        {
            foreach (var name in new[] { "com.apple.screenIsLocked", "com.apple.screenIsUnlocked" })
            {
                Msg.Void(distributed, add, _observer, selector, ObjC.NSString(name), (nint)0);
            }
        }

        // Power-source changes come through the run loop of the thread that asked.
        _source = NotificationCreateRunLoopSource(&PowerSourceChanged, 0);
        if (_source != 0 && NativeLibrary.TryLoad(CoreFoundation, out var cf) && NativeLibrary.TryGetExport(cf, "kCFRunLoopCommonModes", out var modes))
        {
            _loop = RunLoopGetCurrent();
            RunLoopAddSource(_loop, _source, *(nint*)modes);
        }
    }

    [UnmanagedCallersOnly]
    private static void Notified(nint self, nint cmd, nint notification)
    {
        var name = ObjC.ToManaged(Msg.Obj(notification, ObjC.Sel("name")));
        var p = s_current;
        switch (name)
        {
            case "NSWorkspaceWillSleepNotification": p?.Emit(PowerEventKind.Suspending); break;
            case "NSWorkspaceDidWakeNotification": p?.Emit(PowerEventKind.Resumed); break;
            case "com.apple.screenIsLocked": p?.Emit(PowerEventKind.ScreenLocked); break;
            case "com.apple.screenIsUnlocked": p?.Emit(PowerEventKind.ScreenUnlocked); break;
        }
    }

    [UnmanagedCallersOnly]
    private static void PowerSourceChanged(nint context)
    {
        if (s_current is { } p && ReadStatus().Source is var s and not PowerSource.Unknown)
        {
            p.Emit(PowerEventKind.PowerSourceChanged, s);
        }
    }

    private static PowerStatus ReadStatus()
    {
        var info = CopyPowerSourcesInfo();
        if (info == 0)
        {
            return new PowerStatus(PowerSource.Unknown, -1);
        }

        try
        {
            var kind = ProvidingPowerSourceType(info);
            var type = kind == 0 ? "" : ObjC.ToManaged(kind);
            var source = type == "Battery Power" ? PowerSource.Battery : type is "AC Power" or "UPS Power" ? PowerSource.Mains : PowerSource.Unknown;
            var percent = -1;
            var list = CopyPowerSourcesList(info);
            if (list != 0)
            {
                try
                {
                    if (Msg.UL(list, ObjC.Sel("count")) > 0)
                    {
                        var description = PowerSourceDescription(info, Msg.Obj(list, ObjC.Sel("objectAtIndex:"), (nuint)0));
                        if (description != 0)
                        {
                            var current = Msg.Obj(description, ObjC.Sel("objectForKey:"), ObjC.NSString("Current Capacity"));
                            var max = Msg.Obj(description, ObjC.Sel("objectForKey:"), ObjC.NSString("Max Capacity"));
                            if (current != 0 && max != 0 && Msg.Dbl(max, ObjC.Sel("doubleValue")) is var m and > 0)
                            {
                                percent = (int)Math.Clamp(Math.Round(Msg.Dbl(current, ObjC.Sel("doubleValue")) * 100 / m), 0, 100);
                            }
                        }
                    }
                }
                finally
                {
                    CFRelease(list);
                }
            }

            return new PowerStatus(source, percent);
        }
        finally
        {
            CFRelease(info);
        }
    }

    public override PowerStatus Status => ReadStatus();

    // kCGEventSourceStateHIDSystemState is 1 and kCGAnyInputEventType is all bits set.
    public override TimeSpan? IdleTime => TimeSpan.FromSeconds(SecondsSinceLastEvent(1, uint.MaxValue));

    public override void SetIdleThreshold(TimeSpan? threshold)
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _idle = false;
            if (threshold is not { } t)
            {
                return;
            }

            _threshold = t;
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void Poll()
    {
        lock (_gate)
        {
            if (_timer is null || IdleTime is not { } time)
            {
                return;
            }

            var idle = time >= _threshold;
            if (idle != _idle)
            {
                _idle = idle;
                Emit(idle ? PowerEventKind.UserIdle : PowerEventKind.UserActive);
            }
        }
    }

    public override IDisposable Prevent(PowerInhibit what, string reason)
    {
        var ids = new List<uint>();
        try
        {
            if ((what & PowerInhibit.Sleep) != 0)
            {
                ids.Add(Assert("PreventUserIdleSystemSleep", reason));
            }

            if ((what & PowerInhibit.Idle) != 0)
            {
                ids.Add(Assert("PreventUserIdleDisplaySleep", reason));
            }
        }
        catch
        {
            ids.ForEach(static i => Release(i));
            throw;
        }

        return new Hold(ids);
    }

    private static void Release(uint id) => _ = AssertionRelease(id);

    private static uint Assert(string type, string reason)
    {
        uint id;
        // kIOPMAssertionLevelOn is 255.
        if (AssertionCreate(ObjC.NSString(type), 255, ObjC.NSString(reason), &id) != 0)
        {
            throw new ShellUnavailableException("Sleep prevention", "macOS to accept the power assertion " + type);
        }

        return id;
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }

        if (ReferenceEquals(s_current, this))
        {
            s_current = null;
        }

        if (_source != 0)
        {
            if (_loop != 0 && NativeLibrary.TryLoad(CoreFoundation, out var cf) && NativeLibrary.TryGetExport(cf, "kCFRunLoopCommonModes", out var modes))
            {
                RunLoopRemoveSource(_loop, _source, *(nint*)modes);
            }

            CFRelease(_source);
            _source = 0;
        }

        if (_observer != 0)
        {
            var remove = ObjC.Sel("removeObserver:");
            var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
            Msg.Void(ObjC.Send(workspace, "notificationCenter"), remove, _observer);
            var distributed = ObjC.Send(ObjC.Class("NSDistributedNotificationCenter"), "defaultCenter");
            if (distributed != 0)
            {
                Msg.Void(distributed, remove, _observer);
            }

            ObjC.Release(ref _observer);
        }
    }

    private sealed class Hold(List<uint> ids) : IDisposable
    {
        private List<uint>? _ids = ids;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ids, null) is { } list)
            {
                list.ForEach(static i => Release(i));
            }
        }
    }
}
