# Wake-hotkey feature E2E (ASCII only).
# Steps 1-5 are input-free (work under lock screen); steps 6-9 inject a REAL Ctrl+Alt+Q and need an UNLOCKED desktop.
# 0 start from the legacy design's state: Start Menu .lnk carrying the Ctrl+Alt+Q hotkey, no helper, no Run entry
# 1 startup migrates: legacy .lnk removed, native wake helper running, HKCU Run "JieDrawWake" -> JieDrawWake.exe
# 2 cold launch with /show shows canvas immediately
# 3 second instance with /show activates existing & exits; a launch while a DEAD instance is still referenced takes over
# 4 settings toggle off removes the Run entry + stops the helper; toggle on restores both
# 5 autostart of the main app stays OFF by default (no HKCU Run "JieDraw")
# 6 real Ctrl+Alt+Q, app not running -> canvas visible < 2000 ms (the old Explorer .lnk path took ~3400 ms)
# 7 real Ctrl+Alt+Q, app running but hidden -> canvas visible < 1000 ms and no extra process
# 8 helper survives the app, keeps retrying while another process owns the hotkey, and takes over once released
# 9 helper is lightweight (working set < 16 MB)
param(
  [string]$Exe = "$PSScriptRoot\..\src\JieDraw\bin\Release\net8.0-windows\win-x64\publish\JieDraw.exe"
)
$ErrorActionPreference = "Stop"
$Exe = (Resolve-Path $Exe).Path   # normalize ".." segments: the app writes its resolved base directory

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class T5 {
  public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
  [DllImport("user32.dll", SetLastError=true)] public static extern bool CloseDesktop(IntPtr hDesktop);
  [DllImport("user32.dll", SetLastError=true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
  [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
  public static bool IsDesktopLocked() {
    IntPtr h = OpenInputDesktop(0, false, 0x0001);
    if (h == IntPtr.Zero) return true;
    CloseDesktop(h);
    return false;
  }
  // True when nobody owns Ctrl+Alt+Q (probe registers + immediately releases on this thread)
  public static bool HotkeyFree() {
    bool ok = RegisterHotKey(IntPtr.Zero, 95, 0x0002 | 0x0001, 0x51);
    if (ok) UnregisterHotKey(IntPtr.Zero, 95);
    return ok;
  }
}
"@

function Test-Locked {
  if ([T5]::IsDesktopLocked()) { return $true }
  $w = 0
  [void][T5]::GetWindowThreadProcessId([T5]::GetForegroundWindow(), [ref]$w)
  return ($w -ne 0 -and (Get-Process -Id $w -ErrorAction SilentlyContinue).ProcessName -eq "LockApp")
}
function Find-HwndByTitle([int]$procId, [string]$title) {
  $script:th = [IntPtr]::Zero
  $cb = [T5+EnumProc]{ param($h, $l)
    $w = 0
    [void][T5]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId) {
      $t = New-Object System.Text.StringBuilder 128
      [void][T5]::GetWindowText($h, $t, 128)
      if ($t.ToString() -eq $title) { $script:th = $h }
    }
    return $true
  }
  [void][T5]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:th
}
function Invoke-ChildBtn([int]$procId, [string]$buttonId) {
  Start-Process powershell -ArgumentList @(
    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "$PSScriptRoot\invoke-btn.ps1",
    "-ProcId", $procId, "-ButtonId", $buttonId) -WindowStyle Hidden
}
function Helper-Count { @(Get-Process JieDrawWake -ErrorAction SilentlyContinue).Count }
function App-Count { @(Get-Process JieDraw -ErrorAction SilentlyContinue).Count }
function Wait-Helper([bool]$want) {
  for ($i = 0; $i -lt 40; $i++) {
    if ((Helper-Count -gt 0) -eq $want) { return }
    Start-Sleep -Milliseconds 150
  }
  throw "wake helper (running=$want) wait failed"
}
function Press-CtrlAltQ {
  [T5]::keybd_event(0x11, 0, 0, [UIntPtr]::Zero)   # Ctrl down
  [T5]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)   # Alt down
  [T5]::keybd_event(0x51, 0, 0, [UIntPtr]::Zero)   # Q down
  Start-Sleep -Milliseconds 40
  [T5]::keybd_event(0x51, 0, 2, [UIntPtr]::Zero)   # Q up
  [T5]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)   # Alt up
  [T5]::keybd_event(0x11, 0, 2, [UIntPtr]::Zero)   # Ctrl up
}
# Waits for a visible canvas owned by the first JieDraw process; returns elapsed ms since $sw started
function Wait-CanvasVisible([System.Diagnostics.Stopwatch]$sw, [int]$limitMs) {
  while ($sw.ElapsedMilliseconds -lt $limitMs) {
    $p = Get-Process JieDraw -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p -ne $null) {
      $h = Find-HwndByTitle $p.Id "JieDraw"
      if ($h -ne [IntPtr]::Zero -and [T5]::IsWindowVisible($h)) { return $sw.ElapsedMilliseconds }
    }
    Start-Sleep -Milliseconds 10
  }
  throw "canvas not visible within ${limitMs}ms"
}
function Set-WakeToggle([int]$procId, [bool]$on) {
  Invoke-ChildBtn $procId "btnSettings"
  $sh = [IntPtr]::Zero
  for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 150; $sh = Find-HwndByTitle $procId $settingsTitle; if ($sh -ne [IntPtr]::Zero) { break } }
  if ($sh -eq [IntPtr]::Zero) { throw "FAIL 4: settings window not found" }
  $sEl = [System.Windows.Automation.AutomationElement]::FromHandle($sh)
  $chk = $sEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
    (New-Object System.Windows.Automation.PropertyCondition(
      [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "chkWake")))
  $tg = $chk.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
  $isOn = ($tg.Current.ToggleState -eq "On")
  if ($isOn -ne $on) { $tg.Toggle() }
  ($sEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
    (New-Object System.Windows.Automation.PropertyCondition(
      [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "btnOk")))).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 600
}

$runPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$programsDir = [Environment]::GetFolderPath("Programs")   # user Start Menu\Programs
$helperExe = Join-Path (Split-Path $Exe) "JieDrawWake.exe"
# unicode names from code points (this script file is ASCII only)
$lnk = Join-Path $programsDir ([string][char]0x6377 + [char]0x753B + " JieDraw.lnk")
$settingsTitle = [string][char]0x6377 + [char]0x753B + " " + [char]0x8BBE + [char]0x7F6E

# --- 0. legacy state: .lnk with hotkey registered by Explorer, no helper, no Run entries
Stop-Process -Name JieDraw,JieDrawWake -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
Remove-ItemProperty $runPath -Name "JieDraw" -ErrorAction SilentlyContinue
Remove-ItemProperty $runPath -Name "JieDrawWake" -ErrorAction SilentlyContinue
if (-not (Test-Path $helperExe)) { throw "FAIL 0: wake helper missing next to the exe: $helperExe" }
$ws = New-Object -ComObject WScript.Shell
$sc = $ws.CreateShortcut($lnk)
$sc.TargetPath = $Exe; $sc.Arguments = "/show"; $sc.Hotkey = "CTRL+ALT+Q"; $sc.Save()
for ($i = 0; $i -lt 100 -and [T5]::HotkeyFree(); $i++) { Start-Sleep -Milliseconds 50 }   # until Explorer registers it
if ([T5]::HotkeyFree()) { throw "FAIL 0: Explorer did not register the legacy .lnk hotkey (precondition)" }
Write-Host "OK 0: legacy state prepared (.lnk hotkey owned by Explorer, no helper)"

