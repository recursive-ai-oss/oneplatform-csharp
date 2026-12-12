# A black-box UI Automation client for the OnePlatform.UiaProof window: reads the tree, acts on it through the patterns, and checks the
# events that come back. Windows PowerShell 5.1, in the desktop session of the window. Exit code 0 when every check passed.
param([string]$Title = 'UIA proof window', [string]$StopFile = 'stop', [switch]$NoStop)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$refs = @([System.Windows.Automation.AutomationElement], [System.Windows.Automation.AutomationProperty], [System.Windows.DependencyObject]) | ForEach-Object { $_.Assembly.Location } | Select-Object -Unique
Add-Type -ReferencedAssemblies $refs -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Windows.Automation;

public static class Rec
{
    public static readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
    static AutomationFocusChangedEventHandler focus;
    static AutomationPropertyChangedEventHandler prop;
    static StructureChangedEventHandler structure;
    static AutomationEventHandler selected;

    // A screen reader listens on the desktop element, so that is where the events are subscribed.
    public static void Start(AutomationElement window)
    {
        window = AutomationElement.RootElement;
        focus = (s, e) => { try { Log.Enqueue("focus: " + ((AutomationElement)s).Current.Name); } catch (Exception x) { Log.Enqueue("focus: " + x.GetType().Name); } };
        prop = (s, e) => { try { Log.Enqueue("property: " + ((AutomationElement)s).Current.Name + " " + e.Property.ProgrammaticName + " -> " + e.NewValue); } catch (Exception x) { Log.Enqueue("property: " + x.GetType().Name); } };
        structure = (s, e) => { try { Log.Enqueue("structure: " + ((AutomationElement)s).Current.Name + " " + e.StructureChangeType); } catch (Exception x) { Log.Enqueue("structure: " + x.GetType().Name); } };
        selected = (s, e) => { try { Log.Enqueue("selected: " + ((AutomationElement)s).Current.Name); } catch (Exception x) { Log.Enqueue("selected: " + x.GetType().Name); } };
        Automation.AddAutomationFocusChangedEventHandler(focus);
        Automation.AddAutomationPropertyChangedEventHandler(window, TreeScope.Subtree, prop,
            AutomationElement.NameProperty, ValuePattern.ValueProperty, RangeValuePattern.ValueProperty, TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty,
            ExpandCollapsePattern.ExpandCollapseStateProperty, AutomationElement.IsEnabledProperty);
        Automation.AddStructureChangedEventHandler(window, TreeScope.Subtree, structure);
        Automation.AddAutomationEventHandler(SelectionItemPattern.ElementSelectedEvent, window, TreeScope.Subtree, selected);
    }

    public static void Stop() { Automation.RemoveAllEventHandlers(); }
}
'@

# The managed System.Windows.Automation cannot name the properties added after Windows 7 (LandmarkType, LocalizedLandmarkType, LiveSetting):
# AutomationProperty.LookupById returns null for them. IUIAutomation can read any property by id, so the role checks use it.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

[ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationCondition { }

[ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElement
{
    void SetFocus();
    void GetRuntimeId(out IntPtr a);
    void FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
    void FindAll(int scope, IUIAutomationCondition condition, out IntPtr found);
    void FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cache, out IUIAutomationElement found);
    void FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cache, out IntPtr found);
    void BuildUpdatedCache(IntPtr cache, out IUIAutomationElement updated);
    void GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
}

[ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomation
{
    void CompareElements(IUIAutomationElement a, IUIAutomationElement b, out int same);
    void CompareRuntimeIds(IntPtr a, IntPtr b, out int same);
    void GetRootElement(out IUIAutomationElement root);
    void ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
    void ElementFromPoint(long point, out IUIAutomationElement element);
    void GetFocusedElement(out IUIAutomationElement element);
    void GetRootElementBuildCache(IntPtr cache, out IUIAutomationElement root);
    void ElementFromHandleBuildCache(IntPtr hwnd, IntPtr cache, out IUIAutomationElement element);
    void ElementFromPointBuildCache(long point, IntPtr cache, out IUIAutomationElement element);
    void GetFocusedElementBuildCache(IntPtr cache, out IUIAutomationElement element);
    void CreateTreeWalker(IUIAutomationCondition c, out IntPtr walker);
    void get_ControlViewWalker(out IntPtr walker);
    void get_ContentViewWalker(out IntPtr walker);
    void get_RawViewWalker(out IntPtr walker);
    void get_RawViewCondition(out IUIAutomationCondition c);
    void get_ControlViewCondition(out IUIAutomationCondition c);
    void get_ContentViewCondition(out IUIAutomationCondition c);
    void CreateCacheRequest(out IntPtr request);
    void CreateTrueCondition(out IUIAutomationCondition c);
    void CreateFalseCondition(out IUIAutomationCondition c);
    void CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition c);
}

