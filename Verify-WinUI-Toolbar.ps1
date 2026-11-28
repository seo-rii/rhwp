[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $CaptureDark,
    [switch] $VerifyCompactHeader
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpToolbarWindow
{
    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr window, IntPtr ordering, int left, int top,
        int width, int height, uint flags);
}
'@

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$originalDocument = (Resolve-Path -LiteralPath $Fixture).Path
$scratch = $null
$document = $null
$evidenceDirectory = (Resolve-Path -LiteralPath $Evidence).Path
$knownCommands = @('NewDocument', 'OpenDocument', 'SaveDocument', 'UndoButton', 'RedoButton', 'FindToolbar',
    'FormattingToolbar', 'ApplyBold', 'FormattingFontSize', 'ApplyFontSize', 'AlignLeft', 'AlignCenter',
    'AlignRight', 'AlignJustify', 'MoreAlignment')
$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}
$app = $null
$originalDpiContext = [RhwpToolbarWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))

function Get-ToolbarWindow($process) {
    [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
}

function Test-VisibleElement($element) {
    if (-not $element -or $element.Current.IsOffscreen) { return $false }
    $rect = $element.Current.BoundingRectangle
    return -not $rect.IsEmpty -and $rect.Width -ge 2 -and $rect.Height -ge 2
}

function Resize-ToolbarWindow($process, [int] $widthDip, [int] $heightDip = 680) {
    Assert-RhwpForeground $process
    $window = Get-ToolbarWindow $process
    $windowPattern = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$windowPattern) -and
        $windowPattern.Current.WindowVisualState -ne [System.Windows.Automation.WindowVisualState]::Normal) {
        $windowPattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
        Start-Sleep -Milliseconds 350
    }

    $dpi = [RhwpToolbarWindow]::GetDpiForWindow($process.MainWindowHandle)
    if ($dpi -eq 0) { throw 'Could not determine the live WinUI window DPI.' }
    $bounds = $window.Current.BoundingRectangle
    $current = [System.Drawing.Rectangle]::new([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Width, [int]$bounds.Height)
    $screen = [System.Windows.Forms.Screen]::FromRectangle($current).WorkingArea
    $width = [int][Math]::Min([Math]::Round($widthDip * $dpi / 96.0), $screen.Width - 16)
    $height = [int][Math]::Min([Math]::Round($heightDip * $dpi / 96.0), $screen.Height - 16)
    $left = $screen.Left + [int](($screen.Width - $width) / 2)
    $top = $screen.Top + [int](($screen.Height - $height) / 2)

    # Keep this already foreground test app's z-order and active state.
    if (-not [RhwpToolbarWindow]::SetWindowPos($process.MainWindowHandle, [IntPtr]::Zero,
            $left, $top, $width, $height, 0x0014)) {
        throw [System.ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }
    Start-Sleep -Milliseconds 500
    $bounds = (Get-ToolbarWindow $process).Current.BoundingRectangle
    [PSCustomObject]@{
        widthDip = [Math]::Round($bounds.Width * 96.0 / $dpi)
        heightDip = [Math]::Round($bounds.Height * 96.0 / $dpi)
        desktopWidthDip = [Math]::Round($screen.Width * 96.0 / $dpi)
        dpi = $dpi
    }
}

function Capture-ToolbarWindow($process, [string] $fileName) {
    Assert-RhwpForeground $process
    $window = Get-ToolbarWindow $process
    $bounds = $window.Current.BoundingRectangle
    $box = [System.Drawing.Rectangle]::new([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Width, [int]$bounds.Height)
    $display = [System.Windows.Forms.Screen]::FromRectangle($box).Bounds
    $area = [System.Drawing.Rectangle]::Intersect($display, $box)
    $bitmap = [System.Drawing.Bitmap]::new($area.Width, $area.Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try { $graphics.CopyFromScreen($area.Left, $area.Top, 0, 0, $area.Size) }
        finally { $graphics.Dispose() }
        $bitmap.Save((Join-Path $evidenceDirectory $fileName), [System.Drawing.Imaging.ImageFormat]::Png)

        $element = Find-RhwpId $window 'FormattingToolbar'
        if (-not (Test-VisibleElement $element)) { $element = Find-RhwpId $window 'DocumentCommands' }
        $toolbar = $element.Current.BoundingRectangle
        $sampleLeft = [Math]::Max(0, [int]($toolbar.Left - $area.Left + 6))
        $sampleTop = [Math]::Max(0, [int]($toolbar.Top - $area.Top + 3))
        $sampleRight = [Math]::Min($bitmap.Width, [int]($toolbar.Right - $area.Left - 6))
        $sampleBottom = [Math]::Min($bitmap.Height, [int]($toolbar.Bottom - $area.Top - 3))
        $luma = @(for ($y = $sampleTop; $y -lt $sampleBottom; $y += 4) {
            for ($x = $sampleLeft; $x -lt $sampleRight; $x += 6) {
                $color = $bitmap.GetPixel($x, $y)
                [Math]::Round(0.2126 * $color.R + 0.7152 * $color.G + 0.0722 * $color.B)
            }
        })
        $luma = @($luma | Sort-Object)
        $logo = $null
        if ($VerifyCompactHeader) {
            $dpi = [RhwpToolbarWindow]::GetDpiForWindow($process.MainWindowHandle)
            $scale = $dpi / 96.0
            $fileMenu = Find-RhwpId $window 'FileMenu'
            $menu = $fileMenu.Current.BoundingRectangle
            $raw = Find-RhwpId $window 'RhwpTitleLogo'
            $pixels = 0
            $points = @()
            $left = [Math]::Max(0, [int]($menu.Left - $area.Left - 42 * $scale))
            $right = [int]($menu.Left - $area.Left - 1)
            $center = $menu.Top - $area.Top + $menu.Height / 2
            for ($y = [int]($center - 12 * $scale); $y -lt [int]($center + 12 * $scale); $y++) {
                for ($x = $left; $x -lt $right; $x++) {
                    $color = $bitmap.GetPixel($x, $y)
                    if ([int]$color.B - [int]$color.R -gt 45 -and [int]$color.G - [int]$color.R -gt 0) {
                        $pixels++
                        $points += [PSCustomObject]@{ x = $x; y = $y }
                    }
                }
            }
            $width = $null
            if ($pixels) {
                $xs = $points.x | Measure-Object -Minimum -Maximum
                $width = [Math]::Round(($xs.Maximum - $xs.Minimum + 1) / $scale, 1)
            }
            $rawSize = $null
            $rawType = $null
            if ($raw) {
                $box = $raw.Current.BoundingRectangle
                $rawSize = @([Math]::Round($box.Width / $scale, 1), [Math]::Round($box.Height / $scale, 1))
                $rawType = $raw.Current.ControlType.ProgrammaticName
            }
            $logo = [PSCustomObject]@{
                matchedBluePixels = $pixels
                visibleWidthDip = $width
                rawElementFound = [bool]$raw
                rawControlType = $rawType
                rawSizeDip = $rawSize
            }
        }
        [PSCustomObject]@{
            file = $fileName
            pixelWidth = $bitmap.Width
            titleLogo = $logo
            pixelHeight = $bitmap.Height
            toolbarMedianLuminance = if ($luma.Count) { $luma[[int][Math]::Floor($luma.Count / 2)] } else { $null }
        }
    }
    finally { $bitmap.Dispose() }
}

function Read-ToolbarActions($window) {
    $dpi = [RhwpToolbarWindow]::GetDpiForWindow([IntPtr]$window.Current.NativeWindowHandle)
    if ($dpi -eq 0) { throw 'Could not measure native toolbar element DPI.' }
    @(
        foreach ($id in $knownCommands) {
            $element = Find-RhwpId $window $id
            if ($element) {
                [PSCustomObject]@{
                    id = $id
                    name = $element.Current.Name
                    visible = (Test-VisibleElement $element)
                    enabled = $element.Current.IsEnabled
                    widthDip = [Math]::Round($element.Current.BoundingRectangle.Width * 96.0 / $dpi)
                    heightDip = [Math]::Round($element.Current.BoundingRectangle.Height * 96.0 / $dpi)
                    centerYDip = [Math]::Round(($element.Current.BoundingRectangle.Top +
                        $element.Current.BoundingRectangle.Height / 2) * 96.0 / $dpi, 1)
                }
            }
        }
    )
}

function Read-ToolbarButtons($bar) {
    if (-not $bar) { return }
    $buttons = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $bar.FindAll([System.Windows.Automation.TreeScope]::Descendants, $buttons)
}

function Find-ToolbarMoreButton($window) {
    foreach ($owner in @('FormattingToolbar', 'DocumentCommands')) {
        $bar = Find-RhwpId $window $owner
        foreach ($button in (Read-ToolbarButtons $bar)) {
            if ((Test-VisibleElement $button) -and $button.Current.IsEnabled -and
                ($button.Current.AutomationId -eq 'MoreButton' -or
                    $button.Current.Name -match '(?i)^more( options| commands)?$|^(더 보기|기타 명령)$')) {
                $button
            }
        }
    }
}

function Click-ToolbarAction($process, $element) {
    if (-not (Test-VisibleElement $element) -or -not $element.Current.IsEnabled) {
        throw 'The expected toolbar action is unavailable.'
    }
    Assert-RhwpForeground $process
    $rect = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($rect.Left + $rect.Width / 2),
        [int]($rect.Top + $rect.Height / 2), $process.Id)
}

function Find-UnsavedDialogButton($window, [string] $buttonName) {
    $type = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $name = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $buttonName)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.AndCondition]::new($type, $name))
}

