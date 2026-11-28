[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,
    [Parameter(Mandatory)]
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$publish = Join-Path $env:RUNNER_TEMP 'rhwp-winui-studio-publish'
New-Item -ItemType Directory -Path $Output | Out-Null

if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
    $programFiles = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    $vswhere = Join-Path $programFiles 'Microsoft Visual Studio/Installer/vswhere.exe'
    $visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $visualStudio) { throw 'Visual Studio C++ x64 build tools are required.' }
    Import-Module (Join-Path $visualStudio 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $visualStudio -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64'
}

$archiveName = 'wasm-pack-v0.15.0-x86_64-pc-windows-msvc'
$wasmPackArchive = Join-Path $env:RUNNER_TEMP "$archiveName.tar.gz"
Invoke-WebRequest -Uri "https://github.com/wasm-bindgen/wasm-pack/releases/download/v0.15.0/$archiveName.tar.gz" -OutFile $wasmPackArchive
$wasmPackHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $wasmPackArchive).Hash
if ($wasmPackHash -ne '518dc51180c7bc864699c9279b3bc99025bc109123e0249a34ba34d130a509bf') {
    throw 'Unexpected wasm-pack archive SHA-256.'
}
tar.exe -xzf $wasmPackArchive -C $env:RUNNER_TEMP
$env:Path = (Join-Path $env:RUNNER_TEMP $archiveName) + ';' + $env:Path
wasm-pack --version

$runtimeKey = 'Software/Microsoft/EdgeUpdate/Clients/{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
$runtime = @(
    "HKLM:/Software/WOW6432Node/Microsoft/EdgeUpdate/Clients/{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
    "HKLM:/$runtimeKey"
    "HKCU:/$runtimeKey"
) | ForEach-Object { Get-ItemPropertyValue -LiteralPath $_ -Name pv -ErrorAction SilentlyContinue } |
    Where-Object { $_ -and $_ -ne '0.0.0.0' } | Select-Object -First 1
if (-not $runtime) { throw 'WebView2 Evergreen Runtime is required for launch verification.' }

Push-Location -LiteralPath $Repository
try {
    Write-Host 'Building the source-matched Rust WebAssembly package'
    & './scripts/wasm-pack-locked.cmd' --target web --release --out-dir pkg
    npm ci --prefix rhwp-studio
    node rhwp-studio/build-desktop.mjs

    $publishArgs = @(
        'publish', 'apps/WinUI/Rhwp.WinUI.csproj', '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-p:Platform=x64', '-p:WindowsAppSDKSelfContained=true',
        '-p:EnableMsixTooling=true', '-p:IncludeAllContentForSelfExtract=true',
        '-p:PublishSingleFile=true', '-p:RequireRhwpStudio=true', '-o', $publish
    )
    dotnet @publishArgs

    $exe = Get-Item -LiteralPath (Join-Path $publish 'Rhwp.WinUI.exe')
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($exe.FullName))
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'The published file has no MZ header.' }
        $reader.BaseStream.Position = 0x3C
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw 'The published file is not a Windows x64 executable.'
        }
    }
    finally {
        $reader.Dispose()
    }

    $studio = Join-Path $publish 'Studio'
    $bundle = Get-Content -LiteralPath (Join-Path $studio 'bundle.json') -Raw | ConvertFrom-Json
    $wasm = Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $studio $bundle.wasm)
    if (-not (Test-Path -LiteralPath (Join-Path $studio $bundle.entry)) -or $wasm.Hash -ne $bundle.wasmSha256) {
        throw 'The publish directory does not contain the verified Studio bundle.'
    }

    $loaded = @()
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $env:RUNNER_TEMP 'rhwp-winui-studio-dotnet-extract'
    foreach ($sample in @(
        'samples/basic/issue2007_nested_cell_pagination_42065.hwp'
        'samples/issue5599_oracle/3191107_leave_request_form.hwpx'
    )) {
        $path = (Resolve-Path -LiteralPath $sample).Path
        $file = Split-Path -Leaf $path
        $app = Start-Process -FilePath $exe.FullName -ArgumentList ('"{0}"' -f $path) -WorkingDirectory $publish -PassThru
        try {
            $deadline = [DateTime]::UtcNow.AddSeconds(90)
            $title = ''
            while ([DateTime]::UtcNow -lt $deadline) {
                $app.Refresh()
                if ($app.HasExited) { throw ('WinUI exited on launch: {0:X8}' -f $app.ExitCode) }
                $title = $app.MainWindowTitle
                if ($title -like "$file*RHWP") { break }
                Start-Sleep -Milliseconds 500
            }
            if ($title -notlike "$file*RHWP") { throw "Studio did not report opening $file. Window title: $title" }
            $loaded += $file
            Write-Host "Studio reported opening $file"
        }
        finally {
            if (-not $app.HasExited) {
                $null = $app.CloseMainWindow()
                if (-not $app.WaitForExit(5000)) { $app.Kill() }
            }
            $app.Dispose()
        }
    }

    Copy-Item -LiteralPath 'LICENSE', 'THIRD_PARTY.md', 'THIRD_PARTY_LICENSES.md', 'licenses' -Destination $publish -Recurse
    $receipt = [ordered] @{
        sourceRevision = $env:RHWP_SOURCE_COMMIT
        sourceTree = $env:RHWP_SOURCE_TREE
        target = 'win-x64'
        executable = $exe.Name
        executableBytes = $exe.Length
        executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe.FullName).Hash.ToLowerInvariant()
        studioWasmSha256 = $bundle.wasmSha256
        webView2Runtime = $runtime
        openedThroughWindowsLaunch = $loaded
    }
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $publish 'build-receipt.json') -Encoding utf8

    $zip = Join-Path $Output 'rhwp-winui-studio-x64.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $zipHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
    $receipt.archive = (Split-Path -Leaf $zip)
    $receipt.archiveSha256 = $zipHash
    $receipt.archiveBytes = (Get-Item -LiteralPath $zip).Length
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Output 'build-receipt.json') -Encoding utf8
    "$zipHash  $($receipt.archive)" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
    @(
        '### RHWP WinUI Studio x64',
        "Source revision: $($receipt.sourceRevision)",
        "Source tree: $($receipt.sourceTree)",
        "Archive SHA-256: $zipHash",
        "Verified Windows startup and document activation: $($loaded -join ', ')"
    ) >> $env:GITHUB_STEP_SUMMARY
}
finally {
    Pop-Location
}
