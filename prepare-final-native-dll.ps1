[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Repository,
    [Parameter(Mandatory)][string] $NativeArtifact
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$head = git -C $Repository rev-parse HEAD
$tree = git -C $Repository rev-parse 'HEAD^{tree}'
if ($head -ne $env:RHWP_APP_SOURCE -or $tree -ne $env:RHWP_APP_TREE) {
    throw "Unexpected app revision $head with tree $tree."
}
git -C $Repository merge-base --is-ancestor $env:RHWP_SKIA_SOURCE $head
$outsideWinUI = @(git -C $Repository diff --name-only $env:RHWP_SKIA_SOURCE $head |
    Where-Object { $_ -notmatch '^apps/WinUI(\.Smoke)?/' })
if ($outsideWinUI.Count -ne 1 -or $outsideWinUI[0] -ne 'src/native_host/editor.rs') {
    throw 'Unexpected source changes outside the WinUI application.'
}
# These exact Git blobs differ only by the removal of one trailing #[cfg(test)] module.
$editor = 'src/native_host/editor.rs'
$nativeEditor = git -C $Repository ls-tree $env:RHWP_SKIA_SOURCE $editor
$appEditor = git -C $Repository ls-tree $head $editor
if ($nativeEditor -notmatch '100644 blob 16bbb474ff52f93ade631992e67d64db5b599889\s' -or
    $appEditor -notmatch '100644 blob f2c65cb172fb2d7e6f6aed68e1b6f65e6efbe36d\s') {
    throw 'Native editor production source equivalence was not established.'
}

$artifact = (Resolve-Path -LiteralPath $NativeArtifact).Path
$receipt = Get-Content -Raw -LiteralPath (Join-Path $artifact 'native-build-receipt.json') | ConvertFrom-Json -AsHashtable
$dll = Join-Path $artifact 'rhwp_native_ffi.dll'
if ($receipt.sourceRevision -ne $env:RHWP_SKIA_SOURCE -or
    $receipt.sourceTree -ne $env:RHWP_SKIA_TREE -or
    $receipt.target -ne 'x86_64-pc-windows-msvc' -or
    $receipt.profile -ne 'release' -or
    $receipt.status -ne 'passed' -or
    $receipt.browserDependencyCheck -ne 'passed' -or
    $receipt.contracts['selection-formatting-and-table'].status -ne 'passed' -or
    $receipt.contracts['replace-all'].status -ne 'passed' -or
    $receipt.contracts['worker-wait'].status -ne 'passed' -or
    $receipt.contracts['table-cell-keys'].status -ne 'passed' -or
    -not $receipt.nativeCapabilities.createTable -or
    $receipt.nativeCapabilities.maxCreateTableRows -ne 256 -or
    $receipt.nativeCapabilities.maxCreateTableColumns -ne 256 -or
    $receipt.nativeCapabilities.maxCreateTableCells -ne 4096 -or
    -not $receipt.nativeCapabilities.replaceAllMatches -or
    -not $receipt.nativeCapabilities.workerWait -or
    -not $receipt.nativeCapabilities.selectionFormatting -or
    -not $receipt.nativeCapabilities.tableCellTextNavigation -or
    $receipt.nativeSha256 -ne $env:RHWP_SKIA_SHA256 -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash -ne $env:RHWP_SKIA_SHA256) {
    throw 'The source-matched Native Skia DLL or validation receipt does not match the expected artifact.'
}

"RHWP_VERIFIED_NATIVE_DLL=$dll" >> $env:GITHUB_ENV
