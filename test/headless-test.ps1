# Headless regression: no window on screen, no input injection, no clipboard access, no real %APPDATA%\JieDraw.
# Safe to run while the machine is in use. Builds and runs test\headless against the current source.
# Exit code 0 = all pass. ASCII only.
param([string]$Root = "$PSScriptRoot\..")
$ErrorActionPreference = "Continue"
$proj = Join-Path $Root "test\headless\JieDraw.HeadlessTests.csproj"

Write-Host "=== build $proj ==="
dotnet build $proj -c Release -v q --nologo
if ($LASTEXITCODE -ne 0) { Write-Host "FAILED (headless): build error"; exit 1 }

dotnet run --project $proj -c Release --no-build
exit $LASTEXITCODE
