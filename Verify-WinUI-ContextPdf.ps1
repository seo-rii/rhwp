[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $TextFixture,
    [Parameter(Mandatory)][string] $PdfFixture,
    [Parameter(Mandatory)][string] $Evidence,
    [ValidateSet('Context', 'Pdf')][string] $Scenario,
    [string] $ExpectedPaper
)

$ErrorActionPreference = 'Stop'
$Evidence = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Evidence)
$null = New-Item -Path (Split-Path -Parent $Evidence) -ItemType Directory -Force
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run these physical GUI assertions on the disposable Windows desktop.'
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RhwpPdfPreviewDpi
{
    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr window);
}
'@

$app = $null
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$result = [ordered] @{
    status = 'failed'
    scenario = $Scenario
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-VisibleControl($control) {
    return $control -and -not $control.Current.IsOffscreen -and
        -not $control.Current.BoundingRectangle.IsEmpty
}

function Find-VisibleNamedControl($window, [string] $name, $kind) {
    $control = [System.Windows.Automation.AutomationElement]
    $labelCondition = [System.Windows.Automation.PropertyCondition]::new($control::NameProperty, $name)
    $typeCondition = [System.Windows.Automation.PropertyCondition]::new($control::ControlTypeProperty, $kind)
    $condition = [System.Windows.Automation.AndCondition]::new($labelCondition, $typeCondition)
    return $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Test-VisibleControl $_ } | Select-Object -First 1
}

function Find-MenuCommand($window, [string] $name) {
    Find-VisibleNamedControl $window $name ([System.Windows.Automation.ControlType]::MenuItem)
}

function Click-ProbeControl($process, $control) {
    if (-not (Test-VisibleControl $control) -or -not $control.Current.IsEnabled -or
        $control.Current.ProcessId -ne $process.Id) {
        throw 'The expected physical editor control is unavailable.'
    }
    $box = $control.Current.BoundingRectangle
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::Click([int]($box.Left + $box.Width / 2), [int]($box.Top + $box.Height / 2), $process.Id)
}

function Open-ExactFixture($process, [string] $filename) {
    Wait-RhwpState $process 'the exact fixture opened on the visible canvas' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $process.MainWindowTitle.Contains($filename) -and (Find-RhwpId $w 'PagePosition') -and
            $status -and [string]::IsNullOrEmpty($status.Current.Name)
    } 30
}

function Test-RightClickContext($process, $window) {
    $expected = '안녕 Hello 123'
    $target = Find-RhwpClass (Find-RhwpId $window 'DocumentCanvas') 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq $expected } | Select-Object -First 1
    Click-ProbeControl $process $target
    $null = Wait-RhwpState $process 'native document input focus' { Test-RhwpFocus $process 'DirectEditorInput' } 10
    Send-RhwpKeys $process @(0x11, 0x41) # Select the exact body text via the normal native edit shortcut.
    $window = Wait-RhwpState $process 'the paragraph remains visible after native Select All' {
        param($w)
        @(Read-RhwpParagraphs $w) -ccontains $expected
    } 8
    Start-Sleep -Milliseconds 200
    $target = Find-RhwpClass (Find-RhwpId $window 'DocumentCanvas') 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq $expected } | Select-Object -First 1
    $box = $target.Current.BoundingRectangle
    $x = [int]($box.Left + $box.Width / 2)
    $y = [int]($box.Top + $box.Height / 2)
    $mark = 'rhwp-context-menu-clipboard-' + [Guid]::NewGuid().ToString('N')
    try {
        [System.Windows.Forms.Clipboard]::SetText($mark)
        Assert-RhwpForeground $process
        [RhwpAcceptanceInput]::RightClick($x, $y, $process.Id)
        $window = Wait-RhwpState $process 'physical right click opens the edit context popup' {
            param($w)
            (Test-VisibleControl (Find-RhwpId $w 'ContextCopy')) -and
                (Test-VisibleControl (Find-RhwpId $w 'ContextCut')) -and
                (Test-VisibleControl (Find-RhwpId $w 'ContextPaste'))
        } 10
        $seen = @(foreach ($id in @('ContextCut', 'ContextCopy', 'ContextPaste', 'ContextSelectAll', 'ContextFind', 'ContextReplace')) {
            $control = Find-RhwpId $window $id
            if (Test-VisibleControl $control) {
                [PSCustomObject]@{ id = $id; name = $control.Current.Name; enabled = $control.Current.IsEnabled }
            }
        })
        $copy = Find-RhwpId $window 'ContextCopy'
        $rect = $copy.Current.BoundingRectangle
        if ([Math]::Abs($rect.Left - $x) -gt 240 -or [Math]::Abs($rect.Top - $y) -gt 260) {
            throw 'The visible copy command was not anchored to the physically clicked document location.'
        }
        Click-ProbeControl $process $copy
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        do {
            Start-Sleep -Milliseconds 90
            $copied = [System.Windows.Forms.Clipboard]::GetText()
        } while ($copied -ceq $mark -and [DateTime]::UtcNow -lt $deadline)
        $result.contextMenuCommands = $seen
        $result.rightClick = @{ x = $x; y = $y }
        $result.copied = if ($copied -cne $mark) { $copied }
        $result.documentStayedClean = -not $process.MainWindowTitle.Contains(' * ')
        if ($copied -cne $expected -or -not $result.documentStayedClean) {
            throw 'The native context command failed to copy the full selection without editing the file.'
        }
    }
    finally { [System.Windows.Forms.Clipboard]::Clear() }
}

function Get-PdfDialogImage($window) {
    $image = Find-RhwpId $window 'CurrentPagePdfImage'
    if (Test-VisibleControl $image) { return $image }
    $dialog = Find-RhwpId $window 'CurrentPagePdfPreview'
    if (-not (Test-VisibleControl $dialog)) { return }
    $property = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Image)
    return $dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $property)
}

function Read-VisiblePdfRaster($process, $image, [int] $pageNumber) {
    Assert-RhwpForeground $process
    $bounds = $image.Current.BoundingRectangle
    $area = [System.Drawing.Rectangle]::new([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Width, [int]$bounds.Height)
    $safeBounds = [System.Drawing.Rectangle]::Intersect([System.Windows.Forms.Screen]::FromRectangle($area).Bounds, $area)
    if ($safeBounds.Width -lt 170 -or $safeBounds.Height -lt 170) { throw 'PDF preview lacks a visible image surface.' }
    $bitmap = [System.Drawing.Bitmap]::new($safeBounds.Width, $safeBounds.Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try { $graphics.CopyFromScreen($safeBounds.Left, $safeBounds.Top, 0, 0, $safeBounds.Size) }
        finally { $graphics.Dispose() }
        $name = 'current-page-pdf-preview-' + $pageNumber + '.png'
        $path = [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $Evidence) $name))
        $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $white = 0
        $dark = 0
        $inkRows = 0
        $samples = 0
        for ($y = 8; $y -lt $bitmap.Height - 8; $y += 2) {
            $ink = 0
            for ($x = 8; $x -lt $bitmap.Width - 8; $x += 2) {
                $color = $bitmap.GetPixel($x, $y)
                $value = (0.2126 * $color.R + 0.7152 * $color.G + 0.0722 * $color.B)
                if ($value -gt 244) { $white++ }
                if ($value -lt 175) { $dark++; $ink++ }
                $samples++
            }
            if ($ink -ge 3) { $inkRows++ }
        }
        return [PSCustomObject]@{
            page = $pageNumber
            dimensions = "$($bitmap.Width)x$($bitmap.Height)"
            file = $name
            rasterSha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            darkSamples = $dark
            rowsWithDocumentInk = $inkRows
            whiteFraction = [Math]::Round($white / $samples, 4)
            inkObserved = ($white / $samples -gt 0.50 -and $dark -ge 35 -and $inkRows -ge 6)
        }
    }
    finally { $bitmap.Dispose() }
}

function Read-CurrentPagePreview($process, $window, [int] $pageNumber) {
    Click-ProbeControl $process (Find-RhwpId $window 'FileMenu')
    $window = Wait-RhwpState $process 'the native current-page PDF command is enabled' {
        param($w)
        (Find-MenuCommand $w '현재 쪽 PDF 미리보기').Current.IsEnabled
    } 10
    $command = Find-MenuCommand $window '현재 쪽 PDF 미리보기'
    $command.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $close = [System.Windows.Automation.ControlType]::Button
    $title = $pageNumber.ToString() + '쪽 PDF 미리보기'
    $label = [System.Windows.Automation.ControlType]::Text
    $window = Wait-RhwpState $process "page $pageNumber preview shows the actual raster image" {
        param($w)
        $dialog = Find-RhwpId $w 'CurrentPagePdfPreview'
        (($dialog -and $dialog.Current.Name -ceq $title) -or (Find-VisibleNamedControl $w $title $label)) -and
            (Find-VisibleNamedControl $w '닫기' $close) -and
            (Find-VisibleNamedControl $w '새 PDF 저장' $close) -and
            (Test-VisibleControl (Get-PdfDialogImage $w))
    } 30
    Start-Sleep -Milliseconds 250
    $result.previewPages += Read-VisiblePdfRaster $process (Get-PdfDialogImage $window) $pageNumber
    Click-ProbeControl $process (Find-VisibleNamedControl $window '닫기' $close)
    $null = Wait-RhwpState $process 'the PDF popup closed' {
        param($w)
        -not (Find-VisibleNamedControl $w $title $label) -and -not (Get-PdfDialogImage $w)
    } 10
}

try {
    $fixture = if ($Scenario -eq 'Context') { $TextFixture } else { $PdfFixture }
    $fixture = (Resolve-Path -LiteralPath $fixture).Path
    $result.fixtureSha256 = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash.ToLowerInvariant()
    $app = Start-RhwpProbe $exe $fixture
    $window = Open-ExactFixture $app ([IO.Path]::GetFileName($fixture))
    Set-RhwpForeground $app
    if ($ExpectedPaper) { $result.paper = $ExpectedPaper }
    $result.windowDpi = [RhwpPdfPreviewDpi]::GetDpiForWindow($app.MainWindowHandle)
    if ($Scenario -eq 'Context') {
        Test-RightClickContext $app $window
    }
    else {
        $visual = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
        if ($visual.Current.CanMaximize) {
            $visual.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
            Start-Sleep -Milliseconds 350
        }
        $result.previewPages = @()
        Read-CurrentPagePreview $app $window 1
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        Click-ProbeControl $app (Find-RhwpId $window 'ViewMenu')
        $window = Wait-RhwpState $app 'the second page navigation menu is available' {
            param($w)
            (Find-MenuCommand $w '다음 쪽').Current.IsEnabled
        } 10
        (Find-MenuCommand $window '다음 쪽').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $window = Wait-RhwpState $app 'the editor page marker moved to page 2' {
            param($w)
            (Find-RhwpId $w 'PagePosition').Current.Name -match '^2\s*/\s*'
        } 10
        Read-CurrentPagePreview $app $window 2
        if ($result.previewPages.Count -ne 2 -or
            $result.previewPages.rasterSha256[0] -ceq $result.previewPages.rasterSha256[1] -or
            @($result.previewPages | Where-Object { -not $_.inkObserved }).Count -ne 0) {
            throw 'The physical PDF dialogs did not show distinct nonblank first- and second-page document pixels.'
        }
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally { Write-RhwpEvidence $Evidence $result }
}
