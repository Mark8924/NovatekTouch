param(
    [string]$Sm8550Kit = '',
    [switch]$NoSign
)
$ErrorActionPreference = 'Stop'
$out = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'out\pen-buttons'
New-Item -ItemType Directory -Force $out | Out-Null

# Freestanding pure-WDM ARM64 build via SM8550Kit (Clang + lld-link + optional signing & catalog)
if ([string]::IsNullOrWhiteSpace($Sm8550Kit)) {
    $candidates = @(
        (Join-Path (Split-Path (Split-Path (Split-Path $PSScriptRoot))) 'SM8550Kit'),
        (Join-Path (Split-Path (Split-Path (Split-Path (Split-Path $PSScriptRoot)))) 'kit\SM8550Kit')
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c 'tools\win_arm64_build.py')) {
            $Sm8550Kit = $c
            break
        }
    }
}

$builder = if (-not [string]::IsNullOrWhiteSpace($Sm8550Kit)) { Join-Path $Sm8550Kit 'tools\win_arm64_build.py' } else { '' }
if ([string]::IsNullOrWhiteSpace($builder) -or -not (Test-Path -LiteralPath $builder)) {
    throw 'SM8550Kit\tools\win_arm64_build.py not found. Pass -Sm8550Kit <path-to-SM8550Kit>.'
}

$py = if (Get-Command python3 -ErrorAction SilentlyContinue) { 'python3' } else { 'python' }
$buildArgs = @(
    $builder,
    '--name', 'M80pKeys',
    '--src', (Join-Path $PSScriptRoot 'M80pKeysWdm.c'),
    '--import-lib', 'ntoskrnl.exe:MmMapLockedPagesSpecifyCache,ZwCreateKey,ZwSetValueKey,KeInitializeTimer,KeSetTimerEx,KeCancelTimer,KeInitializeDpc',
    '--inf', (Join-Path $PSScriptRoot 'M80pKeys.inf'),
    '--out-dir', $out
)
if ($NoSign) { $buildArgs += '--no-sign' }
& $py @buildArgs
if ($LASTEXITCODE) { throw 'M80pKeys WDM cross-build failed' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'M80pKeys.inf') -Destination (Join-Path $out 'M80pKeys.inf') -Force
