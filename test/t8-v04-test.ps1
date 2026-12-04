# v0.4.0 full runtime E2E verification (ASCII only). Lock-aware for mouse/keyboard steps.
# 1 version 0.4.0 + row-1/row-2 layout + narrow window (MinWidth 660 DIP) statusText non-overlap
# 2 canvas background cycle (white -> grid -> dot -> dark -> white) persisted & exported
# 3 transparent clipboard copy writes native PNG stream with actual alpha=0 transparent pixels
# 4 Ctrl+7/8/9/0 shortcuts + ALL 4 shapes (line+Shift horizontal, ellipse+Shift circle, rect+color+segment hit-test, arrow+undo/redo)
# 5 real OLE Drag & Drop of an image file onto canvas
# 6 Open Save Folder via Ctrl+Shift+O (verifies Explorer opens save dir + trace log, then closes Explorer cleanly)
# 7 AnnotateWindow full runtime: draw blue stroke -> undo -> redo -> erase -> pen -> draw -> toolbar Esc closes both windows
# 8 ScreenshotOverlayWindow full runtime: full virtual screen + live pixel size badge during drag + right-click cancel
# 9 SettingsWindow hotkeyBox Backspace clears hotkey text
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
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Forms;
public static class T8 {
  public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, int data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
  [DllImport("user32.dll", SetLastError=true)] public static extern bool CloseDesktop(IntPtr hDesktop);
  public struct RECT { public int L; public int T; public int R; public int B; }
  public static bool IsDesktopLocked() {
    IntPtr h = OpenInputDesktop(0, false, 0x0001);
    if (h == IntPtr.Zero) return true;
    CloseDesktop(h);
    return false;
  }
  // Real Win32 OLE Drag & Drop of a file path from a tiny helper form onto target screen coordinates
  public static DragDropEffects PerformFileDrop(string filePath, int startX, int startY, int targetX, int targetY) {
    DragDropEffects result = DragDropEffects.None;
    Exception err = null;
    var t = new Thread(() => {
      try {
        using (var form = new Form()) {
          form.FormBorderStyle = FormBorderStyle.None;
          form.ShowInTaskbar = false;
          form.StartPosition = FormStartPosition.Manual;
          form.Left = startX - 20;
          form.Top = startY - 20;
          form.Width = 40;
          form.Height = 40;
          form.TopMost = true;
          form.Shown += (s, e) => {
            var starter = new Thread(() => {
              Thread.Sleep(120);
              SetCursorPos(startX, startY);
              Thread.Sleep(50);
              mouse_event(2, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN triggers MouseDown -> DoDragDrop
            });
            starter.Start();
          };
          form.MouseDown += (s, e) => {
            var mover = new Thread(() => {
              Thread.Sleep(150);
              for (int i = 0; i <= 15; i++) {
                int x = startX + (targetX - startX) * i / 15;
                int y = startY + (targetY - startY) * i / 15;
                SetCursorPos(x, y);
                Thread.Sleep(20);
              }
              Thread.Sleep(180);
              mouse_event(4, 0, 0, 0, UIntPtr.Zero); // LEFTUP drops file
            });
            mover.Start();
            var data = new DataObject(DataFormats.FileDrop, new string[] { filePath });
            result = form.DoDragDrop(data, DragDropEffects.Copy);
            mover.Join(2000);
            form.Close();
          };
          Application.Run(form);
        }
      } catch (Exception ex) { err = ex; }
    });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    if (!t.Join(10000)) throw new TimeoutException("OLE file drop timed out");
    if (err != null) throw err;
    return result;
  }
}
"@ -ReferencedAssemblies System.Windows.Forms, System.Drawing
[void][T8]::SetProcessDPIAware()

$appDir = Join-Path $env:APPDATA "JieDraw"
$settingsPath = Join-Path $appDir "settings.json"
$tracePath = Join-Path $appDir "trace.log"
$winX = 150; $winY = 120; $winW = 1050; $winH = 720

function Test-Locked {
  if ([T8]::IsDesktopLocked()) { return $true }
  $w = 0
  [void][T8]::GetWindowThreadProcessId([T8]::GetForegroundWindow(), [ref]$w)
  return ($w -ne 0 -and (Get-Process -Id $w -ErrorAction SilentlyContinue).ProcessName -eq "LockApp")
}
function Find-HwndByTitle([int]$procId, [string]$title) {
  $script:t8h = [IntPtr]::Zero
  $cb = [T8+EnumProc]{ param($h, $l)
    $w = 0
    [void][T8]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId) {
      $t = New-Object System.Text.StringBuilder 128
      [void][T8]::GetWindowText($h, $t, 128)
      if ($t.ToString() -eq $title) { $script:t8h = $h }
    }
    return $true
  }
  [void][T8]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:t8h
}
function Wait-Hwnd([int]$procId, [string]$title, [bool]$want = $true) {
  for ($i = 0; $i -lt 45; $i++) {
    Start-Sleep -Milliseconds 150
    $h = Find-HwndByTitle $procId $title
    if ($want -and $h -ne [IntPtr]::Zero) { return $h }
    if (-not $want -and $h -eq [IntPtr]::Zero) { return [IntPtr]::Zero }
  }
  throw "window [$title] wait failed (want=$want)"
}
function Toggle([IntPtr]$hwnd) { [void][T8]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]::Zero) }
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
function Click-Chip([IntPtr]$hwnd, [string]$id) {
  $el = El $hwnd $id
  for ($attempt = 1; $attempt -le 3; $attempt++) {
    $r = $el.Current.BoundingRectangle
    [void][T8]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds 150
    [T8]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [T8]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 350
    if (Is-Selected $hwnd $id) { return }
  }
  throw "chip $id not selected after 3 clicks"
}
function Click-At([int]$x, [int]$y) {
  [void][T8]::SetCursorPos($x, $y)
  Start-Sleep -Milliseconds 140
  [T8]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [T8]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 400
}
function Drag([int]$x0, [int]$y0, [int]$x1, [int]$y1, [bool]$shift = $false) {
  if ($shift) { [T8]::keybd_event(0x10, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 80 }
  [void][T8]::SetCursorPos($x0, $y0)
  Start-Sleep -Milliseconds 140
  [T8]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
  for ($i = 0; $i -le 18; $i++) {
    [void][T8]::SetCursorPos($x0 + [int](($x1 - $x0) * $i / 18), $y0 + [int](($y1 - $y0) * $i / 18))
    Start-Sleep -Milliseconds 12
  }
  [T8]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  if ($shift) { Start-Sleep -Milliseconds 80; [T8]::keybd_event(0x10, 0, 2, [UIntPtr]::Zero) }
  Start-Sleep -Milliseconds 450
}
function Send-KeyCombo([byte[]]$mods, [byte]$vk) {
  foreach ($m in $mods) { [T8]::keybd_event($m, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 40 }
  [T8]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 50
  [T8]::keybd_event($vk, 0, 2, [UIntPtr]::Zero)
  for ($i = $mods.Length - 1; $i -ge 0; $i--) { Start-Sleep -Milliseconds 40; [T8]::keybd_event($mods[$i], 0, 2, [UIntPtr]::Zero) }
  Start-Sleep -Milliseconds 350
}
function Save-Latest([IntPtr]$hwnd) {
  Press $hwnd "btnSave"
  Start-Sleep -Milliseconds 900
  $dir = Join-Path ([Environment]::GetFolderPath("MyPictures")) "JieDraw"
  return (Get-ChildItem $dir -Filter *.png | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
}
function Count-NonWhite([string]$png) {
  $bmp = New-Object System.Drawing.Bitmap($png)
  $count = 0
  $sx = [Math]::Max(1, [int]($bmp.Width / 300))
  $sy = [Math]::Max(1, [int]($bmp.Height / 300))
  for ($y = 0; $y -lt $bmp.Height; $y += $sy) {
    for ($x = 0; $x -lt $bmp.Width; $x += $sx) {
      $c = $bmp.GetPixel($x, $y)
      if ($c.R -lt 235 -or $c.G -lt 235 -or $c.B -lt 235) { $count++ }
    }
  }
  $bmp.Dispose(); return $count
}
function Get-NonWhiteBBox([string]$png) {
  $bmp = New-Object System.Drawing.Bitmap($png)
  $minX = $bmp.Width; $maxX = -1; $minY = $bmp.Height; $maxY = -1; $hits = 0
  for ($y = 0; $y -lt $bmp.Height; $y += 2) {
    for ($x = 0; $x -lt $bmp.Width; $x += 2) {
      $c = $bmp.GetPixel($x, $y)
      if ($c.R -lt 220 -or $c.G -lt 220 -or $c.B -lt 220) {
        $hits++
        if ($x -lt $minX) { $minX = $x }; if ($x -gt $maxX) { $maxX = $x }
        if ($y -lt $minY) { $minY = $y }; if ($y -gt $maxY) { $maxY = $y }
      }
    }
  }
  $bmp.Dispose()
  return @{ Hits = $hits; W = ($maxX - $minX); H = ($maxY - $minY); MinY = $minY; MaxY = $maxY }
}
function Count-ScreenBlue([int]$x0, [int]$y0, [int]$w, [int]$h) {
  $bmp = New-Object System.Drawing.Bitmap($w, $h)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($x0, $y0, 0, 0, (New-Object System.Drawing.Size($w, $h)))
  $g.Dispose()
  $hits = 0
  for ($y = 0; $y -lt $h; $y += 2) {
    for ($x = 0; $x -lt $w; $x += 2) {
      $c = $bmp.GetPixel($x, $y)
      if ($c.B -gt 170 -and $c.R -lt 150 -and $c.G -gt 100 -and $c.G -lt 215) { $hits++ }
    }
  }
  $bmp.Dispose()
  return $hits
}
function Get-Setting([string]$name) { (Get-Content $settingsPath -Raw | ConvertFrom-Json).$name }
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
  $h = Find-HwndByTitle $p.Id "JieDraw"
  if ($h -eq [IntPtr]::Zero) { throw "canvas window not found" }
  if (-not [T8]::IsWindowVisible($h)) { Toggle $h; Start-Sleep -Milliseconds 800 }
  [void][T8]::SetWindowPos($h, [IntPtr]::Zero, $winX, $winY, $winW, $winH, 0x0004)
  Start-Sleep -Milliseconds 600
  return @($p, $h)
}

# --- clean start
Stop-App
foreach ($f in @("draft.isf", "draft-images.json")) { Remove-Item (Join-Path $appDir $f) -Force -ErrorAction SilentlyContinue }
Remove-Item (Join-Path $appDir "draft-images") -Recurse -Force -ErrorAction SilentlyContinue
Set-Settings @{ PenColor = "#1A1A1A"; PenSize = 4; CanvasBackground = "white"; TransparentExport = $false; Hotkey = "Alt+Q" }
$pair = Start-App; $proc = $pair[0]; $h = $pair[1]
$locked = Test-Locked

# --- 1. version 0.4.0 + row-1/row-2 layout + narrow window (MinWidth 660 DIP = 990px @ 150%) statusText room
$ver = (Get-Item $Exe).VersionInfo.FileVersion
if ($ver -notlike "0.4.0*") { throw "FAIL 1: expected version 0.4.0, got $ver" }
$wr = New-Object T8+RECT
[void][T8]::GetWindowRect($h, [ref]$wr)
foreach ($id in @("mShapeLine","mShapeArrow","mShapeRect","mShapeEllipse","btnBg")) {
  $r = (El $h $id).Current.BoundingRectangle
  if ($r.IsEmpty -or $r.Right -gt $wr.R + 2) { throw "FAIL 1: $id missing or out of bounds" }
}
$saveRight = (El $h "btnSave").Current.BoundingRectangle.Right
if ($saveRight -gt $wr.R + 2) { throw "FAIL 1: row-2 overflows window ($saveRight vs $($wr.R))" }
# Shrink to MinWidth=660 DIP (990px @ 150%) and flash status to verify statusText is not squished or overlapped
[void][T8]::SetWindowPos($h, [IntPtr]::Zero, $winX, $winY, 990, $winH, 0x0004)
Start-Sleep -Milliseconds 350
Press $h "btnBg"; Start-Sleep -Milliseconds 250
$stRect = (El $h "statusText").Current.BoundingRectangle
$lineRect = (El $h "mShapeLine").Current.BoundingRectangle
if ($stRect.Width -lt 100) { throw "FAIL 1: narrow-window statusText squished (width=$($stRect.Width))" }
if ($stRect.Right -gt $lineRect.Left + 2) { throw "FAIL 1: narrow-window statusText overlaps mShapeLine ($($stRect.Right) > $($lineRect.Left))" }
# restore window width & cycle bg back to white (grid -> dot -> dark -> white)
[void][T8]::SetWindowPos($h, [IntPtr]::Zero, $winX, $winY, $winW, $winH, 0x0004)
Start-Sleep -Milliseconds 250
Write-Host ("OK 1: version={0}, narrow-window statusText width={1:F0}px (clear of shapes), row-2 intact" -f $ver, $stRect.Width)

# --- 2. canvas background cycle (already on grid from step 1 -> verify grid, dot, dark, white)
if ((Get-Setting "CanvasBackground") -ne "grid") { throw "FAIL 2: expected grid" }
$pngGrid = Save-Latest $h
$gridNonWhite = Count-NonWhite $pngGrid
if ($gridNonWhite -lt 50) { throw "FAIL 2: grid background not rendered in PNG (nonWhite=$gridNonWhite)" }

Press $h "btnBg"; Start-Sleep -Milliseconds 350
if ((Get-Setting "CanvasBackground") -ne "dot") { throw "FAIL 2: expected dot" }
$pngDot = Save-Latest $h
$dotNonWhite = Count-NonWhite $pngDot
if ($dotNonWhite -lt 20) { throw "FAIL 2: dot background not rendered in PNG (nonWhite=$dotNonWhite)" }

Press $h "btnBg"; Start-Sleep -Milliseconds 350
if ((Get-Setting "CanvasBackground") -ne "dark") { throw "FAIL 2: expected dark" }
$pngDark = Save-Latest $h
$bmpDark = New-Object System.Drawing.Bitmap($pngDark)
$px = $bmpDark.GetPixel([int]($bmpDark.Width / 2), [int]($bmpDark.Height / 2))
$bmpDark.Dispose()
if ($px.R -gt 45 -or $px.G -gt 45 -or $px.B -gt 50) { throw "FAIL 2: dark bg export not dark ($($px.R),$($px.G),$($px.B))" }

Press $h "btnBg"; Start-Sleep -Milliseconds 350
if ((Get-Setting "CanvasBackground") -ne "white") { throw "FAIL 2: expected white after cycle" }
Write-Host "OK 2: bg cycle white->grid->dot->dark->white persisted & exported (grid=$gridNonWhite, dot=$dotNonWhite, dark=$($px.R),$($px.G),$($px.B))"

# --- 3. transparent clipboard copy writes native PNG stream with actual alpha=0 transparent pixels
if ($locked) {
  Write-Host "SKIP 3: clipboard test skipped on locked desktop"
} else {
  Stop-App
  Set-Settings @{ TransparentExport = $true; CanvasBackground = "white" }
  $pair = Start-App; $proc = $pair[0]; $h = $pair[1]
  Press $h "btnCopy"
  Start-Sleep -Milliseconds 900
  if (-not [System.Windows.Forms.Clipboard]::ContainsData("PNG")) { throw "FAIL 3: clipboard missing native PNG stream" }
  $stream = [System.Windows.Forms.Clipboard]::GetData("PNG")
  $pngBmp = New-Object System.Drawing.Bitmap($stream)
  $corner = $pngBmp.GetPixel(10, 10)
  $pngBmp.Dispose()
  if ($corner.A -ne 0) { throw "FAIL 3: clipboard PNG stream corner pixel not transparent (A=$($corner.A))" }
  Write-Host "OK 3: clipboard native PNG stream decodable with true alpha=0 transparent pixels"
  Stop-App
  Set-Settings @{ TransparentExport = $false; CanvasBackground = "white" }
  $pair = Start-App; $proc = $pair[0]; $h = $pair[1]
}

# --- 4. Ctrl+7/8/9/0 shortcuts + ALL 4 shapes + Shift constraint + color preserves shape + segment hit-test + undo/redo
if ($locked) {
  Write-Host "SKIP 4: shape keyboard/mouse tests skipped on locked desktop"
} else {
  [void][T8]::SetForegroundWindow($h); Start-Sleep -Milliseconds 250
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  $ink = (El $h "inkCanvas").Current.BoundingRectangle
  $cx = [int]($ink.X + $ink.Width / 2); $cy = [int]($ink.Y + $ink.Height / 2)

  # 4a: Ctrl+7 -> Line with Shift held snaps tilted drag (dx=200, dy=26) to strict horizontal
  Send-KeyCombo @(0x11) 0x37  # Ctrl+7
  if (-not (Is-Selected $h "mShapeLine")) { throw "FAIL 4a: Ctrl+7 did not select mShapeLine" }
  Drag ($cx - 100) ($cy) ($cx + 100) ($cy + 26) $true
  $pngLine = Save-Latest $h
  $lb = Get-NonWhiteBBox $pngLine
  if ($lb.Hits -lt 40 -or $lb.W -lt 150 -or $lb.H -gt 20) {
    throw "FAIL 4a: Shift+Line not snapped horizontal (hits=$($lb.Hits), bbox=$($lb.W)x$($lb.H))"
  }

  # 4b: Ctrl+0 -> Ellipse with Shift held turns non-square drag (160x80) into circle (W ~= H)
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  Send-KeyCombo @(0x11) 0x30  # Ctrl+0
  if (-not (Is-Selected $h "mShapeEllipse")) { throw "FAIL 4b: Ctrl+0 did not select mShapeEllipse" }
  Drag ($cx - 80) ($cy - 80) ($cx + 80) ($cy) $true
  $pngEll = Save-Latest $h
  $eb = Get-NonWhiteBBox $pngEll
  if ($eb.Hits -lt 80 -or [Math]::Abs($eb.W - $eb.H) -gt 16) {
    throw "FAIL 4b: Shift+Ellipse not circular (hits=$($eb.Hits), bbox=$($eb.W)x$($eb.H))"
  }

  # 4c: Ctrl+9 -> Rect, switch color keeps shape mode, segment point-select midpoint
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  Send-KeyCombo @(0x11) 0x39  # Ctrl+9
  if (-not (Is-Selected $h "mShapeRect")) { throw "FAIL 4c: Ctrl+9 did not select mShapeRect" }
  Click-Chip $h "swatch_E5484D"
  if (-not (Is-Selected $h "mShapeRect")) { throw "FAIL 4c: color click jumped out of mShapeRect" }
  Drag ($cx - 120) ($cy - 80) ($cx + 120) ($cy + 80) $false
  $pngRect = Save-Latest $h
  $rectInk = Count-NonWhite $pngRect
  if ($rectInk -lt 80) { throw "FAIL 4c: rectangle not drawn (ink=$rectInk)" }

  Click-Chip $h "mClick"
  Click-At $cx ($cy - 80)
  $st = (El $h "statusText").Current.Name
  if ($st -notmatch "1") { throw "FAIL 4c: segment point-select missed rect top edge midpoint (status=[$st])" }

  # 4d: Ctrl+8 -> Arrow + Undo/Redo
  Send-KeyCombo @(0x11) 0x38  # Ctrl+8
  if (-not (Is-Selected $h "mShapeArrow")) { throw "FAIL 4d: Ctrl+8 did not select mShapeArrow" }
  Drag ($cx - 100) ($cy + 110) ($cx + 100) ($cy + 110) $false
  $pngBoth = Save-Latest $h
  $bothInk = Count-NonWhite $pngBoth
  if ($bothInk -le $rectInk) { throw "FAIL 4d: arrow not added ($rectInk -> $bothInk)" }

  Press $h "btnUndo"; Start-Sleep -Milliseconds 450
  $undoInk = Count-NonWhite (Save-Latest $h)
  if ($undoInk -ge $bothInk -or $undoInk -lt $rectInk * 0.7) { throw "FAIL 4d: undo failed ($bothInk -> $undoInk vs $rectInk)" }

  Press $h "btnRedo"; Start-Sleep -Milliseconds 450
  $redoInk = Count-NonWhite (Save-Latest $h)
  if ($redoInk -lt $bothInk * 0.85) { throw "FAIL 4d: redo failed ($redoInk vs $bothInk)" }
  Write-Host "OK 4: Ctrl+7/8/9/0, Line+Shift ($($lb.W)x$($lb.H)), Ellipse+Shift ($($eb.W)x$($eb.H)), Rect+segment-hit, Arrow+Undo/Redo ($rectInk->$bothInk->$undoInk->$redoInk)"
}

# --- 5. Real OLE Drag & Drop of an image file onto canvas
if ($locked) {
  Write-Host "SKIP 5: drag-and-drop test skipped on locked desktop"
} else {
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  $dropPng = Join-Path $OutDir "t8-drop-green.png"
  $gbmp = New-Object System.Drawing.Bitmap(180, 140)
  $gg = [System.Drawing.Graphics]::FromImage($gbmp)
  $gg.Clear([System.Drawing.Color]::FromArgb(255, 20, 200, 40))
  $gg.Dispose()
  $gbmp.Save($dropPng, [System.Drawing.Imaging.ImageFormat]::Png)
  $gbmp.Dispose()

  $ink = (El $h "inkCanvas").Current.BoundingRectangle
  $dropX = [int]($ink.X + $ink.Width / 2); $dropY = [int]($ink.Y + $ink.Height / 2)
  $srcX = [Math]::Max(30, $winX - 40); $srcY = $winY + 200
  $eff = [T8]::PerformFileDrop($dropPng, $srcX, $srcY, $dropX, $dropY)
  Start-Sleep -Milliseconds 700
  $pngAfterDrop = Save-Latest $h
  $db = New-Object System.Drawing.Bitmap($pngAfterDrop)
  $mid = $db.GetPixel([int]($db.Width / 2), [int]($db.Height / 2))
  $db.Dispose()
  if ($mid.G -lt 160 -or $mid.R -gt 60 -or $mid.B -gt 80) {
    throw "FAIL 5: dropped green image not on canvas (effect=$eff, centerRGB=$($mid.R),$($mid.G),$($mid.B))"
  }
  Write-Host "OK 5: real OLE file Drag & Drop landed on canvas (effect=$eff, centerRGB=$($mid.R),$($mid.G),$($mid.B))"
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
  Press $h "btnClear"; Start-Sleep -Milliseconds 300
}

# --- 6. Open Save Folder via Ctrl+Shift+O (and close the opened Explorer window cleanly)
if ($locked) {
  Write-Host "SKIP 6: Ctrl+Shift+O skipped on locked desktop"
} else {
  $saveDir = Join-Path ([Environment]::GetFolderPath("MyPictures")) "JieDraw"
  [void](Save-Latest $h)
  $beforeLines = (Get-Content $tracePath).Count
  [void][T8]::SetForegroundWindow($h); Start-Sleep -Milliseconds 250
  Send-KeyCombo @(0x11, 0x10) 0x4F  # Ctrl+Shift+O
  Start-Sleep -Milliseconds 1500
  $newLog = (Get-Content $tracePath | Select-Object -Skip $beforeLines) -join "`n"
  if ($newLog -notmatch "open save folder:") { throw "FAIL 6: Ctrl+Shift+O did not trigger OpenSaveFolder in trace.log" }
  # Verify Explorer window opened for saveDir and close it cleanly
  $shell = New-Object -ComObject Shell.Application
  $opened = $false
  foreach ($w in @($shell.Windows())) {
    try {
      $p = $w.Document.Folder.Self.Path
      if ($p -and $p.TrimEnd('\') -ieq $saveDir.TrimEnd('\')) {
        $opened = $true
        $w.Quit()
      }
    } catch {}
  }
  if (-not $opened) { throw "FAIL 6: Explorer window for $saveDir did not appear" }
  Write-Host "OK 6: Ctrl+Shift+O opened save folder in Explorer and verified/closed cleanly"
}

# --- 7. AnnotateWindow full runtime: draw -> undo -> redo -> erase -> pen -> draw -> toolbar Esc closes both
$annoTitle = [string][char]0x6377 + [char]0x753B + " " + [char]0x5C4F + [char]0x5E55 + [char]0x6279 + [char]0x6CE8
$toolTitle = [string][char]0x6377 + [char]0x753B + " " + [char]0x6279 + [char]0x6CE8 + [char]0x5DE5 + [char]0x5177
Press $h "btnAnnotate"
$ah = Wait-Hwnd $proc.Id $annoTitle $true
$th = Wait-Hwnd $proc.Id $toolTitle $true
foreach ($id in @("btnAnnoMode","btnAnnoPen","btnAnnoMarker","btnAnnoErase","btnAnnoUndo","btnAnnoRedo","btnAnnoClear","btnAnnoShot","btnAnnoExit")) {
  [void](El $th $id)
}
if (-not $locked) {
  Start-Sleep -Milliseconds 300
  $baseBlue = Count-ScreenBlue 220 390 460 70
  Drag 250 420 650 420 $false
  $drawnBlue = Count-ScreenBlue 220 390 460 70
  if ($drawnBlue -le $baseBlue + 40) { throw "FAIL 7: annotate stroke not rendered on screen ($baseBlue -> $drawnBlue)" }

  Press $th "btnAnnoUndo"; Start-Sleep -Milliseconds 400
  $undoneBlue = Count-ScreenBlue 220 390 460 70
  if ($undoneBlue -gt $baseBlue + 15) { throw "FAIL 7: annotate undo did not clear stroke ($drawnBlue -> $undoneBlue vs base $baseBlue)" }

  Press $th "btnAnnoRedo"; Start-Sleep -Milliseconds 400
  $redoneBlue = Count-ScreenBlue 220 390 460 70
  if ($redoneBlue -le $baseBlue + 40) { throw "FAIL 7: annotate redo did not restore stroke ($redoneBlue vs base $baseBlue)" }

  # Switch to Erase -> back to Pen -> verify drawing still works (fixes fatal eraser trap)
  Press $th "btnAnnoErase"; Start-Sleep -Milliseconds 250
  Press $th "btnAnnoPen"; Start-Sleep -Milliseconds 250
  $baseBlue2 = Count-ScreenBlue 220 490 460 70
  Drag 250 520 650 520 $false
  $drawnBlue2 = Count-ScreenBlue 220 490 460 70
  if ($drawnBlue2 -le $baseBlue2 + 40) { throw "FAIL 7: erase->pen switch failed to draw ($baseBlue2 -> $drawnBlue2)" }

  # Focus toolbar and press Esc -> both toolbar and overlay must close
  [void][T8]::SetForegroundWindow($th); Start-Sleep -Milliseconds 250
  Send-KeyCombo @() 0x1B  # Esc
  [void](Wait-Hwnd $proc.Id $annoTitle $false)
  [void](Wait-Hwnd $proc.Id $toolTitle $false)
  Write-Host "OK 7: AnnotateWindow draw->undo->redo ($baseBlue->$drawnBlue->$undoneBlue->$redoneBlue), erase->pen draw ($baseBlue2->$drawnBlue2), toolbar Esc exits both"
} else {
  Press $th "btnAnnoExit"
  [void](Wait-Hwnd $proc.Id $annoTitle $false)
  Write-Host "OK 7 (partial/locked): AnnotateWindow controls present & exited"
}

# --- 8. ScreenshotOverlayWindow: full virtual screen + live pixel size badge during drag + right-click cancel
if (-not [T8]::IsWindowVisible($h)) { Toggle $h; Start-Sleep -Milliseconds 700 }
Start-Process powershell -ArgumentList @(
  "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "$PSScriptRoot\invoke-btn.ps1",
  "-ProcId", $proc.Id, "-ButtonId", "btnScreenshot") -WindowStyle Hidden
$shotTitle = [string][char]0x6377 + [char]0x753B + " " + [char]0x622A + [char]0x56FE
$sh = Wait-Hwnd $proc.Id $shotTitle $true
$sr = New-Object T8+RECT
[void][T8]::GetWindowRect($sh, [ref]$sr)
$vw = [T8]::GetSystemMetrics(78); $vh = [T8]::GetSystemMetrics(79)
$sw = $sr.R - $sr.L; $shh = $sr.B - $sr.T
if ($sw -lt $vw - 4 -or $shh -lt $vh - 4) {
  [void][T8]::PostMessage($sh, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
  throw "FAIL 8: screenshot overlay too small (${sw}x${shh} vs virtual ${vw}x${vh})"
}
if (-not $locked) {
  # Drag without releasing left button -> inspect live size badge text -> right-click to cancel
  [void][T8]::SetCursorPos(300, 300); Start-Sleep -Milliseconds 150
  [T8]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)  # LEFTDOWN
  for ($i = 1; $i -le 10; $i++) {
    [void][T8]::SetCursorPos(300 + $i * 24, 300 + $i * 15)
    Start-Sleep -Milliseconds 15
  }
  Start-Sleep -Milliseconds 150
  $badgeText = (El $sh "shotSizeText").Current.Name
  # Right-click cancels immediately while dragging
  [T8]::mouse_event(8, 0, 0, 0, [UIntPtr]::Zero)   # RIGHTDOWN
  Start-Sleep -Milliseconds 50
  [T8]::mouse_event(16, 0, 0, 0, [UIntPtr]::Zero)  # RIGHTUP
  [T8]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)   # LEFTUP cleanup
  [void](Wait-Hwnd $proc.Id $shotTitle $false)
  if ($badgeText -notmatch "\d+\s*.*px") { throw "FAIL 8: live pixel size badge missing/invalid (text=[$badgeText])" }
  Write-Host "OK 8: ScreenshotOverlay full virtual screen (${sw}x${shh}), live badge=[$badgeText], right-click canceled cleanly"
} else {
  [void][T8]::PostMessage($sh, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
  [void](Wait-Hwnd $proc.Id $shotTitle $false)
  Write-Host "OK 8 (partial/locked): ScreenshotOverlay full virtual screen (${sw}x${shh})"
}

# --- 9. SettingsWindow hotkeyBox Backspace clears hotkey text
if (-not $locked) {
  if (-not [T8]::IsWindowVisible($h)) { Toggle $h; Start-Sleep -Milliseconds 700 }
  Start-Process powershell -ArgumentList @(
    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "$PSScriptRoot\invoke-btn.ps1",
    "-ProcId", $proc.Id, "-ButtonId", "btnSettings") -WindowStyle Hidden
  $setTitle = [string][char]0x6377 + [char]0x753B + " " + [char]0x8BBE + [char]0x7F6E
  $setH = Wait-Hwnd $proc.Id $setTitle $true
  $hkEl = El $setH "hotkeyBox"
  $hkr = $hkEl.Current.BoundingRectangle
  Click-At ([int]($hkr.X + $hkr.Width / 2)) ([int]($hkr.Y + $hkr.Height / 2))
  Send-KeyCombo @() 0x08  # Backspace
  $hkVal = $hkEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
  Send-KeyCombo @() 0x1B  # Esc cancel
  [void](Wait-Hwnd $proc.Id $setTitle $false)
  if ($hkVal -ne "") { throw "FAIL 9: Backspace did not clear hotkeyBox (value=[$hkVal])" }
  Write-Host "OK 9: SettingsWindow hotkeyBox cleared by Backspace and canceled via Esc"
}

Stop-App
Write-Host "ALL PASS (t8 v0.4.0)"
