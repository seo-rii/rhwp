[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Repository,
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $InputReceipt
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$head = git -C $Repository rev-parse HEAD
$tree = git -C $Repository rev-parse 'HEAD^{tree}'
if ($head -ne $env:RHWP_APP_SOURCE -or $tree -ne $env:RHWP_APP_TREE) {
    throw "Unexpected candidate source $head with tree $tree."
}
git -C $Repository merge-base --is-ancestor $env:RHWP_BASELINE_SOURCE $head
$changes = @(git -C $Repository diff --name-only $env:RHWP_BASELINE_SOURCE $head)
if ($changes | Where-Object { $_ -notmatch '^apps/WinUI(\.Smoke)?/' }) {
    throw 'The preview differs from the verified executable outside the WinUI app and its smoke tests.'
}

$baseline = (Resolve-Path -LiteralPath $Baseline).Path
$receipt = Get-Content -Raw -LiteralPath (Join-Path $baseline 'build-receipt.json') | ConvertFrom-Json -AsHashtable
$exe = Join-Path $baseline 'Rhwp.WinUI.exe'
if ($receipt.sourceRevision -ne $env:RHWP_BASELINE_SOURCE -or
    $receipt.sourceTree -ne $env:RHWP_BASELINE_TREE -or
    $receipt.nativeSourceRevision -ne $env:RHWP_SKIA_SOURCE -or
    $receipt.nativeSourceTree -ne $env:RHWP_SKIA_TREE -or
    $receipt.nativeSha256 -ne $env:RHWP_SKIA_SHA256 -or
    $receipt.executableSha256 -ne $env:RHWP_BASELINE_SHA256 -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash -ne $env:RHWP_BASELINE_SHA256) {
    throw 'The reference executable or Rust provenance does not match the previous validated build.'
}

$fixture = (Resolve-Path -LiteralPath (Join-Path $Repository 'samples/basic/issue2007_nested_cell_pagination_42065.hwp')).Path
$extract = Join-Path $env:RUNNER_TEMP 'rhwp-preview-reference-bundle'
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $extract
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = Join-Path $env:RUNNER_TEMP 'rhwp-nonexistent-browser-runtime'
$app = Start-Process -FilePath $exe -WorkingDirectory $baseline -ArgumentList ('"{0}"' -f $fixture) -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    $native = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw ('Reference executable exited: {0:X8}' -f $app.ExitCode) }
        $native = $app.Modules | Where-Object ModuleName -eq 'rhwp_native_ffi.dll' | Select-Object -First 1
        if ($native) { break }
        Start-Sleep -Milliseconds 250
    }
    $extractRoot = $extract + [IO.Path]::DirectorySeparatorChar
    if (-not $native -or -not $native.FileName.StartsWith($extractRoot, [StringComparison]::OrdinalIgnoreCase) -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $native.FileName).Hash -ne $env:RHWP_SKIA_SHA256) {
        throw 'The reference executable did not load the source-matched bundled Native Skia DLL.'
    }
    "RHWP_VERIFIED_NATIVE_DLL=$($native.FileName)" >> $env:GITHUB_ENV
}
finally {
    if (-not $app.HasExited) {
        [void]$app.CloseMainWindow()
        if (-not $app.WaitForExit(5000)) { $app.Kill() }
    }
    $app.Dispose()
}
$receipt.sourceRevision = $receipt.nativeSourceRevision
$receipt.sourceTree = $receipt.nativeSourceTree
$receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $InputReceipt -Encoding utf8
