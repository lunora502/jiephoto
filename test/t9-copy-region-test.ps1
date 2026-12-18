# v0.5 "copy region": drag a rectangle on the canvas -> that area goes to the clipboard as an image. ASCII only.
# NEEDS AN UNLOCKED, UNATTENDED DESKTOP: shows the canvas, injects real mouse/keyboard input and overwrites the clipboard.
# 1 toolbar button arms -> real drag -> clipboard image size matches the drag (physical px), pixels match the canvas
#   (white canvas above the pasted image, red inside it), pen tool restored afterwards
# 2 Ctrl+Shift+C arms the same way; Esc cancels without hiding the canvas; pressing the button again cancels
# 3 right-click cancels; the pen still draws afterwards
param(
  [string]$Exe = "$PSScriptRoot\..\src\JieDraw\bin\Release\net8.0-windows\win-x64\publish\JieDraw.exe",
  [string]$OutDir = "$PSScriptRoot\..\test-out"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class T9 {
  public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, int data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
  [DllImport("user32.dll", SetLastError=true)] public static extern bool CloseDesktop(IntPtr hDesktop);
  public static bool IsDesktopLocked() {
    IntPtr h = OpenInputDesktop(0, false, 0x0001);
    if (h == IntPtr.Zero) return true;
    CloseDesktop(h);
    return false;
  }
}
"@
[void][T9]::SetProcessDPIAware()

$appDir = Join-Path $env:APPDATA "JieDraw"
$settingsPath = Join-Path $appDir "settings.json"
$tracePath = Join-Path $appDir "trace.log"
$winX = 150; $winY = 120; $winW = 1050; $winH = 720

function Test-Locked {
  if ([T9]::IsDesktopLocked()) { return $true }
  $w = 0
  [void][T9]::GetWindowThreadProcessId([T9]::GetForegroundWindow(), [ref]$w)
  return ($w -ne 0 -and (Get-Process -Id $w -ErrorAction SilentlyContinue).ProcessName -eq "LockApp")
}
function Find-HwndByTitle([int]$procId, [string]$title) {
  $script:t9h = [IntPtr]::Zero
  $cb = [T9+EnumProc]{ param($h, $l)
    $w = 0
    [void][T9]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId) {
      $t = New-Object System.Text.StringBuilder 128
      [void][T9]::GetWindowText($h, $t, 128)
      if ($t.ToString() -eq $title) { $script:t9h = $h }
    }
    return $true
  }
  [void][T9]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:t9h
}
function Toggle([IntPtr]$hwnd) { [void][T9]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]::Zero) }
function El([IntPtr]$hwnd, [string]$id) {
  $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
  $cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
  $b = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
  if ($b -eq $null) { throw "element $id not found" }
  return $b
}
function Press([IntPtr]$hwnd, [string]$id) {
  (El $hwnd $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Is-Selected([IntPtr]$hwnd, [string]$id) {
  $pat = $null
  if (-not (El $hwnd $id).TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pat)) { return $false }
  return $pat.Current.IsSelected
}
function Drag([int]$x0, [int]$y0, [int]$x1, [int]$y1) {
  [void][T9]::SetCursorPos($x0, $y0)
  Start-Sleep -Milliseconds 140
  [T9]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
  for ($i = 1; $i -le 18; $i++) {
    [void][T9]::SetCursorPos($x0 + [int](($x1 - $x0) * $i / 18), $y0 + [int](($y1 - $y0) * $i / 18))
    Start-Sleep -Milliseconds 12
  }
  [T9]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 450
}
function Send-KeyCombo([byte[]]$mods, [byte]$vk) {
  foreach ($m in $mods) { [T9]::keybd_event($m, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 40 }
  [T9]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 50
  [T9]::keybd_event($vk, 0, 2, [UIntPtr]::Zero)
  for ($i = $mods.Length - 1; $i -ge 0; $i--) { Start-Sleep -Milliseconds 40; [T9]::keybd_event($mods[$i], 0, 2, [UIntPtr]::Zero) }
  Start-Sleep -Milliseconds 350
}
function Set-Settings([hashtable]$values) {
  $cfg = if (Test-Path $settingsPath) { Get-Content $settingsPath -Raw | ConvertFrom-Json } else { [PSCustomObject]@{} }
  foreach ($k in $values.Keys) {
    if ($cfg.PSObject.Properties[$k] -ne $null) { $cfg.$k = $values[$k] }
    else { $cfg | Add-Member -NotePropertyName $k -NotePropertyValue $values[$k] }
  }
  New-Item -ItemType Directory -Force -Path $appDir | Out-Null
  $cfg | ConvertTo-Json | Set-Content $settingsPath -Encoding UTF8
}
function Stop-App { Stop-Process -Name JieDraw -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 600 }
function Start-App {
  Start-Process -FilePath $Exe
  Start-Sleep -Milliseconds 2200
  $p = Get-Process JieDraw | Select-Object -First 1
  $hwnd = Find-HwndByTitle $p.Id "JieDraw"
  if ($hwnd -eq [IntPtr]::Zero) { throw "canvas window not found" }
  if (-not [T9]::IsWindowVisible($hwnd)) { Toggle $hwnd; Start-Sleep -Milliseconds 800 }
  [void][T9]::SetWindowPos($hwnd, [IntPtr]::Zero, $winX, $winY, $winW, $winH, 0x0004)
  Start-Sleep -Milliseconds 600
  return @($p, $hwnd)
}
# trace.log lines appended since a mark (the app logs every copy-region state change)
function Trace-Since([int]$mark) { return ((Get-Content $tracePath) | Select-Object -Skip $mark) -join "`n" }

# --- clean start
Stop-App
foreach ($f in @("draft.isf", "draft-images.json")) { Remove-Item (Join-Path $appDir $f) -Force -ErrorAction SilentlyContinue }
Remove-Item (Join-Path $appDir "draft-images") -Recurse -Force -ErrorAction SilentlyContinue
Set-Settings @{ PenColor = "#1A1A1A"; PenSize = 4; CanvasBackground = "white"; TransparentExport = $false; Hotkey = "Alt+Q"; Topmost = $true }
$pair = Start-App; $proc = $pair[0]; $h = $pair[1]
if (Test-Locked) {
  Stop-App
  Write-Host "SKIP (locked desktop): copy-region needs real mouse input and the clipboard"
  exit 0
}

# --- 1. button arms -> real drag -> clipboard image
[void][T9]::SetForegroundWindow($h); Start-Sleep -Milliseconds 250
# Canvas content: solid red 400x300 image pasted at the canvas center (600x450 physical px at 150%).
$bmpRed = New-Object System.Drawing.Bitmap(400, 300)
$gRed = [System.Drawing.Graphics]::FromImage($bmpRed)
$gRed.Clear([System.Drawing.Color]::FromArgb(255, 220, 40, 40)); $gRed.Dispose()
[System.Windows.Forms.Clipboard]::SetImage($bmpRed); $bmpRed.Dispose()
Start-Sleep -Milliseconds 300
Press $h "btnPaste"; Start-Sleep -Milliseconds 800

$ink = (El $h "inkCanvas").Current.BoundingRectangle
$cx = [int]($ink.X + $ink.Width / 2); $cy = [int]($ink.Y + $ink.Height / 2)
$mark = (Get-Content $tracePath).Count
Press $h "btnCopyRegion"; Start-Sleep -Milliseconds 300
# drag: starts 35px above the pasted image, ends inside it -> crop = white band on top, red below
Drag ($cx - 100) ($cy - 260) ($cx + 100) ($cy + 60)
Start-Sleep -Milliseconds 900
$log = Trace-Since $mark
if ($log -notmatch "copy region: armed") { throw "FAIL 1: btnCopyRegion did not arm. log=[$log]" }
$m = [regex]::Match($log, "copy region: crop (\d+)x(\d+)px")
if (-not $m.Success) { throw "FAIL 1: drag produced no region copy. log=[$log]" }
$cropW = [int]$m.Groups[1].Value; $cropH = [int]$m.Groups[2].Value
if ([Math]::Abs($cropW - 200) -gt 2 -or [Math]::Abs($cropH - 140) -gt 2) {
  throw "FAIL 1: crop ${cropW}x${cropH}px, expected about 200x140 (200x140 physical px drag)"
}
$clip = [System.Windows.Forms.Clipboard]::GetImage()
if ($clip -eq $null) { throw "FAIL 1: clipboard has no image" }
if ([Math]::Abs($clip.Width - $cropW) -gt 1 -or [Math]::Abs($clip.Height - $cropH) -gt 1) {
  throw "FAIL 1: clipboard image $($clip.Width)x$($clip.Height) != crop ${cropW}x${cropH}"
}
$cTop = $clip.GetPixel([int]($clip.Width / 2), 8)
$cMid = $clip.GetPixel([int]($clip.Width / 2), 90)
$clip.Dispose()
if ($cTop.R -lt 240 -or $cTop.G -lt 240 -or $cTop.B -lt 240) {
  throw "FAIL 1: crop top should be white canvas above the image, got $($cTop.R),$($cTop.G),$($cTop.B)"
}
if ($cMid.R -lt 200 -or $cMid.G -gt 60 -or $cMid.B -gt 60) {
  throw "FAIL 1: crop middle should be the red pasted image, got $($cMid.R),$($cMid.G),$($cMid.B)"
}
if ($log -notmatch "clipboard: ") { throw "FAIL 1: clipboard write not logged. log=[$log]" }
if (-not (Is-Selected $h "mPen")) { throw "FAIL 1: tool not restored to pen after copy" }
Write-Host "OK 1: drag -> clipboard image ${cropW}x${cropH}px, white top band + red image content, pen restored"

# --- 2. Ctrl+Shift+C arms; Esc cancels without hiding; pressing the button again cancels
$mark = (Get-Content $tracePath).Count
[void][T9]::SetForegroundWindow($h); Start-Sleep -Milliseconds 250
Send-KeyCombo @(0x11, 0x10) 0x43  # Ctrl+Shift+C
$log = Trace-Since $mark
if ($log -notmatch "copy region: armed") { throw "FAIL 2: Ctrl+Shift+C did not arm copy region. log=[$log]" }
Send-KeyCombo @() 0x1B  # Esc
Start-Sleep -Milliseconds 300
$log = Trace-Since $mark
if ($log -notmatch "copy region: cancelled") { throw "FAIL 2: Esc did not cancel copy region. log=[$log]" }
if (-not [T9]::IsWindowVisible($h)) { throw "FAIL 2: Esc hid the canvas instead of only canceling copy region" }
Press $h "btnCopyRegion"; Start-Sleep -Milliseconds 250
Press $h "btnCopyRegion"; Start-Sleep -Milliseconds 250
$log = Trace-Since $mark
if ([regex]::Matches($log, "copy region: cancelled").Count -lt 2) {
  throw "FAIL 2: pressing the button twice should arm then cancel. log=[$log]"
}
Write-Host "OK 2: Ctrl+Shift+C arms, Esc cancels (canvas stays visible), button toggles arm/cancel"

# --- 3. right-click cancels; the pen still draws afterwards
$mark = (Get-Content $tracePath).Count
Press $h "btnCopyRegion"; Start-Sleep -Milliseconds 250
# the cursor is still on the canvas from step 1
[T9]::mouse_event(8, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60   # RIGHTDOWN
[T9]::mouse_event(16, 0, 0, 0, [UIntPtr]::Zero)                               # RIGHTUP
Start-Sleep -Milliseconds 400
$log = Trace-Since $mark
if ($log -notmatch "copy region: cancelled") { throw "FAIL 3: right-click did not cancel copy region. log=[$log]" }
Drag ($cx + 150) ($cy - 40) ($cx + 260) ($cy + 40)
Start-Sleep -Milliseconds 800
$log = Trace-Since $mark
if ($log -notmatch "undo push burst") { throw "FAIL 3: pen did not draw after cancel. log=[$log]" }
if (-not (Is-Selected $h "mPen")) { throw "FAIL 3: pen chip not selected after cancel" }
Write-Host "OK 3: right-click cancels, pen draws again afterwards"

Stop-App
Write-Host "ALL PASS (t9 copy region)"
