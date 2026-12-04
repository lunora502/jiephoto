# Color palette E2E (ASCII only). Mouse parts need an UNLOCKED desktop.
# 1 startup: 17 preset swatches + custom cell in a 2x9 grid, row-2 toolbar still one line,
#   and BOTH the color swatch and the size chip stay selected (GroupName regression)
# 2 click size then swatch: selections independent, PenColor persisted, ink drawn in that color
# 3 custom cell with no custom color -> system color dialog (owned by canvas, on top); cancel keeps state
# 4 pick RGB in the dialog -> applied + persisted, ink drawn in the custom color
# 5 preset <-> custom switching without the dialog
# 6 restart: custom selection restored; unknown PenColor adopted into the custom cell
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
public static class T7 {
  public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
  [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
  [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
  [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr h, int id);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
  [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr hDesktop);
  public struct RECT { public int L; public int T; public int R; public int B; }
  public struct POINT { public int X; public int Y; }
  public static bool IsDesktopLocked() {
    IntPtr h = OpenInputDesktop(0, false, 0x0001);
    if (h == IntPtr.Zero) return true;
    CloseDesktop(h);
    return false;
  }
}
"@
[void][T7]::SetProcessDPIAware()

$settingsPath = Join-Path $env:APPDATA "JieDraw\settings.json"
$appDir = Join-Path $env:APPDATA "JieDraw"
$winX = 150; $winY = 120; $winW = 1050; $winH = 720   # 700x480 DIP at 150%: the tightest common width

function Find-CanvasHwnd([int]$procId) {
  $script:t7h = [IntPtr]::Zero
  $cb = [T7+EnumProc]{ param($h, $l)
    $w = 0
    [void][T7]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId) {
      $t = New-Object System.Text.StringBuilder 128
      [void][T7]::GetWindowText($h, $t, 128)
      if ($t.ToString() -eq "JieDraw") { $script:t7h = $h }
    }
    return $true
  }
  [void][T7]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:t7h
}
# Visible top-level dialog (class #32770) owned by the JieDraw process
function Find-DialogHwnd([int]$procId) {
  $script:t7d = [IntPtr]::Zero
  $cb = [T7+EnumProc]{ param($h, $l)
    $w = 0
    [void][T7]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId -and [T7]::IsWindowVisible($h)) {
      $c = New-Object System.Text.StringBuilder 128
      [void][T7]::GetClassName($h, $c, 128)
      if ($c.ToString() -eq "#32770") { $script:t7d = $h }
    }
    return $true
  }
  [void][T7]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:t7d
}
function Wait-Dialog([int]$procId, [bool]$appear) {
  for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 150
    $d = Find-DialogHwnd $procId
    if ($appear -and $d -ne [IntPtr]::Zero) { return $d }
    if (-not $appear -and $d -eq [IntPtr]::Zero) { return [IntPtr]::Zero }
  }
  throw "dialog did not $(if ($appear) { 'appear' } else { 'close' })"
}
function Toggle([IntPtr]$hwnd) { [void][T7]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]0) }
function Test-Locked {
  if ([T7]::IsDesktopLocked()) { return $true }
  # Win11: the lock screen (LockApp) can be the foreground window on the input desktop, where
  # OpenInputDesktop still succeeds but every injected click lands on the lock screen instead
  $w = 0
  [void][T7]::GetWindowThreadProcessId([T7]::GetForegroundWindow(), [ref]$w)
  return ($w -ne 0 -and (Get-Process -Id $w -ErrorAction SilentlyContinue).ProcessName -eq "LockApp")
}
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
function Park([IntPtr]$hwnd) {
  $r = (El $hwnd "inkCanvas").Current.BoundingRectangle
  [void][T7]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))   # off the toolbar: no tooltips over swatches
}
# RadioButton chips only react to real clicks (UIA Select sets IsChecked without Click), so click + verify
function Click-Chip([IntPtr]$hwnd, [string]$id) {
  $el = El $hwnd $id
  for ($attempt = 1; $attempt -le 3; $attempt++) {
    $r = $el.Current.BoundingRectangle
    [void][T7]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds 160
    [T7]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [T7]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 350
    if (Is-Selected $hwnd $id) { Park $hwnd; return }
  }
  throw "chip $id not selected after 3 real clicks"
}
function Draw-Line([int]$x0, [int]$y, [int]$len) {
  [void][T7]::SetCursorPos($x0, $y)
  Start-Sleep -Milliseconds 140
  [T7]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
  for ($i = 0; $i -le 30; $i++) { [void][T7]::SetCursorPos($x0 + $i * [int]($len / 30), $y); Start-Sleep -Milliseconds 10 }
  [T7]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 500
}
function Save-Latest {
  Press $script:h "btnSave"
  Start-Sleep -Milliseconds 700
  $dir = Join-Path ([Environment]::GetFolderPath("MyPictures")) "JieDraw"
  return (Get-ChildItem $dir -Filter *.png | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
}
# Count pixels within +/-tol of (r,g,b) in a canvas-relative band of the exported PNG
function Count-PixelsNear([string]$png, [int]$x0, [int]$x1, [int]$y0, [int]$y1, [int]$r, [int]$g, [int]$b, [int]$tol) {
  $bmp = New-Object System.Drawing.Bitmap($png)
  $count = 0
  for ($y = $y0; $y -lt $y1; $y++) {
    for ($x = $x0; $x -lt $x1; $x++) {
      $c = $bmp.GetPixel($x, $y)
      if ([Math]::Abs($c.R - $r) -le $tol -and [Math]::Abs($c.G - $g) -le $tol -and [Math]::Abs($c.B - $b) -le $tol) { $count++ }
    }
  }
  $bmp.Dispose(); return $count
}
function Get-Setting([string]$name) { (Get-Content $settingsPath -Raw | ConvertFrom-Json).$name }
function Set-Settings([hashtable]$values) {
  $cfg = Get-Content $settingsPath -Raw | ConvertFrom-Json
  foreach ($k in $values.Keys) {
    if ($cfg.PSObject.Properties[$k] -ne $null) { $cfg.$k = $values[$k] }
    else { $cfg | Add-Member -NotePropertyName $k -NotePropertyValue $values[$k] }
  }
  $cfg | ConvertTo-Json | Set-Content $settingsPath -Encoding UTF8
}
function Start-App {
  Start-Process -FilePath $Exe
  Start-Sleep -Milliseconds 2200
  $proc = Get-Process JieDraw | Select-Object -First 1
  $h = Find-CanvasHwnd $proc.Id
  if ($h -eq [IntPtr]::Zero) { throw "canvas window not found" }
  if (-not [T7]::IsWindowVisible($h)) { Toggle $h; Start-Sleep -Milliseconds 900 }
  [void][T7]::SetWindowPos($h, [IntPtr]::Zero, $winX, $winY, $winW, $winH, 0x0004)
  Start-Sleep -Milliseconds 900
  return $h
}
function Stop-App { Stop-Process -Name JieDraw -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 700 }

# ---- clean start with a known color/size
Stop-App
foreach ($f in @("draft.isf", "draft-images.json")) { Remove-Item (Join-Path $appDir $f) -Force -ErrorAction SilentlyContinue }
Remove-Item (Join-Path $appDir "draft-images") -Recurse -Force -ErrorAction SilentlyContinue
Set-Settings @{ PenColor = "#E5484D"; PenSize = 4; CustomColor = "" }
$h = Start-App
$proc = Get-Process JieDraw | Select-Object -First 1
$locked = Test-Locked

# --- 1. palette shape, single-row toolbar, independent selections
$root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
$cond = New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "inkCanvas")
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$swatches = @{}
foreach ($e in $all) {
  $id = $e.Current.AutomationId
  if ($id -like "swatch_*" -or $id -eq "swatchCustom") { $swatches[$id] = $e.Current.BoundingRectangle }
}
if ($swatches.Count -ne 18) { throw "FAIL 1: expected 18 swatch cells, got $($swatches.Count)" }
$rows = $swatches.Values | ForEach-Object { [Math]::Round($_.Y) } | Group-Object
if ($rows.Count -ne 2 -or @($rows | Where-Object { $_.Count -ne 9 }).Count -ne 0) { throw "FAIL 1: swatches are not a 2x9 grid (rows: $(($rows | ForEach-Object { $_.Count }) -join 'x'))" }
if (-not (Is-Selected $h "swatch_E5484D")) { throw "FAIL 1: PenColor swatch not selected at startup" }
if (-not (Is-Selected $h "s2")) { throw "FAIL 1: PenSize chip not selected at startup" }
$gridTop = ($swatches.Values | ForEach-Object { $_.Top } | Measure-Object -Minimum).Minimum
$gridBottom = ($swatches.Values | ForEach-Object { $_.Bottom } | Measure-Object -Maximum).Maximum
$centers = @($gridTop + ($gridBottom - $gridTop) / 2) + @("s1", "mPen", "mLasso", "btnCopy", "btnSave") | ForEach-Object {
  if ($_ -is [string]) { $r = (El $h $_).Current.BoundingRectangle; [Math]::Round($r.Y + $r.Height / 2) }
  else { [Math]::Round($_) }
}
if ((($centers | Measure-Object -Maximum).Maximum - ($centers | Measure-Object -Minimum).Minimum) -gt 3) { throw "FAIL 1: row-2 controls not on one line (centers: $($centers -join ','))" }
$wr = New-Object T7+RECT
[void][T7]::GetWindowRect($h, [ref]$wr)
$saveRight = (El $h "btnSave").Current.BoundingRectangle.Right
if ($saveRight -gt $wr.R + 2) { throw "FAIL 1: row-2 overflows window (right=$saveRight vs $($wr.R))" }
Write-Host ("OK 1: 2x9 palette, one-line row-2 (centers {0}-{1}, spare {2}px), color+size both selected" -f ($centers | Measure-Object -Minimum).Minimum, ($centers | Measure-Object -Maximum).Maximum, ($wr.R - $saveRight))

