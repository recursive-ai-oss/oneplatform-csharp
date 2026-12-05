# A listen-only UI Automation client, like a screen reader that starts before the app is asked anything: subscribes on the desktop element,
# never reads the proof window's tree, and checks that the app's own changes (OnePlatform.UiaProof --changes) arrive as events.
# Windows PowerShell 5.1 in the MTA. Exit code 0 when every expected event arrived.
param([int]$HostPid, [int]$Seconds = 40)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$refs = @([System.Windows.Automation.AutomationElement], [System.Windows.Automation.AutomationProperty], [System.Windows.DependencyObject]) | ForEach-Object { $_.Assembly.Location } | Select-Object -Unique
Add-Type -ReferencedAssemblies $refs -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Windows.Automation;

public static class Listen
{
    public static readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
    static AutomationPropertyChangedEventHandler prop;
    static AutomationEventHandler selected;

    public static void Start(int pid)
    {
        prop = (s, e) => { try { var el = (AutomationElement)s; if (el.Current.ProcessId == pid) Log.Enqueue("property " + e.Property.ProgrammaticName + " -> " + e.NewValue); } catch (Exception) { } };
        selected = (s, e) => { try { var el = (AutomationElement)s; if (el.Current.ProcessId == pid) Log.Enqueue("selected " + el.Current.Name); } catch (Exception) { } };
        Automation.AddAutomationPropertyChangedEventHandler(AutomationElement.RootElement, TreeScope.Subtree, prop,
            AutomationElement.NameProperty, ExpandCollapsePattern.ExpandCollapseStateProperty, SelectionItemPattern.IsSelectedProperty);
        Automation.AddAutomationEventHandler(SelectionItemPattern.ElementSelectedEvent, AutomationElement.RootElement, TreeScope.Subtree, selected);
    }

    public static void Stop() { Automation.RemoveAllEventHandlers(); }
}
'@
[Listen]::Start($HostPid)
Start-Sleep -Seconds $Seconds
[Listen]::Stop()
$log = @([Listen]::Log.ToArray())
$log | ForEach-Object { Write-Output "  $_" }
$failed = 0
foreach ($want in @('NameProperty -> Renamed', 'ExpandCollapseStateProperty -> (Expanded|Collapsed|0|1)', 'IsSelectedProperty -> True', 'selected ')) {
    if (@($log -match $want).Count -gt 0) { Write-Output "ok: $want" } else { $failed++; Write-Output "FAILED: no event matching '$want'" }
}
Write-Output "LISTEN: $failed failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }
