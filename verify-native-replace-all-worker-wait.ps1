[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $Candidate,

    [Parameter(Mandatory)]
    [string] $Output,

    [Parameter(Mandatory)]
    [string] $Evidence
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. (Join-Path $PSScriptRoot 'native-compiled-inputs.ps1')

$Candidate = (Resolve-Path -LiteralPath $Candidate).Path
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$Evidence = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Evidence)
if (Test-Path -LiteralPath $Output) { throw 'Use a new validated output path.' }
$null = New-Item -Path $Evidence -ItemType Directory -Force
$receiptPath = Join-Path $Evidence 'native-build-receipt.json'
$receipt = Get-Content -Raw -LiteralPath (Join-Path $Candidate 'native-build-receipt.json') | ConvertFrom-Json -AsHashtable
if ($receipt.status -cne 'candidate') { throw 'Expected a distinct unverified Native build receipt.' }
$receipt.status = 'in-progress'
$receipt.lastCheck = 'validate the exact Native candidate and contract sources'
$receipt.candidateRun = if ($env:RHWP_NATIVE_REUSE_RUN) { $env:RHWP_NATIVE_REUSE_RUN } else { $env:GITHUB_RUN_ID }
$receipt.candidateArchiveSha256 = $env:RAW_CANDIDATE_DIGEST
$receipt.contracts = [ordered]@{}
if ($receipt.acceptanceProfileOverrides.lto -cne 'thin' -or
    $receipt.acceptanceProfileOverrides.codegenUnits -cne '16') {
    throw 'Candidate used a different Native Windows acceptance profile.'
}

function Invoke-NativeContract([string] $name, [string] $scriptPath, [switch] $LibraryOption, [switch] $NativeSkia, [switch] $Markup) {
    $contractArgs = @($scriptPath)
    if ($LibraryOption) { $contractArgs += '--library' }
    $contractArgs += $nativeDll
    if ($NativeSkia) { $contractArgs += @('--native-skia', 'enabled', '--document-proof', (Join-Path $Evidence 'full-document.pdf')) }
    if ($Markup) { $contractArgs += @('--proof', (Join-Path $Evidence 'markup')) }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $item = [ordered]@{
        status = 'running'
        path = $scriptPath
    }
    $receipt.contracts[$name] = $item
    try {
        $item.sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $scriptPath).Hash.ToLowerInvariant()
        & python @contractArgs 2>&1 | Tee-Object -FilePath (Join-Path $Evidence ($name + '.log'))
        if ($LASTEXITCODE -ne 0) { throw "$name returned $LASTEXITCODE." }
        $item.status = 'passed'
    }
    catch {
        $item.status = 'failed'
        $item.error = $_.Exception.Message
        Write-Warning "$name failed. Continuing the other independent contracts."
    }
    finally {
        $item.exitCode = $LASTEXITCODE
        $item.durationSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 3)
    }
}