function Enable-ToolbarFormatting($process) {
    $window = Wait-RhwpState $process 'the HWPX and formatting toolbar' {
        param($w)
        $canvas = Find-RhwpId $w 'DocumentCanvas'
        $toolbar = Find-RhwpId $w 'FormattingToolbar'
        $status = Find-RhwpId $w 'DocumentStatus'
        return $canvas -and $toolbar -and $status -and [string]::IsNullOrEmpty($status.Current.Name) -and
            $process.MainWindowTitle.Contains([IO.Path]::GetFileName($document))
    }
    Set-RhwpForeground $process
    (Find-RhwpId $window 'DocumentCanvas').SetFocus()
    Send-RhwpKeys $process @(0x71) # F2 enters the document at the initial caret.
    $null = Wait-RhwpState $process 'native editing focus before selecting a character' {
        Test-RhwpFocus $process 'DirectEditorInput'
    }
    Send-RhwpKeys $process @(0x10, 0x27) # Shift+Right
    Wait-RhwpState $process 'enabled native formatting' {
        param($w)
        $bold = Find-RhwpId $w 'ApplyBold'
        $size = Find-RhwpId $w 'FormattingFontSize'
        return $bold -and $size -and $bold.Current.IsEnabled -and $size.Current.IsEnabled
    }
}

