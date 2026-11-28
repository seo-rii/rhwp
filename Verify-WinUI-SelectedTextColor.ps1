[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $VerifyAutomaticFontSize,
    [switch] $VerifyFontSizeCommandContinuity
)

$ErrorActionPreference = 'Stop'
$verifySize = $VerifyAutomaticFontSize -or $VerifyFontSizeCommandContinuity
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
if ($verifySize) {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpFormattingWindow
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
'@
}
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

function Click-LiveControl($process, $element, [switch] $Right) {
    if (-not (Is-LiveControl $element)) { throw 'A rendered formatting control was unavailable.' }
    Assert-RhwpForeground $process
    $box = $element.Current.BoundingRectangle
    $x = [int]($box.Left + $box.Width / 2)
    $y = [int]($box.Top + $box.Height / 2)
    if ($Right) { [RhwpAcceptanceInput]::RightClick($x, $y, $process.Id) }
    else { [RhwpAcceptanceInput]::Click($x, $y, $process.Id) }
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

function Invoke-FormattingSave($process) {
    $editor = Wait-RhwpState $process 'the Save command is available after the edit settles' {
        param($w)
        Is-LiveControl (Find-RhwpId $w 'SaveDocument')
    } 12
    Invoke-FormattingButton (Find-RhwpId $editor 'SaveDocument')
}

function Save-FormattingEdit($process, [string] $previousHash, [string] $description) {
    Invoke-FormattingSave $process
    return Wait-RhwpState $process $description {
        -not $process.MainWindowTitle.Contains(' * ') -and
        (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $previousHash
    } 15
}

function Find-SampleParagraph($editor) {
    Find-RhwpClass (Find-RhwpId $editor 'DocumentCanvas') 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq $sample } | Select-Object -First 1
}

function Assert-PersistedSize($appearance, [int] $size, [string] $text) {
    $matching = @($appearance.runs | Where-Object { $_.sizeHwpUnits -eq $size })
    if ($matching.Count -ne 1 -or $matching[0].text -cne $text) {
        throw "The saved HWPX did not apply size $size only to '$text'."
    }
}

function Confirm-SelectedText($process, [string] $expected) {
    Set-Clipboard -Value ([Guid]::NewGuid().ToString())
    Send-RhwpKeys $process @(0x11, 0x43)
    $null = Wait-RhwpState $process "the editor copy contains the exact selection '$expected'" {
        (Get-Clipboard -Raw) -ceq $expected
    } 8
}

function Read-HwpxXml($zip, [string] $name) {
    $reader = [IO.StreamReader]::new($zip.GetEntry($name).Open())
    try {
        $document = [System.Xml.XmlDocument]::new()
        $document.PreserveWhitespace = $true
        $document.LoadXml($reader.ReadToEnd())
        return $document
    }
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
        $coloredRuns = @($section.SelectNodes("//*[local-name()='run'][*[local-name()='t']]") | ForEach-Object {
            $paragraphRun = $_
            $id = $paragraphRun.GetAttribute('charPrIDRef')
            $properties = $header.SelectSingleNode("//*[local-name()='charPr' and @id='$id']")
            [PSCustomObject]@{
                text = (@($paragraphRun.SelectNodes("./*[local-name()='t']") | ForEach-Object InnerText) -join '')
                color = $properties.GetAttribute('textColor')
                sizeHwpUnits = [int]$properties.GetAttribute('height')
            }
        })
        [PSCustomObject]@{
            font = $face.GetAttribute('face')
            runs = $coloredRuns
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
    if ($verifySize) {
        # Keep the formatting controls and the page available for the same pointer gesture.
        # SWP_NOSENDCHANGING lets the right edge extend past a narrow desktop.
        $state.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
        $screen = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
        if (-not [RhwpFormattingWindow]::SetWindowPos($app.MainWindowHandle, [IntPtr]::Zero,
                $screen.Left, $screen.Top, [Math]::Max($screen.Width, 1440), $screen.Height, 0x0414)) {
            throw [System.ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
        }
        $window = Wait-RhwpState $app 'the paragraph is visible in the resized editor' {
            param($w) Is-LiveControl (Find-SampleParagraph $w)
        } 12
        $result.editorWidth = $window.Current.BoundingRectangle.Width
    }
    elseif ($state.Current.CanMaximize) {
        $state.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Milliseconds 350
    }
    Set-RhwpForeground $app
    Click-LiveControl $app (Find-SampleParagraph $window)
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
    Invoke-FormattingSave $app
    $window = Wait-RhwpState $app 'the font-only edit is saved' { -not $app.MainWindowTitle.Contains(' * ') } 15
    $fontHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash

    $result.stage = 'apply the exact hexadecimal color to Hello only'
    Click-LiveControl $app (Find-SampleParagraph $window)
    $null = Wait-RhwpState $app 'direct editing focus after the font change' { Test-RhwpFocus $app 'DirectEditorInput' } 10
    Send-RhwpKeys $app @(0x23) # End.
    1..4 | ForEach-Object { Send-RhwpKeys $app @(0x25) }
    1..5 | ForEach-Object { Send-RhwpKeys $app @(0x10, 0x25) } # Select Hello.
    $window = Show-AppearanceCommands $app $window 'FormattingTextColor'
    Invoke-FormattingButton (Find-RhwpId $window 'FormattingTextColor')
    $result.openedFromToolbarAutomation = $true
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
    $window = Wait-RhwpState $app 'the entered color enables Apply without losing hex input focus' {
        param($w)
        (Test-RhwpFocus $app 'HexTextBox') -and (Find-AppearanceApply $w)
    } 8
    Click-LiveControl $app (Find-AppearanceApply $window)
    $window = Wait-RhwpState $app 'Apply from the focused hex input commits the selected text color' {
        param($w)
        -not (Find-AppearanceApply $w) -and $app.MainWindowTitle.Contains(' * ') -and
        (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    $result.appliedWithHexFocused = $true
    $previousSavedHash = $fontHash
    if ($verifySize) {
        $result.stage = 'verify selected color in the HWPX before testing size'
        $window = Save-FormattingEdit $app $fontHash 'the selected color has been saved before testing size'
        $result.persistedColor = Read-PersistedAppearance $copy
        $onlySelectedText = @($result.persistedColor.runs | Where-Object { $_.color -ieq $color })
        if ($result.persistedColor.font -ine $font -or $result.persistedColor.body -cne $sample -or
            $onlySelectedText.Count -ne 1 -or $onlySelectedText[0].text -cne 'Hello') {
            throw 'The saved color before font size testing did not match the original selection.'
        }
        $previousSavedHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash
        $result.stage = 'commit and save font size with Enter'
        if (Find-RhwpId $window 'ApplyFontSize') { throw 'The former font size Apply button is still present.' }
        $window = Show-AppearanceCommands $app $window 'FormattingFontSize'
        $size = Find-RhwpId $window 'FormattingFontSize'
        $size.SetFocus()
        $window = Wait-RhwpState $app 'the toolbar font size has input focus' {
            Test-RhwpFocus $app 'FormattingFontSize'
        } 8
        (Find-RhwpId $window 'FormattingFontSize').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('16')
        Send-RhwpKeys $app @(0x0D)
        $window = Wait-RhwpState $app 'Enter commits a font-size edit' {
            $app.MainWindowTitle.Contains(' * ')
        } 12
        $result.enterReturnedEditorFocus = (Test-RhwpFocus $app 'DirectEditorInput')
        $window = Save-FormattingEdit $app $previousSavedHash 'the font size entered with Enter is saved'
        $result.persistedAfterEnter = Read-PersistedAppearance $copy
        Assert-PersistedSize $result.persistedAfterEnter 1600 'Hello'
        $result.enterCommitted = $true
        $previousSavedHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash

        $result.stage = 'commit and save font size with click-away'
        Click-LiveControl $app (Find-SampleParagraph $window)
        $null = Wait-RhwpState $app 'the paragraph accepts keyboard input after saving' {
            Test-RhwpFocus $app 'DirectEditorInput'
        } 8
        Send-RhwpKeys $app @(0x23)
        1..3 | ForEach-Object { Send-RhwpKeys $app @(0x10, 0x25) } # Select 123 only.
        $window = Show-AppearanceCommands $app $window 'FormattingFontSize'
        $size = Find-RhwpId $window 'FormattingFontSize'
        $size.SetFocus()
        $window = Wait-RhwpState $app 'the toolbar font size receives focus again' {
            Test-RhwpFocus $app 'FormattingFontSize'
        } 8
        (Find-RhwpId $window 'FormattingFontSize').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('19')
        Click-LiveControl $app (Find-SampleParagraph $window)
        $window = Wait-RhwpState $app 'click-away left font-size focus and committed a document edit' {
            -not (Test-RhwpFocus $app 'FormattingFontSize') -and
            $app.MainWindowTitle.Contains(' * ')
        } 15
        $window = Save-FormattingEdit $app $previousSavedHash 'the font size entered before clicking away is saved'
        $result.persistedAfterClickAway = Read-PersistedAppearance $copy
        Assert-PersistedSize $result.persistedAfterClickAway 1900 '123'
        $result.focusLossCommitted = $true
        $previousSavedHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash
    }
    if ($VerifyFontSizeCommandContinuity) {
        $result.stage = 'apply a pending font size before opening the right-click menu'
        Click-LiveControl $app (Find-SampleParagraph $window)
        $null = Wait-RhwpState $app 'the paragraph accepts keyboard input before the context command' {
            Test-RhwpFocus $app 'DirectEditorInput'
        } 8
        Send-RhwpKeys $app @(0x24) # Home
        1..2 | ForEach-Object { Send-RhwpKeys $app @(0x10, 0x27) } # Select 안녕.
        Confirm-SelectedText $app '안녕'
        $window = Show-AppearanceCommands $app $window 'FormattingFontSize'
        $size = Find-RhwpId $window 'FormattingFontSize'
        $result.contextFontSizeWindow = $size.Current.BoundingRectangle.ToString()
        $size.SetFocus()
        $window = Wait-RhwpState $app 'font-size input owns focus before right-click' {
            Test-RhwpFocus $app 'FormattingFontSize'
        } 5
        (Find-RhwpId $window 'FormattingFontSize').GetCurrentPattern(
            [System.Windows.Automation.ValuePattern]::Pattern).SetValue('21')
        Click-LiveControl $app (Find-SampleParagraph $window) -Right
        $window = Wait-RhwpState $app 'context menu opens on the updated document revision' {
            param($w)
            Is-LiveControl (Find-RhwpId $w 'ContextFind')
        } 12
        $result.contextCommandFoundEditedDocument = $app.MainWindowTitle.Contains(' * ')
        Invoke-FormattingButton (Find-RhwpId $window 'ContextFind')
        $null = Wait-RhwpState $app 'the context Find command opens the search panel' {
            Test-RhwpFocus $app 'SearchQuery'
        } 12
        Send-RhwpKeys $app @(0x1B)
        $window = Wait-RhwpState $app 'closing Find restores editor focus' {
            Test-RhwpFocus $app 'DirectEditorInput'
        } 12
        $result.contextCommandAfterFontSize = $true
        $window = Save-FormattingEdit $app $previousSavedHash 'the font size entered before the right-click is saved'
        $result.persistedAfterContextCommand = Read-PersistedAppearance $copy
        Assert-PersistedSize $result.persistedAfterContextCommand 2100 '안녕'
        $previousSavedHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash

        $result.stage = 'open the New command after a pending toolbar font size'
        Click-LiveControl $app (Find-SampleParagraph $window)
        $null = Wait-RhwpState $app 'the paragraph accepts keyboard input before New' {
            Test-RhwpFocus $app 'DirectEditorInput'
        } 8
        Send-RhwpKeys $app @(0x23) # End
        1..4 | ForEach-Object { Send-RhwpKeys $app @(0x25) }
        1..5 | ForEach-Object { Send-RhwpKeys $app @(0x10, 0x25) } # Select Hello.
        Confirm-SelectedText $app 'Hello'
        $window = Show-AppearanceCommands $app $window 'FormattingFontSize'
        $size = Find-RhwpId $window 'FormattingFontSize'
        $size.SetFocus()
        $window = Wait-RhwpState $app 'font-size input owns focus before New' {
            Test-RhwpFocus $app 'FormattingFontSize'
        } 5
        (Find-RhwpId $window 'FormattingFontSize').GetCurrentPattern(
            [System.Windows.Automation.ValuePattern]::Pattern).SetValue('23')
        Click-LiveControl $app (Find-RhwpId $window 'NewDocument')
        $buttonClass = [System.Windows.Automation.ControlType]::Button
        $window = Wait-RhwpState $app 'New opens the unsaved-changes dialog after the font size change' {
            param($w)
            Find-NamedFormattingControl $w '저장 안함' $buttonClass
        } 12
        Click-LiveControl $app (Find-NamedFormattingControl $window '취소' $buttonClass)
        $window = Wait-RhwpState $app 'canceling New keeps the active document available' {
            param($w)
            -not (Find-NamedFormattingControl $w '저장 안함' $buttonClass) -and
            (Is-LiveControl (Find-RhwpId $w 'SaveDocument'))
        } 12
        $result.newCommandAfterFontSize = $true
    }
    $result.stage = 'verify the saved HWPX run, font record, and color'
    if (-not $VerifyAutomaticFontSize -or $VerifyFontSizeCommandContinuity) {
        $null = Save-FormattingEdit $app $previousSavedHash 'the chosen appearance is saved to the original scratch HWPX'
    }
    $result.persisted = Read-PersistedAppearance $copy
    if ($result.persisted.font -ine $font -or $result.persisted.color -ine $color -or $result.persisted.body -cne $sample) {
        throw 'The body text, installed font, or hexadecimal color did not persist.'
    }
    $colored = @($result.persisted.runs | Where-Object { $_.color -ieq $color })
    if ($colored.Count -ne 1 -or $colored[0].text -cne 'Hello') {
        throw 'The applied color changed text outside the original selection.'
    }
    if ($verifySize) {
        $helloSize = if ($VerifyFontSizeCommandContinuity) { 2300 } else { 1600 }
        Assert-PersistedSize $result.persisted $helloSize 'Hello'
        Assert-PersistedSize $result.persisted 1900 '123'
    }
    if ($VerifyFontSizeCommandContinuity) {
        Assert-PersistedSize $result.persisted 2100 '안녕'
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
