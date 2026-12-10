# Drives WindowProbe --modal with real keyboard and pointer input (SendInput) and captures only that window's rectangle.
#
#   powershell -ExecutionPolicy Bypass -File ModalDrive.ps1 -Exe <path to WindowProbe.exe> -Out <folder>
#
# Checks, in order: a lone Alt tap leaves the loop running; Alt+Space opens the system menu and the loop keeps ticking while it is open;
# Escape closes it; dragging the bottom-right corner redraws the content mid-drag.
param([string]$Exe, [string]$Out)
$ErrorActionPreference = 'Continue'
New-Item -ItemType Directory -Force $Out | Out-Null
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;

public static class Drive
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; [FieldOffset(8)] public MOUSEINPUT mi; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] i, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint c, uint t);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr c);
    static Drive() { SetProcessDpiAwarenessContext(new IntPtr(-4)); }

    static void Send(INPUT i) { SendInput(1, new[] { i }, Marshal.SizeOf(typeof(INPUT))); }
    static INPUT K(ushort vk, bool up) { var i = new INPUT { type = 1 }; i.ki.vk = vk; i.ki.scan = (ushort)MapVirtualKey(vk, 0); i.ki.flags = (uint)(up ? 2 : 0); return i; }
    public static void Down(ushort vk) { Send(K(vk, false)); System.Threading.Thread.Sleep(40); }
    public static void Up(ushort vk) { Send(K(vk, true)); System.Threading.Thread.Sleep(80); }
    public static void Tap(ushort vk) { Down(vk); Up(vk); }
    static void Mouse(uint flags) { var i = new INPUT { type = 0 }; i.mi.flags = flags; Send(i); }
    public static void Foreground(IntPtr h) { SetForegroundWindow(h); }
    public static void MouseDown(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(80); Mouse(2); System.Threading.Thread.Sleep(80); }
    public static void MouseTo(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(60); }
    public static void MouseUp() { Mouse(4); System.Threading.Thread.Sleep(100); }
    public static string Rect(IntPtr h) { RECT r; GetWindowRect(h, out r); return r.L + "," + r.T + "," + r.R + "," + r.B; }

    // Only the window's own rectangle (and what is drawn over it, such as its system menu) is copied.
    public static void Capture(IntPtr h, string path, int extra)
    {
        RECT r; GetWindowRect(h, out r);
        int w = r.R - r.L + extra, hh = r.B - r.T + extra;
        using (var bmp = new Bitmap(w, hh))
        using (var g = Graphics.FromImage(bmp))
        {
            var screen = GetDC(IntPtr.Zero);
            var dst = g.GetHdc();
            BitBlt(dst, 0, 0, w, hh, screen, r.L, r.T, 0x40CC0020); // SRCCOPY | CAPTUREBLT: layered windows such as the system menu too
            g.ReleaseHdc(dst);
            ReleaseDC(IntPtr.Zero, screen);
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
'@
$log = Join-Path $Out 'probe.log'
Remove-Item $log -ea 0
$p = Start-Process $Exe -ArgumentList '--modal', '--seconds', '90' -PassThru -RedirectStandardOutput $log -NoNewWindow
Start-Sleep 4
$h = $p.MainWindowHandle
for ($i = 0; $i -lt 20 -and $h -eq [IntPtr]::Zero; $i++) { Start-Sleep 1; $p.Refresh(); $h = $p.MainWindowHandle }
"hwnd $h rect " + [Drive]::Rect($h)
function Ticks { (Select-String -Path $log -Pattern '^TICK' | Measure-Object).Count }
function Mark($name) { $n = Ticks; Write-Host "$name : ticks so far $n"; return $n }
# A process started by a job is not foreground: tap Alt (this is the documented way to be allowed to), bring the window forward, and click
# inside it so it has the keyboard.
[Drive]::Tap(0x12); [Drive]::Foreground($h); Start-Sleep 1
$r0 = ([Drive]::Rect($h)).Split(',') | ForEach-Object { [int]$_ }
[Drive]::MouseDown($r0[0] + 300, $r0[1] + 250); [Drive]::MouseUp(); Start-Sleep 1
Write-Host ("keys seen so far: " + (Select-String -Path $log -Pattern '^KEY' | Measure-Object).Count)

# 1. a lone Alt tap
$a = Mark 'before Alt tap'
[Drive]::Tap(0x12); Start-Sleep 2
$b = Mark 'after Alt tap + 2 s'
"RESULT alt-tap loop kept running: " + ($b -gt $a + 10)
# If the Alt tap had opened the keyboard menu loop, this key would go to the menu, not to the window.
[Drive]::Tap(0x47); Start-Sleep 4
"RESULT key after the Alt tap reached the window (the probe grows on G): " + ((Select-String -Path $log -Pattern '^DO G' | Measure-Object).Count -eq 1)

# 1b. the input-method keys by their virtual key: Kanji (0x19), Convert (0x1C), Nonconvert (0x1D), Kana (0x15)
foreach ($vk in 0x19, 0x1C, 0x1D, 0x15) { [Drive]::Tap([uint16]$vk) }
Start-Sleep 1
Write-Host ("RESULT input-method keys named: " + ((Select-String -Path $log -Pattern '^KEY (KanjiMode|Convert|NonConvert|KanaMode) ' | ForEach-Object { $_.Matches[0].Groups[1].Value }) -join ','))

# 2. Alt+Space: the system menu opens, the loop keeps ticking
[Drive]::Capture($h, "$Out\menu-0-before.png", 0)
[Drive]::Down(0x12); [Drive]::Tap(0x20); [Drive]::Up(0x12); Start-Sleep 1
$a = Mark 'menu open'
[Drive]::Capture($h, "$Out\menu-1-open.png", 120)
Start-Sleep 1
[Drive]::Capture($h, "$Out\menu-2-open-later.png", 120)
$b = Mark 'menu open +1.5 s'
"RESULT system menu open, ticks kept coming: " + ($b -ge $a + 7)
[Drive]::Tap(0x1B); Start-Sleep 1
$c = Mark 'after Escape'; Start-Sleep 1
"RESULT after Escape ticks still come: " + ((Ticks) -gt $c + 5)

# 3. drag the bottom-right corner
$r = ([Drive]::Rect($h)).Split(',') | ForEach-Object { [int]$_ }
$x = $r[2] - 3; $y = $r[3] - 3
[Drive]::Capture($h, "$Out\drag-0-before.png", 0)
[Drive]::MouseDown($x, $y)
for ($s = 1; $s -le 12; $s++) { [Drive]::MouseTo($x + $s * 15, $y + $s * 8) }
Start-Sleep -Milliseconds 300
"rect mid-drag " + [Drive]::Rect($h)
[Drive]::Capture($h, "$Out\drag-1-mid.png", 0)
$t0 = Ticks; Start-Sleep 1; "ticks during held drag: " + ((Ticks) - $t0)
[Drive]::MouseUp()
Start-Sleep 1
[Drive]::Capture($h, "$Out\drag-2-after.png", 0)
"rect after " + [Drive]::Rect($h)

# 4. a title-bar drag moves the window while the loop runs
$r = ([Drive]::Rect($h)).Split(',') | ForEach-Object { [int]$_ }
$tx = [int](($r[0] + $r[2]) / 2); $ty = $r[1] + 12
$t0 = Ticks
[Drive]::MouseDown($tx, $ty)
for ($s = 1; $s -le 10; $s++) { [Drive]::MouseTo($tx + $s * 12, $ty + $s * 6) }
"ticks during held title drag: " + ((Ticks) - $t0) + " rect " + [Drive]::Rect($h)
[Drive]::MouseUp()

Stop-Process -Id $p.Id -Force
Select-String -Path $log -Pattern '^(KEY|DO)' | Select-Object -First 40 | ForEach-Object { $_.Line }