function Measure-FormattingDuringCaretMoves($process) {
    $window = Get-ToolbarWindow $process
    $toolbar = Find-RhwpId $window 'FormattingToolbar'
    $outline = $toolbar.Current.BoundingRectangle
    $baselineBox = [int[]]@($outline.Left, $outline.Top, $outline.Width, $outline.Height)
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $observations = @(for ($step = 0; $step -lt 12; $step++) {
        # Start with one grapheme selected. Shift+Right/Left alternates
        # between two and one, so neither move should disable formatting.
        $arrow = if ($step % 2 -eq 0) { 0x27 } else { 0x25 }
        Send-RhwpKeys $process @(0x10, $arrow)
        for ($sample = 0; $sample -lt 3; $sample++) {
            $window = Get-ToolbarWindow $process
            $toolbar = Find-RhwpId $window 'FormattingToolbar'
            $bold = Find-RhwpId $window 'ApplyBold'
            $fontSize = Find-RhwpId $window 'FormattingFontSize'
            $align = Find-RhwpId $window 'AlignRight'
            $rect = $toolbar.Current.BoundingRectangle
            $box = [int[]]@($rect.Left, $rect.Top, $rect.Width, $rect.Height)
            [PSCustomObject]@{
                key = if ($arrow -eq 0x27) { 'Shift+Right' } else { 'Shift+Left' }
                elapsedMilliseconds = [Math]::Round($stopwatch.Elapsed.TotalMilliseconds, 2)
                toolbarVisible = (Test-VisibleElement $toolbar)
                boundsStable = (($box -join ',') -eq ($baselineBox -join ','))
                boldEnabled = [bool]($bold -and $bold.Current.IsEnabled)
                fontSizeEnabled = [bool]($fontSize -and $fontSize.Current.IsEnabled)
                alignEnabled = [bool]($align -and $align.Current.IsEnabled)
            }
            Start-Sleep -Milliseconds 12
        }
    })
    $disruptions = @($observations | Where-Object {
        -not ($_.toolbarVisible -and $_.boundsStable -and $_.boldEnabled -and
            $_.fontSizeEnabled -and $_.alignEnabled)
    })
    [PSCustomObject]@{
        moves = 12
        intendedSamples = 36
        minimumWaitBetweenSamplesMs = 12
        discontinuityCount = $disruptions.Count
        samples = $observations
    }
}

