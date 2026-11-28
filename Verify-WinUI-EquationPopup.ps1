[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $RequireColor,
    [switch] $RequireUnscrolledPreview,
    [switch] $VerifyPointerInsert,
    [switch] $VerifyKeyboardInsert
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Drawing
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$fixturePath = (Resolve-Path -LiteralPath $Fixture).Path
$fixtureHash = (Get-FileHash -LiteralPath $fixturePath -Algorithm SHA256).Hash
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-equation-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$originalText = '안녕 Hello 123'
$expression = '{a+b} over {c}'
$result = [ordered]@{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = $fixtureHash.ToLowerInvariant()
    requireColor = $RequireColor.IsPresent
    requireUnscrolledPreview = $RequireUnscrolledPreview.IsPresent
}

function Is-Visible($control) {
    return $control -and -not $control.Current.IsOffscreen -and -not $control.Current.BoundingRectangle.IsEmpty
}

function Click-EquationControl($process, $control) {
    if (-not (Is-Visible $control) -or -not $control.Current.IsEnabled) { throw 'The selected Equation UI control is unavailable.' }
    $bounds = $control.Current.BoundingRectangle
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $process.Id)
}

function Find-EquationButton($window, [string] $name) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Is-Visible $_ } | Select-Object -First 1
}

function Open-EquationDialog($process, $window) {
    Click-EquationControl $process (Find-RhwpId $window 'InsertMenu')
    $window = Wait-RhwpState $process 'the body-caret Equation command is enabled' {
        param($w)
        $item = Find-RhwpId $w 'InsertEquation'
        (Is-Visible $item) -and $item.Current.IsEnabled
    } 10
    (Find-RhwpId $window 'InsertEquation').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-RhwpState $process 'the native equation editor is visible' {
        param($w)
        (Is-Visible (Find-RhwpId $w 'EquationScript')) -and (Find-EquationButton $w '삽입')
    } 10
}


function Read-EquationScript($window) {
    $field = Find-RhwpId $window 'EquationScript'
    $value = $null
    if ($field -and $field.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
        return $value.Current.Value
    }
}

function Set-EquationText($window, [string] $id, [string] $value) {
    (Find-RhwpId $window $id).GetCurrentPattern(
        [System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}

function Read-PreviewLayout($window) {
    $image = Find-RhwpId $window 'EquationPreviewImage'
    $status = Find-RhwpId $window 'EquationPreviewStatus'
    $imageBounds = if ($image) { $image.Current.BoundingRectangle.ToString() }
    $statusName = if ($status) { [string]$status.Current.Name }
    [ordered]@{
        imagePresent = [bool]$image
        imageVisible = [bool](Is-Visible $image)
        imageBounds = $imageBounds
        status = $statusName
        statusVisible = [bool](Is-Visible $status)
    }
}

function Move-EquationScroll($window, [double] $position) {
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    $element = Find-RhwpId $window 'EquationScript'
    $pattern = [System.Windows.Automation.ScrollPattern]::Pattern
    while ($element) {
        $scroll = $null
        if ($element.TryGetCurrentPattern($pattern, [ref]$scroll) -and $scroll.Current.VerticallyScrollable) {
            $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $position)
            return $true
        }
        $element = $walker.GetParent($element)
    }
    return $false
}

function Save-EquationPreview($app, $window, [string] $file, [string] $expectedColor) {
    Assert-RhwpForeground $app
    $image = Find-RhwpId $window 'EquationPreviewImage'
    if (-not (Is-Visible $image)) { throw 'No visible equation preview image to capture.' }
    $rect = $image.Current.BoundingRectangle
    $width = [int][Math]::Floor($rect.Width)
    $height = [int][Math]::Floor($rect.Height)
    if ($width -lt 4 -or $height -lt 4 -or $width -gt 1000 -or $height -gt 500) {
        throw "Unexpected equation preview bounds [$rect]."
    }
    $bitmap = [System.Drawing.Bitmap]::new($width, $height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen([int]$rect.Left, [int]$rect.Top, 0, 0, $bitmap.Size)
        }
        finally { $graphics.Dispose() }
        $expected = [System.Drawing.ColorTranslator]::FromHtml($expectedColor)
        $matchingInk = 0
        for ($y = 0; $y -lt $height; $y++) {
            for ($x = 0; $x -lt $width; $x++) {
                $pixel = $bitmap.GetPixel($x, $y)
                if ([Math]::Abs($pixel.R - $expected.R) -le 16 -and
                    [Math]::Abs($pixel.G - $expected.G) -le 16 -and
                    [Math]::Abs($pixel.B - $expected.B) -le 16) {
                    $matchingInk += 1
                }
            }
        }
        if ($matchingInk -lt 3) { return $null }
        $nil = New-Item -ItemType Directory -Path (Split-Path -Parent $file) -Force
        $bitmap.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
        [ordered]@{ width = $width; height = $height; matchingInk = $matchingInk; image = $file }
    }
    finally { $bitmap.Dispose() }
}

