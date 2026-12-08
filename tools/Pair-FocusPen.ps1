$ErrorActionPreference = 'Stop'
$exe = Join-Path (Split-Path $PSScriptRoot) 'out\FindFocusPen.exe'
# Build from this checkout so an old binary cannot silently ignore --select.
& "$PSScriptRoot\Build-PenTools.ps1"
& $exe --select
exit $LASTEXITCODE
