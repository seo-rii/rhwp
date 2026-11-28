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

function Wait-FormatControl($app, [string] $id) {
    Wait-AppState $app "enabled formatting control $id" {
        param($window)
        $control = Find-AutomationId $window $id
        return $control -and $control.Current.IsEnabled
    }
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    Find-AutomationId $window $id
}

function Confirm-NativeFormatting($app, [string] $copy, [string] $persisted) {
    $before = Read-HwpxBodyFormat $copy $persisted
    $align = if ($before.Alignment -eq 'RIGHT') { 'Center' } else { 'Right' }
    $beforeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $copy).Hash
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $point = Find-BodyParagraphPoint $window $persisted
    if (-not $point -or [RhwpSmokeKeyboard]::GetForegroundWindow() -ne $app.MainWindowHandle) {
        throw 'The reopened formatting fixture has no foreground body paragraph target.'
    }
    [RhwpSmokeKeyboard]::Click($point.X, $point.Y, $app.Id)
    Wait-AppState $app 'direct editor focus at the reopened body paragraph' {
        Test-FocusedId $app 'DirectEditorInput'
    }
    $marker = '48276130'
    if (Test-ParagraphToken $window $marker) { throw 'Formatting marker is already present in the fixture.' }
    Send-AppDigits $app $marker
    Wait-AppState $app 'formatting marker in native body paragraph' {
        param($activeWindow)
        return (Test-ParagraphToken $activeWindow $marker) -and $app.MainWindowTitle.Contains(' * ')
    }

    foreach ($digit in $marker.ToCharArray()) { Send-AppKeys $app @(0x10, 0x25) } # Shift+Left selects from the caret.
    $null = Wait-FormatControl $app 'ApplyBold'
    Send-AppKeys $app @(0x11, 0x42) # Ctrl+B
    Start-Sleep -Milliseconds 300
    $sizeField = Wait-FormatControl $app 'FormattingFontSize'
    $sizeField.SetFocus()
    Wait-AppState $app 'font-size textbox focus' { Test-FocusedId $app 'FormattingFontSize' }
    Send-AppKeys $app @(0x11, 0x41) # Ctrl+A in the font-size field.
    Send-AppDigits $app '18'
    $null = Wait-FormatControl $app 'ApplyFontSize'
    Send-AppKeys $app @(0x0D) # Enter commits the font size.
    Start-Sleep -Milliseconds 300
    $alignmentButton = Wait-FormatControl $app ("Align$align")
    $invoke = $alignmentButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    Start-Sleep -Milliseconds 300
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
