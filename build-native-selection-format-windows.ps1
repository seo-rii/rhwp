[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$target = 'x86_64-pc-windows-msvc'

if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or -not $IsWindows) {
    throw 'Run this script in 64-bit PowerShell on Windows x64.'
}

$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $Output) { throw "Choose a new output path: $Output" }

$previousCargoTarget = $env:CARGO_TARGET_DIR
$nativeTarget = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-native-x64-' + [Guid]::NewGuid().ToString('N'))

Push-Location -LiteralPath $Repository
try {
    $head = git rev-parse HEAD
    $tree = git rev-parse 'HEAD^{tree}'
    if ($head -ne $env:RHWP_NATIVE_SOURCE -or $tree -ne $env:RHWP_NATIVE_TREE) {
        throw "Unexpected source revision $head with tree $tree."
    }
    if (git status --porcelain '--untracked-files=no') {
        throw 'Use a source checkout with no changes to tracked files.'
    }
    if ((Get-Content Cargo.toml -Raw) -notmatch '(?m)^\[profile\.release\]') {
        throw 'The source does not declare the expected release profile.'
    }

    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $programFiles = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
        $vswhere = Join-Path $programFiles 'Microsoft Visual Studio/Installer/vswhere.exe'
        $visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if (-not $visualStudio) { throw 'Visual Studio C++ x64 build tools are required.' }
        Import-Module (Join-Path $visualStudio 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
        Enter-VsDevShell -VsInstallPath $visualStudio -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64'
    }

    $env:CARGO_TARGET_DIR = $nativeTarget
    $graph = cargo +1.93.1 tree --locked -p rhwp-native-ffi --features native-skia --target $target -e 'normal,build'
    $webDependencies = $graph | Select-String '\b(wasm-bindgen|js-sys|web-sys) v\d'
    if ($webDependencies) { throw "Unexpected browser dependencies in the Native Skia graph: $webDependencies" }

    cargo +1.93.1 build --locked --release -p rhwp-native-ffi --features native-skia --target $target
    $nativeDll = Join-Path $nativeTarget "$target/release/rhwp_native_ffi.dll"
    $probe = python scripts/package-native-host.py --probe-library $nativeDll
    $capabilities = $probe | ConvertFrom-Json
    foreach ($name in @('accessibilityPageSnapshots', 'renderTiledRegion', 'livePdfExport',
                       'tableCellParagraphCommands', 'tableCellTextNavigation', 'selectionFormatting')) {
        if (-not $capabilities.$name) { throw "The Native DLL lacks the required $name capability." }
    }
    python bindings/Native/tests/native_cell_paragraph_commands_contract.py --library $nativeDll
    python bindings/Native/tests/native_commands_contract.py --library $nativeDll

    $nativeInfo = Get-Item -LiteralPath $nativeDll
    $nativeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $nativeDll).Hash.ToLowerInvariant()
    New-Item -Path $Output -ItemType Directory | Out-Null
    Copy-Item -LiteralPath $nativeDll, 'LICENSE', 'THIRD_PARTY.md', 'THIRD_PARTY_LICENSES.md', 'licenses' -Destination $Output -Recurse
    "$nativeHash  $($nativeInfo.Name)" | Set-Content -LiteralPath (Join-Path $Output 'DLL.sha256') -Encoding ascii
    [ordered] @{
        sourceRevision = $head
        sourceTree = $tree
        target = $target
        rustToolchain = '1.93.1'
        profile = 'release'
        features = @('native-skia')
        nativeFile = $nativeInfo.Name
        nativeBytes = $nativeInfo.Length
        nativeSha256 = $nativeHash
        nativeCapabilities = $capabilities
        nativeCellParagraphCommandsContract = 'passed'
        nativeSelectionFormattingContract = 'passed'
        browserDependencyCheck = 'passed'
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Output 'native-build-receipt.json') -Encoding utf8

    @(
        "Native DLL SHA-256: $nativeHash"
        "Native source: $head"
        "Native source tree: $tree"
        'Windows C ABI nested table editing contract passed, including HWP/HWPX round trips.'
        'Windows C ABI formatting readback, mixed formatting and revision guards passed.'
        'Native Skia Cargo graph contains no wasm-bindgen, js-sys, or web-sys.'
    ) | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
finally {
    $env:CARGO_TARGET_DIR = $previousCargoTarget
    Pop-Location
}
