[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,
    [Parameter(Mandatory)]
    [string] $Output,
    [Parameter(Mandatory)]
    [string] $Evidence,

    [switch] $VerifyManaged,

    [switch] $RequireSdkPayloadExcluded
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = (Resolve-Path -LiteralPath $Repository).Path
$output = (Resolve-Path -LiteralPath $Output).Path
$evidence = (New-Item -ItemType Directory -Path $Evidence).FullName
$receiptPath = Join-Path $output 'build-receipt.json'
$receipt = Get-Content -Raw -LiteralPath $receiptPath | ConvertFrom-Json -AsHashtable
$smoke = (New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP 'rhwp-native-launch')).FullName
$exe = Join-Path $smoke $receipt.executable
Copy-Item -LiteralPath (Join-Path $output $receipt.executable) -Destination $exe
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $smoke 'bundle'
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = Join-Path $smoke 'nonexistent-browser-runtime'
$bundleRoot = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR + [IO.Path]::DirectorySeparatorChar
$hwp = Join-Path $repository 'samples/basic/issue2007_nested_cell_pagination_42065.hwp'
$hwpx = Join-Path $repository 'samples/issue5599_oracle/3191107_leave_request_form.hwpx'

$runtimeClient = 'Microsoft/EdgeUpdate/Clients/{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
$runtimeVersions = @(
    "HKLM:/SOFTWARE/WOW6432Node/$runtimeClient"
    "HKLM:/SOFTWARE/$runtimeClient"
    "HKCU:/SOFTWARE/$runtimeClient"
) | ForEach-Object { Get-ItemPropertyValue -LiteralPath $_ -Name pv -ErrorAction SilentlyContinue } |
    Where-Object { $_ -and $_ -ne '0.0.0.0' } | Sort-Object -Unique
$runtimeRoots = @($env:ProgramFiles, [Environment]::GetEnvironmentVariable('ProgramFiles(x86)'), $env:LOCALAPPDATA)
$runtimeFiles = @($runtimeRoots | Where-Object { $_ } | ForEach-Object {
    $candidate = Join-Path $_ 'Microsoft/EdgeWebView/Application'
    if (Test-Path -LiteralPath $candidate) {
        Get-ChildItem -LiteralPath $candidate -Filter 'msedgewebview2.exe' -File -Recurse
    }
})

$app = Start-Process -FilePath $exe -ArgumentList ('"{0}"' -f $hwp) -WorkingDirectory $smoke -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(75)
    $loadedWebViewModules = @()
    $browserProcesses = @()
    $module = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw ('WinUI process exited on launch: {0:X8}' -f $app.ExitCode) }
        $module = $app.Modules | Where-Object ModuleName -eq 'rhwp_native_ffi.dll' | Select-Object -First 1
        $loadedWebViewModules += @($app.Modules | Where-Object ModuleName -match 'webview|chromium|msedge' |
            ForEach-Object ModuleName)
        $browserProcesses += @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($app.Id)" |
            Where-Object Name -match 'msedgewebview2|msedge|chrome|chromium' | ForEach-Object Name)
        if ($module -and $app.MainWindowTitle.Contains([IO.Path]::GetFileName($hwp))) { break }
        Start-Sleep -Milliseconds 500
    }
    if (-not $module -or -not $app.MainWindowTitle.Contains([IO.Path]::GetFileName($hwp))) {
        throw 'The standalone EXE did not open the HWP fixture and load the Native Skia DLL.'
    }
    $moduleHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $module.FileName).Hash.ToLowerInvariant()
    if (-not $module.FileName.StartsWith($bundleRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $moduleHash -ne $receipt.nativeSha256) { throw 'App loaded an unexpected Native DLL.' }
    if ($browserProcesses) { throw "Chromium child process observed: $browserProcesses" }
}
finally {
    if (-not $app.HasExited) {
        $null = $app.CloseMainWindow()
        if (-not $app.WaitForExit(5000)) { $app.Kill() }
    }
    $app.Dispose()
}

$nativeSmoke = Join-Path $repository 'apps/WinUI.Smoke/Verify-Windows.ps1'
powershell.exe -NoLogo -NoProfile -File $nativeSmoke -AppPath $exe -Hwp $hwp -Hwpx $hwpx -TimeoutSeconds 90

