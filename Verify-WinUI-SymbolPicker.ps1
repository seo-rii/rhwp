[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Read-XmlPart($archive, [string] $path) {
    $entry = $archive.GetEntry($path)
    if (-not $entry) { throw "HWPX part is missing: $path" }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml] $xml = $reader.ReadToEnd(); return ,$xml }
    finally { $reader.Dispose() }
}

function Open-SymbolPicker {
    Send-RhwpKeys $app @(0x12, 0x79) # Alt+F10
    return Wait-RhwpState $app 'the focused native symbol search' {
        param($w)
        $search = Find-RhwpId $w 'SymbolSearch'
        $search -and -not $search.Current.IsOffscreen -and (Test-RhwpFocus $app 'SymbolSearch')
    } 12
}

function Set-SymbolQuery($window, [string] $query) {
    (Find-RhwpId $window 'SymbolSearch').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($query)
}

function Insert-QueriedSymbol($window, [string] $query, [string] $glyphId, [string] $expected) {
    Set-SymbolQuery $window $query
    $window = Wait-RhwpState $app "selectable symbol $glyphId" {
        param($w)
        $item = Find-RhwpId $w $glyphId
        $item -and -not $item.Current.IsOffscreen
    } 10
    $item = Find-RhwpId $window $glyphId
    $proof.selectionNames.Add($item.Current.Name)
    Send-RhwpKeys $app @(0x0D)
    $null = Wait-RhwpState $app 'selected symbol inserted and editing focus restored' {
        param($w)
        (Test-RhwpFocus $app 'DirectEditorInput') -and @(Read-RhwpParagraphs $w) -ccontains $expected
    } 15
}

$proof = [ordered] @{ status = 'failed'; source = $env:RHWP_APP_SOURCE; selectionNames = [Collections.Generic.List[string]]::new() }
$app = $null
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-symbols-' + [guid]::NewGuid().ToString('N') + '.hwpx')
try {
    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $proof.sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    Copy-Item -LiteralPath (Resolve-Path -LiteralPath $Fixture).Path -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the supplied one-paragraph text fixture' {
        param($w) @(Read-RhwpParagraphs $w) -ccontains '안녕 Hello 123'
    } 45
    Set-RhwpForeground $app
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $paragraph = Find-RhwpClass $canvas 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq '안녕 Hello 123' -and -not $_.Current.IsOffscreen } |
        Select-Object -First 1
    if (-not $paragraph) { throw 'The known fixture paragraph is not visible.' }
    $r = $paragraph.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int] ($r.Left + $r.Width / 2), [int] ($r.Top + $r.Height / 2), $app.Id)
    $null = Wait-RhwpState $app 'native document edit focus' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x11, 0x41)

    $window = Open-SymbolPicker
    Set-SymbolQuery $window 'U+D800'
    $window = Wait-RhwpState $app 'surrogate code unit is rejected' {
        param($w)
        $preview = Find-RhwpId $w 'SymbolPreview'
        $preview -and $preview.Current.Name -ceq '일치하는 문자가 없습니다.'
    } 8
    $proof.invalidScalarRejected = $true
    Insert-QueriedSymbol $window 'U+221E' 'Symbol221E' '∞'
    $proof.replacedSelectedParagraph = $true

    Send-RhwpKeys $app @(0x11, 0x42)
    $window = Open-SymbolPicker
    Insert-QueriedSymbol $window '※' 'Symbol203B' '∞※'
    $proof.insertedLiteralGlyph = $true
    Send-RhwpKeys $app @(0x11, 0x53)
    $null = Wait-RhwpState $app 'saved HWPX after both symbols' { -not $app.MainWindowTitle.Contains(' * ') } 15
    $archive = [IO.Compression.ZipFile]::OpenRead($copy)
    try {
        $section = Read-XmlPart $archive 'Contents/section0.xml'
        $header = Read-XmlPart $archive 'Contents/header.xml'
        $run = $section.SelectSingleNode("//*[local-name()='run'][*[local-name()='t' and text()='※']]")
        if (-not $run) { throw 'The literal symbol did not persist in its own formatted text run.' }
        $style = $run.GetAttribute('charPrIDRef')
        $bold = $header.SelectSingleNode("//*[local-name()='charPr' and @id='$style']/*[local-name()='bold']")
        if (-not $bold) { throw 'The literal symbol did not inherit the native bold typing style.' }
        $proof.persistedBoldStyle = $true
    }
    finally { $archive.Dispose() }
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    Write-RhwpEvidence $Evidence $proof
    if ($app) { $null = Stop-RhwpProbe $app }
    Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
}
