param(
    [string]$KitRoot = ${env:WindowsSdkDir},
    [string]$WdkRoot = $KitRoot,
    [string]$Version = '10.0.26100.0'
)
$ErrorActionPreference = 'Stop'
if (!$KitRoot -or !$WdkRoot) { throw 'Specify the SDK and WDK roots or use a Visual Studio developer shell.' }
$out = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'out\pen-buttons'
$wdk = "$WdkRoot\Include\$Version"
$lib = "$WdkRoot\Lib\$Version\km\ARM64"
$wdfLib = "$WdkRoot\Lib\wdf\kmdf\ARM64\1.15"
New-Item -ItemType Directory -Force $out | Out-Null
$object = Join-Path (Split-Path $out) 'M80pKeys.obj'
& cl.exe /nologo /c /kernel /GS- /Zl /O2 /wd5103 /std:c11 /D_ARM64_=1 /DARM64=1 /D_WIN64=1 /D_WIN32_WINNT=0x0A00 /DNTDDI_VERSION=0x0A000010 /DKMDF_VERSION_MAJOR=1 /DKMDF_VERSION_MINOR=15 "/I$wdk\km" "/I$wdk\km\crt" "/I$wdk\shared" "/I$KitRoot\Include\$Version\shared" "/I$WdkRoot\Include\wdf\kmdf\1.15" "/Fo$object" "$PSScriptRoot\M80pKeys.c"
if ($LASTEXITCODE) { throw 'M80p keyboard filter compilation failed' }
& link.exe /NOLOGO /NODEFAULTLIB /DRIVER /SUBSYSTEM:NATIVE,10.00 /MACHINE:ARM64 /ENTRY:FxDriverEntry /DYNAMICBASE /NXCOMPAT /INTEGRITYCHECK /RELEASE "/OUT:$out\M80pKeys.sys" $object "$wdfLib\wdfdriverentry.lib" "$wdfLib\wdfldr.lib" "$lib\ntoskrnl.lib" "$lib\hal.lib" "$lib\BufferOverflowFastFailK.lib"
if ($LASTEXITCODE) { throw 'M80p keyboard filter link failed' }
Copy-Item "$PSScriptRoot\M80pKeys.inf" $out -Force
