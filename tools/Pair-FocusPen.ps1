$ErrorActionPreference = 'Stop'
$localExe = Join-Path $PSScriptRoot 'FindFocusPen.exe'
$outExe = Join-Path (Split-Path $PSScriptRoot) 'out\FindFocusPen.exe'
$exe = if (Test-Path -LiteralPath $localExe) { $localExe } else { $null }

if (-not $exe) {
    $builder = Join-Path $PSScriptRoot 'Build-PenTools.ps1'
    if (Test-Path -LiteralPath $builder) {
        # Build from this directory so flat release packages and repo checkouts both work.
        & $builder
    }
    if (Test-Path -LiteralPath $localExe) {
        $exe = $localExe
    } elseif (Test-Path -LiteralPath $outExe) {
        $exe = $outExe
    } else {
        throw "FindFocusPen.exe not found at $localExe or $outExe"
    }
}

& $exe --select
$rc = $LASTEXITCODE
if ($rc -eq 0) {
    # Best-effort BLE HID idle power-management hardening when running elevated.
    try {
        $bleHidRoot = 'HKLM:\SYSTEM\CurrentControlSet\Enum\BTHLEDevice'
        if (Test-Path -LiteralPath $bleHidRoot) {
            Get-ChildItem -LiteralPath $bleHidRoot -ErrorAction SilentlyContinue |
                Where-Object { $_.PSChildName -like '{00001812-*VID&010022_PID&4D80*' } |
                ForEach-Object {
                    Get-ChildItem -LiteralPath $_.PSPath -ErrorAction SilentlyContinue | ForEach-Object {
                        $dpKey = Join-Path $_.PSPath 'Device Parameters'
                        if (-not (Test-Path -LiteralPath $dpKey)) {
                            New-Item -Path $dpKey -Force -ErrorAction Stop | Out-Null
                        }
                        New-ItemProperty -Path $dpKey -Name 'EnhancedPowerManagementEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
                        New-ItemProperty -Path $dpKey -Name 'AllowIdleIrpInD3' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
                    }
                }
        }
    } catch {}
}
exit $rc