if ($locked) { Write-Host "SKIP 2-6a: desktop locked (real clicks unavailable)" }
# Single-pass loop: `break` drops out of the remaining mouse steps if the desktop locks mid-run
foreach ($once in 1..1) {
  if ($locked) { break }
  # --- 2. size click keeps swatch selection; swatch click keeps size; ink is drawn in that color
  Click-Chip $h "s3"
  if (-not (Is-Selected $h "swatch_E5484D")) { throw "FAIL 2: size click cleared the color selection" }
  Click-Chip $h "swatch_3B82F6"
  if (-not (Is-Selected $h "s3")) { throw "FAIL 2: swatch click cleared the size selection" }
  if ((Get-Setting "PenColor") -ne "#3B82F6") { throw "FAIL 2: PenColor not persisted" }
  $ink = (El $h "inkCanvas").Current.BoundingRectangle
  $lx = [int]($ink.X + $ink.Width * 0.10); $ly = [int]($ink.Y + $ink.Height * 0.5)
  Draw-Line $lx $ly 300
  $png2 = Save-Latest
  $cx = [int]($ink.Width * 0.10) + 20; $cy = [int]($ink.Height * 0.5)
  $blue = Count-PixelsNear $png2 $cx ($cx + 260) ($cy - 14) ($cy + 14) 59 130 246 45
  if ($blue -lt 800) { throw "FAIL 2: stroke not drawn in blue #3B82F6 (pixels=$blue)" }
  Write-Host "OK 2: size/color selections independent; blue stroke rendered (pixels=$blue)"

  if (Test-Locked) { Write-Host "SKIP 3-6a: desktop locked during the run"; break }
  # --- 3. custom cell, no custom color yet -> dialog owned by canvas and on top; cancel keeps state
  Click-Chip $h "swatchCustom"
  $dlg = Wait-Dialog $proc.Id $true
  if ([T7]::GetWindow($dlg, 4) -ne $h) { throw "FAIL 3: color dialog is not owned by the canvas window" }
  $dr = New-Object T7+RECT
  [void][T7]::GetWindowRect($dlg, [ref]$dr)
  $pt = New-Object T7+POINT; $pt.X = [int](($dr.L + $dr.R) / 2); $pt.Y = [int](($dr.T + $dr.B) / 2)
  if ([T7]::GetAncestor([T7]::WindowFromPoint($pt), 2) -ne $dlg) { throw "FAIL 3: color dialog is covered by another window" }
  [void][T7]::PostMessage($dlg, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)   # WM_CLOSE = cancel
  [void](Wait-Dialog $proc.Id $false)
  Start-Sleep -Milliseconds 400
  if ((Get-Setting "PenColor") -ne "#3B82F6") { throw "FAIL 3: cancelled dialog changed PenColor" }
  if ((Is-Selected $h "swatchCustom") -or -not (Is-Selected $h "swatch_3B82F6")) { throw "FAIL 3: selection not restored after cancel" }
  Write-Host "OK 3: color dialog owned by canvas and on top; cancel keeps color and selection"

  if (Test-Locked) { Write-Host "SKIP 4-6a: desktop locked during the run"; break }
  # --- 4. pick RGB(200,100,50) in the dialog -> applied, persisted, drawn
  Click-Chip $h "swatchCustom"
  $dlg = Wait-Dialog $proc.Id $true
  $ids = @(706, 707, 708)   # COLOR_RED / COLOR_GREEN / COLOR_BLUE edit boxes
  $vals = @("200", "100", "50")
  for ($i = 0; $i -lt 3; $i++) { [void][T7]::SendMessage([T7]::GetDlgItem($dlg, $ids[$i]), 0x000C, [IntPtr]::Zero, $vals[$i]) }
  Start-Sleep -Milliseconds 1200   # the dialog samples the edit boxes on a timer
  [void][T7]::PostMessage($dlg, 0x0111, [IntPtr]1, [T7]::GetDlgItem($dlg, 1))   # WM_COMMAND IDOK
  [void](Wait-Dialog $proc.Id $false)
  Start-Sleep -Milliseconds 400
  if ((Get-Setting "PenColor") -ne "#C86432" -or (Get-Setting "CustomColor") -ne "#C86432") { throw "FAIL 4: picked color not applied (PenColor=$(Get-Setting 'PenColor') CustomColor=$(Get-Setting 'CustomColor'))" }
  if (-not (Is-Selected $h "swatchCustom")) { throw "FAIL 4: custom cell not selected after picking" }
  Press $h "btnClear"; Start-Sleep -Milliseconds 400
  Draw-Line $lx $ly 300
  $png4 = Save-Latest
  $custom = Count-PixelsNear $png4 $cx ($cx + 260) ($cy - 14) ($cy + 14) 200 100 50 45
  if ($custom -lt 800) { throw "FAIL 4: stroke not drawn in custom color (pixels=$custom)" }
  Write-Host "OK 4: custom color #C86432 applied, persisted and rendered (pixels=$custom)"

  if (Test-Locked) { Write-Host "SKIP 5-6a: desktop locked during the run"; break }
  # --- 5. preset <-> custom switching without the dialog
  Click-Chip $h "swatch_E5484D"
  if ((Get-Setting "PenColor") -ne "#E5484D") { throw "FAIL 5: preset click did not apply" }
  Click-Chip $h "swatchCustom"
  if ((Find-DialogHwnd $proc.Id) -ne [IntPtr]::Zero) { throw "FAIL 5: dialog opened when re-selecting the existing custom color" }
  if ((Get-Setting "PenColor") -ne "#C86432") { throw "FAIL 5: custom cell click did not re-apply the custom color" }
  Write-Host "OK 5: preset <-> custom switching is one click, no dialog"

  if (Test-Locked) { Write-Host "SKIP 6a: desktop locked during the run"; break }
  # --- 6a. restart restores the custom selection
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  Stop-App
  $h = Start-App
  if (-not (Is-Selected $h "swatchCustom")) { throw "FAIL 6a: custom selection not restored after restart" }
  Write-Host "OK 6a: custom color still selected after restart"
}

