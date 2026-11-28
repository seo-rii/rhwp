[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$source = (Resolve-Path -LiteralPath $Fixture).Path
$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-font-color-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$sample = '안녕 Hello 123'
$font = 'Arial'
$color = '#B00046'
$app = $null
$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Is-LiveControl($element) {
    return $element -and -not $element.Current.IsOffscreen -and $element.Current.IsEnabled -and
        -not $element.Current.BoundingRectangle.IsEmpty
}

function Click-LiveControl($process, $element) {
    if (-not (Is-LiveControl $element)) { throw 'A rendered formatting control was unavailable.' }
    Assert-RhwpForeground $process
    $box = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($box.Left + $box.Width / 2), [int]($box.Top + $box.Height / 2), $process.Id)
}

function Find-NamedFormattingControl($window, [string] $name, $kind) {
    $element = [System.Windows.Automation.AutomationElement]
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($element::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty, $kind))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Is-LiveControl $_ } | Select-Object -First 1
}

function Find-AppearanceApply($window) {
    return Find-NamedFormattingControl $window '적용' ([System.Windows.Automation.ControlType]::Button)
}

function Invoke-FormattingButton($button) {
    if (-not (Is-LiveControl $button) -or $button.Current.ProcessId -ne $app.Id) {
        throw 'The expected formatting button is unavailable.'
    }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Show-AppearanceCommands($process, $editor, [string] $id) {
    if (-not (Is-LiveControl (Find-RhwpId $editor $id))) {
        $commandBar = Find-RhwpId $editor 'DocumentCommands'
        $overflow = Find-RhwpId $commandBar 'MoreButton'
        if (Is-LiveControl $overflow) {
            Invoke-FormattingButton $overflow
            $result.usedToolbarOverflow = $true
        }
    }
    return Wait-RhwpState $process "the selected text can use $id" {
        param($w) Is-LiveControl (Find-RhwpId $w $id)
    } 12
}

function Read-HwpxXml($zip, [string] $name) {
    $reader = [IO.StreamReader]::new($zip.GetEntry($name).Open())
    try { return [xml]$reader.ReadToEnd() }
    finally { $reader.Dispose() }
}

function Read-PersistedAppearance($path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $section = Read-HwpxXml $zip 'Contents/section0.xml'
        $header = Read-HwpxXml $zip 'Contents/header.xml'
        $run = $section.SelectSingleNode("//*[local-name()='run'][*[local-name()='t' and contains(.,'Hello')]]")
        $styleId = $run.GetAttribute('charPrIDRef')
        $style = $header.SelectSingleNode("//*[local-name()='charPr' and @id='$styleId']")
        $latin = $style.SelectSingleNode("./*[local-name()='fontRef']").GetAttribute('latin')
        $face = $header.SelectSingleNode("//*[local-name()='fontface' and @lang='LATIN']/*[local-name()='font' and @id='$latin']")
        [PSCustomObject]@{
            font = $face.GetAttribute('face')
            color = $style.GetAttribute('textColor')
            body = (@($section.SelectNodes("//*[local-name()='t']") | ForEach-Object InnerText) -join '')
        }
    }
    finally { $zip.Dispose() }
}

