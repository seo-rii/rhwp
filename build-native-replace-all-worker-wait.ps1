[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $Output,

    [Parameter(Mandatory)]
    [string] $Evidence
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. (Join-Path $PSScriptRoot 'native-compiled-inputs.ps1')

$target = 'x86_64-pc-windows-msvc'
$toolchain = '1.93.1'
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$Evidence = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Evidence)
if ((Test-Path -LiteralPath $Output) -or (Test-Path -LiteralPath $Evidence)) {
    throw 'Use new output and evidence directories.'
}

$null = New-Item -Path $Evidence -ItemType Directory
$receiptPath = Join-Path $Evidence 'native-build-receipt.json'
$receipt = [ordered]@{
    status = 'in-progress'
    lastCheck = 'verify source identity and runner'
    target = $target
    rustToolchain = $toolchain
    profile = 'release'
    acceptanceProfileOverrides = [ordered]@{ lto = $env:CARGO_PROFILE_RELEASE_LTO; codegenUnits = $env:CARGO_PROFILE_RELEASE_CODEGEN_UNITS }
    features = @('native-skia')
}
$previousCargoTarget = $env:CARGO_TARGET_DIR
$nativeTarget = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-replace-worker-windows-' + [Guid]::NewGuid().ToString('N'))
$sourceEntered = $false

try {
    if (-not $IsWindows -or [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
        throw 'Run this script in PowerShell on Windows x64.'
    }
    if ($env:RHWP_NATIVE_SOURCE -notmatch '^[0-9a-f]{40}$' -or $env:RHWP_NATIVE_TREE -notmatch '^[0-9a-f]{40}$') {
        throw 'Set the approved Native source commit and tree before compilation.'
    }

    if ($env:CARGO_PROFILE_RELEASE_LTO -cne 'false' -or $env:CARGO_PROFILE_RELEASE_CODEGEN_UNITS -cne '16') {
        throw 'Select the isolated no-LTO Windows acceptance profile before compilation.'
    }

    Push-Location -LiteralPath $Repository
    $sourceEntered = $true
    $receipt.sourceRevision = git rev-parse HEAD
    $receipt.sourceTree = git rev-parse 'HEAD^{tree}'
    if ($receipt.sourceRevision -cne $env:RHWP_NATIVE_SOURCE -or $receipt.sourceTree -cne $env:RHWP_NATIVE_TREE) {
        throw "Unexpected source revision $($receipt.sourceRevision) with tree $($receipt.sourceTree)."
    }
    if (git status --porcelain '--untracked-files=no') {
        throw 'Use a source checkout with no tracked changes.'
    }
    if ((Get-Content Cargo.toml -Raw) -notmatch '(?m)^\[profile\.release\]') {
        throw 'The source does not declare the expected release profile.'
    }
    $receipt.compiledInputsSha256 = Get-NativeCompiledInputsSha256
    $receipt.cargoLockSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath 'Cargo.lock').Hash.ToLowerInvariant()

    $receipt.lastCheck = 'prepare the x64 MSVC toolchain'
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $programFiles = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
        $vswhere = Join-Path $programFiles 'Microsoft Visual Studio/Installer/vswhere.exe'
        $visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if (-not $visualStudio) { throw 'Visual Studio C++ x64 build tools are required.' }
        Import-Module (Join-Path $visualStudio 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
        Enter-VsDevShell -VsInstallPath $visualStudio -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64'
    }
    & python -c "import struct; assert struct.calcsize('P') == 8"

    $env:CARGO_TARGET_DIR = $nativeTarget
    $receipt.lastCheck = 'validate the browser-free Native Skia dependency graph'
    $graph = & cargo "+$toolchain" tree --locked -p rhwp-native-ffi --features native-skia --target $target -e 'normal,build'
    $graph | Set-Content -LiteralPath (Join-Path $Evidence 'cargo-tree.txt') -Encoding utf8
    $webDependencies = $graph | Select-String '\b(wasm-bindgen|js-sys|web-sys) v\d'
    if ($webDependencies) { throw "Unexpected browser dependencies in the Native Skia graph: $webDependencies" }
    $receipt.browserDependencyCheck = 'passed'

    $receipt.lastCheck = 'compile Native Skia with ThinLTO and 16 codegen units'
    & cargo "+$toolchain" build --locked --release -p rhwp-native-ffi --features native-skia --target $target
    $nativeDll = Join-Path $nativeTarget "$target/release/rhwp_native_ffi.dll"
    $nativeInfo = Get-Item -LiteralPath $nativeDll
    $receipt.nativeFile = $nativeInfo.Name
    $receipt.nativeBytes = $nativeInfo.Length
    $receipt.nativeSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $nativeDll).Hash.ToLowerInvariant()
    "$($receipt.nativeSha256)  $($nativeInfo.Name)" | Set-Content -LiteralPath (Join-Path $Evidence 'DLL.sha256') -Encoding ascii

    $receipt.lastCheck = 'verify Native capabilities'
    $probe = & python 'scripts/package-native-host.py' --probe-library $nativeDll
    $capabilities = $probe | ConvertFrom-Json
    $receipt.nativeCapabilities = $capabilities
    foreach ($name in @('nativeSkia', 'accessibilityPageSnapshots', 'renderTiledRegion',
                       'selectionFormatting', 'replaceAllMatches', 'workerWait', 'createTable')) {
        if ($capabilities.$name -ne $true) { throw "The Native DLL lacks the required $name capability." }
    }

    if ($capabilities.maxCreateTableRows -ne 256 -or $capabilities.maxCreateTableColumns -ne 256 -or
        $capabilities.maxCreateTableCells -ne 4096) {
        throw 'Create Table bounds do not match the approved Native contract.'
    }

    $receipt.lastCheck = 'stage an unverified exact-build candidate'
    $null = New-Item -Path $Output -ItemType Directory
    Copy-Item -LiteralPath $nativeDll, 'LICENSE', 'THIRD_PARTY.md', 'THIRD_PARTY_LICENSES.md', 'licenses' -Destination $Output -Recurse
    Copy-Item -LiteralPath (Join-Path $Evidence 'DLL.sha256') -Destination $Output
    $receipt.status = 'candidate'
}
catch {
    $receipt.status = 'failed'
    throw
}
finally {
    $env:CARGO_TARGET_DIR = $previousCargoTarget
    if ($sourceEntered) { Pop-Location }
    $receipt | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $receiptPath -Encoding utf8
}

Copy-Item -LiteralPath $receiptPath -Destination $Output
if ($env:GITHUB_STEP_SUMMARY) {
    @(
        "Native source $($receipt.sourceRevision)"
        "Native source tree $($receipt.sourceTree)"
        "Native DLL SHA-256 $($receipt.nativeSha256)"
        'Acceptance flags: CARGO_PROFILE_RELEASE_LTO=false and CARGO_PROFILE_RELEASE_CODEGEN_UNITS=16.'
        'This candidate awaits independent native contract checks.'
        'Native Skia Cargo graph excludes wasm-bindgen, js-sys and web-sys.'
    ) | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