public static class Native
{
    static IUIAutomation a = (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("E22AD333-B25F-460C-83D0-0581107395C9")));

    static IUIAutomationElement Find(IUIAutomationElement from, int scope, string name)
    {
        IUIAutomationCondition c; a.CreatePropertyCondition(30005, name, out c);
        IUIAutomationElement e; from.FindFirst(scope, c, out e);
        return e;
    }

    // The value of a property by id: of the element named `name` under the window titled `window`; null when there is no such element.
    public static object Prop(string window, string name, int propertyId)
    {
        IUIAutomationElement root; a.GetRootElement(out root);
        var w = Find(root, 2, window);
        if (w == null) return null;
        var e = Find(w, 4, name);
        if (e == null) return null;
        object v; e.GetCurrentPropertyValue(propertyId, out v);
        return v;
    }
}
'@

$AE = [System.Windows.Automation.AutomationElement]
$passed = 0; $failed = 0
function Check($ok, $what) { if ($ok) { $script:passed++; Write-Output "ok: $what" } else { $script:failed++; Write-Output "FAILED: $what" } }
function Wait-Log($pattern, $ms = 5000) {
    $end = [Environment]::TickCount + $ms
    while ([Environment]::TickCount -lt $end) {
        if (@([Rec]::Log.ToArray()) -match $pattern) { return $true }
        Start-Sleep -Milliseconds 100
    }
    return $false
}

# The window, found the way a screen reader would: a child of the desktop with the title.
$cond = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Title)
$window = $null
for ($i = 0; $i -lt 50 -and -not $window; $i++) { $window = $AE::RootElement.FindFirst('Children', $cond); if (-not $window) { Start-Sleep -Milliseconds 200 } }
Check ($null -ne $window) "found the window '$Title'"
if (-not $window) {
    Write-Output 'top-level windows UI Automation sees:'
    $AE::RootElement.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { Write-Output ("  '{0}' class={1} pid={2}" -f $_.Current.Name, $_.Current.ClassName, $_.Current.ProcessId) }
    exit 1
}
[Rec]::Start($window)

# ---- the tree ------------------------------------------------------------------------------------------------------------------------
$walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
function Show($el, $depth) {
    $c = $el.Current
    $r = $c.BoundingRectangle
    $patterns = ($el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName -replace 'PatternIdentifiers.Pattern', '' }) -join ','
    Write-Output ("{0}{1} [{2}] '{3}' id={4} enabled={5} focusable={6} rect=({7:0},{8:0},{9:0},{10:0}) patterns={11}" -f ('  ' * $depth), $c.ControlType.ProgrammaticName.Replace('ControlType.', ''), $c.LocalizedControlType, $c.Name, $c.AutomationId, $c.IsEnabled, $c.IsKeyboardFocusable, $r.X, $r.Y, $r.Width, $r.Height, $patterns)
    for ($ch = $walker.GetFirstChild($el); $null -ne $ch; $ch = $walker.GetNextSibling($ch)) { Show $ch ($depth + 1) }
}
Show $window 0
# The provider's root is the window element itself (UI Automation merges the two), so the window's children are the app's nodes,
# followed by whatever Windows adds for the frame (title bar).
$root = $window
Check ($window.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window) 'the window keeps its Window control type'
$kids = @(); for ($ch = $walker.GetFirstChild($root); $null -ne $ch; $ch = $walker.GetNextSibling($ch)) { $kids += $ch }
$names = @($kids | ForEach-Object { $_.Current.Name })
Check (($names | Select-Object -First 5) -join '|' -eq 'Save|Name|Volume|Remember me|Files') "children in reading order ($($names -join '|'))"
$kids = @($kids | Select-Object -First 5)
$last = $kids[4]
Check ($walker.GetPreviousSibling($last).Current.Name -eq 'Remember me') 'previous sibling'
Check ($walker.GetParent($kids[0]).Current.Name -eq $Title) 'parent'

