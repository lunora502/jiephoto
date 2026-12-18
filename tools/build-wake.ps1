# Builds the native hotkey wake helper (JieDrawWake.exe) from src\JieDrawWake\main.rs.
# Zero dependencies: only rustc (stable) + the Windows SDK linker that ships with it.
# Output is committed at src\JieDraw\Assets\JieDrawWake.exe so builds without rustc still ship it.
param(
  [string]$Out = "$PSScriptRoot\..\src\JieDraw\Assets\JieDrawWake.exe"
)
$ErrorActionPreference = "Stop"

$rustc = Get-Command rustc -ErrorAction SilentlyContinue
if ($null -eq $rustc) { throw "rustc not found on PATH (install via rustup). The committed JieDrawWake.exe can still be used." }

$src = "$PSScriptRoot\..\src\JieDrawWake\main.rs"
New-Item -ItemType Directory -Force -Path (Split-Path $Out) | Out-Null

# size-optimized: fat LTO, single code unit, stripped, no unwind tables, no debug info (avoids a stray .pdb)
& rustc -C opt-level=z -C lto=fat -C codegen-units=1 -C strip=symbols -C panic=abort -C debuginfo=0 $src -o $Out
if ($LASTEXITCODE -ne 0) { throw "rustc failed with exit code $LASTEXITCODE" }
Remove-Item ([System.IO.Path]::ChangeExtension($Out, ".pdb")) -ErrorAction SilentlyContinue   # MSVC toolchain still emits a linker .pdb; not needed

$size = (Get-Item $Out).Length
Write-Host ("JieDrawWake.exe built: {0} ({1:N0} bytes)" -f $Out, $size)
