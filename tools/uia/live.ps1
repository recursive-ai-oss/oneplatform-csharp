# A UI Automation client written against the COM interfaces (IUIAutomation, not the managed wrapper, which predates live regions): reads the
# LiveSetting property of the proof window's live regions and listens for LiveRegionChanged while OnePlatform.UiaProof --live changes them.
# Windows PowerShell 5.1 in the MTA. Exit code 0 when every check passed.
param([int]$HostPid, [int]$Seconds = 30)

Add-Type -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;

[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElement
{
    void SetFocus();
    void GetRuntimeId(out IntPtr runtimeId);
    void FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
    void FindAll(int scope, IUIAutomationCondition condition, out IUIAutomationElementArray found);
    void FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cache, out IUIAutomationElement found);
    void FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cache, out IntPtr found);
    void BuildUpdatedCache(IntPtr cache, out IUIAutomationElement updated);
    void GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
}

[ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElementArray
{
    int Length { get; }
    void GetElement(int index, out IUIAutomationElement element);
}

[ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationCondition { }

[ComImport, Guid("146c3c17-f12e-4e22-8c27-f894b9b85b21"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationEventHandler
{
    void HandleAutomationEvent(IUIAutomationElement sender, int eventId);
}

// Only the slots used are named; the others keep the vtable in order (UIAutomationClient.h).
[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomation
{
    void CompareElements(IUIAutomationElement a, IUIAutomationElement b, out int same);
    void CompareRuntimeIds(IntPtr a, IntPtr b, out int same);
    void GetRootElement(out IUIAutomationElement root);
    void ElementFromHandle(IntPtr hwnd, out IUIAutomationElement e);
    void ElementFromPoint(long pt, out IUIAutomationElement e);
    void GetFocusedElement(out IUIAutomationElement e);
    void GetRootElementBuildCache(IntPtr c, out IUIAutomationElement e);
    void ElementFromHandleBuildCache(IntPtr h, IntPtr c, out IUIAutomationElement e);
    void ElementFromPointBuildCache(long pt, IntPtr c, out IUIAutomationElement e);
    void GetFocusedElementBuildCache(IntPtr c, out IUIAutomationElement e);
    void CreateTreeWalker(IntPtr c, out IntPtr w);
    void get_ControlViewWalker(out IntPtr w);
    void get_ContentViewWalker(out IntPtr w);
    void get_RawViewWalker(out IntPtr w);
    void get_RawViewCondition(out IntPtr c);
    void get_ControlViewCondition(out IntPtr c);
    void get_ContentViewCondition(out IntPtr c);
    void CreateCacheRequest(out IntPtr c);
    void CreateTrueCondition(out IUIAutomationCondition c);
    void CreateFalseCondition(out IUIAutomationCondition c);
    void CreatePropertyCondition(int id, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition c);
    void CreatePropertyConditionEx(int id, [MarshalAs(UnmanagedType.Struct)] object value, int flags, out IUIAutomationCondition c);
    void CreateAndCondition(IUIAutomationCondition a, IUIAutomationCondition b, out IUIAutomationCondition c);
    void CreateAndConditionFromArray(IntPtr a, out IUIAutomationCondition c);
    void CreateAndConditionFromNativeArray(IntPtr a, int n, out IUIAutomationCondition c);
    void CreateOrCondition(IUIAutomationCondition a, IUIAutomationCondition b, out IUIAutomationCondition c);
    void CreateOrConditionFromArray(IntPtr a, out IUIAutomationCondition c);
    void CreateOrConditionFromNativeArray(IntPtr a, int n, out IUIAutomationCondition c);
    void CreateNotCondition(IUIAutomationCondition a, out IUIAutomationCondition c);
    void AddAutomationEventHandler(int eventId, IUIAutomationElement element, int scope, IntPtr cache, IUIAutomationEventHandler handler);
    void RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, IUIAutomationEventHandler handler);
}

[ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
public class CUIAutomation { }

[ComVisible(true)]
public class LiveHandler : IUIAutomationEventHandler
{
    public static readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
    public int Pid;

    public void HandleAutomationEvent(IUIAutomationElement sender, int eventId)
    {
        try
        {
            object pid; sender.GetCurrentPropertyValue(30002, out pid);
            if ((int)pid != Pid) return;
            object name; sender.GetCurrentPropertyValue(30005, out name);
            object live; sender.GetCurrentPropertyValue(30135, out live);
            Log.Enqueue("event " + eventId + " " + name + " live=" + live);
        }
        catch (Exception x) { Log.Enqueue("handler error " + x.GetType().Name); }
    }
}

public static class Live
{
    public static IUIAutomation Ui = (IUIAutomation)new CUIAutomation();
    static LiveHandler handler;

    public static IUIAutomationElement Root() { IUIAutomationElement r; Ui.GetRootElement(out r); return r; }

    public static List<IUIAutomationElement> All(IUIAutomationElement from, int scope)
    {
        IUIAutomationCondition all; Ui.CreateTrueCondition(out all);
        IUIAutomationElementArray arr; from.FindAll(scope, all, out arr);
        var list = new List<IUIAutomationElement>();
        for (int i = 0; i < arr.Length; i++) { IUIAutomationElement e; arr.GetElement(i, out e); list.Add(e); }
        return list;
    }

    public static string Prop(IUIAutomationElement e, int id)
    {
        object v; e.GetCurrentPropertyValue(id, out v);
        return v == null ? "<empty>" : v.ToString();
    }

    public static void Start(IUIAutomationElement root, int pid)
    {
        handler = new LiveHandler(); handler.Pid = pid;
        Ui.AddAutomationEventHandler(20024, root, 7, IntPtr.Zero, handler);
    }

    public static void Stop(IUIAutomationElement root) { Ui.RemoveAutomationEventHandler(20024, root, handler); }
}
'@

$root = [Live]::Root()
$window = $null
foreach ($e in [Live]::All($root, 2)) { if ([Live]::Prop($e, 30002) -eq "$HostPid") { $window = $e } }
if ($window -eq $null) { Write-Output "FAILED: no window of pid $HostPid"; exit 1 }
$failed = 0
# 30135 = UIA_LiveSettingPropertyId; 0 off, 1 polite, 2 assertive. Empty counts as off.
$settings = @{}
foreach ($e in [Live]::All($window, 4)) {
    $n = [Live]::Prop($e, 30005)
    foreach ($key in 'ticker', 'alert', 'quiet', 'Save') { if ($n.StartsWith($key)) { $settings[$key] = [Live]::Prop($e, 30135) } }
}
foreach ($want in @(@('ticker', '1'), @('alert', '2'), @('quiet', '<empty>'), @('Save', '<empty>'))) {
    $got = $settings[$want[0]]
    if ($got -eq $want[1] -or ($want[1] -eq '<empty>' -and $got -eq '0')) { Write-Output "ok: LiveSetting of $($want[0]) = $got" } else { $failed++; Write-Output "FAILED: LiveSetting of $($want[0]) = $got, want $($want[1])" }
}
[Live]::Start($root, $HostPid)
Start-Sleep -Seconds $Seconds
[Live]::Stop($root)
$log = @([LiveHandler]::Log.ToArray())
$log | ForEach-Object { Write-Output "  $_" }
foreach ($want in @('event 20024 ticker: \d+ live=1', 'event 20024 alert: \d+ live=2')) {
    if (@($log -match $want).Count -gt 0) { Write-Output "ok: $want" } else { $failed++; Write-Output "FAILED: no event matching '$want'" }
}
if (@($log -match 'quiet|Save').Count -gt 0) { $failed++; Write-Output 'FAILED: an event came from a node that is not live' }
Write-Output "LIVE: $failed failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }
