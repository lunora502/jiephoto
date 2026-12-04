# Paste image & draw E2E test (ASCII only).
# 1 bitmap paste + centered alignment check (no (0,0) offset bug)
# 2 mixed clipboard (Text + Image) not hijacked by Ink.CanPaste()
# 3 FileDrop PNG file paste
# 4 paste auto-switches back to pen -> draw directly -> two-stage clear -> undo restores both
# 5 draft persistence restores pasted image across restart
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
public static class T6 {
  public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
  [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr hDesktop);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  public static bool IsDesktopLocked() {
    IntPtr h = OpenInputDesktop(0, false, 0x0001);
    if (h == IntPtr.Zero) return true;
    CloseDesktop(h);
    return false;
  }
}
"@
[void][T6]::SetProcessDPIAware()

function Find-HwndByTitle([int]$procId, [string]$title) {
  $script:t6h = [IntPtr]::Zero
  $cb = [T6+EnumProc]{ param($h, $l)
    $w = 0
    [void][T6]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId) {
      $t = New-Object System.Text.StringBuilder 128
      [void][T6]::GetWindowText($h, $t, 128)
      if ($t.ToString() -eq $title) { $script:t6h = $h }
    }
    return $true
  }
  [void][T6]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:t6h
}

function Toggle([IntPtr]$hwnd) { [void][T6]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]0) }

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

function Status([IntPtr]$hwnd) { (El $hwnd "statusText").Current.Name }

function Save-Snap([IntPtr]$hwnd) {
  Start-Sleep -Milliseconds 1150
  Press $hwnd "btnSave"
  Start-Sleep -Milliseconds 600
  $dir = Join-Path ([Environment]::GetFolderPath("MyPictures")) "JieDraw"
  return (Get-ChildItem $dir -Filter *.png | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
}

function Get-PixelAt([string]$png, [double]$rx, [double]$ry) {
  $bmp = New-Object System.Drawing.Bitmap($png)
  $px = $bmp.GetPixel([int]($bmp.Width * $rx), [int]($bmp.Height * $ry))
  $bmp.Dispose()
  return $px
}

function Count-InkPixelsInBand([string]$png, [double]$x0, [double]$x1, [double]$y0, [double]$y1) {
  $bmp = New-Object System.Drawing.Bitmap($png)
  $count = 0
  $ix0 = [int]($bmp.Width * $x0); $ix1 = [int]($bmp.Width * $x1)
  $iy0 = [int]($bmp.Height * $y0); $iy1 = [int]($bmp.Height * $y1)
  for ($y = $iy0; $y -lt $iy1; $y += 2) {
    for ($x = $ix0; $x -lt $ix1; $x += 2) {
      $c = $bmp.GetPixel($x, $y)
      if ($c.R -lt 235 -or $c.G -lt 235 -or $c.B -lt 235) { $count++ }
    }
  }
  $bmp.Dispose()
  return $count
}

function Draw-Line([int]$x0, [int]$y, [int]$len) {
  [void][T6]::SetCursorPos($x0, $y)
  Start-Sleep -Milliseconds 140
  [T6]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
  for ($i = 0; $i -le 20; $i++) {
    [void][T6]::SetCursorPos($x0 + $i * [int]($len / 20), $y)
    Start-Sleep -Milliseconds 12
  }
  [T6]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 500
}

function Select-Chip([IntPtr]$hwnd, [string]$chipId) {
  $el = El $hwnd $chipId
  $pat = $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
  for ($attempt = 1; $attempt -le 3; $attempt++) {
    $r = $el.Current.BoundingRectangle
    [void][T6]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds 160
    [T6]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [T6]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 350
    if ($pat.Current.IsSelected) { return }
  }
  throw "chip $chipId not selected"
}

function Make-SolidBitmap([int]$w, [int]$h, [System.Drawing.Color]$bg, [System.Drawing.Color]$center) {
  $bmp = New-Object System.Drawing.Bitmap($w, $h)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.Clear($bg)
  $br = New-Object System.Drawing.SolidBrush($center)
  $g.FillRectangle($br, [int]($w / 4), [int]($h / 4), [int]($w / 2), [int]($h / 2))
  $br.Dispose()
  $g.Dispose()
  return $bmp
}

function Clear-All([IntPtr]$hwnd) {
  Press $hwnd "btnClear"; Start-Sleep -Milliseconds 300
  Press $hwnd "btnClear"; Start-Sleep -Milliseconds 300
}

# Clean start
Stop-Process -Name JieDraw -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
$appDir = Join-Path $env:APPDATA "JieDraw"
Remove-Item (Join-Path $appDir "draft.isf") -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $appDir "draft-images.json") -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $appDir "draft-images") -Recurse -Force -ErrorAction SilentlyContinue

Start-Process -FilePath $Exe
Start-Sleep -Milliseconds 2000
$proc = Get-Process JieDraw | Select-Object -First 1
$h = Find-HwndByTitle $proc.Id "JieDraw"
if ($h -eq [IntPtr]::Zero) { throw "FAIL 0: canvas missing" }
if (-not [T6]::IsWindowVisible($h)) { Toggle $h; Start-Sleep -Milliseconds 800 }
[void][T6]::SetWindowPos($h, [IntPtr]::Zero, 150, 120, 1050, 720, 0x0004)
Start-Sleep -Milliseconds 400
Clear-All $h

# Locked = input desktop is not ours, OR the Win11 lock screen (LockApp) is the foreground window:
# in the latter state OpenInputDesktop still succeeds but injected clicks land on the lock screen
$w = 0
[void][T6]::GetWindowThreadProcessId([T6]::GetForegroundWindow(), [ref]$w)
$fgProc = if ($w -ne 0) { (Get-Process -Id $w -ErrorAction SilentlyContinue).ProcessName } else { "" }
$locked = [T6]::IsDesktopLocked() -or $fgProc -eq "LockApp"

# --- 1. Bitmap paste + centered alignment check
$bmp1 = Make-SolidBitmap 360 260 ([System.Drawing.Color]::FromArgb(255, 40, 90, 220)) ([System.Drawing.Color]::FromArgb(255, 220, 40, 40))
[System.Windows.Forms.Clipboard]::SetImage($bmp1)
$bmp1.Dispose()
Start-Sleep -Milliseconds 250
Press $h "btnPaste"
Start-Sleep -Milliseconds 700
$st1 = Status $h
if ($st1 -notmatch [char]0x56FE) { throw "FAIL 1: status=[$st1]" }
$png1 = Save-Snap $h
$corner1 = Get-PixelAt $png1 0.03 0.03
$center1 = Get-PixelAt $png1 0.50 0.50
if ($corner1.R -lt 240 -or $corner1.G -lt 240 -or $corner1.B -lt 240) {
  throw "FAIL 1: corner not white (image misaligned to 0,0?) corner=$corner1"
}
if ($center1.R -lt 190 -or $center1.G -gt 80 -or $center1.B -gt 80) {
  throw "FAIL 1: center not red center=$center1"
}
Write-Host "OK 1: bitmap pasted centered & exported accurately (corner=white, center=$center1)"

# --- 2. Mixed clipboard (Text + Image) must NOT be hijacked by Ink.CanPaste()
Clear-All $h
$bmp2 = Make-SolidBitmap 300 220 ([System.Drawing.Color]::FromArgb(255, 30, 180, 60)) ([System.Drawing.Color]::FromArgb(255, 30, 180, 60))
$dataObj = New-Object System.Windows.Forms.DataObject
$dataObj.SetData([System.Windows.Forms.DataFormats]::UnicodeText, "copied from webpage")
$dataObj.SetData([System.Windows.Forms.DataFormats]::Bitmap, $bmp2)
[System.Windows.Forms.Clipboard]::SetDataObject($dataObj, $true)
$bmp2.Dispose()
Start-Sleep -Milliseconds 250
Press $h "btnPaste"
Start-Sleep -Milliseconds 700
$st2 = Status $h
if ($st2 -notmatch [char]0x56FE) { throw "FAIL 2: mixed clipboard hijacked! status=[$st2]" }
$png2 = Save-Snap $h
$center2 = Get-PixelAt $png2 0.50 0.50
if ($center2.G -lt 150 -or $center2.R -gt 80) { throw "FAIL 2: green image missing center=$center2" }
Write-Host "OK 2: mixed clipboard (Text+Bitmap) pasted image without hijack (center=$center2)"