if ($VerifyManaged) {
    $managedOut = Join-Path $env:RUNNER_TEMP 'rhwp-native-managed-smoke'
    $managedProject = Join-Path $repository 'apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj'
    dotnet build $managedProject -c Release -o $managedOut
    Copy-Item -LiteralPath $module.FileName -Destination $managedOut
    $managedSmoke = Join-Path $managedOut 'Rhwp.WinUI.Smoke.dll'
    dotnet $managedSmoke $hwp $hwpx --live-pdf
    $receipt.managedNativeSmoke = 'passed'
}

$project = Join-Path $repository 'apps/WinUI'
$assets = Get-Content -Raw -LiteralPath (Join-Path $project 'obj/project.assets.json') | ConvertFrom-Json -AsHashtable
$depsFiles = @(Get-ChildItem (Join-Path $project 'bin') -Filter 'Rhwp.WinUI.deps.json' -File -Recurse)
if (-not $depsFiles) { throw 'Expected a generated Rhwp.WinUI.deps.json for the dependency inspection.' }
$depsWebView = @($depsFiles | ForEach-Object {
    $deps = Get-Content -Raw -LiteralPath $_.FullName | ConvertFrom-Json -AsHashtable
    $deps.libraries.Keys | Where-Object { $_ -match 'webview|chromium' }
} | Sort-Object -Unique)
$files = @(Get-ChildItem -LiteralPath $output, $bundleRoot -Recurse -File)
$packagedWebView = @($files | Where-Object Name -match 'webview|chromium|msedge' |
    ForEach-Object Name | Sort-Object -Unique)
if ($packagedWebView -match '^(msedgewebview2|msedge|chrome|chromium)\.exe$') {
    throw 'Unexpected embedded browser runtime executable.'
}
if ($RequireSdkPayloadExcluded -and ($packagedWebView -or $loadedWebViewModules)) {
    throw "Unexpected WebView2-named SDK payload or modules: $packagedWebView $loadedWebViewModules"
}
if ($files | Where-Object { $_.Extension -eq '.wasm' -or $_.FullName -match '[\\/]Studio[\\/]' }) {
    throw 'Unexpected WASM or Studio payload in the native executable.'
}

$receipt.sourceTree = $env:RHWP_APP_TREE
$receipt.renderedAndExposedThroughUIA = @([IO.Path]::GetFileName($hwp), [IO.Path]::GetFileName($hwpx))
$receipt.nativeModuleFromStandaloneBundle = $true
$receipt.webView2RuntimeRegistryVersions = @($runtimeVersions)
$receipt.webView2RuntimeFilesDetectedInDefaultFolders = [bool]$runtimeFiles
$receipt.webView2ExecutableFolderUnavailableForSmoke = -not (Test-Path -LiteralPath $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER)
$receipt.webView2NamedPackages = @($assets.libraries.Keys | Where-Object { $_ -match 'webview|chromium' } | Sort-Object -Unique)
$receipt.webView2NamedDeps = $depsWebView
$receipt.webView2NamedPackagedFiles = $packagedWebView
$receipt.webView2NamedLoadedModules = @($loadedWebViewModules | Sort-Object -Unique)
$receipt.browserChildProcessesObserved = @($browserProcesses | Sort-Object -Unique)
$receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
Copy-Item -LiteralPath $receiptPath -Destination $evidence
"$($receipt.executableSha256)  $($receipt.executable)" |
    Set-Content -LiteralPath (Join-Path $evidence 'Rhwp.WinUI.exe.sha256') -Encoding ascii

@(
    '### RHWP native WinUI x64',
    "Source SHA: $($receipt.sourceRevision)",
    "EXE SHA-256: $($receipt.executableSha256)",
    'Standalone EXE loaded the source-matched Native Skia DLL.',
    'Both HWP and HWPX rendered their first page and exposed text through UI Automation.',
    "Runner WebView2 registry versions: $($runtimeVersions -join ', ')",
    "WebView2-named SDK dependencies: $($receipt.webView2NamedPackages -join ', ')",
    "WebView2-named packaged files: $($packagedWebView -join ', ')",
    "WebView2-named loaded modules: $($receipt.webView2NamedLoadedModules -join ', ')"
) >> $env:GITHUB_STEP_SUMMARY