Push-Location -LiteralPath $Repository
try {
    if ($receipt.sourceRevision -cne $env:RHWP_NATIVE_SOURCE -or $receipt.sourceTree -cne $env:RHWP_NATIVE_TREE -or
        $receipt.nativeFile -cne 'rhwp_native_ffi.dll' -or $receipt.browserDependencyCheck -cne 'passed') {
        throw 'Native candidate identity does not match the approved build.'
    }
    $nativeDll = Join-Path $Candidate $receipt.nativeFile
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $nativeDll).Hash.ToLowerInvariant() -cne $receipt.nativeSha256) {
        throw 'Native candidate DLL SHA-256 does not match the receipt.'
    }
    $testSource = if ($env:RHWP_NATIVE_TEST_SOURCE) { $env:RHWP_NATIVE_TEST_SOURCE } else { $env:RHWP_NATIVE_SOURCE }
    $testTree = if ($env:RHWP_NATIVE_TEST_TREE) { $env:RHWP_NATIVE_TEST_TREE } else { $env:RHWP_NATIVE_TREE }
    $receipt.contractSourceRevision = git rev-parse HEAD
    $receipt.contractSourceTree = git rev-parse 'HEAD^{tree}'
    if ($receipt.contractSourceRevision -cne $testSource -or $receipt.contractSourceTree -cne $testTree -or
        (Get-NativeCompiledInputsSha256) -cne $receipt.compiledInputsSha256 -or
        (git status --porcelain '--untracked-files=no')) {
        throw 'The contract source or compiled input inventory differs from the approved candidate.'
    }

    $receipt.lastCheck = 'validate editing, formatting, drawing, and picture ABI contracts'
    Invoke-NativeContract 'selection-formatting-and-table' 'bindings/Native/tests/native_commands_contract.py' -LibraryOption
    Invoke-NativeContract 'table-cell-blocks' 'bindings/Native/tests/native_table_cell_selection_contract.py' -LibraryOption
    Invoke-NativeContract 'typing-character-formatting' 'bindings/Native/tests/native_typing_format_contract.py' -LibraryOption
    Invoke-NativeContract 'native-ime-edit' 'bindings/Native/tests/native_ime_edit_contract.py' -LibraryOption
    Invoke-NativeContract 'table-cell-keys' 'bindings/Native/tests/native_cell_paragraph_commands_contract.py' -LibraryOption
    Invoke-NativeContract 'replace-all' 'bindings/Native/tests/native_search_contract.py'
    Invoke-NativeContract 'live-document-markup' 'bindings/Native/tests/native_document_markup_contract.py' -LibraryOption -Markup
    Invoke-NativeContract 'header-footer' 'bindings/Native/tests/native_header_footer_contract.py' -LibraryOption
    Invoke-NativeContract 'live-document-pdf' 'bindings/Native/tests/native_worker_pdf_contract.py' -LibraryOption -NativeSkia
    Invoke-NativeContract 'worker-wait' 'bindings/Native/tests/native_worker_contract.py'
    Invoke-NativeContract 'equation-insertion' 'bindings/Native/tests/native_equation_contract.py' -LibraryOption
    Invoke-NativeContract 'shape-insertion' 'bindings/Native/tests/native_shapes_contract.py' -LibraryOption
    Invoke-NativeContract 'paragraph-styles' 'bindings/Native/tests/native_paragraph_style_contract.py' -LibraryOption
    Invoke-NativeContract 'picture-insertion-and-properties' 'bindings/Native/tests/native_picture_contract.py' -LibraryOption
    Invoke-NativeContract 'table-cell-appearance' 'bindings/Native/tests/native_cell_appearance_contract.py' -LibraryOption
    Invoke-NativeContract 'shape-text-and-properties' 'bindings/Native/tests/native_shape_text_contract.py' -LibraryOption
    Invoke-NativeContract 'picture-body-move' 'bindings/Native/tests/native_picture_move_contract.py' -LibraryOption
    Invoke-NativeContract 'character-and-paragraph-shapes' 'bindings/Native/tests/native_text_shape_contract.py' -LibraryOption
    Invoke-NativeContract 'page-border-and-fill' 'bindings/Native/tests/native_page_border_fill_contract.py' -LibraryOption
    Invoke-NativeContract 'document-history' 'bindings/Native/tests/native_document_history_contract.py' -LibraryOption

    $failed = @($receipt.contracts.Keys | Where-Object { $receipt.contracts[$_].status -cne 'passed' })
    if ($failed.Count -ne 0) { throw ('Native contracts failed: ' + ($failed -join ', ')) }
    foreach ($name in @('tableCellParagraphSelection', 'pageSetup', 'tableObjectProperties', 'insertEquation',
                        'textUnitSelection', 'characterFontColorFormatting', 'systemFontFamilies',
                        'characterDecorationFormatting', 'characterHighlightFormatting', 'insertShape',
                        'paragraphStyles', 'insertPicture', 'pictureObjectProperties', 'tableCellSelection',
                        'insertPictureInCell', 'createTableInCell', 'characterTypingFormatting', 'cellPictureObjectProperties',
                        'tableBorderHitTest', 'deleteTableAndPictureObjects', 'equationColor',
                        'tableGridEditing', 'characterFontLanguageSlots', 'characterMetricsFormatting',
                        'drawingObjectSelection', 'picturePlacement', 'pageLayoutCommands', 'headerFooterEdit',
                        'documentPdfExport', 'documentDocxExport', 'tableCellAppearance', 'shapeObjectProperties',
                        'shapeTextEditing', 'exportPictureOriginal', 'movePictureObject', 'textShapeFormatting',
                        'pageBorderFill', 'documentHistory')) {
        if ($receipt.nativeCapabilities[$name] -ne $true) {
            throw "The validated Native DLL must advertise $name."
        }
    }
    $receipt.lastCheck = 'stage the validated Native DLL'
    $null = New-Item -Path $Output -ItemType Directory
    Copy-Item -Path (Join-Path $Candidate '*') -Destination $Output -Recurse
    $receipt.status = 'passed'
}
catch {
    $receipt.status = 'failed'
    throw
}
finally {
    Pop-Location
    $receipt | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $receiptPath -Encoding utf8
}
Copy-Item -LiteralPath $receiptPath -Destination $Output -Force
if ($env:GITHUB_STEP_SUMMARY) {
    'Document history, page borders, full text and cell properties, shape text editing, original pictures and dragging passed through the exact Windows C ABI.' |
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