# --- 3. FileDrop PNG file paste (Explorer Ctrl+C image file)
Clear-All $h
$sampleFile = Join-Path $OutDir "t6-sample.png"
$bmp3 = Make-SolidBitmap 320 240 ([System.Drawing.Color]::FromArgb(255, 245, 200, 30)) ([System.Drawing.Color]::FromArgb(255, 245, 200, 30))
$bmp3.Save($sampleFile, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp3.Dispose()
$files = New-Object System.Collections.Specialized.StringCollection
[void]$files.Add($sampleFile)
[System.Windows.Forms.Clipboard]::SetFileDropList($files)
Start-Sleep -Milliseconds 250
Press $h "btnPaste"
Start-Sleep -Milliseconds 700
$st3 = Status $h
if ($st3 -notmatch [char]0x56FE) { throw "FAIL 3: filedrop paste status=[$st3]" }
$png3 = Save-Snap $h
$center3 = Get-PixelAt $png3 0.50 0.50
if ($center3.R -lt 210 -or $center3.G -lt 170 -or $center3.B -gt 80) {
  throw "FAIL 3: yellow filedrop image missing center=$center3"
}
Write-Host "OK 3: FileDrop PNG pasted onto canvas (center=$center3)"

# --- 3b. Native PNG stream format ("PNG") with alpha channel (input-free)
Clear-All $h
$bmpAlpha = New-Object System.Drawing.Bitmap(260, 200, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$ga = [System.Drawing.Graphics]::FromImage($bmpAlpha)
$ga.Clear([System.Drawing.Color]::Transparent)
$brP = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 140, 40, 200))
$ga.FillRectangle($brP, 60, 40, 140, 120)
$brP.Dispose(); $ga.Dispose()
$pngStream = New-Object System.IO.MemoryStream
$bmpAlpha.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
$bmpAlpha.Dispose()
$pngStream.Position = 0
$pngData = New-Object System.Windows.Forms.DataObject
$pngData.SetData("PNG", $pngStream)
[System.Windows.Forms.Clipboard]::SetDataObject($pngData, $true)
Start-Sleep -Milliseconds 250
Press $h "btnPaste"
Start-Sleep -Milliseconds 700
$png3b = Save-Snap $h
$center3b = Get-PixelAt $png3b 0.50 0.50
$pngStream.Dispose()
if ($center3b.R -lt 110 -or $center3b.B -lt 170 -or $center3b.G -gt 80) {
  throw "FAIL 3b: native PNG stream paste failed center=$center3b"
}
Write-Host "OK 3b: native PNG stream with alpha pasted accurately (center=$center3b)"

# --- 3c. Image clear -> Undo restores -> Redo clears -> Undo restores (input-free)
Press $h "btnClear"
Start-Sleep -Milliseconds 450
$png3c1 = Save-Snap $h
$cClear = Get-PixelAt $png3c1 0.50 0.50
if ($cClear.R -lt 240 -or $cClear.G -lt 240 -or $cClear.B -lt 240) {
  throw "FAIL 3c: clear image failed center=$cClear"
}
Press $h "btnUndo"
Start-Sleep -Milliseconds 450
$png3c2 = Save-Snap $h
$cUndo = Get-PixelAt $png3c2 0.50 0.50
if ($cUndo.R -lt 110 -or $cUndo.B -lt 170 -or $cUndo.G -gt 80) {
  throw "FAIL 3c: undo did not restore cleared image center=$cUndo"
}
Press $h "btnRedo"
Start-Sleep -Milliseconds 450
$png3c3 = Save-Snap $h
$cRedo = Get-PixelAt $png3c3 0.50 0.50
if ($cRedo.R -lt 240 -or $cRedo.G -lt 240 -or $cRedo.B -lt 240) {
  throw "FAIL 3c: redo did not re-clear image center=$cRedo"
}
Press $h "btnUndo"
Start-Sleep -Milliseconds 450
Write-Host "OK 3c: image clear / undo / redo verified"

# Restore yellow FileDrop image on canvas for steps 4 & 5
Clear-All $h
$files2 = New-Object System.Collections.Specialized.StringCollection
[void]$files2.Add($sampleFile)
[System.Windows.Forms.Clipboard]::SetFileDropList($files2)
Start-Sleep -Milliseconds 200
Press $h "btnPaste"
Start-Sleep -Milliseconds 600

