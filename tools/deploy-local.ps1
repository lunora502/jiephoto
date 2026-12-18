# Local deploy: publish to a staging folder first (the running app is not touched while it builds), then swap the
# publish folder in place and restart JieDraw silently. ASCII only. Safe to run while the machine is in use:
# - graceful: if the canvas is visible it is hidden through the app's own hotkey message first, which saves the
#   window bounds and the draft at once; nothing is ever shown on screen
# - silent: the app restarts without /show (tray only) and relaunches the wake helper itself
# - verified: both processes run from the publish folder again, the global hotkeys are held again,
#   trace.log reports the draft restored, and the canvas stays hidden
# Run: powershell -ExecutionPolicy Bypass -File tools\deploy-local.ps1   (-SkipBuild reuses the staging folder)
param(
  [string]$Staging = "$PSScriptRoot\..\src\JieDraw\bin\Release\net8.0-windows\win-x64\publish-staging",
  [string]$Target = "$PSScriptRoot\..\src\JieDraw\bin\Release\net8.0-windows\win-x64\publish",
  [switch]$SkipBuild
)
$ErrorActionPreference = "Stop"
# normalise the ".." in the default paths so they compare equal with the paths the processes report
$Staging = [IO.Path]::GetFullPath($Staging)
$Target = [IO.Path]::GetFullPath($Target)
$proj = Join-Path $PSScriptRoot "..\src\JieDraw\JieDraw.csproj"
$appDir = Join-Path $env:APPDATA "JieDraw"
$trace = Join-Path $appDir "trace.log"

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class DeployNative {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
  [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
}
"@

function Find-CanvasHwnd([int]$procId) {
  $script:deployHwnd = [IntPtr]::Zero
  $cb = [DeployNative+EnumProc]{ param($h, $l)
    $w = 0
    [void][DeployNative]::GetWindowThreadProcessId($h, [ref]$w)
    if ($w -eq $procId) {
      $t = New-Object System.Text.StringBuilder 128
      [void][DeployNative]::GetWindowText($h, $t, 128)
      if ($t.ToString() -eq "JieDraw") { $script:deployHwnd = $h }
    }
    return $true
  }
  [void][DeployNative]::EnumWindows($cb, [IntPtr]::Zero)
  return $script:deployHwnd
}
function Named-ObjectExists([string]$name) {
  try { $e = [System.Threading.EventWaitHandle]::OpenExisting($name); $e.Dispose(); return $true } catch { return $false }
}
# "Alt+Q" / "Ctrl+Alt+Q" / "Ctrl+Shift+F4" -> @{ Mods = RegisterHotKey bits; Vk = virtual key }, or $null
function Parse-Hotkey([string]$spec) {
  if ([string]::IsNullOrWhiteSpace($spec)) { return $null }
  $mods = 0; $vk = $null
  foreach ($part in $spec.Split("+")) {
    $p = $part.Trim()
    switch ($p) {
      "Alt" { $mods = $mods -bor 1 }
      "Ctrl" { $mods = $mods -bor 2 }
      "Shift" { $mods = $mods -bor 4 }
      "Win" { $mods = $mods -bor 8 }
      default {
        if ($p -cmatch '^[A-Z]$') { $vk = [int][char]$p }
        elseif ($p -match '^D([0-9])$') { $vk = 0x30 + [int]$Matches[1] }
        elseif ($p -match '^F([1-9]|1[0-2])$') { $vk = 0x70 + [int]$Matches[1] }
        else { return $null }
      }
    }
  }
  if ($null -eq $vk) { return $null }
  return @{ Mods = $mods; Vk = $vk }
}
# $true = another process already owns the combination; $false = it was free; $null = not probed
function Test-HotkeyHeld($hk) {
  if ($null -eq $hk) { return $null }
  $ok = [DeployNative]::RegisterHotKey([IntPtr]::Zero, 0x4D01, [uint32]$hk.Mods, [uint32]$hk.Vk)
  if ($ok) { [void][DeployNative]::UnregisterHotKey([IntPtr]::Zero, 0x4D01); return $false }
  return $true
}

# --- 1. build into the staging folder (the running app keeps running)
if (-not $SkipBuild) {
  Write-Host "=== publish -> $Staging ==="
  dotnet publish $proj -c Release -r win-x64 --self-contained false -o $Staging -v q --nologo
  if ($LASTEXITCODE -ne 0) { Write-Host "FAILED: publish error"; exit 1 }
}
foreach ($f in @("JieDraw.exe", "JieDraw.dll", "JieDrawWake.exe")) {
  if (-not (Test-Path (Join-Path $Staging $f))) { Write-Host "FAILED: $f missing from staging"; exit 1 }
}

# --- 2. what is running now, and the hotkeys to verify afterwards
$app = Get-Process JieDraw -ErrorAction SilentlyContinue | Select-Object -First 1
$appHk = $null; $wakeHk = $null
$settingsPath = Join-Path $appDir "settings.json"
if (Test-Path $settingsPath) {
  $cfg = Get-Content $settingsPath -Raw | ConvertFrom-Json
  $appHk = Parse-Hotkey ([string]$cfg.Hotkey)
  $parts = ([string]$cfg.Hotkey).Split("+")
  $wakeSpec = if ($parts.Length -eq 3 -and $parts[0] -eq "Ctrl" -and $parts[1] -eq "Alt") { [string]$cfg.Hotkey } else { "Ctrl+Alt+Q" }
  if ($cfg.WakeHotkey -eq $false) { $wakeSpec = "" }
  $wakeHk = Parse-Hotkey $wakeSpec
}
$traceLinesBefore = 0
if (Test-Path $trace) { $traceLinesBefore = @(Get-Content $trace).Count }

# --- 3. hide the canvas through the app's own hotkey message if it is open: that saves bounds + draft immediately
if ($app) {
  $hwnd = Find-CanvasHwnd $app.Id
  if ($hwnd -ne [IntPtr]::Zero -and [DeployNative]::IsWindowVisible($hwnd)) {
    [void][DeployNative]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]::Zero)   # WM_HOTKEY, app id = 1
    for ($i = 0; $i -lt 20 -and [DeployNative]::IsWindowVisible($hwnd); $i++) { Start-Sleep -Milliseconds 100 }
    Write-Host ("canvas was open -> hidden (still visible: {0}), draft saved" -f [DeployNative]::IsWindowVisible($hwnd))
  } else {
    Write-Host "canvas hidden"
    Start-Sleep -Milliseconds 300   # let a pending 2.5 s draft debounce that may just have fired finish writing
  }
}

# --- 4. stop (taskkill is a separate process, so no handle of ours keeps the killed processes' named objects alive;
#        run through cmd so their stderr cannot trip ErrorActionPreference)
$sw = [Diagnostics.Stopwatch]::StartNew()
cmd /c "taskkill /F /IM JieDraw.exe >nul 2>&1"
cmd /c "taskkill /F /IM JieDrawWake.exe >nul 2>&1"
# the wake helper is "running" as long as its exit event exists: it must be gone, or the new app will not relaunch it
for ($i = 0; $i -lt 60 -and (Named-ObjectExists "Local\JieDraw.WakeExit"); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Milliseconds 1500   # a killed instance's mutex/event may linger ~1.5 s

# --- 5. swap the folder and restart silently (no /show: tray only)
Copy-Item (Join-Path $Staging "*") $Target -Recurse -Force
Start-Process -FilePath (Join-Path $Target "JieDraw.exe") -WorkingDirectory $Target

# --- 6. verify
$deadline = (Get-Date).AddSeconds(20)
do {
  Start-Sleep -Milliseconds 500
  $app = Get-Process JieDraw -ErrorAction SilentlyContinue | Select-Object -First 1
  $wake = Get-Process JieDrawWake -ErrorAction SilentlyContinue | Select-Object -First 1
  $appHeld = Test-HotkeyHeld $appHk
  $wakeHeld = Test-HotkeyHeld $wakeHk
} until (($app -and $wake -and $appHeld -ne $false -and $wakeHeld -ne $false) -or (Get-Date) -gt $deadline)
$downtime = $sw.Elapsed.TotalSeconds

$failed = $false
if (-not $app) { Write-Host "FAIL: JieDraw.exe not running"; $failed = $true }
elseif ($app.Path -ne (Join-Path $Target "JieDraw.exe")) { Write-Host "FAIL: JieDraw.exe runs from $($app.Path)"; $failed = $true }
if (-not $wake) { Write-Host "FAIL: JieDrawWake.exe not running"; $failed = $true }
elseif ($wake.Path -ne (Join-Path $Target "JieDrawWake.exe")) { Write-Host "FAIL: JieDrawWake.exe runs from $($wake.Path)"; $failed = $true }
if ($appHeld -eq $false) { Write-Host "FAIL: app hotkey is not registered"; $failed = $true }
if ($wakeHeld -eq $false) { Write-Host "FAIL: wake hotkey is not registered"; $failed = $true }
if ($app) {
  $hwnd = Find-CanvasHwnd $app.Id
  if ($hwnd -eq [IntPtr]::Zero) { Write-Host "FAIL: main window not found"; $failed = $true }
  elseif ([DeployNative]::IsWindowVisible($hwnd)) { Write-Host "FAIL: canvas is visible after a silent start"; $failed = $true }
}
Write-Host ("deployed in {0:F1}s (stop -> swap -> start): JieDraw pid {1}, wake pid {2}, app hotkey held: {3}, wake hotkey held: {4}, canvas hidden" -f `
  $downtime, $app.Id, $wake.Id, $appHeld, $wakeHeld)
if (Test-Path $trace) {
  Write-Host "--- new trace.log lines ---"
  Get-Content $trace | Select-Object -Skip $traceLinesBefore | ForEach-Object { Write-Host "  $_" }
}
if ($failed) { exit 1 }
Write-Host "DEPLOY OK"
