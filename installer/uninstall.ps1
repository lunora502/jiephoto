# JieDraw uninstaller (removes files, shortcuts, autostart) - ASCII only
# NOTE: keep this file ASCII-only (Windows PowerShell 5.1 reads BOM-less UTF-8 as ANSI);
#       shortcut names are built from code points so they match what install.ps1 creates.
param(
  [string]$Target = "$env:LOCALAPPDATA\JieDraw",
  [switch]$KeepFiles
)
$ErrorActionPreference = "Continue"

Stop-Process -Name JieDraw -Force -ErrorAction SilentlyContinue
Stop-Process -Name JieDrawWake -Force -ErrorAction SilentlyContinue   # native hotkey wake helper

Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "JieDraw" -ErrorAction SilentlyContinue
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "JieDrawWake" -ErrorAction SilentlyContinue
Write-Host "autostart removed"

$shortcutName = [string][char]0x6377 + [char]0x753B + " JieDraw.lnk"                 # product name in Chinese
$garbledName = [string][char]0x93B9 + [char]0x98CE + [char]0x657E + " JieDraw.lnk"   # left by installers <= v0.4 that read the UTF-8 name as ANSI
$desktop = [Environment]::GetFolderPath("Desktop")
foreach ($n in @($shortcutName, $garbledName)) { Remove-Item (Join-Path $desktop $n) -Force -ErrorAction SilentlyContinue }
$startMenu = Join-Path ([Environment]::GetFolderPath("StartMenu")) "Programs"
foreach ($n in @($shortcutName, $garbledName)) { Remove-Item (Join-Path $startMenu $n) -Force -ErrorAction SilentlyContinue }
Write-Host "shortcuts removed"

if (-not $KeepFiles) {
  Remove-Item $Target -Recurse -Force -ErrorAction SilentlyContinue
  Write-Host "files removed from $Target"
}
Write-Host "settings kept at %APPDATA%\JieDraw (delete manually if unwanted)"
Write-Host "UNINSTALL DONE"