function Read-ToolbarZoom($window) {
    $control = Find-RhwpId $window 'ZoomValue'
    if ($control -and $control.Current.Name -match '(\d+)\s*%') {
        return [int]$Matches[1]
    }
    return 0
}

function Invoke-ToolbarViewCommand($process, [string] $commandId) {
    $window = Get-ToolbarWindow $process
    Click-ToolbarAction $process (Find-RhwpId $window 'ViewMenu')
    $window = Wait-RhwpState $process "the View command $commandId" {
        param($w)
        $command = Find-RhwpId $w $commandId
        return (Test-VisibleElement $command) -and $command.Current.IsEnabled
    } 8
    $command = Find-RhwpId $window $commandId
    $invoke = $command.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    Start-Sleep -Milliseconds 450
}

function Verify-ToolbarFitCommands($process) {
    $wide = Resize-ToolbarWindow $process 1080
    Invoke-ToolbarViewCommand $process 'FitPageWidth'
    $fitWidth = Read-ToolbarZoom (Get-ToolbarWindow $process)

    Invoke-ToolbarViewCommand $process 'FitWholePage'
    $fitPage = Read-ToolbarZoom (Get-ToolbarWindow $process)
    $short = Resize-ToolbarWindow $process 1080 470
    $shorterFitPage = Read-ToolbarZoom (Get-ToolbarWindow $process)

    Invoke-ToolbarViewCommand $process 'Zoom100Percent'
    $manual = Read-ToolbarZoom (Get-ToolbarWindow $process)
    $null = Resize-ToolbarWindow $process 560 500
    $manualAfterResize = Read-ToolbarZoom (Get-ToolbarWindow $process)
    $null = Resize-ToolbarWindow $process 1080

    [PSCustomObject]@{
        wideHeightDip = $wide.heightDip
        shortHeightDip = $short.heightDip
        widthFitPercent = $fitWidth
        wholePageFitPercent = $fitPage
        wholePageAfterShortenPercent = $shorterFitPage
        manualPercent = $manual
        manualAfterResizePercent = $manualAfterResize
        passed = ($fitWidth -gt $fitPage -and $fitPage -gt $shorterFitPage -and
            $shorterFitPage -gt 0 -and $manual -eq 100 -and $manualAfterResize -eq 100)
    }
}

