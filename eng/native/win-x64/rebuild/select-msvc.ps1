#Requires -Version 7.2
# Run inside an x64 VS 2026 developer shell before configuring a fresh Ninja build.
# This script changes only the calling process environment. Use a new job-local destination.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Destination)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (!$IsWindows -or $env:VSCMD_ARG_HOST_ARCH -ne 'x64' -or $env:VSCMD_ARG_TGT_ARCH -ne 'x64' -or
    $env:VisualStudioVersion -ne '18.0' -or !$env:WindowsSdkDir) {
    throw 'Enter the x64 host / x64 target Visual Studio 2026 developer shell first.'
}
if ($env:WindowsSDKVersion -notmatch '^10\.0\.26100\.0[\\/]?$') {
    throw "Expected Windows SDK 10.0.26100.0, found $env:WindowsSDKVersion."
}
if (![IO.Path]::IsPathFullyQualified($Destination) -or $Destination -match '[;"]') {
    throw 'The toolchain destination must be an absolute directory without path-list separators or quotes.'
}
$destinationPath = [IO.Path]::GetFullPath($Destination)
$root = (New-Item -ItemType Directory -Path $destinationPath).FullName
$toolsVersion = '14.52.37025'
$tools = "$root\VC\Tools\MSVC\$toolsVersion"
$bin = "$tools\bin\Hostx64\x64"
$redist = "$root\VC\Redist\MSVC\$toolsVersion"
$crt = "$redist\x64\Microsoft.VC145.CRT"

# Visual Studio 18.12.2, Microsoft.VC.14.52 build 14.52.37029, English resources.
# Source: Microsoft's VisualStudio.vsman, local catalog.json SHA-256
# 68a588de1aa6cf09011b853f099d71fbf13c249e1ccada84b1056e258b8dc5be.
$base = 'https://download.visualstudio.microsoft.com/download/pr/aad09a18-fd5d-45d3-91e5-9fc87e932d9f'
$packages = [ordered]@{
    'Tools.HostX64.TargetX64.base'          = 'e8805f002246115e6c5a8444ba87a9f30e86c35943129f798f6deb99825685f8'
    'Tools.HostX64.TargetX64.Res.base.enu'  = 'fbeb2488e009141ff915ad300569305efb24a79b7258cdfc50d73c05dc9a934e'
    'Premium.Tools.HostX64.TargetX64.base'  = '9f0c6d49eed2d1bd1202022f515ac6ecb2e3e8a886605691be836a5817dcb54a'
    'Prem.HostX64.TargetX64.Res.base.enu'   = '7f6f60f052b0d1cd19186ea202618f91f200e0ac275e657e21614b12de0454b9'
    'CRT.Headers.base'                     = '97fac068e1b7d84d2596394523ffd13f4d93878f7313361d39bbf7579a803fe4'
    'CRT.x64.Desktop.base'                 = '6e94791c63d5bd58f1495e2e0ab6c37756f1b06fc9400ef72c729ea0661413d3'
    # This package also supplies the desktop /MD import libraries (msvcrt, msvcprt, vcruntime).
    'CRT.x64.Store.base'                   = 'b42af543b1261f0fce5b88fb9fe876c1e3d7579cf768f37cbd676aa571942a07'
    'CRT.Redist.X64.base'                  = '40d09d7e3ee369b84c7fb47cb76e773c54f2614e24d72fbcbf38a3821f67f86b'
}
foreach ($package in $packages.GetEnumerator()) {
    $name = "Microsoft.VC.14.52.$($package.Key).vsix"
    $hash = $package.Value
    $file = Join-Path $root $name
    Write-Host "Fetching $name ($hash)"
    Invoke-WebRequest -Uri "$base/$hash/$name" -OutFile $file -MaximumRedirection 0 -MaximumRetryCount 2 -RetryIntervalSec 5 -TimeoutSec 180
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ine $hash) {
        throw "Microsoft package digest mismatch: $name"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($file)
    try {
        $count = 0
        foreach ($entry in $zip.Entries) {
            $path = [Uri]::UnescapeDataString($entry.FullName)
            if ($path -notmatch '^Contents/(VC/(?:Tools/MSVC/14\.52\.37025/(?:bin/Hostx64/x64|include|lib/x64|modules)|Redist/MSVC/14\.52\.37025/x64/Microsoft\.VC145\.CRT)/.+)$') {
                continue
            }
            $relative = $Matches[1]
            if ($relative -match '[:\\]|(^|/)\.\.?(/|$)') { throw "Invalid package member: $path" }
            $target = [IO.Path]::GetFullPath($relative, $root)
            if (!$target.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) { throw "Invalid destination: $target" }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $false)
            $count++
        }
        if (!$count) { throw "Missing expected payload in $name." }
    } finally {
        $zip.Dispose()
    }
}

foreach ($name in 'cl.exe','c1.dll','c1xx.dll','c2.dll','lib.exe','link.exe') {
    $expected = if ($name -in 'lib.exe','link.exe') { '14.52.37029.0' } else { '19.52.37029.0' }
    if ((Get-Item -LiteralPath "$bin\$name").VersionInfo.FileVersion -cne $expected) {
        throw "Expected $name $expected."
    }
}
foreach ($name in 'msvcp140','msvcp140_1','msvcp140_2','msvcp140_atomic_wait','msvcp140_codecvt_ids',
                  'vcruntime140','vcruntime140_1','vcruntime140_threads','concrt140') {
    if ((Get-Item -LiteralPath "$crt\$name.dll").VersionInfo.FileVersion -cne '14.52.37029.0') {
        throw "Expected $name.dll 14.52.37029.0."
    }
}
foreach ($name in 'include\version','include\vector','include\vcruntime.h','lib\x64\msvcrt.lib',
                  'lib\x64\msvcprt.lib','lib\x64\vcruntime.lib') {
    if (!(Test-Path -LiteralPath "$tools\$name" -PathType Leaf)) { throw "Missing $name." }
}

# Keep SDK / VS utilities. Never fall back to a different toolset's headers, libraries or compiler.
function Select-ToolPath([string]$First, [string]$Current) {
    $other = $Current.Split(';') | Where-Object { $_ -and $_ -notmatch '[\\/]VC[\\/](Tools|Redist)[\\/]MSVC[\\/]' }
    (@($First) + @($other)) -join ';'
}
$env:VCToolsVersion = $toolsVersion
$env:VCToolsInstallDir = "$tools\"
$env:VCToolsRedistDir = "$redist\"
$env:Path = Select-ToolPath $bin $env:Path
$env:INCLUDE = Select-ToolPath "$tools\include" $env:INCLUDE
$env:LIB = Select-ToolPath "$tools\lib\x64" $env:LIB
$env:LIBPATH = Select-ToolPath "$tools\lib\x64" $env:LIBPATH
$env:CC = "$bin\cl.exe"
$env:CXX = "$bin\cl.exe"
# CMake's InstallRequiredSystemLibraries uses find_path(MSVC_REDIST_DIR).
$env:CMAKE_INCLUDE_PATH = Select-ToolPath $redist $env:CMAKE_INCLUDE_PATH
foreach ($name in 'cl.exe','link.exe','lib.exe','dumpbin.exe') {
    $command = Get-Command $name -ErrorAction Stop
    if ($command.CommandType -ne 'Application' -or $command.Source -ine "$bin\$name") {
        throw "Expected $bin\$name first on PATH, found $($command.Source)."
    }
}
Write-Host "Selected MSVC 19.52.37029.0 at $bin, Release CRT at $crt."
