param([switch]$ListOnly, [switch]$Watch)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'M80pPressureBridge.exe'
if (!(Test-Path -LiteralPath $exe)) {
    $exe = Join-Path (Split-Path $PSScriptRoot) 'out\M80pPressureBridge.exe'
}
if ($ListOnly) {
    & $exe --list
    exit $LASTEXITCODE
}
if ($Watch) {
    & $exe --watch
    exit $LASTEXITCODE
}
$paths = @(& $exe --list)
if ($paths.Count -lt 2) { throw "Expected Focus Pen pressure HID and NovatekTouch Col06 sink, found $($paths.Count)" }
& $exe $paths[0] $paths[1]
exit $LASTEXITCODE
