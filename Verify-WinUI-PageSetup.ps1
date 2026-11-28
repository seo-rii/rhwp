[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$original = (Resolve-Path -LiteralPath $Fixture).Path
$originalHash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash
$app = $null
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-page-setup-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$result = [ordered] @{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-VisibleControl($control) {
    return $control -and -not $control.Current.IsOffscreen -and $control.Current.IsEnabled -and
        -not $control.Current.BoundingRectangle.IsEmpty
}

function Click-PageSetupControl($process, $control) {
    if (-not (Test-VisibleControl $control) -or $control.Current.ProcessId -ne $process.Id) {
        throw 'The expected page setup command is unavailable.'
    }
    Assert-RhwpForeground $process
    $box = $control.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($box.Left + $box.Width / 2), [int]($box.Top + $box.Height / 2), $process.Id)
}

function Find-PageSetupButton($window, [string] $name) {
    $control = [System.Windows.Automation.AutomationElement]
    $type = [System.Windows.Automation.PropertyCondition]::new($control::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $label = [System.Windows.Automation.PropertyCondition]::new($control::NameProperty, $name)
    $condition = [System.Windows.Automation.AndCondition]::new($type, $label)
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Test-VisibleControl $_ } | Select-Object -First 1
}

function Invoke-PageSetupMenu($process, $window, [string] $menu, [string] $command) {
    Click-PageSetupControl $process (Find-RhwpId $window $menu)
    $window = Wait-RhwpState $process "enabled $command in $menu" {
        param($w)
        Test-VisibleControl (Find-RhwpId $w $command)
    } 10
    (Find-RhwpId $window $command).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Open-PageSetupDialog($process, $window) {
    Invoke-PageSetupMenu $process $window 'PageMenu' 'PageSetup'
    Wait-RhwpState $process 'the page setup controls and Apply button' {
        param($w)
        (Test-VisibleControl (Find-RhwpId $w 'PaperOrientation')) -and (Find-PageSetupButton $w '적용')
    } 10
}

function Get-NumberEdit($control) {
    $test = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $control.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $test)
}

function Read-PageSetupNumber($window, [string] $id) {
    $control = Find-RhwpId $window $id
    $pattern = $null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$pattern)) {
        return $pattern.Current.Value
    }
    $edit = Get-NumberEdit $control
    return [double]$edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
}

function Enter-LeftMargin($process, $window, [int] $millimeters) {
    $margin = Get-NumberEdit (Find-RhwpId $window 'MarginLeft')
    $margin.SetFocus()
    Send-RhwpKeys $process @(0x11, 0x41)
    Send-RhwpDigits $process ([string]$millimeters)
    Send-RhwpKeys $process @(0x09) # Commit the number through normal focus movement.
    return Wait-RhwpState $process "the visible left margin accepted $millimeters mm through the keyboard" {
        param($w)
        (Read-PageSetupNumber $w 'MarginLeft') -eq $millimeters
    } 10
}

function Read-PaperOrientation($window) {
    $combo = Find-RhwpId $window 'PaperOrientation'
    $selections = $combo.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    return $selections[0].Current.Name
}

function Save-PageSetupScreenshot($process, $window) {
    Assert-RhwpForeground $process
    $bounds = $window.Current.BoundingRectangle
    $appBounds = [System.Drawing.Rectangle]::new([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Width, [int]$bounds.Height)
    $display = [System.Windows.Forms.Screen]::FromRectangle($appBounds).Bounds
    $capture = [System.Drawing.Rectangle]::Intersect($appBounds, $display)
    $bitmap = [System.Drawing.Bitmap]::new($capture.Width, $capture.Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try { $graphics.CopyFromScreen($capture.Left, $capture.Top, 0, 0, $capture.Size) }
        finally { $graphics.Dispose() }
        $name = Join-Path (Split-Path -Path $Evidence -Parent) 'native-page-setup.png'
        $bitmap.Save([IO.Path]::GetFullPath($name), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $bitmap.Dispose() }
}

function Read-PageCanvasRatio($window) {
    $paper = (Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
    if ($paper.Width -gt 0 -and $paper.Height -gt 0) { return [Math]::Round($paper.Width / $paper.Height, 3) }
    return 0.0
}

function Read-PageSetupFields($window) {
    return [PSCustomObject]@{
        orientation = (Read-PaperOrientation $window)
        width = (Read-PageSetupNumber $window 'PaperWidth')
        height = (Read-PageSetupNumber $window 'PaperHeight')
        left = (Read-PageSetupNumber $window 'MarginLeft')
    }
}

try {
    Copy-Item -LiteralPath $original -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the page menu and editable document' {
        param($w)
        (Test-VisibleControl (Find-RhwpId $w 'PageMenu')) -and @(Read-RhwpParagraphs $w) -ccontains '안녕 Hello 123'
    }
    $windowState = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($windowState.Current.CanMaximize) {
        $windowState.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Milliseconds 350
    }
    Set-RhwpForeground $app
    Invoke-PageSetupMenu $app $window 'ViewMenu' 'FitWholePage'
    $window = Wait-RhwpState $app 'the initial portrait paper fits in the viewport' {
        param($w)
        $ratio = Read-PageCanvasRatio $w
        $ratio -gt 0 -and $ratio -lt 0.9
    } 10
    $result.initialCanvasRatio = Read-PageCanvasRatio $window
    $window = Open-PageSetupDialog $app $window
    $result.initial = Read-PageSetupFields $window
    if ($result.initial.orientation -cne '세로' -or $result.initial.width -ge $result.initial.height) {
        throw 'The real HWPX fixture did not report its expected portrait paper orientation.'
    }

    $window = Enter-LeftMargin $app $window 25
    Click-PageSetupControl $app (Find-PageSetupButton $window '취소')
    $window = Wait-RhwpState $app 'cancelling an adjusted margin keeps the document clean' {
        param($w)
        -not (Find-PageSetupButton $w '취소') -and -not $app.MainWindowTitle.Contains(' * ')
    } 10
    $result.cancelKeptCleanDocument = $true

    $window = Open-PageSetupDialog $app $window
    if ((Read-PageSetupNumber $window 'MarginLeft') -ne $result.initial.left) {
        throw 'The cancelled page setup margin was still applied.'
    }
    $combo = Find-RhwpId $window 'PaperOrientation'
    $combo.SetFocus()
    Send-RhwpKeys $app @(0x20) # Space opens the native combo box.
    Send-RhwpKeys $app @(0x23) # End selects its final landscape option.
    Send-RhwpKeys $app @(0x0D)
    $window = Wait-RhwpState $app 'landscape swaps the displayed paper dimensions' {
        param($w)
        (Read-PaperOrientation $w) -ceq '가로' -and
            (Read-PageSetupNumber $w 'PaperWidth') -gt (Read-PageSetupNumber $w 'PaperHeight')
    } 10
    $window = Enter-LeftMargin $app $window 23
    $result.pending = Read-PageSetupFields $window
    Save-PageSetupScreenshot $app $window
    Click-PageSetupControl $app (Find-PageSetupButton $window '적용')
    $window = Wait-RhwpState $app 'the committed HWPX page has landscape geometry' {
        param($w)
        $app.MainWindowTitle.Contains(' * ') -and (Read-PageCanvasRatio $w) -gt 1.1
    } 12
    $result.appliedCanvasRatio = Read-PageCanvasRatio $window
    Click-PageSetupControl $app (Find-RhwpId $window 'UndoButton')
    $window = Wait-RhwpState $app 'one Undo restores the original portrait geometry' {
        param($w)
        $ratio = Read-PageCanvasRatio $w
        $ratio -gt 0 -and $ratio -lt 0.9 -and (Test-VisibleControl (Find-RhwpId $w 'RedoButton'))
    } 12
    $result.undoCanvasRatio = Read-PageCanvasRatio $window
    Click-PageSetupControl $app (Find-RhwpId $window 'RedoButton')
    $window = Wait-RhwpState $app 'Redo restores landscape before saving' {
        param($w)
        $app.MainWindowTitle.Contains(' * ') -and (Read-PageCanvasRatio $w) -gt 1.1
    } 12
    Click-PageSetupControl $app (Find-RhwpId $window 'SaveDocument')
    $null = Wait-RhwpState $app 'saving writes the edited scratch HWPX' {
        -not $app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $originalHash
    } 16
    if (-not (Stop-RhwpProbe $app)) { throw 'The saved document did not close cleanly.' }
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the saved HWPX is open in a new editor' {
        param($w)
        (Test-VisibleControl (Find-RhwpId $w 'PageMenu')) -and @(Read-RhwpParagraphs $w) -ccontains '안녕 Hello 123'
    }
    Set-RhwpForeground $app
    $window = Open-PageSetupDialog $app $window
    $result.reopened = Read-PageSetupFields $window
    if ($result.reopened.orientation -cne '가로' -or $result.reopened.width -lt $result.reopened.height -or
        [Math]::Abs($result.reopened.left - 23.0) -gt 0.01) {
        throw 'Landscape geometry and the edited 23 mm margin did not persist after a separate-process reopen.'
    }
    Click-PageSetupControl $app (Find-PageSetupButton $window '취소')
    $result.originalFixtureUnchanged = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -eq $originalHash
    if (-not $result.originalFixtureUnchanged) { throw 'The probe unexpectedly changed the supplied fixture.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $result
    }
}