function Read-EquationSection($path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('Contents/section0.xml').Open())
        try { [xml]$reader.ReadToEnd() }
        finally { $reader.Dispose() }
    }
    finally { $zip.Dispose() }
}

function Read-PersistedEquation($path) {
    $section = Read-EquationSection $path
    $equations = @($section.SelectNodes("//*[local-name()='equation']"))
    if ($equations.Count -ne 1) { throw 'The saved HWPX did not contain exactly one equation object.' }
    $object = $equations[0]
    [PSCustomObject]@{
        script = $object.SelectSingleNode("./*[local-name()='script']").InnerText
        fontSizeHwpUnits = [int]$object.GetAttribute('baseUnit')
        color = $object.GetAttribute('textColor').ToUpperInvariant()
        bodyText = @($section.SelectNodes("/*/*[local-name()='p']/*[local-name()='run']/*[local-name()='t']") |
            ForEach-Object InnerText)
    }
}

try {
    Copy-Item -LiteralPath $fixturePath -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the editable HWPX paragraph and Insert menu' {
        param($w)
        (Is-Visible (Find-RhwpId $w 'InsertMenu')) -and @(Read-RhwpParagraphs $w) -ccontains $originalText
    } 30
    Set-RhwpForeground $app
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $paragraph = Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object { $_.Current.Name -ceq $originalText } |
        Select-Object -First 1
    Click-EquationControl $app $paragraph
    $window = Wait-RhwpState $app 'the normal Native body caret' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x23) # End selects an insertion point after the original paragraph text.
    $window = Open-EquationDialog $app $window
    $result.stage = 'symbol search and first live preview'
    Set-EquationText $window 'EquationSymbolSearch' 'U+03B1'
    $window = Wait-RhwpState $app 'the Unicode search finds alpha' {
        param($w)
        Find-EquationButton $w 'α  alpha'
    } 10
    Click-EquationControl $app (Find-EquationButton $window 'α  alpha')
    $window = Wait-RhwpState $app 'inserting a search result updates the script and focus' {
        param($w)
        (Read-EquationScript $w) -ceq 'alpha' -and
        (Test-RhwpFocus $app 'EquationScript')
    } 10
    $window = Wait-RhwpState $app 'inserting a search result renders the alpha preview' {
        param($w)
        $image = Find-RhwpId $w 'EquationPreviewImage'
        $image -and (-not $RequireUnscrolledPreview -or (Is-Visible $image))
    } 15
    $result.alphaPreviewBeforeScrolling = Read-PreviewLayout $window
    if (-not $result.alphaPreviewBeforeScrolling.imageVisible) {
        $result.scrolledToAlphaPreview = Move-EquationScroll $window 100
        $window = Wait-RhwpState $app 'the rendered alpha preview is visible after scrolling' {
            param($w)
            Is-Visible (Find-RhwpId $w 'EquationPreviewImage')
        } 10
        $null = Move-EquationScroll $window 0
    }
    $result.searchAndPreview = $true

    Set-EquationText $window 'EquationScript' ''
    $result.stage = 'fraction template and placeholder'
    $window = Wait-RhwpState $app 'the fraction template is visible' {
        param($w)
        Find-EquationButton $w '분수  over'
    } 8
    Click-EquationControl $app (Find-EquationButton $window '분수  over')
    $window = Wait-RhwpState $app 'fraction template is inserted at the cursor' {
        param($w)
        (Read-EquationScript $w) -ceq '{} over {}' -and (Test-RhwpFocus $app 'EquationScript')
    } 10
    Send-RhwpDigits $app '12'
    $window = Wait-RhwpState $app 'fraction template focuses the first placeholder' {
        param($w)
        (Read-EquationScript $w) -ceq '{12} over {}'
    } 10
    $result.templatePlaceholder = $true

    $result.stage = 'script completion'
    Set-EquationText $window 'EquationScript' 'sq'
    (Find-RhwpId $window 'EquationScript').SetFocus()
    $window = Wait-RhwpState $app 'the equation script contains the autocomplete prefix and has focus' {
        param($w)
        (Read-EquationScript $w) -ceq 'sq' -and (Test-RhwpFocus $app 'EquationScript')
    } 5
    Send-RhwpKeys $app @(0x23) # End places the real text cursor after the prefix.
    Start-Sleep -Milliseconds 450
    $result.suggestionListExposed = [bool](Is-Visible (Find-RhwpId $window 'EquationSuggestions'))
    Send-RhwpKeys $app @(0x09) # Tab must replace the prefix and retain input focus.
    $window = Wait-RhwpState $app 'Tab completes the square root command' {
        param($w)
        (Read-EquationScript $w) -ceq 'sqrt {}' -and (Test-RhwpFocus $app 'EquationScript')
    } 10
    $result.keyboardAutocomplete = $true
    Click-EquationControl $app (Find-EquationButton $window '취소')
    $window = Wait-RhwpState $app 'cancel leaves the editable file clean' {
        param($w)
        -not (Find-EquationButton $w '취소') -and -not $app.MainWindowTitle.Contains(' * ')
    } 10
    $result.cancelWasClean = $true

    $window = Open-EquationDialog $app $window
    $result.stage = 'raster ink and persisted equation'
    Set-EquationText $window 'EquationScript' $expression
    (Find-RhwpId $window 'EquationFontSize').GetCurrentPattern(
        [System.Windows.Automation.RangeValuePattern]::Pattern).SetValue(18)
    $expectedColor = '#000000'
    if ($RequireColor) {
        $result.stage = 'select and dismiss the formula color picker'
        $window = Wait-RhwpState $app 'the formula color button is visible' {
            param($w)
            $button = Find-RhwpId $w 'EquationColorButton'
            (Is-Visible $button) -and $button.Current.IsEnabled
        } 10
        Click-EquationControl $app (Find-RhwpId $window 'EquationColorButton')
        $window = Wait-RhwpState $app 'the formula color picker and its RGB input' {
            param($w)
            Is-Visible (Find-RhwpId $w 'HexTextBox')
        } 10
        $field = Find-RhwpId $window 'HexTextBox'
        $field.SetFocus()
        $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('#123456')
        $window = Wait-RhwpState $app 'the formula color swatch is updated' {
            param($w)
            (Find-RhwpId $w 'EquationColorButton').Current.Name.EndsWith('#123456')
        } 10
        $result.selectedColor = '#123456'
        Send-RhwpKeys $app @(0x1B) # Dismiss the flyout above the dialog before capturing the preview.
        $window = Wait-RhwpState $app 'the color flyout is closed and the equation dialog remains open' {
            param($w)
            (Is-Visible (Find-RhwpId $w 'EquationColorButton')) -and
            (-not (Is-Visible (Find-RhwpId $w 'HexTextBox')))
        } 10
        $expectedColor = '#123456'
    }
    $result.stage = 'capture the equation preview ink'
    $window = Wait-RhwpState $app 'the configured fraction is rendered before inserting' {
        param($w)
        [bool](Find-RhwpId $w 'EquationPreviewImage')
    } 15
    $result.fractionPreviewBeforeScrolling = Read-PreviewLayout $window
    if (-not $RequireUnscrolledPreview) {
        $result.scrolledToFractionPreview = Move-EquationScroll $window 100
    }
    $previewPath = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Evidence), 'preview.png')
    $window = Wait-RhwpState $app "the equation preview shows $expectedColor ink" {
        param($w)
        if (Is-Visible (Find-RhwpId $w 'EquationPreviewImage')) {
            $result.preview = Save-EquationPreview $app $w $previewPath $expectedColor
        }
        [bool]$result.preview
    } 8
    $result.stage = 'insert the configured equation'
    if ($VerifyKeyboardInsert) {
        (Find-RhwpId $window 'EquationScript').SetFocus()
        $null = Wait-RhwpState $app 'the equation script has focus before confirming by keyboard' {
            Test-RhwpFocus $app 'EquationScript'
        } 8
        Send-RhwpKeys $app @(0x11, 0x0D) # Ctrl+Enter accepts the same equation.
        $result.confirmation = 'Ctrl+Enter'
    }
    else {
        $window = Wait-RhwpState $app 'the visible primary insert button is enabled' {
            param($w)
            $button = Find-EquationButton $w '삽입'
            (Is-Visible $button) -and $button.Current.IsEnabled
        } 8
        $button = Find-EquationButton $window '삽입'
        if ($VerifyPointerInsert) {
            Click-EquationControl $app $button
            $result.confirmation = 'pointer'
        }
        else {
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            $result.confirmation = 'button automation'
        }
    }
    $window = Wait-RhwpState $app 'inserting the native equation commits and restores editing focus' {
        $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    $result.insertedFromPopup = $true
    $result.stage = 'store the document after undoing the equation'
    Send-RhwpKeys $app @(0x11, 0x5A) # Ctrl+Z reverts the single equation insertion.
    $window = Wait-RhwpState $app 'one Undo enables Redo' {
        param($w)
        $redo = Find-RhwpId $w 'RedoButton'
        $redo -and $redo.Current.IsEnabled -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    Send-RhwpKeys $app @(0x11, 0x53) # Ctrl+S verifies that Undo removed the equation from the actual file.
    $window = Wait-RhwpState $app 'the document after Undo is saved' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        -not $app.MainWindowTitle.Contains(' * ') -and $status -and
        $status.Current.Name.StartsWith('저장했습니다.') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 15
    $undone = Read-EquationSection $copy
    $undoneText = (@($undone.SelectNodes("//*[local-name()='t']") | ForEach-Object InnerText) -join '')
    if ($undone.SelectSingleNode("//*[local-name()='equation']") -or $undoneText -cne $originalText) {
        throw 'One Undo did not remove the equation and retain the original body.'
    }
    $result.undoRemovedEquation = $true
    $undoneHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash
    $result.stage = 'redo and store the inserted equation and trailing text'
    Send-RhwpKeys $app @(0x11, 0x10, 0x5A)
    $window = Wait-RhwpState $app 'Redo restores the equation and the body caret' {
        $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    Send-RhwpDigits $app '9182'
    $window = Wait-RhwpState $app 'immediate typing after the inserted equation keeps the prior body text' {
        param($w)
        $text = @(Read-RhwpParagraphs $w)
        $text -ccontains $originalText -and $text -ccontains '9182'
    } 12
    $result.undoRedoAndTyping = $true
    Send-RhwpKeys $app @(0x11, 0x53) # Ctrl+S
    $null = Wait-RhwpState $app 'the equation and trailing text were saved to the scratch HWPX' {
        -not $app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $undoneHash
    } 15
    $result.persisted = Read-PersistedEquation $copy
    if ($result.persisted.script -cne $expression -or $result.persisted.fontSizeHwpUnits -ne 1800 -or
        $result.persisted.color -cne $expectedColor -or
        $result.persisted.bodyText -cnotcontains $originalText -or $result.persisted.bodyText -cnotcontains '9182') {
        throw 'The saved equation script, size, and surrounding document content do not match the edited file.'
    }
    $savedDocument = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Evidence), 'saved.hwpx')
    Copy-Item -LiteralPath $copy -Destination $savedDocument
    $result.savedDocumentSha256 = (Get-FileHash -LiteralPath $savedDocument -Algorithm SHA256).Hash.ToLowerInvariant()
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
        try {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
            $script = Find-RhwpId $window 'EquationScript'
            $scriptText = $null
            $focusedId = $null
            if ($script) { $scriptText = Read-EquationScript $window }
            if ($focused) { $focusedId = $focused.Current.AutomationId }
            $result.activeDialog = [ordered] @{
                script = $scriptText
                scriptFocused = (Test-RhwpFocus $app 'EquationScript')
                focusedId = $focusedId
                suggestionsVisible = [bool](Is-Visible (Find-RhwpId $window 'EquationSuggestions'))
                preview = (Read-PreviewLayout $window)
            }
        }
        catch { $result.dialogDiagnosticError = $_.Exception.Message }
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