function Save-DarkToolbarProof {
    $record = [ordered] @{ status = 'unavailable' }
    $result.dark = $record
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        $record.reason = 'Dark-theme capture only changes the disposable hosted runner profile.'
        return
    }

    $personalize = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
    $name = 'AppsUseLightTheme'
    if (-not (Test-Path -LiteralPath $personalize)) {
        $record.reason = 'Windows did not expose the app-mode preference.'
        return
    }

    $values = Get-ItemProperty -LiteralPath $personalize
    $entry = $values.PSObject.Properties[$name]
    $darkApp = $null
    try {
        New-ItemProperty -LiteralPath $personalize -Name $name -Value 0 -PropertyType DWord -Force | Out-Null
        $darkApp = Start-RhwpProbe $exe $document
        $null = Wait-RhwpState $darkApp 'the fresh application follows the OS app-mode preference' {
            param($w)
            return (Find-RhwpId $w 'DocumentCommands') -and
                $darkApp.MainWindowTitle.Contains([IO.Path]::GetFileName($document))
        }
        Set-RhwpForeground $darkApp
        $record.window = Resize-ToolbarWindow $darkApp 1080
        $null = Enable-ToolbarFormatting $darkApp
        $record.capture = Capture-ToolbarWindow $darkApp 'toolbar-wide-dark-request.png'
        $luma = $record.capture.toolbarMedianLuminance
        $light = $result.wide.capture.toolbarMedianLuminance
        if ($null -ne $luma -and $null -ne $light -and $luma -lt 115 -and $light - $luma -ge 25) {
            $record.status = 'passed'
            Rename-Item -LiteralPath (Join-Path $evidenceDirectory $record.capture.file) -NewName 'toolbar-wide-dark.png'
            $record.capture.file = 'toolbar-wide-dark.png'
        }
        else { $record.reason = 'The desktop capture did not show an observable dark toolbar.' }
    }
    catch { $record.reason = $_.Exception.Message }
    finally {
        try {
            if ($darkApp) { $record.closed = Stop-RhwpProbe $darkApp }
        }
        finally {
            if ($null -ne $entry) {
                New-ItemProperty -LiteralPath $personalize -Name $name -Value $entry.Value -PropertyType DWord -Force | Out-Null
            }
            else { Remove-ItemProperty -LiteralPath $personalize -Name $name }
            $after = (Get-ItemProperty -LiteralPath $personalize).PSObject.Properties[$name]
            $record.preferenceRestored = if ($null -eq $entry) { $null -eq $after } else { $after.Value -eq $entry.Value }
            if (-not $record.preferenceRestored) { throw 'The runner theme preference was not restored.' }
        }
    }
}

