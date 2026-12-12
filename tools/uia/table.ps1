# Times what a UI Automation client pays to read a big table served by OnePlatform.UiaProof --table N, and checks the Grid, Table and Text
# patterns on it: the first look, the grid's counts, cells by row and column, headers, a walk over the rows with the tree walker, and the Text
# pattern of the text area with its TextChanged and TextSelectionChanged events. Windows PowerShell 5.1 in the desktop session, in the MTA (events
# arrive on worker threads). Exit code 0 when every check passed.
#   powershell -MTA -File tools\uia\table.ps1 -HostPid <pid> [-Walk 0] [-Capture out.png]
param([int]$HostPid, [int]$Walk = 0, [string]$Capture = '')

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase, System.Drawing
$refs = @([System.Windows.Automation.AutomationElement], [System.Windows.Automation.AutomationProperty], [System.Windows.DependencyObject]) | ForEach-Object { $_.Assembly.Location } | Select-Object -Unique
Add-Type -ReferencedAssemblies $refs -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Automation;

public static class TableRec
{
    public static readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
    static AutomationEventHandler changed, selection;
    public static void Start(AutomationElement el)
    {
        changed = (s, e) => Log.Enqueue("TextChanged");
        selection = (s, e) => Log.Enqueue("TextSelectionChanged");
        Automation.AddAutomationEventHandler(TextPattern.TextChangedEvent, el, TreeScope.Subtree, changed);
        Automation.AddAutomationEventHandler(TextPattern.TextSelectionChangedEvent, el, TreeScope.Subtree, selection);
    }
    public static void Stop() { Automation.RemoveAllEventHandlers(); }
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
}
'@

$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
$CT = [System.Windows.Automation.ControlType]
$fails = 0
function Check($ok, $what) { if ($ok) { "PASS $what" } else { $script:fails++; "FAIL $what" } }
function Ms($sw) { '{0:0.0} ms' -f $sw.Elapsed.TotalMilliseconds }

$h = [IntPtr](Get-Process -Id $HostPid).MainWindowHandle
$first = [Diagnostics.Stopwatch]::StartNew()
$table = $null; $tries = 0
while (-not $table -and $tries -lt 20) {
    $tries++
    try {
        $win = $AE::FromHandle($h)
        $table = $win.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($AE::ControlTypeProperty), $CT::Table))
    } catch { "  try ${tries}: $($_.Exception.Message) after $(Ms $first)" }
    if (-not $table) { Start-Sleep -Milliseconds 300 }
}
"FIRST-LOOK table reached after $tries tries, $(Ms $first)"
if (-not $table) { 'FAIL no table'; exit 1 }

$grid = $table.GetCurrentPattern([System.Windows.Automation.GridPattern]::Pattern)
$tp = $table.GetCurrentPattern([System.Windows.Automation.TablePattern]::Pattern)
$rows = $grid.Current.RowCount; $cols = $grid.Current.ColumnCount
"GRID rows=$rows columns=$cols; table name='$($table.Current.Name)' row-or-column-major=$($tp.Current.RowOrColumnMajor)"
Check ($cols -eq 4 -and $rows -gt 0) 'grid counts'
$headers = $tp.Current.GetColumnHeaders() | ForEach-Object { $_.Current.Name }
"TABLE column headers: $($headers -join ', ')"
Check (($headers -join ',') -eq 'Item,Qty,Price,Status') 'table column headers'

