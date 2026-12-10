param([switch]$ListOnly, [switch]$Watch)
$ErrorActionPreference = 'Stop'
$exe = Join-Path (Split-Path $PSScriptRoot) 'out\M80pPressureBridge.exe'
if ($ListOnly) {
    & $exe --list
    exit $LASTEXITCODE
}
if ($Watch) {
    do {
        try {
            # A bridge started manually can keep serving the current session.
            $existing = Get-Process M80pPressureBridge -ErrorAction SilentlyContinue |
                Where-Object SessionId -eq (Get-Process -Id $PID).SessionId
            if ($existing) { $existing | Wait-Process -ErrorAction SilentlyContinue; continue }
            & $exe --watch
        } catch {
        }
        Start-Sleep -Milliseconds 500
    } while ($Watch)
    return
}
$paths = @(& $exe --list)
if ($paths.Count -lt 2) { throw "Expected Focus Pen pressure HID and NovatekTouch Col06 sink, found $($paths.Count)" }
& $exe $paths[0] $paths[1]
exit $LASTEXITCODE
