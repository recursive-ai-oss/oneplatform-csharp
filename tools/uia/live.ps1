# A UI Automation client for the proof window's live regions: reads the LiveSetting property through the COM interface (IUIAutomation; the
# managed wrapper predates it) and listens for LiveRegionChanged (event 20024) while OnePlatform.UiaProof --live changes the regions.
# Windows PowerShell 5.1 in the MTA. Exit code 0 when every check passed.
param([int]$HostPid, [int]$Seconds = 30)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$refs = @([System.Windows.Automation.AutomationElement], [System.Windows.Automation.AutomationEvent], [System.Windows.Automation.AutomationEventHandler], [System.Windows.DependencyObject]) | ForEach-Object { $_.Assembly.Location } | Select-Object -Unique
Add-Type -ReferencedAssemblies $refs -TypeDefinition @'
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

public static class Live
{
    public static IUIAutomation Ui = (IUIAutomation)new CUIAutomation();

    static IUIAutomationElement root;

    static List<IUIAutomationElement> All(IUIAutomationElement from, int scope)
    {
        IUIAutomationCondition all; Ui.CreateTrueCondition(out all);
        IUIAutomationElementArray arr; from.FindAll(scope, all, out arr);
        var list = new List<IUIAutomationElement>();
        for (int i = 0; i < arr.Length; i++) { IUIAutomationElement e; arr.GetElement(i, out e); list.Add(e); }
        return list;
    }

    static string Prop(IUIAutomationElement e, int id)
    {
        object v; e.GetCurrentPropertyValue(id, out v);
        return v == null ? "<empty>" : v.ToString();
    }

    // The LiveSetting (30135) of the first node of the window of this process whose name starts with each prefix.
    public static Dictionary<string, string> Settings(int pid, string[] prefixes)
    {
        Ui.GetRootElement(out root);
        var result = new Dictionary<string, string>();
        foreach (var w in All(root, 2))
        {
            if (Prop(w, 30002) != pid.ToString()) continue;
            foreach (var e in All(w, 4))
            {
                var n = Prop(e, 30005);
                foreach (var p in prefixes) if (n.StartsWith(p) && !result.ContainsKey(p)) result[p] = Prop(e, 30135);
            }
        }
        return result;
    }

    public static readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
    static System.Windows.Automation.AutomationEventHandler handler;
    static System.Windows.Automation.AutomationEvent evt;

    // The framework's wrapper has no LiveRegionChanged identifier, so one is made for the OS's own event id; the subscription itself is the OS's
    // (UiaAddEvent), the same one every client uses.
    public static void Start(int pid)
    {
        evt = (System.Windows.Automation.AutomationEvent)Activator.CreateInstance(typeof(System.Windows.Automation.AutomationEvent),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public, null, new object[] { 20024, "LiveRegionChanged" }, null);
        handler = delegate (object s, System.Windows.Automation.AutomationEventArgs e)
        {
            try
            {
                var el = (System.Windows.Automation.AutomationElement)s;
                if (el.Current.ProcessId == pid) Log.Enqueue("event " + e.EventId.Id + " " + el.Current.Name);
            }
            catch (Exception x) { Log.Enqueue("handler error " + x.GetType().Name); }
        };
        System.Windows.Automation.Automation.AddAutomationEventHandler(evt, System.Windows.Automation.AutomationElement.RootElement, System.Windows.Automation.TreeScope.Subtree, handler);
    }

    public static void Stop() { System.Windows.Automation.Automation.RemoveAllEventHandlers(); }
}
'@

$failed = 0
# 30135 = UIA_LiveSettingPropertyId; 0 off, 1 polite, 2 assertive. Empty counts as off.
$settings = [Live]::Settings($HostPid, [string[]]@('ticker', 'alert', 'quiet', 'Save'))
if ($settings.Count -eq 0) { Write-Output "FAILED: no window of pid $HostPid"; exit 1 }
foreach ($want in @(@('ticker', '1'), @('alert', '2'), @('quiet', '<empty>'), @('Save', '<empty>'))) {
    $got = $settings[$want[0]]
    if ($got -eq $want[1] -or ($want[1] -eq '<empty>' -and $got -eq '0')) { Write-Output "ok: LiveSetting of $($want[0]) = $got" } else { $failed++; Write-Output "FAILED: LiveSetting of $($want[0]) = $got, want $($want[1])" }
}
[Live]::Start($HostPid)
Start-Sleep -Seconds $Seconds
[Live]::Stop()
$log = @([Live]::Log.ToArray())
$log | ForEach-Object { Write-Output "  $_" }
foreach ($want in @('event 20024 ticker: \d+', 'event 20024 alert: \d+')) {
    if (@($log -match $want).Count -gt 0) { Write-Output "ok: $want" } else { $failed++; Write-Output "FAILED: no event matching '$want'" }
}
if (@($log -match 'quiet|Save').Count -gt 0) { $failed++; Write-Output 'FAILED: an event came from a node that is not live' }
Write-Output "LIVE: $failed failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }
