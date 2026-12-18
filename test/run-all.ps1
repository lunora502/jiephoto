# Runs every regression suite in its own PowerShell process against the current publish output.
# Backs up %APPDATA%\JieDraw first and restores it afterwards. ASCII only.
#
# WARNING: these suites show the canvas, dialogs, a full-screen annotate layer and a screenshot overlay,
# and they inject REAL mouse and keyboard input. They cannot run in the background: run this only when
# nobody is using the machine (takes about 10 minutes). See dev doc section 9.3.
# Exception: headless-test.ps1 shows nothing on screen and touches neither input nor the clipboard
# (it builds from source instead of using the publish output); it is also safe to run on its own.
param(
  [string]$Root = "$PSScriptRoot\..",
  [string[]]$Suites = @(
    "headless-test.ps1",
    "smoke-test.ps1", "uia-test.ps1", "uia-settings-test.ps1", "uia-v02-test.ps1",
    "uia-undo-test.ps1", "uia-select-paste-test.ps1",
    "t1-test.ps1", "t2-test.ps1", "t3-test.ps1", "t4-test.ps1",
    "t5-test.ps1", "t6-paste-image-test.ps1", "t7-color-palette-test.ps1", "t8-v04-test.ps1",
    "t9-copy-region-test.ps1"
  )
)
$ErrorActionPreference = "Continue"
$Root = (Resolve-Path $Root).Path
$appDir = Join-Path $env:APPDATA "JieDraw"
$sj = Join-Path $appDir "settings.json"
$bakDir = Join-Path $Root "test-out\appdata-backup"
$pub = Join-Path $Root "src\JieDraw\bin\Release\net8.0-windows\win-x64\publish"

function Backup-AppData {
  New-Item -ItemType Directory -Force -Path $bakDir | Out-Null
  foreach ($item in @("settings.json", "draft.isf", "draft-images.json", "draft-images")) {
    $src = Join-Path $appDir $item
    if (Test-Path $src) { Copy-Item $src (Join-Path $bakDir $item) -Recurse -Force }
  }
}
function Restore-AppData {
  Stop-Process -Name JieDraw,JieDrawWake -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 500
  foreach ($item in @("settings.json", "draft.isf", "draft-images.json", "draft-images")) {
    $dst = Join-Path $appDir $item
    $src = Join-Path $bakDir $item
    if (Test-Path $dst) { Remove-Item $dst -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $src) { Copy-Item $src $dst -Recurse -Force }
  }
  Remove-Item $bakDir -Recurse -Force -ErrorAction SilentlyContinue
}

Stop-Process -Name JieDraw,JieDrawWake -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
Backup-AppData
Write-Host ("binary: {0} (JieDraw.dll {1}, v{2})" -f $pub, (Get-Item (Join-Path $pub "JieDraw.dll")).LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), (Get-Item (Join-Path $pub "JieDraw.exe")).VersionInfo.FileVersion)

$passed = 0; $failed = @()
foreach ($s in $Suites) {
  Stop-Process -Name JieDraw,JieDrawWake -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 600
  foreach ($f in @("draft.isf", "draft-images.json")) { Remove-Item (Join-Path $appDir $f) -Force -ErrorAction SilentlyContinue }
  Remove-Item (Join-Path $appDir "draft-images") -Recurse -Force -ErrorAction SilentlyContinue
  $cfg = Get-Content $sj -Raw | ConvertFrom-Json
  $cfg.Hotkey = "Alt+Q"; $cfg.PenColor = "#1A1A1A"; $cfg.PenSize = 4; $cfg.Topmost = $true
  $cfg.SaveDir = ""; $cfg.TransparentExport = $false; $cfg.CanvasBackground = "white"; $cfg.UpdateUrl = ""; $cfg.WakeHotkey = $true
  $cfg | ConvertTo-Json | Set-Content $sj -Encoding UTF8
  Write-Host "=== RUN $s ==="
  $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Root "test\$s") 2>&1
  $code = $LASTEXITCODE
  $out | ForEach-Object { Write-Host $_ }
  if ($code -eq 0) { $passed++ } else { Write-Host "FAILED $s (exit=$code)"; $failed += "$s (exit=$code)" }
}
Write-Host "=== SUMMARY: $passed / $($Suites.Count) passed ==="
$failed | ForEach-Object { Write-Host "  - $_" }

Restore-AppData
Write-Host "user AppData restored"
# product state afterwards: wake helper resident when wake is on (no window), app not running
if ((Get-Content $sj -Raw | ConvertFrom-Json).WakeHotkey -ne $false) {
  Start-Process -FilePath (Join-Path $pub "JieDrawWake.exe")
  Start-Sleep -Milliseconds 800
}
Write-Host ("final: helper procs={0}, app procs={1}" -f @(Get-Process JieDrawWake -ErrorAction SilentlyContinue).Count, @(Get-Process JieDraw -ErrorAction SilentlyContinue).Count)
if ($failed.Count -gt 0) { exit 1 }