try {
    $fixtureHash = (Get-FileHash -LiteralPath $originalDocument -Algorithm SHA256).Hash
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-toolbar-' + [Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($scratch)
    $document = Join-Path $scratch ([IO.Path]::GetFileName($originalDocument))
    Copy-Item -LiteralPath $originalDocument -Destination $document
    $app = Start-RhwpProbe $exe $document
    $null = Wait-RhwpState $app 'the native document toolbar' {
        param($w)
        return (Find-RhwpId $w 'DocumentCommands') -and
            $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document))
    }
    Set-RhwpForeground $app
    $result.wide = [ordered] @{ window = Resize-ToolbarWindow $app 1080 }
    $window = Enable-ToolbarFormatting $app
    $result.wide.actions = Read-ToolbarActions $window
    if ($VerifyCompactHeader) {
        $nativeBar = Find-RhwpId $window 'DocumentCommands'
        $result.wide.commandBarHeightDip = [Math]::Round(
            $nativeBar.Current.BoundingRectangle.Height * 96.0 / $result.wide.window.dpi, 1)
    }
    $result.wide.capture = Capture-ToolbarWindow $app 'toolbar-wide-light.png'
    $result.formattingCaretMoves = Measure-FormattingDuringCaretMoves $app

    $result.narrow = [ordered] @{ window = Resize-ToolbarWindow $app 560 }
    $window = Get-ToolbarWindow $app
    $result.narrow.actions = Read-ToolbarActions $window
    $result.narrow.capture = Capture-ToolbarWindow $app 'toolbar-narrow-light.png'
    $result.narrow.overflowCandidates = @(
        foreach ($owner in @('FormattingToolbar', 'DocumentCommands')) {
            foreach ($button in (Read-ToolbarButtons (Find-RhwpId $window $owner))) {
                if (Test-VisibleElement $button) {
                    [PSCustomObject]@{ owner = $owner; id = $button.Current.AutomationId; name = $button.Current.Name }
                }
            }
        }
    )
    $more = Find-ToolbarMoreButton $window | Select-Object -First 1
    $result.narrow.overflowOpened = $false
    if ($more) {
        Click-ToolbarAction $app $more
        Start-Sleep -Milliseconds 350
        $result.narrow.overflowOpened = $true
        $overflowWindow = Get-ToolbarWindow $app
        $result.narrow.overflowActions = Read-ToolbarActions $overflowWindow
        $visibleSaveAs = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::NameProperty, '다른 이름으로 저장')
        $saveAs = $overflowWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $visibleSaveAs)
        if (Test-VisibleElement $saveAs) {
            $result.narrow.overflowSaveAsWidthDip = [Math]::Round(
                $saveAs.Current.BoundingRectangle.Width * 96.0 / $result.narrow.window.dpi)
        }
        $result.narrow.overflowCapture = Capture-ToolbarWindow $app 'toolbar-narrow-overflow-light.png'
        Send-RhwpKeys $app @(0x1B) # Escape closes the native popup.
    }

    $result.zoomModes = Verify-ToolbarFitCommands $app
    $null = Resize-ToolbarWindow $app 1080
    $window = Get-ToolbarWindow $app
    Click-ToolbarAction $app (Find-RhwpId $window 'FindToolbar')
    $window = Wait-RhwpState $app 'toolbar Find opens a visible search field' {
        param($w)
        return (Test-VisibleElement (Find-RhwpId $w 'SearchQuery'))
    } 12
    $result.findOpenedSearch = $true
    Send-RhwpKeys $app @(0x1B)
    $window = Get-ToolbarWindow $app
    (Find-RhwpId $window 'DocumentCanvas').SetFocus()
    Send-RhwpKeys $app @(0x71)
    $null = Wait-RhwpState $app 'focus before a disposable dirty edit' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpDigits $app '9162'
    $window = Wait-RhwpState $app 'the scratch document has an unsaved change' {
        param($w)
        return $app.MainWindowTitle.Contains(' * ') -and
            @(Read-RhwpParagraphs $w | Where-Object { $_ -match '9162' }).Count -gt 0
    }
    Click-ToolbarAction $app (Find-RhwpId $window 'NewDocument')
    $window = Wait-RhwpState $app 'toolbar New asks about unsaved changes' {
        param($w)
        return (Test-VisibleElement (Find-UnsavedDialogButton $w '취소')) -and
            (Test-VisibleElement (Find-UnsavedDialogButton $w '저장 안함'))
    } 12
    Click-ToolbarAction $app (Find-UnsavedDialogButton $window '취소')
    $window = Wait-RhwpState $app 'cancelling New preserves the previous unsaved document' {
        param($w)
        return $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and
            $app.MainWindowTitle.Contains(' * ') -and
            -not (Test-VisibleElement (Find-UnsavedDialogButton $w '취소'))
    } 12
    $result.cancelNewPreservedDirtyDocument = $true
    Click-ToolbarAction $app (Find-RhwpId $window 'NewDocument')
    $window = Wait-RhwpState $app 'the second New request shows the exact 저장 안함 button' {
        param($w)
        return (Test-VisibleElement (Find-UnsavedDialogButton $w '저장 안함'))
    } 12
    $discard = Find-UnsavedDialogButton $window '저장 안함'
    $result.discardLabel = $discard.Current.Name
    Click-ToolbarAction $app $discard
    $null = Wait-RhwpState $app 'discarding through toolbar New opens an editable blank document' {
        param($w)
        $page = Find-RhwpId $w 'PagePosition'
        return $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and $page -and
            $page.Current.Name -match '^1\s*/\s*1' -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    $result.newOpenedBlank = $true

    $result.closed = Stop-RhwpProbe $app
    $app = $null
    if (-not $result.closed) { throw 'The toolbar probe did not close the blank document cleanly.' }

    if ($CaptureDark) { Save-DarkToolbarProof }

    $result.originalFixtureUnchanged = $fixtureHash -eq (Get-FileHash -LiteralPath $originalDocument -Algorithm SHA256).Hash
    if (-not $result.originalFixtureUnchanged) { throw 'The toolbar probe modified the fixture.' }
    if ($result.wide.window.desktopWidthDip -ge 996 -and $result.wide.window.widthDip -lt 980) {
        throw 'The wide toolbar capture did not reach 980 logical pixels.'
    }
    if ($result.narrow.window.widthDip -lt 520 -or $result.narrow.window.widthDip -gt 600) {
        throw 'The narrow toolbar capture did not reach the requested 520–600 logical pixels.'
    }
    foreach ($requiredId in @('NewDocument', 'OpenDocument', 'SaveDocument', 'UndoButton', 'RedoButton', 'FindToolbar')) {
        if (-not ($result.narrow.actions | Where-Object { $_.id -eq $requiredId -and $_.visible })) {
            throw "Priority command $requiredId was hidden at the narrow width."
        }
    }
    if (-not $result.narrow.overflowOpened) { throw 'The narrow toolbar did not open native command overflow.' }
    if (-not ($result.narrow.overflowActions | Where-Object {
        $_.id -eq 'FormattingFontSize' -and $_.visible
    })) { throw 'Narrow native overflow did not expose the formatting group.' }
    foreach ($primaryId in @('NewDocument', 'OpenDocument', 'SaveDocument')) {
        $primary = $result.wide.actions | Where-Object id -eq $primaryId
        if (-not $primary.visible -or [Math]::Abs($primary.widthDip - 40) -gt 2) {
            throw "Expected a visible 40 DIP wide $primaryId button."
        }
    }
    $fontField = $result.wide.actions | Where-Object id -eq 'FormattingFontSize'
    $expectedFontHeight = if ($VerifyCompactHeader) { 32 } else { 34 }
    if (-not $fontField.visible -or [Math]::Abs($fontField.heightDip - $expectedFontHeight) -gt 2) {
        throw "Expected a visible $expectedFontHeight DIP font size field."
    }
    if ($VerifyCompactHeader) {
        if ($result.wide.commandBarHeightDip -gt 40) { throw 'The compact command bar exceeded 40 DIP.' }
        $center = ($result.wide.actions | Where-Object id -eq 'NewDocument').centerYDip
        foreach ($id in @('NewDocument', 'OpenDocument', 'SaveDocument', 'UndoButton', 'RedoButton', 'FindToolbar',
                'FormattingToolbar', 'ApplyBold', 'FormattingFontSize', 'ApplyFontSize', 'AlignLeft', 'AlignCenter',
                'AlignRight', 'AlignJustify', 'MoreAlignment')) {
            $action = $result.wide.actions | Where-Object id -eq $id
            $expectedHeight = if ($id -eq 'FormattingToolbar') { 36 }
                elseif ($id -in @('NewDocument', 'OpenDocument', 'SaveDocument', 'UndoButton', 'RedoButton', 'FindToolbar')) { 38 }
                else { 32 }
            if (-not $action.visible -or [Math]::Abs($action.heightDip - $expectedHeight) -gt 2 -or
                [Math]::Abs($action.centerYDip - $center) -gt 2) {
                throw "Unexpected compact toolbar bounds for $id (height $($action.heightDip), center $($action.centerYDip))."
            }
        }
        if ($result.dark.status -ne 'passed') { throw 'The dark WinUI toolbar could not be observed.' }
        foreach ($capture in @($result.wide.capture, $result.narrow.capture, $result.dark.capture)) {
            $logo = $capture.titleLogo
            if (-not $logo -or $logo.matchedBluePixels -lt 20 -or $logo.visibleWidthDip -gt 20) {
                throw "The rhwp logo was not visibly rendered in $($capture.file)."
            }
            if ($logo.rawElementFound -and ($logo.rawControlType -ne 'ControlType.Image' -or
                [Math]::Abs($logo.rawSizeDip[0] - 20) -gt 1 -or [Math]::Abs($logo.rawSizeDip[1] - 20) -gt 1)) {
                throw "Unexpected raw rhwp logo bounds in $($capture.file)."
            }
        }
    }
    if ($result.narrow.overflowSaveAsWidthDip -lt 100) {
        throw 'The save-as command lacked enough visible width for the overflow label.'
    }
    if (-not $result.zoomModes.passed) { throw 'The View zoom modes did not respond correctly to resizing.' }
    if ($result.formattingCaretMoves.discontinuityCount -ne 0) {
        throw 'The toolbar lost its bounds or enabled formatting during a valid selection move.'
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        if ($originalDpiContext -ne [IntPtr]::Zero) {
            [void][RhwpToolbarWindow]::SetThreadDpiAwarenessContext($originalDpiContext)
        }
        if ($scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
        Write-RhwpEvidence (Join-Path $evidenceDirectory 'gui-toolbar.json') $result
    }
}