function ByName($name) { $root.FindFirst('Descendants', (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name))) }
$save = ByName 'Save'; $name = ByName 'Name'; $vol = ByName 'Volume'; $check = ByName 'Remember me'; $files = ByName 'Files'
Check ($save.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button) 'Save is a Button'
Check ($name.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit) 'Name is an Edit'
Check ($vol.Current.ControlType -eq [System.Windows.Automation.ControlType]::Slider) 'Volume is a Slider'
Check ($check.Current.ControlType -eq [System.Windows.Automation.ControlType]::CheckBox) 'Remember me is a CheckBox'
Check ($files.Current.ControlType -eq [System.Windows.Automation.ControlType]::List) 'Files is a List'
Check ($save.Current.HelpText -eq 'Saves the file') 'help text'
$email = ByName 'Email'
Check ($email -ne $null -and $email.Current.HelpText -eq 'name@example.com') "the placeholder is the help text of a field with no description ('$($email.Current.HelpText)')"
$rect = $save.Current.BoundingRectangle
$wr = $window.Current.BoundingRectangle
Check ($rect.Width -eq 100 -and $rect.Height -eq 36 -and $rect.X -gt $wr.X -and $rect.Y -gt $wr.Y) "button rectangle is its size, inside the window ($rect in $wr)"
Check (-not $save.Current.IsOffscreen) 'the button is on screen'

# ---- hit testing ---------------------------------------------------------------------------------------------------------------------
$point = New-Object System.Windows.Point(($rect.X + 10), ($rect.Y + 10))
$hit = $AE::FromPoint($point)
Check ($hit.Current.Name -eq 'Save') "FromPoint over the button finds '$($hit.Current.Name)'"

# ---- patterns ------------------------------------------------------------------------------------------------------------------------
$null = $save.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Check (Wait-Log 'NameProperty -> Saved') 'invoking the button renamed it and raised the Name property event'
Check ((ByName 'Saved') -ne $null) 'the new name is readable'
Check (Wait-Log 'structure: Files') 'the structure event for the list arrived'
Check (@((ByName 'Files').FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition)).Count -eq 4) 'the list now has four items'

$toggle = $check.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
Check ($toggle.Current.ToggleState -eq 'Off') 'check box starts off'
$toggle.Toggle()
Check (Wait-Log 'ToggleStateProperty -> (On|1)') 'toggling raised the ToggleState event'
Check ($check.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On') 'check box is on'

$value = $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
Check ($value.Current.Value -eq 'Ada') 'text field reads Ada'
$value.SetValue('Grace')
Check (Wait-Log 'ValueProperty -> Grace') 'setting the value raised the Value event'
Check ($name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -eq 'Grace') 'text field reads Grace'

# A password manager's path: find the field, see it is a password, and set its value through the Value pattern.
$pw = ByName 'Password'
Check ($pw -ne $null) 'the password field is in the tree'
Check ($pw.Current.IsPassword) 'it says it is a password field'
Check ($pw.Current.ControlType.ProgrammaticName -eq 'ControlType.Edit') 'it is an edit control'
$pwValue = $pw.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
Check ($pwValue.Current.Value -eq '') 'its value does not read back'
Check (-not $pwValue.Current.IsReadOnly) 'its Value pattern takes a set'
$pwValue.SetValue('hunter2')
Check ($pwValue.Current.Value -eq '') 'it still does not read back after the set'

$range = $vol.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
Check ($range.Current.Value -eq 3 -and $range.Current.Minimum -eq 0 -and $range.Current.Maximum -eq 10) 'slider reads 3 of 0..10'
$range.SetValue(7)
Check (Wait-Log 'RangeValuePattern.*ValueProperty -> 7') 'setting the slider raised the RangeValue event'
Check ($vol.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).Current.Value -eq 7) 'slider reads 7'
$refused = $false; try { $range.SetValue(70) } catch { $refused = $true }
Check $refused 'a value outside the range is refused'

$plan = ByName 'plan.md'
Check ($plan.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected -eq $false) 'plan.md starts unselected'
$plan.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
Check (Wait-Log 'selected: plan.md') 'selecting raised the ElementSelected event'
Check ($plan.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) 'plan.md is selected'
Check (-not (ByName 'notes.txt').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) 'notes.txt no longer is'

