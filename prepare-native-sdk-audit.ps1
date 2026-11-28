[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $Baseline,

    [Parameter(Mandatory)]
    [string] $Evidence
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = (Resolve-Path -LiteralPath $Repository).Path
$baseline = (Resolve-Path -LiteralPath $Baseline).Path
$evidence = (New-Item -ItemType Directory -Path $Evidence).FullName
if ((git -C $repository rev-parse HEAD) -ne $env:RHWP_APP_SOURCE -or
    (git -C $repository rev-parse 'HEAD^{tree}') -ne $env:RHWP_APP_TREE) {
    throw 'Unexpected native app for SDK audit.'
}
git -C $repository merge-base --is-ancestor $env:RHWP_SKIA_SOURCE $env:RHWP_APP_SOURCE
$changed = git -C $repository diff --name-only $env:RHWP_SKIA_SOURCE $env:RHWP_APP_SOURCE
$outsideApp = @($changed | Where-Object { $_ -notmatch '^apps/WinUI(\.Smoke)?/' })
if ($outsideApp) {
    $allowedTest = 'rhwp-studio/tests/subsecond-runtime.test.ts'
    if ($outsideApp.Count -ne 1 -or $outsideApp[0] -ne $allowedTest -or
        (git -C $repository rev-parse "${env:RHWP_APP_SOURCE}:$allowedTest") -ne $env:RHWP_ALLOWED_TEST_BLOB) {
        throw 'The previous artifact does not match all Native Skia source inputs.'
    }
}

$receiptPath = Join-Path $baseline 'build-receipt.json'
$receipt = Get-Content -Raw -LiteralPath $receiptPath | ConvertFrom-Json -AsHashtable
$exe = Join-Path $baseline $receipt.executable
if ($receipt.sourceRevision -ne $env:RHWP_SKIA_SOURCE -or $receipt.sourceTree -ne $env:RHWP_SKIA_TREE -or
    $receipt.nativeSha256 -ne $env:RHWP_SKIA_SHA256 -or $receipt.managedNativeSmoke -ne 'passed' -or
    $receipt.renderedAndExposedThroughUIA.Count -ne 2 -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash -ne $receipt.executableSha256) {
    throw 'The prior executable did not match the trusted GitHub build receipt.'
}

$extract = Join-Path $env:RUNNER_TEMP 'rhwp-native-input/bundle'
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $extract
$native = $null
$app = Start-Process -FilePath $exe -WorkingDirectory $baseline -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw ('Baseline executable exited: {0:X8}' -f $app.ExitCode) }
        $native = $app.Modules | Where-Object ModuleName -eq 'rhwp_native_ffi.dll' | Select-Object -First 1
        if ($native) { break }
        Start-Sleep -Milliseconds 500
    }
    $extractRoot = $extract + [IO.Path]::DirectorySeparatorChar
    if (-not $native -or -not $native.FileName.StartsWith($extractRoot, [StringComparison]::OrdinalIgnoreCase) -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $native.FileName).Hash -ne $receipt.nativeSha256) {
        throw 'The previously published executable did not extract its source-matched Native Skia DLL.'
    }
}
finally {
    if (-not $app.HasExited) {
        $null = $app.CloseMainWindow()
        if (-not $app.WaitForExit(5000)) { $app.Kill() }
    }
    $app.Dispose()
}

$project = Join-Path $repository 'apps/WinUI/Rhwp.WinUI.csproj'
dotnet restore $project -r win-x64 -p:Platform=x64
$assetsPath = Join-Path $repository 'apps/WinUI/obj/project.assets.json'
$assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json -AsHashtable

$receipt.appAuditSourceRevision = $env:RHWP_APP_SOURCE
$receipt.appAuditSourceTree = $env:RHWP_APP_TREE
$receipt.webView2NamedPackages = @($assets.libraries.Keys | Where-Object { $_ -match 'webview|chromium' } | Sort-Object -Unique)
$receipt.webView2NamedPackagedFiles = @(Get-ChildItem -LiteralPath $baseline, $extract -Recurse -File |
    Where-Object Name -match 'webview|chromium|msedge' | ForEach-Object Name | Sort-Object -Unique)
$receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $evidence 'build-receipt.json') -Encoding utf8
"RHWP_VERIFIED_NATIVE_DLL=$($native.FileName)" >> $env:GITHUB_ENV