# --- 4. Auto-switch back to pen + draw directly + two-stage clear + undo restores both
if ($locked) {
  Write-Host "SKIP 4: desktop locked (mouse drawing skipped)"
} else {
  # Switch to rect select first, then paste -> must auto-switch back to pen!
  Select-Chip $h "mRect"
  Press $h "btnPaste"
  Start-Sleep -Milliseconds 700
  $penPat = (El $h "mPen").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
  if (-not $penPat.Current.IsSelected) { throw "FAIL 4a: paste did not switch back to pen mode" }

  # Draw directly on left blank margin (outside the centered image) without clicking pen
  $inkRect = (El $h "inkCanvas").Current.BoundingRectangle
  $lx = [int]($inkRect.X + $inkRect.Width * 0.08)
  $ly = [int]($inkRect.Y + $inkRect.Height * 0.50)
  Draw-Line $lx $ly 120

  $png4a = Save-Snap $h
  $darkBefore = Count-InkPixelsInBand $png4a 0.04 0.25 0.42 0.58
  if ($darkBefore -lt 20) { throw "FAIL 4b: direct hand-drawing after paste not visible (ink=$darkBefore)" }
  Write-Host "OK 4a: paste auto-switched to pen & direct drawing succeeded (ink=$darkBefore)"

  # First Clear -> clears strokes only, keeps pasted image
  Press $h "btnClear"
  Start-Sleep -Milliseconds 500
  $png4b = Save-Snap $h
  $darkAfterClear1 = Count-InkPixelsInBand $png4b 0.04 0.25 0.42 0.58
  $centerAfterClear1 = Get-PixelAt $png4b 0.50 0.50
  if ($darkAfterClear1 -gt 5) { throw "FAIL 4c: first clear did not remove strokes (ink=$darkAfterClear1)" }
  if ($centerAfterClear1.R -lt 210 -or $centerAfterClear1.G -lt 170) {
    throw "FAIL 4c: first clear unexpectedly removed image (center=$centerAfterClear1)"
  }
  Write-Host "OK 4b: first clear removed strokes and preserved image"

  # Second Clear -> clears images too
  Press $h "btnClear"
  Start-Sleep -Milliseconds 500
  $png4c = Save-Snap $h
  $centerAfterClear2 = Get-PixelAt $png4c 0.50 0.50
  if ($centerAfterClear2.R -lt 240 -or $centerAfterClear2.G -lt 240 -or $centerAfterClear2.B -lt 240) {
    throw "FAIL 4d: second clear did not remove image (center=$centerAfterClear2)"
  }
  Write-Host "OK 4c: second clear removed images"

  # Undo 1 -> restores images
  Press $h "btnUndo"
  Start-Sleep -Milliseconds 450
  $png4d = Save-Snap $h
  $centerUndo1 = Get-PixelAt $png4d 0.50 0.50
  if ($centerUndo1.R -lt 210 -or $centerUndo1.G -lt 170) {
    throw "FAIL 4e: first undo did not restore image (center=$centerUndo1)"
  }

  # Undo 2 -> restores strokes
  Press $h "btnUndo"
  Start-Sleep -Milliseconds 450
  $png4e = Save-Snap $h
  $darkUndo2 = Count-InkPixelsInBand $png4e 0.04 0.25 0.42 0.58
  if ($darkUndo2 -lt 20) { throw "FAIL 4f: second undo did not restore strokes (ink=$darkUndo2)" }
  Write-Host "OK 4d: two undos restored image and strokes in order (ink=$darkUndo2)"
}

# --- 5. Draft persistence restores pasted image across restart
Press $h "btnHide"
Start-Sleep -Milliseconds 600
Stop-Process -Name JieDraw -Force
Start-Sleep -Milliseconds 700
Start-Process -FilePath $Exe
Start-Sleep -Milliseconds 2000
$proc2 = Get-Process JieDraw | Select-Object -First 1
$h2 = Find-HwndByTitle $proc2.Id "JieDraw"
if ($h2 -eq [IntPtr]::Zero) { throw "FAIL 5: relaunch failed" }
if (-not [T6]::IsWindowVisible($h2)) { Toggle $h2; Start-Sleep -Milliseconds 800 }
$png5 = Save-Snap $h2
$center5 = Get-PixelAt $png5 0.50 0.50
if ($center5.R -lt 210 -or $center5.G -lt 170 -or $center5.B -gt 80) {
  throw "FAIL 5: pasted image not restored from draft (center=$center5)"
}
Write-Host "OK 5: pasted image persisted and restored across restart"

# Cleanup
Clear-All $h2
Press $h2 "btnHide"
Start-Sleep -Milliseconds 400
Write-Host "T6 PASTE IMAGE ALL PASS"