# ---- expand and collapse -------------------------------------------------------------------------------------------------------------
$projects = ByName 'Projects'
$ec = $projects.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
Check ($ec.Current.ExpandCollapseState -eq 'Collapsed') 'the tree item starts collapsed'
$ec.Expand()
Check (Wait-Log 'ExpandCollapseStateProperty -> (Expanded|1)') 'expanding raised the ExpandCollapseState event'
Check ($projects.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq 'Expanded') 'the tree item reads expanded'

# ---- roles: control type, localized control type, landmark type (Core-AAM 1.2, UIA column) --------------------------------------------
# Sanity check of the COM reader: the control type (30003) of the window's Save button is Button (50000).
Check ([Native]::Prop($Title, 'Saved', 30003) -eq 50000) 'IUIAutomation reads the control type by property id'
$CT = [System.Windows.Automation.ControlType]
# role, control type, localized control type ('' = the system's own word for the control type), landmark type (0 = none), localized landmark
$expected = @(
    @('Alert', 'Group', 'alert', 0, '', 2), @('AlertDialog', 'Pane', 'alert dialog', 0, '', 0), @('Dialog', 'Pane', 'dialog', 0, '', 0),
    @('Status', 'Group', 'status', 0, '', 1), @('RadioGroup', 'List', '', 0, '', 0), @('ColumnHeader', 'DataItem', 'column header', 0, '', 0),
    @('RowHeader', 'HeaderItem', '', 0, '', 0), @('Row', 'DataItem', 'row', 0, '', 0), @('Cell', 'DataItem', 'item', 0, '', 0),
    @('Switch', 'Button', 'toggleswitch', 0, '', 0), @('Navigation', 'Group', 'navigation', 80003, '', 0), @('Main', 'Group', 'main', 80002, '', 0),
    @('Banner', 'Group', 'banner', 80000, 'banner', 0), @('ContentInfo', 'Group', 'content information', 80000, 'content information', 0),
    @('Complementary', 'Group', 'complementary', 80000, 'complementary', 0), @('Region', 'Group', 'region', 80000, 'region', 0),
    @('Search', 'Group', 'search', 80004, '', 0), @('Form', 'Group', 'form', 80001, '', 0), @('Heading', 'Text', 'heading', 0, '', 0), @('Meter', 'ProgressBar', 'meter', 0, '', 0))
foreach ($e in $expected) {
    $el = ByName ('r-' + $e[0])
    if (-not $el) { Check $false "role $($e[0]) is in the tree"; continue }
    $ct = $el.Current.ControlType.ProgrammaticName.Replace('ControlType.', '')
    Check ($ct -eq $e[1]) "$($e[0]) is a $($e[1]) (was $ct)"
    if ($e[2] -ne '') { Check ($el.Current.LocalizedControlType -eq $e[2]) "$($e[0]) says '$($e[2])' (was '$($el.Current.LocalizedControlType)')" }
    $lm = [Native]::Prop($Title, 'r-' + $e[0], 30157)
    $lmNumber = if ($lm -is [int]) { $lm } else { 0 }
    Check ($lmNumber -eq $e[3]) "$($e[0]) has landmark type $($e[3]) (was $lm)"
    if ($e[4] -ne '') { Check ([Native]::Prop($Title, 'r-' + $e[0], 30158) -eq $e[4]) "$($e[0]) has localized landmark type '$($e[4])'" }
    $live = [Native]::Prop($Title, 'r-' + $e[0], 30135)
    $liveNumber = if ($live -is [int]) { $live } else { 0 }
    Check ($liveNumber -eq $e[5]) "$($e[0]) has live setting $($e[5]) (was $live)"
}

# ---- focus ---------------------------------------------------------------------------------------------------------------------------
$name.SetFocus()
Check (Wait-Log 'focus: Name') 'moving focus raised the focus event'
$focused = $AE::FocusedElement
Check ($focused.Current.Name -eq 'Name') "the focused element is '$($focused.Current.Name)'"
Check ($name.Current.HasKeyboardFocus) 'HasKeyboardFocus is true on the field'

Write-Output '--- events seen'
[Rec]::Log.ToArray() | ForEach-Object { Write-Output "  $_" }
[Rec]::Stop()
if (-not $NoStop) { Set-Content -Path $StopFile -Value 'stop' }
Write-Output "CHECKS: $passed passed, $failed failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }
