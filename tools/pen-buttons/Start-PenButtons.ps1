$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'M80pPenButtons.exe'
if (!(Test-Path -LiteralPath $exe)) {
    $exe = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'out\M80pPenButtons.exe'
}
& $exe --watch
exit $LASTEXITCODE
