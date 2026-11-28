function Read-HwpxBodyFormat([string] $path, [string] $marker) {
    Add-Type -AssemblyName 'System.IO.Compression.FileSystem'
    $zip = [System.IO.Compression.ZipFile]::OpenRead($path)
    try {
        $headerReader = [IO.StreamReader]::new($zip.GetEntry('Contents/header.xml').Open())
        try { [xml]$header = $headerReader.ReadToEnd() }
        finally { $headerReader.Dispose() }
        foreach ($entry in ($zip.Entries | Where-Object FullName -match '^Contents/section\d+\.xml$')) {
            $reader = [IO.StreamReader]::new($entry.Open())
            try { [xml]$section = $reader.ReadToEnd() }
            finally { $reader.Dispose() }
            foreach ($paragraph in $section.SelectNodes("/*/*[local-name()='p']")) {
                $runs = @($paragraph.SelectNodes("./*[local-name()='run']") | ForEach-Object {
                    [PSCustomObject]@{
                        Id = $_.GetAttribute('charPrIDRef')
                        Text = ($_.SelectNodes("./*[local-name()='t']") | ForEach-Object InnerText) -join ''
                    }
                })
                $paragraphText = ($runs | ForEach-Object Text) -join ''
                $start = $paragraphText.IndexOf($marker, [StringComparison]::Ordinal)
                if ($start -lt 0) { continue }
                $end = $start + $marker.Length
                $offset = 0
                $styles = @(foreach ($run in $runs) {
                    $runEnd = $offset + $run.Text.Length
                    if ($offset -lt $end -and $runEnd -gt $start -and $run.Text.Length -gt 0) {
                        $shape = $header.SelectSingleNode("//*[local-name()='charPr' and @id='$($run.Id)']")
                        [PSCustomObject]@{
                            Height = [int]$shape.GetAttribute('height')
                            Bold = [bool]$shape.SelectSingleNode("./*[local-name()='bold']")
                        }
                    }
                    $offset = $runEnd
                })
                $paragraphId = $paragraph.GetAttribute('paraPrIDRef')
                $align = $header.SelectSingleNode("//*[local-name()='paraPr' and @id='$paragraphId']/*[local-name()='align']")
                return [PSCustomObject]@{ Alignment = $align.GetAttribute('horizontal'); Styles = $styles }
            }
        }
        throw 'The formatting marker is missing from the saved HWPX body paragraphs.'
    }
    finally { $zip.Dispose() }
}

function Wait-NativeRaster($app) {
    Wait-AppState $app 'rendered document viewport' {
        param($window)
        $status = Find-AutomationId $window 'DocumentStatus'
        return $status -and [string]::IsNullOrEmpty($status.Current.Name) -and (Find-DocumentParagraphs $window)
    }
    Start-Sleep -Milliseconds 300
}

function Read-FormattingUi($app) {
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
    $snapshot = [ordered]@{ Focus = if ($focus) { $focus.Current.AutomationId } else { '' } }
    foreach ($id in @('FormattingToolbar', 'ApplyBold', 'FormattingFontSize', 'AlignCenter', 'DocumentStatus')) {
        $item = Find-AutomationId $window $id
        $snapshot[$id] = if ($item) { [ordered]@{
            Found = $true
            Enabled = $item.Current.IsEnabled
            Class = $item.Current.ClassName
            Status = if ($id -eq 'DocumentStatus') { $item.Current.Name }
        } } else { [ordered]@{ Found = $false } }
    }
    return $snapshot
}

function Wait-FormatControl($app, [string] $id, [int] $timeout = 30) {
    Wait-AppState $app "enabled formatting control $id" {
        param($window)
        $control = Find-AutomationId $window $id
        return $control -and $control.Current.IsEnabled
    } $timeout
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    Find-AutomationId $window $id
}

function Invoke-NativeBold($app) {
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $bold = Find-AutomationId $window 'ApplyBold'
    if (-not $bold) {
        $toolbar = Find-AutomationId $window 'FormattingToolbar'
        $class = [System.Windows.Automation.AutomationElement]::ClassNameProperty
        $condition = [System.Windows.Automation.PropertyCondition]::new($class, 'SplitButton')
        if ($toolbar) { $bold = $toolbar.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition) }
    }
    if (-not $bold -or -not $bold.Current.IsEnabled -or
        [RhwpSmokeKeyboard]::GetForegroundWindow() -ne $app.MainWindowHandle) {
        throw 'The native Bold split button is unavailable or the editor is not foreground.'
    }
    $invoke = $null
    if ($bold.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
        $invoke.Invoke()
        return 'InvokePattern'
    }
    $bounds = $bold.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $bounds.Width -lt 8 -or $bounds.Height -lt 4) { throw 'The Bold split button is not hittable.' }
    [RhwpSmokeKeyboard]::Click([int]($bounds.Left + $bounds.Width / 4), [int]($bounds.Top + $bounds.Height / 2), $app.Id)
    return 'left-half pointer hit'
}

function Confirm-NativeFormatting($app, [string] $copy, [string] $persisted) {
    $before = Read-HwpxBodyFormat $copy $persisted
    $align = if ($before.Alignment -eq 'RIGHT') { 'Center' } else { 'Right' }
    $beforeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $copy).Hash
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    [void][RhwpSmokeKeyboard]::SetForegroundWindow($app.MainWindowHandle)
    (Find-AutomationId $window 'DocumentCanvas').SetFocus()
    Wait-AppState $app 'document canvas focus before body formatting' { Test-FocusedId $app 'DocumentCanvas' }
    Send-AppKeys $app @(0x71) # F2 chooses the first body caret on the reopened fixture.
    Wait-AppState $app 'direct editor focus at the first body caret' {
        Test-FocusedId $app 'DirectEditorInput'
    }
    $result.formattingObservations = [ordered]@{ AfterBodyF2 = (Read-FormattingUi $app) }
    $marker = '48276130'
    if (Test-ParagraphToken $window $marker) { throw 'Formatting marker is already present in the fixture.' }
    Send-AppDigits $app $marker
    Wait-AppState $app 'formatting marker in native body paragraph' {
        param($activeWindow)
        return (Test-ParagraphToken $activeWindow $marker) -and $app.MainWindowTitle.Contains(' * ')
    }

    if ([RhwpSmokeKeyboard]::GetForegroundWindow() -ne $app.MainWindowHandle) { throw 'The editor lost foreground.' }
    $result.formattingObservations.PhysicalShiftWasHeld = [RhwpSmokeKeyboard]::SelectLeft($marker.Length)
    try {
        $null = Wait-FormatControl $app 'FormattingFontSize' 8
        $result.formattingObservations.Selection = 'physical Shift+Left'
    }
    catch {
        $result.formattingObservations.AfterKeyboardSelection = Read-FormattingUi $app
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        $range = Find-BodyParagraphPoint $window $marker
        if (-not $range -or [RhwpSmokeKeyboard]::GetForegroundWindow() -ne $app.MainWindowHandle) { throw }
        [RhwpSmokeKeyboard]::Drag($range.Left + 1, $range.Right - 1, $range.Y, $app.Id)
        $null = Wait-FormatControl $app 'FormattingFontSize' 8
        $result.formattingObservations.Selection = 'native body pointer drag'
    }
    $result.formattingObservations.AfterSelection = Read-FormattingUi $app
    $result.formattingObservations.BoldInvocation = Invoke-NativeBold $app
    Start-Sleep -Milliseconds 300
    $sizeField = Wait-FormatControl $app 'FormattingFontSize'
    $result.formattingObservations.AfterBoldRequest = Read-FormattingUi $app
    $sizeField.SetFocus()
    Wait-AppState $app 'font-size textbox focus' { Test-FocusedId $app 'FormattingFontSize' }
    Send-AppKeys $app @(0x11, 0x41) # Ctrl+A in the font-size field.
    Send-AppDigits $app '18'
    $null = Wait-FormatControl $app 'ApplyFontSize'
    Send-AppKeys $app @(0x0D) # Enter commits the font size.
    Start-Sleep -Milliseconds 300
    $alignmentButton = Wait-FormatControl $app ("Align$align")
    $result.formattingObservations.AfterFontSizeRequest = Read-FormattingUi $app
    $invoke = $alignmentButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    Start-Sleep -Milliseconds 300
    $result.formattingObservations.AfterAlignmentRequest = Read-FormattingUi $app
    Wait-AppState $app 'direct editor focus after formatting' { Test-FocusedId $app 'DirectEditorInput' }
    Send-AppKeys $app @(0x11, 0x53) # Ctrl+S
    Wait-AppState $app 'saved formatting and clean title' {
        return -not $app.MainWindowTitle.Contains(' * ') -and
            (Get-FileHash -Algorithm SHA256 -LiteralPath $copy).Hash -ne $beforeHash
    }
    $savedFormat = Read-HwpxBodyFormat $copy $marker
    if ($savedFormat.Alignment -ne $align -or -not $savedFormat.Styles -or
        ($savedFormat.Styles | Where-Object { -not $_.Bold -or $_.Height -ne 1800 })) {
        throw ('Saved HWPX formatting did not match the GUI operations: ' + ($savedFormat | ConvertTo-Json -Compress))
    }
    $result.formatting = [ordered]@{ Status = 'passed'; Bold = $true; SizePoints = 18; Alignment = $savedFormat.Alignment }
}

function Read-RunnerKoreanLayouts() {
    $korean = @(Get-WinUserLanguageList | Where-Object {
        $_.LanguageTag -match '^ko(?:-|$)' -or ($_.InputMethodTips | Where-Object { $_ -match '^0412:' })
    } | Select-Object LanguageTag, InputMethodTips)
    $layout = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Keyboard Layouts\00000412' -ErrorAction SilentlyContinue
    [ordered]@{
        ConfiguredKoreanInputProfiles = $korean
        KoreanKeyboardEntryExists = [bool]$layout
        KoreanKeyboardBinaryExists = if ($layout.'Layout File') {
            Test-Path -LiteralPath (Join-Path "$env:WINDIR\System32" $layout.'Layout File')
        } else { $false }
    }
}

function Save-NativeEditorPreview($app, [string] $path) {
    if ([RhwpSmokeKeyboard]::GetForegroundWindow() -ne $app.MainWindowHandle) {
        throw 'The editor is not foreground. Desktop capture was withheld.'
    }
    Add-Type -AssemblyName 'System.Drawing'
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $bounds = $window.Current.BoundingRectangle
    $screen = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $area = [System.Drawing.Rectangle]::Intersect($screen, [System.Drawing.Rectangle]::FromLTRB(
        [int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Right, [int]$bounds.Bottom))
    if ($area.Width -lt 1 -or $area.Height -lt 1) { throw 'The editor has no visible desktop bounds.' }
    $bitmap = [System.Drawing.Bitmap]::new($area.Width, $area.Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try { $graphics.CopyFromScreen($area.Left, $area.Top, 0, 0, $area.Size) }
        finally { $graphics.Dispose() }
        $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $bitmap.Dispose() }
    return [ordered]@{ File = (Split-Path -Leaf $path); Width = $area.Width; Height = $area.Height }
}