try {
    $result.stage = 'load the real HWPX body'
    Copy-Item -LiteralPath $source -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the real body and normal viewport' {
        param($w)
        @(Read-RhwpParagraphs $w) -ccontains $sample
    }
    $state = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($state.Current.CanMaximize) {
        $state.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Milliseconds 350
    }
    Set-RhwpForeground $app
    $paragraph = Find-RhwpClass (Find-RhwpId $window 'DocumentCanvas') 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq $sample } | Select-Object -First 1
    Click-LiveControl $app $paragraph
    $null = Wait-RhwpState $app 'direct editing focus' { Test-RhwpFocus $app 'DirectEditorInput' } 10
    Send-RhwpKeys $app @(0x11, 0x41)
    $result.stage = 'select Arial from the installed Windows list'
    $window = Show-AppearanceCommands $app $window 'FormattingFont'
    Invoke-FormattingButton (Find-RhwpId $window 'FormattingFont')
    $window = Wait-RhwpState $app 'the real installed-font list and its search input' {
        param($w)
        (Is-LiveControl (Find-RhwpId $w 'FontFamilySearch')) -and (Is-LiveControl (Find-RhwpId $w 'SystemFontFamilies'))
    } 12
    $search = Find-RhwpId $window 'FontFamilySearch'
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($font)
    $listItem = [System.Windows.Automation.ControlType]::ListItem
    $window = Wait-RhwpState $app 'the filtered Windows font list contains Arial' {
        param($w)
        Find-NamedFormattingControl (Find-RhwpId $w 'SystemFontFamilies') $font $listItem
    } 12
    $family = Find-NamedFormattingControl (Find-RhwpId $window 'SystemFontFamilies') $font $listItem
    $family.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Click-LiveControl $app (Find-AppearanceApply $window)
    $window = Wait-RhwpState $app 'the installed font was committed and closed its chooser' {
        param($w)
        $app.MainWindowTitle.Contains(' * ') -and -not (Is-LiveControl (Find-RhwpId $w 'FontFamilySearch'))
    } 12
    $result.fontWasCommitted = $true

    $result.stage = 'apply the exact visible hexadecimal character color'
    $paragraph = Find-RhwpClass (Find-RhwpId $window 'DocumentCanvas') 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq $sample } | Select-Object -First 1
    Click-LiveControl $app $paragraph
    $null = Wait-RhwpState $app 'direct editing focus after the font change' { Test-RhwpFocus $app 'DirectEditorInput' } 10
    Send-RhwpKeys $app @(0x11, 0x41)
    $window = Show-AppearanceCommands $app $window 'FormattingTextColor'
    Invoke-FormattingButton (Find-RhwpId $window 'FormattingTextColor')
    $window = Wait-RhwpState $app 'the native color dialog is visible' {
        param($w)
        (Find-AppearanceApply $w) -and (-not (Is-LiveControl (Find-RhwpId $w 'FontFamilySearch')))
    } 12
    $hex = Find-RhwpId $window 'HexTextBox'
    if (-not (Is-LiveControl $hex)) {
        $more = Find-RhwpId $window 'MoreButton'
        if (Is-LiveControl $more) { Invoke-FormattingButton $more }
        $window = Wait-RhwpState $app 'the hex color editor is visible' { param($w) Is-LiveControl (Find-RhwpId $w 'HexTextBox') } 8
        $hex = Find-RhwpId $window 'HexTextBox'
    }
    $hex.SetFocus()
    $hex.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($color)
    Send-RhwpKeys $app @(0x09)
    Start-Sleep -Milliseconds 150
    Click-LiveControl $app (Find-AppearanceApply $window)
    $window = Wait-RhwpState $app 'color dialog has closed and document can save' {
        param($w)
        -not (Find-AppearanceApply $w) -and (Is-LiveControl (Find-RhwpId $w 'SaveDocument'))
    } 12
    $result.stage = 'verify the saved HWPX run, font record, and color'
    Click-LiveControl $app (Find-RhwpId $window 'SaveDocument')
    $null = Wait-RhwpState $app 'the chosen appearance is saved to the original scratch HWPX' {
        -not $app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $sourceHash
    } 15
    $result.persisted = Read-PersistedAppearance $copy
    if ($result.persisted.font -ine $font -or $result.persisted.color -ine $color -or $result.persisted.body -cne $sample) {
        throw 'The body text, installed font, or hexadecimal color did not persist.'
    }
    $result.originalFixtureUnchanged = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -eq $sourceHash
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $editor = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $result.controls = @($editor.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
                -not $_.Current.IsOffscreen -and $_.Current.ClassName -notlike 'Document*'
            } | Select-Object -Last 80 | ForEach-Object {
                [ordered]@{ id = $_.Current.AutomationId; name = $_.Current.Name; class = $_.Current.ClassName }
            })
        }
        catch { $result.diagnosticError = $_.Exception.Message }
    }
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $result
    }
}
