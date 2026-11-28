[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string] $ExpectedHead,

    [Parameter(Mandatory)]
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$target = 'x86_64-pc-windows-msvc'
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or -not $IsWindows) {
    throw 'Run this script in 64-bit PowerShell on Windows x64.'
}
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $Output) {
    throw "Choose a new output path: $Output"
}

Push-Location -LiteralPath $Repository
$previousCargoTarget = $env:CARGO_TARGET_DIR
$nativeTarget = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-winui-x64-' + [Guid]::NewGuid().ToString('N'))
try {
    $head = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -ne $ExpectedHead) { throw "Expected source $ExpectedHead, got $head." }
    $changes = git status --porcelain '--untracked-files=no'
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Use a checkout with no changes to tracked files.' }

    $installedSdks = dotnet --list-sdks
    if ($LASTEXITCODE -ne 0 -or -not ($installedSdks -match '^10\.')) { throw 'The .NET 10 SDK is required.' }

    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $programFiles = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
        $vswhere = Join-Path $programFiles 'Microsoft Visual Studio/Installer/vswhere.exe'
        $visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($LASTEXITCODE -ne 0 -or -not $visualStudio) { throw 'Visual Studio C++ x64 build tools are required.' }
        Import-Module (Join-Path $visualStudio 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
        Enter-VsDevShell -VsInstallPath $visualStudio -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64'
    }

    rustup target add --toolchain 1.93.1 $target
    if ($LASTEXITCODE -ne 0) { throw "Failed to prepare the Rust target $target." }
    $env:CARGO_TARGET_DIR = $nativeTarget
    cargo +1.93.1 build --locked --release -p rhwp-native-ffi --features native-skia --target $target
    if ($LASTEXITCODE -ne 0) { throw 'The Native Skia build failed.' }
    $nativeDll = Join-Path $nativeTarget "$target/release/rhwp_native_ffi.dll"

    $probe = python scripts/package-native-host.py --probe-library $nativeDll
    if ($LASTEXITCODE -ne 0) { throw 'The fresh Native Skia DLL did not pass its ABI probe.' }
    $capabilities = $probe | ConvertFrom-Json
    foreach ($name in @('accessibilityPageSnapshots', 'renderTiledRegion', 'livePdfExport')) {
        if (-not $capabilities.$name) { throw "The Native DLL lacks the required $name capability." }
    }
    $nativeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $nativeDll).Hash.ToLowerInvariant()

    $publishArgs = @(
        'publish', 'apps/WinUI/Rhwp.WinUI.csproj', '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-p:Platform=x64', '-p:WindowsAppSDKSelfContained=true',
        '-p:EnableMsixTooling=true', '-p:IncludeAllContentForSelfExtract=true',
        '-p:PublishSingleFile=true', "-p:RhwpNativeDll=$nativeDll", '-o', $Output
    )
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'The WinUI application publish failed.' }

    $exe = Join-Path $Output 'Rhwp.WinUI.exe'
    $exeInfo = Get-Item -LiteralPath $exe
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($exe))
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'The published file has no MZ header.' }
        $reader.BaseStream.Position = 0x3C
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw 'The published file is not a Windows x64 PE executable.'
        }
    }
    finally {
        $reader.Dispose()
    }
    Copy-Item -LiteralPath 'LICENSE', 'THIRD_PARTY.md', 'THIRD_PARTY_LICENSES.md', 'licenses' -Destination $Output -Recurse
    [ordered] @{
        sourceRevision = $head
        target = $target
        nativeSha256 = $nativeHash
        nativeCapabilities = $capabilities
        executable = $exeInfo.Name
        executableBytes = $exeInfo.Length
        executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToLowerInvariant()
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Output 'build-receipt.json') -Encoding utf8
    Write-Output $exe
}
finally {
    $env:CARGO_TARGET_DIR = $previousCargoTarget
    Pop-Location
}
