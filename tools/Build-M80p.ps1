param([Parameter(Mandatory=$true)][string]$Zig,
      [Parameter(Mandatory=$true)][string]$KitPath)
$ErrorActionPreference = 'Stop'
$compiler = (Resolve-Path $Zig).Path
$clangHeaders = Join-Path (Split-Path $compiler) 'lib/include'
$project = Split-Path $PSScriptRoot
$kit = (Resolve-Path $KitPath).Path
$output = Join-Path $project 'out'
New-Item -ItemType Directory -Force $output | Out-Null

function Run-Zig([string[]]$Arguments) {
    & $compiler @Arguments
    if ($LASTEXITCODE -ne 0) { throw "zig $($Arguments[0]) returned $LASTEXITCODE" }
}

Push-Location $output
try {
    Run-Zig @('cc','-target','aarch64-windows-gnu','-O2',"$project/tests/test_m80_hover.c",'-o','test-hover.exe')
    & .\test-hover.exe
    if ($LASTEXITCODE -ne 0) { throw "Hover decoder test failed at case $LASTEXITCODE" }
    Write-Output 'Synthetic frame tests passed.'
    Run-Zig @('cc','-target','aarch64-windows-gnu','-O2',"$project/tests/test_pen_scan.c","$project/src/NvtProtocol.c",'-o','test-pen-scan.exe')
    & .\test-pen-scan.exe
    if ($LASTEXITCODE) { throw 'Pen scan protocol test failed' }

    $objects = @()
    foreach ($name in @('NovatekTouch','NvtProtocol','NvtTouchCore','GeniSpi')) {
        $obj = "$name.obj"
        Run-Zig @('clang','--target=aarch64-pc-windows-msvc','-ffreestanding','-fno-builtin','-fno-stack-protector','-mno-stack-arg-probe','-O2','-Wall','-Wextra','-Werror',"-I$kit/include","-I$clangHeaders",'-c',"$project/src/$name.c",'-o',$obj)
        $objects += $obj
    }
    # Reuse the upstream kit's kernel import list with its supplementary thread APIs.
    $builder = Get-Content -Raw "$kit/tools/win_arm64_build.py"
    $block = [regex]::Match($builder,'(?s)default_nt\s*=\s*\((.*?)\)')
    if (!$block.Success) { throw 'Upstream import list missing.' }
    $kernel = (([regex]::Matches($block.Groups[1].Value,'"([^"]*)"') | ForEach-Object {$_.Groups[1].Value}) -join '') -split ','
    $kernel += @('KeSetPriorityThread','KeGetCurrentThread','KeSetBasePriorityThread','memset','memcpy','memmove')
    $imports = @{'ntoskrnl.exe'=$kernel; 'hidclass.sys'=@('HidRegisterMinidriver')}
    $libs = @()
    foreach ($dll in $imports.Keys) {
        $def = "$dll.def"
        $lib = "$dll.lib"
        @("LIBRARY $dll",'EXPORTS') + ($imports[$dll] | Sort-Object -Unique) | Set-Content -Encoding ASCII $def
        Run-Zig @('dlltool','-m','arm64','-d',$def,'-l',$lib)
        $libs += $lib
    }
    $linkArgs = @('lld-link','/NOLOGO','/DRIVER:WDM','/SUBSYSTEM:NATIVE,10.00','/OSVERSION:10.0','/BASE:0x1C0000000','/DYNAMICBASE','/HIGHENTROPYVA','/FIXED:NO','/NXCOMPAT','/TSAWARE:NO','/INTEGRITYCHECK','/ENTRY:DriverEntry','/OUT:NovatekTouch.sys') + $objects + $libs
    Run-Zig $linkArgs
    $pe = [IO.File]::ReadAllBytes((Join-Path $output 'NovatekTouch.sys'))
    $offset = [BitConverter]::ToInt32($pe,0x3c)
    if ([BitConverter]::ToUInt16($pe,$offset+4) -ne 0xaa64 -or [BitConverter]::ToUInt16($pe,$offset+24+68) -ne 1) { throw 'Expected ARM64 native image.' }
    Write-Output "ARM64 native image built: $output\NovatekTouch.sys (unsigned)"
} finally {
    Pop-Location
}
