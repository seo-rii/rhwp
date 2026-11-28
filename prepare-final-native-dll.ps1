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
$appNativeBase = if ($env:RHWP_APP_NATIVE_BASE) { $env:RHWP_APP_NATIVE_BASE } else { $env:RHWP_SKIA_SOURCE }
git -C $Repository merge-base --is-ancestor $appNativeBase $head
$changes = @(git -C $Repository diff --name-only $appNativeBase $head)
if ($changes | Where-Object { $_ -notmatch '^apps/WinUI(\.Smoke)?/' }) {
    throw 'The independently pinned app has changes outside WinUI since its Native base.'
}

$artifact = (Resolve-Path -LiteralPath $NativeArtifact).Path
$receipt = Get-Content -Raw -LiteralPath (Join-Path $artifact 'native-build-receipt.json') | ConvertFrom-Json -AsHashtable
$dll = Join-Path $artifact 'rhwp_native_ffi.dll'
if ($receipt.sourceRevision -ne $env:RHWP_SKIA_SOURCE -or
    $receipt.sourceTree -ne $env:RHWP_SKIA_TREE -or
    $receipt.target -ne 'x86_64-pc-windows-msvc' -or
    $receipt.profile -ne 'release' -or
    $receipt.nativeCellParagraphCommandsContract -ne 'passed' -or
    $receipt.nativeSelectionFormattingContract -ne 'passed' -or
    -not $receipt.nativeCapabilities.selectionFormatting -or
    -not $receipt.nativeCapabilities.tableCellTextNavigation -or
    $receipt.nativeSha256 -ne $env:RHWP_SKIA_SHA256 -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash -ne $env:RHWP_SKIA_SHA256) {
    throw 'The source-matched Native Skia DLL or validation receipt does not match the expected artifact.'
}

"RHWP_VERIFIED_NATIVE_DLL=$dll" >> $env:GITHUB_ENV