# --- 6b. unknown PenColor (hand-edited settings) is adopted by the custom cell (input-free)
Stop-App
Set-Settings @{ PenColor = "#123456"; CustomColor = "" }
$h = Start-App
if (-not (Is-Selected $h "swatchCustom")) { throw "FAIL 6b: unknown PenColor not adopted by the custom cell" }
Press $h "btnHide"; Start-Sleep -Milliseconds 900   # hiding the canvas flushes settings (SaveWindowBounds)
if ((Get-Setting "CustomColor") -ne "#123456") { throw "FAIL 6b: adopted CustomColor not persisted ($((Get-Setting 'CustomColor')))" }
Toggle $h; Start-Sleep -Milliseconds 900
Write-Host "OK 6b: unknown PenColor #123456 adopted by the custom cell"

# toolbar screenshot for the record
$wr = New-Object T7+RECT
[void][T7]::GetWindowRect($h, [ref]$wr)
[void][T7]::SetCursorPos($wr.L + 300, $wr.B - 30); Start-Sleep -Milliseconds 400
$shot = Join-Path $OutDir "t7-palette.png"
$bmp = New-Object System.Drawing.Bitmap(($wr.R - $wr.L), 120)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($wr.L, $wr.T, 0, 0, $bmp.Size)
$g.Dispose(); $bmp.Save($shot, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()

Stop-App
Write-Host "T7 COLOR PALETTE ALL PASS"
