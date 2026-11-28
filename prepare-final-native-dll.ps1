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
# The WinUI and Rust production candidates develop in independent Git branches.
# Both source pins use this exact managed ABI binding and the verified DLL must advertise ABI v1.
$binding = git -C $Repository ls-tree $head 'bindings/csharp/RhwpNative.cs'
if ($binding -cnotmatch '^100644 blob 0363aebcaf576fb8e5b6ad0d72119bde6c7b0fc6\s+bindings/csharp/RhwpNative\.cs$') {
    throw 'The WinUI checkout does not use the unchanged verified Native interop binding.'
}

$artifact = (Resolve-Path -LiteralPath $NativeArtifact).Path
$receipt = Get-Content -Raw -LiteralPath (Join-Path $artifact 'native-build-receipt.json') | ConvertFrom-Json -AsHashtable
$dll = Join-Path $artifact 'rhwp_native_ffi.dll'
if ($receipt.sourceRevision -ne $env:RHWP_SKIA_SOURCE -or
    $receipt.sourceTree -ne $env:RHWP_SKIA_TREE -or
    $receipt.contractSourceRevision -ne $env:RHWP_SKIA_TEST_SOURCE -or
    $receipt.contractSourceTree -ne $env:RHWP_SKIA_TEST_TREE -or
    $receipt.target -ne 'x86_64-pc-windows-msvc' -or
    $receipt.profile -ne 'release' -or
    $receipt.acceptanceProfileOverrides.lto -cne $env:RHWP_SKIA_LTO -or
    $receipt.acceptanceProfileOverrides.codegenUnits -cne '16' -or
    $receipt.status -ne 'passed' -or
    $receipt.browserDependencyCheck -ne 'passed' -or
    $receipt.nativeCapabilities.abiVersion -ne 1 -or
    $receipt.contracts['selection-formatting-and-table'].status -ne 'passed' -or
    $receipt.contracts['replace-all'].status -ne 'passed' -or
    $receipt.contracts['worker-wait'].status -ne 'passed' -or
    $receipt.contracts['equation-insertion'].status -ne 'passed' -or
    $receipt.contracts['table-cell-keys'].status -ne 'passed' -or
    -not $receipt.nativeCapabilities.createTable -or
    $receipt.nativeCapabilities.maxCreateTableRows -ne 256 -or
    $receipt.nativeCapabilities.maxCreateTableColumns -ne 256 -or
    $receipt.nativeCapabilities.maxCreateTableCells -ne 4096 -or
    -not $receipt.nativeCapabilities.replaceAllMatches -or
    -not $receipt.nativeCapabilities.workerWait -or
    -not $receipt.nativeCapabilities.selectionFormatting -or
    -not $receipt.nativeCapabilities.tableCellTextNavigation -or
    -not $receipt.nativeCapabilities.tableCellParagraphSelection -or
    -not $receipt.nativeCapabilities.pageSetup -or
    -not $receipt.nativeCapabilities.tableObjectProperties -or
    -not $receipt.nativeCapabilities.insertEquation -or
    -not $receipt.nativeCapabilities.textUnitSelection -or
    -not $receipt.nativeCapabilities.characterFontColorFormatting -or
    -not $receipt.nativeCapabilities.systemFontFamilies -or
    $receipt.nativeSha256 -notmatch '^[0-9a-f]{64}$' -or
    $receipt.nativeSha256 -cne $env:RHWP_SKIA_SHA256 -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash -ne $receipt.nativeSha256) {
    throw 'The source-matched Native Skia DLL or validation receipt does not match the expected artifact.'
}

if ($env:RHWP_EXTENDED_NATIVE -ceq 'true') {
    foreach ($contract in @('shape-insertion', 'paragraph-styles', 'picture-insertion-and-properties')) {
        if ($receipt.contracts[$contract].status -cne 'passed') { throw "Missing Native ABI proof: $contract." }
    }
    foreach ($capability in @('insertShape', 'paragraphStyles', 'characterDecorationFormatting',
                              'characterHighlightFormatting', 'insertPicture', 'pictureObjectProperties')) {
        if ($receipt.nativeCapabilities[$capability] -ne $true) { throw "Missing Native capability: $capability." }
    }
}

foreach ($contract in @('table-cell-blocks', 'typing-character-formatting', 'native-ime-edit')) {
    if ($receipt.contracts[$contract].status -cne 'passed') { throw "Missing Native editor ABI proof: $contract." }
}
foreach ($capability in @('tableCellSelection', 'createTableInCell', 'insertPictureInCell',
                           'characterTypingFormatting', 'cellPictureObjectProperties')) {
    if ($receipt.nativeCapabilities[$capability] -ne $true) { throw "Missing Native editor capability: $capability." }
}

if ($env:RHWP_OBJECT_NATIVE -ceq 'true') {
    foreach ($capability in @('tableBorderHitTest', 'deleteTableAndPictureObjects', 'equationColor')) {
        if ($receipt.nativeCapabilities[$capability] -ne $true) { throw "Missing Native object capability: $capability." }
    }
}

if ($env:RHWP_REFINEMENTS_NATIVE -ceq 'true') {
    foreach ($contract in @('header-footer', 'live-document-pdf')) {
        if ($receipt.contracts[$contract].status -cne 'passed') { throw "Missing Native ABI proof: $contract." }
    }
    foreach ($capability in @('tableGridEditing', 'characterFontLanguageSlots', 'characterMetricsFormatting',
                              'drawingObjectSelection', 'picturePlacement', 'pageLayoutCommands',
                              'headerFooterEdit', 'documentPdfExport')) {
        if ($receipt.nativeCapabilities[$capability] -ne $true) { throw "Missing Native editor refinement: $capability." }
    }
}

"RHWP_VERIFIED_NATIVE_DLL=$dll" >> $env:GITHUB_ENV