foreach ($pair in @(@(0,0), @(1,1), @(5,2), @([int]($rows / 2),3), @(($rows - 1),1))) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $cell = $grid.GetItem($pair[0], $pair[1])
    $gi = $cell.GetCurrentPattern([System.Windows.Automation.GridItemPattern]::Pattern)
    $ti = $cell.GetCurrentPattern([System.Windows.Automation.TableItemPattern]::Pattern)
    $hd = $ti.Current.GetColumnHeaderItems() | ForEach-Object { $_.Current.Name }
    $name = $cell.Current.Name
    $t = Ms $sw
    "CELL ($($pair[0]),$($pair[1])): '$name' row=$($gi.Current.Row) column=$($gi.Current.Column) span=$($gi.Current.RowSpan)x$($gi.Current.ColumnSpan) grid='$($gi.Current.ContainingGrid.Current.Name)' columnHeader='$($hd -join ',')' in $t"
    Check ($gi.Current.Row -eq $pair[0] -and $gi.Current.Column -eq $pair[1]) "grid item position ($($pair[0]),$($pair[1]))"
}

# The walk: sibling navigation over the rows, timing the first and the last thousand.
$limit = if ($Walk -gt 0) { [Math]::Min($Walk, $rows) } else { $rows }
$w = [System.Windows.Automation.TreeWalker]::ControlViewWalker
$total = [Diagnostics.Stopwatch]::StartNew(); $chunk = [Diagnostics.Stopwatch]::StartNew()
$k = $w.GetFirstChild($table); $n = 1; $firstChunk = 0; $lastChunk = 0
while ($k -and $n -lt $limit) {
    $k = $w.GetNextSibling($k); $n++
    if ($n % 1000 -eq 0) { $lastChunk = $chunk.Elapsed.TotalMilliseconds; if ($n -eq 1000) { $firstChunk = $lastChunk }; $chunk.Restart() }
}
"WALK $n of $limit rows in $(Ms $total); first 1000 rows $('{0:0.0}' -f $firstChunk) ms, last 1000 rows $('{0:0.0}' -f $lastChunk) ms"
Check ($n -eq $limit) 'walk reached the last row'

# The Text pattern.
$field = $win.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($AE::NameProperty), 'Notes'))
[TableRec]::Start($win)
$text = $field.GetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern)
$doc = $text.DocumentRange.GetText(-1)
"TEXT document: '$($doc -replace "`n", '\n')'"
$sel = $text.GetSelection()[0]
"TEXT selection: '$($sel.GetText(-1))'"
Check ($sel.GetText(-1) -eq 'Lov') 'selection text'
$r = $sel.Clone(); $r.ExpandToEnclosingUnit([System.Windows.Automation.Text.TextUnit]::Word)
"TEXT word around the selection: '$($r.GetText(-1))'"
Check ($r.GetText(-1) -eq 'Lovelace ') 'word unit'
$r.MoveEndpointByUnit([System.Windows.Automation.Text.TextPatternRangeEndpoint]::End, [System.Windows.Automation.Text.TextUnit]::Word, 1) | Out-Null
$moved = $r.Move([System.Windows.Automation.Text.TextUnit]::Line, 1)
"TEXT after Move(line,1) ($moved): '$($r.GetText(-1))'"
Check ($moved -eq 1 -and $r.GetText(-1) -like 'She saw*') 'line move'
$out = $null; while ([TableRec]::Log.TryDequeue([ref]$out)) {}
$r.Select(); Start-Sleep -Milliseconds 800
$field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('typed text'); Start-Sleep -Milliseconds 800
$heard = @(); while ([TableRec]::Log.TryDequeue([ref]$out)) { $heard += $out }
"EVENTS heard: $($heard -join ', ')"
Check ($heard -contains 'TextSelectionChanged') 'TextSelectionChanged heard after Select'
Check ($heard -contains 'TextChanged') 'TextChanged heard after the text was set'
"TEXT now: '$($text.DocumentRange.GetText(-1))'"
[TableRec]::Stop()

if ($Capture) {
    $rect = $win.Current.BoundingRectangle
    $bmp = New-Object System.Drawing.Bitmap ([int]$rect.Width), ([int]$rect.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp); $hdc = $g.GetHdc()
    [void][TableRec]::PrintWindow($h, $hdc, 2); $g.ReleaseHdc($hdc); $g.Dispose()
    $bmp.Save($Capture); "captured $Capture"
}
"RESULT failures=$fails"
exit $fails