# --- 1. startup migrates to the native wake helper
Start-Process -FilePath $Exe
Start-Sleep -Milliseconds 1200
Wait-Helper $true
for ($i = 0; $i -lt 40 -and (Test-Path $lnk); $i++) { Start-Sleep -Milliseconds 150 }
if (Test-Path $lnk) { throw "FAIL 1: legacy .lnk with hotkey still present after startup" }
$run = Get-ItemProperty $runPath -ErrorAction SilentlyContinue
if ($run.JieDrawWake -ne ('"' + $helperExe + '"')) { throw "FAIL 1: HKCU Run JieDrawWake=[$($run.JieDrawWake)] expect `"$helperExe`"" }
$proc = Get-Process JieDraw | Select-Object -First 1
Write-Host "OK 1: migrated - legacy .lnk removed, wake helper running, logon entry registered"

# --- 2. cold launch with /show shows canvas immediately
Stop-Process -Name JieDraw -Force
Start-Sleep -Milliseconds 800
$sw = [System.Diagnostics.Stopwatch]::StartNew()
Start-Process -FilePath $Exe -ArgumentList "/show"
$visMs = Wait-CanvasVisible $sw 8000
if ($visMs -gt 2500) { throw "FAIL 2: /show took ${visMs}ms to show the canvas" }
$proc = Get-Process JieDraw | Select-Object -First 1
$h2 = Find-HwndByTitle $proc.Id "JieDraw"
if (-not [T5]::IsWindowVisible($h2)) { throw "FAIL 2: canvas not visible after /show launch" }
Write-Host "OK 2: /show cold launch shows canvas in ${visMs}ms"

# --- 3. second instance with /show activates existing and exits
[void][T5]::PostMessage($h2, 0x0312, [IntPtr]1, [IntPtr]0); Start-Sleep -Milliseconds 600   # hide
$sw.Restart()
Start-Process -FilePath $Exe -ArgumentList "/show"
[void](Wait-CanvasVisible $sw 5000)
if ((App-Count) -ne 1) { throw "FAIL 3: second instance did not exit ($((App-Count)))" }
Write-Host "OK 3: second /show launch activated the existing instance in $($sw.ElapsedMilliseconds)ms"

# --- 3b. a dead instance whose kernel objects are still referenced must not swallow the next launch.
#          Hold its process handle so its single-instance mutex + activate event outlive the process itself
#          (same as Task Manager / a script holding a handle); the next launch has to take over.
$dead = [System.Diagnostics.Process]::GetProcessesByName("JieDraw") | Select-Object -First 1
$null = $dead.Handle
$dead.Kill()
for ($i = 0; $i -lt 40 -and -not $dead.HasExited; $i++) { Start-Sleep -Milliseconds 50 }
$m = $null
$zombie = [System.Threading.Mutex]::TryOpenExisting("Local\JieDraw.Instance", [ref]$m)
if ($m) { $m.Dispose() }
if (-not $zombie) { $dead.Dispose(); throw "FAIL 3b: precondition not met (referenced dead instance keeps its mutex)" }
$sw.Restart()
Start-Process -FilePath $Exe -ArgumentList "/show"
[void](Wait-CanvasVisible $sw 8000)
if ((App-Count) -ne 1) { throw "FAIL 3b: expected exactly one live instance after take-over ($((App-Count)))" }
Write-Host "OK 3b: launch while a dead instance was still referenced took over (canvas visible in $($sw.ElapsedMilliseconds)ms)"
$dead.Dispose()
# 3c. the same take-over WITHOUT /show must stay silent: the signal sent to the dead instance is not replayed
$dead2 = [System.Diagnostics.Process]::GetProcessesByName("JieDraw") | Select-Object -First 1
$null = $dead2.Handle
$dead2.Kill()
for ($i = 0; $i -lt 40 -and -not $dead2.HasExited; $i++) { Start-Sleep -Milliseconds 50 }
$m = $null
$zombie2 = [System.Threading.Mutex]::TryOpenExisting("Local\JieDraw.Instance", [ref]$m)
if ($m) { $m.Dispose() }
if (-not $zombie2) { $dead2.Dispose(); throw "FAIL 3c: precondition not met (referenced dead instance keeps its mutex)" }
Start-Process -FilePath $Exe
Start-Sleep -Milliseconds 2500
$proc = Get-Process JieDraw | Select-Object -First 1
$h3c = Find-HwndByTitle $proc.Id "JieDraw"
if ($h3c -eq [IntPtr]::Zero -or [T5]::IsWindowVisible($h3c)) { $dead2.Dispose(); throw "FAIL 3c: silent take-over launch must not show the canvas" }
$dead2.Dispose()
Write-Host "OK 3c: silent take-over launch (no /show) stays hidden"
$proc = Get-Process JieDraw | Select-Object -First 1

# --- 4. settings toggle: off removes Run entry + stops helper, on restores both
if (-not [T5]::IsWindowVisible((Find-HwndByTitle $proc.Id "JieDraw"))) { [void][T5]::PostMessage((Find-HwndByTitle $proc.Id "JieDraw"), 0x0312, [IntPtr]1, [IntPtr]0); Start-Sleep -Milliseconds 600 }
Set-WakeToggle $proc.Id $false
$run = Get-ItemProperty $runPath -ErrorAction SilentlyContinue
if ($run.JieDrawWake) { throw "FAIL 4: HKCU Run JieDrawWake not removed after toggle off" }
Wait-Helper $false
Write-Host "OK 4a: toggle off removed logon entry and stopped the helper"
Set-WakeToggle $proc.Id $true
$run = Get-ItemProperty $runPath -ErrorAction SilentlyContinue
if ($run.JieDrawWake -ne ('"' + $helperExe + '"')) { throw "FAIL 4: HKCU Run JieDrawWake=[$($run.JieDrawWake)] after toggle on" }
Wait-Helper $true
Write-Host "OK 4b: toggle on restored logon entry and restarted the helper"

# --- 5. main app autostart stays OFF by default
$run = Get-ItemProperty $runPath -ErrorAction SilentlyContinue
if ($run.JieDraw) { throw "FAIL 5: HKCU Run entry for the main app exists without user opt-in" }
Write-Host "OK 5: main-app autostart stays OFF (only the tiny wake helper is registered)"

# --- 9. helper is lightweight (no input needed)
$w = Get-Process JieDrawWake | Select-Object -First 1
if ($w.WorkingSet64 -gt 16MB) { throw "FAIL 9: wake helper working set {0:N1} MB exceeds 16 MB" -f ($w.WorkingSet64/1MB) }
Write-Host ("OK 9: wake helper working set {0:N1} MB (private {1:N1} MB)" -f ($w.WorkingSet64/1MB), ($w.PrivateMemorySize64/1MB))

# --- 6-8. real key presses
$locked = Test-Locked
if ($locked) {
  Write-Host "SKIP 6-8: desktop locked (synthetic keys cannot reach the hotkey layer)"
} else {
  # give Explorer time to release the old registration and the helper (1s retry) to take over
  Start-Sleep -Milliseconds 2500

  # --- 6. real Ctrl+Alt+Q with the app NOT running
  Stop-Process -Name JieDraw -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 700
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  Press-CtrlAltQ
  $visMs = Wait-CanvasVisible $sw 8000
  if ($visMs -gt 2000) { throw "FAIL 6: cold wake took ${visMs}ms (helper does not own the hotkey? legacy .lnk path takes ~3400ms)" }
  Write-Host "OK 6: real Ctrl+Alt+Q cold wake -> canvas visible in ${visMs}ms"
  Start-Sleep -Milliseconds 600

  # --- 7. real Ctrl+Alt+Q with the app RUNNING but hidden: same process, just shown
  $proc = Get-Process JieDraw | Select-Object -First 1
  $h = Find-HwndByTitle $proc.Id "JieDraw"
  if ([T5]::IsWindowVisible($h)) { [void][T5]::PostMessage($h, 0x0312, [IntPtr]1, [IntPtr]0); Start-Sleep -Milliseconds 600 }
  $sw.Restart()
  Press-CtrlAltQ
  [void](Wait-CanvasVisible $sw 5000)
  if ($sw.ElapsedMilliseconds -gt 1000) { throw "FAIL 7: warm wake took $($sw.ElapsedMilliseconds)ms" }
  if ((App-Count) -ne 1 -or (Get-Process JieDraw | Select-Object -First 1).Id -ne $proc.Id) { throw "FAIL 7: warm wake started another process" }
  Write-Host "OK 7: real Ctrl+Alt+Q warm wake -> canvas visible in $($sw.ElapsedMilliseconds)ms, same process"

  # --- 8. helper keeps retrying while another process owns the hotkey, then takes over
  Stop-Process -Name JieDraw,JieDrawWake -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 500
  $holder = Start-Process powershell -ArgumentList @(
    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "$PSScriptRoot\hold-hotkey.ps1", "-Seconds", "4") -WindowStyle Hidden -PassThru
  for ($i = 0; $i -lt 100 -and [T5]::HotkeyFree(); $i++) { Start-Sleep -Milliseconds 100 }
  if ([T5]::HotkeyFree()) { Stop-Process -Id $holder.Id -Force -ErrorAction SilentlyContinue; throw "FAIL 8: hotkey holder could not take Ctrl+Alt+Q" }
  Start-Process -FilePath $helperExe               # starts while the key is owned by someone else
  Start-Sleep -Milliseconds 2000
  if ((Helper-Count) -ne 1) { throw "FAIL 8: helper gave up / duplicated while the hotkey was busy" }
  if (-not $holder.WaitForExit(12000)) { Stop-Process -Id $holder.Id -Force -ErrorAction SilentlyContinue; throw "FAIL 8: hotkey holder did not exit" }
  $took = $false
  for ($i = 0; $i -lt 60; $i++) { if (-not [T5]::HotkeyFree()) { $took = $true; break }; Start-Sleep -Milliseconds 100 }
  if (-not $took) { throw "FAIL 8: helper did not take over the hotkey after it was released" }
  $sw.Restart()
  Press-CtrlAltQ                               # proof that the HELPER (not Explorer) owns it now
  $visMs = Wait-CanvasVisible $sw 8000
  if ($visMs -gt 2000) { throw "FAIL 8: wake after take-over took ${visMs}ms" }
  Write-Host "OK 8: helper retried while busy, took over after release, wake -> canvas visible in ${visMs}ms"
  Start-Sleep -Milliseconds 600
}

# leave the product state: wake on, app resident
if ((App-Count) -eq 0) { Start-Process -FilePath $Exe; Start-Sleep -Milliseconds 1500 }
Wait-Helper $true
Write-Host "WAKE-SHORTCUT ALL PASS"
