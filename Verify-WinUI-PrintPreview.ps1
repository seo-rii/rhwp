[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run the physical print probe on the disposable Windows desktop.'
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class RhwpPrintFileEdit
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr SetEditText(IntPtr window, uint message, IntPtr unused, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr GetEditText(IntPtr window, uint message, IntPtr capacity, StringBuilder text);
}
'@

function Test-Visible($element) {
    return $element -and -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty
}

function Find-Controls($root, $type) {
    $property = [System.Windows.Automation.AutomationElement]::ControlTypeProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $type)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Test-Visible $_ }
}

function Find-Named($root, $type, [string] $name) {
    $named = Find-Controls $root $type | Where-Object { ($_.Current.Name.Trim().TrimEnd(':').Trim().Replace('&', '')) -eq $name } |
        Select-Object -First 1
    if ($named) { return $named }

    # Hosted Server can expose every real Win32 child as a Pane. Restrict the
    # fallback to known control IDs inside the already identified native dialog.
    $ids = @{ Print = '1'; Cancel = '2'; Pages = '1059'; 'Current Page' = '1058'; Save = '1' }
    if ($root.Current.ClassName -ne '#32770' -or -not $ids.ContainsKey($name)) { return }
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
        $_.Current.AutomationId -eq $ids[$name] -and
            ($_.Current.Name.Trim().TrimEnd(':').Trim().Replace('&', '')) -eq $name -and (Test-Visible $_)
    } | Select-Object -First 1
}

function Wait-Value([string] $description, [scriptblock] $probe, [int] $seconds = 12) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        try {
            $value = & $probe
            if ($value) { return $value }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out checking $description."
}

function Get-ForegroundElement {
    $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
    if ($handle -ne [IntPtr]::Zero) {
        return [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    }
}

function Click-Expected($control, [int] $processId) {
    if (-not (Test-Visible $control) -or -not $control.Current.IsEnabled -or $control.Current.ProcessId -ne $processId) {
        throw 'The expected clickable control is unavailable.'
    }
    $bounds = $control.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $processId)
}

function Is-EditControl($control) {
    return $control -and ($control.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit -or
        $control.Current.ClassName -eq 'Edit')
}

function Set-ExactValue($control, [string] $value) {
    $pattern = $null
    if (-not (Is-EditControl $control) -or -not $control.Current.IsEnabled) { throw 'A verified Edit input is unavailable.' }
    if ($control.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        $pattern.SetValue($value)
        if ($pattern.Current.Value -cne $value) { throw 'The dialog did not retain the exact requested value.' }
        return
    }
    $handle = [IntPtr]$control.Current.NativeWindowHandle
    if ($handle -eq [IntPtr]::Zero) { throw 'The native Edit peer has no verified HWND.' }
    $null = [RhwpPrintFileEdit]::SetEditText($handle, 0x000C, [IntPtr]::Zero, $value)
    $text = [Text.StringBuilder]::new(1024)
    $null = [RhwpPrintFileEdit]::GetEditText($handle, 0x000D, [IntPtr]1024, $text)
    if ($text.ToString() -cne $value) { throw 'The native dialog did not retain the exact requested value.' }
}

function Get-PrintSaveDialog {
    $window = Get-ForegroundElement
    if (-not $window -or $window.Current.Name -ne 'Save Print Output As') { return }
    if ($window.Current.ProcessId -ne $app.Id) {
        $process = Get-Process -Id $window.Current.ProcessId -ErrorAction SilentlyContinue
        if (-not $process -or $process.ProcessName -notin @('splwow64', 'spoolsv', 'PrintIsolationHost', 'PrintDialog', 'PrintFilterPipelineSvc') -or
            (Split-Path -Parent $process.Path) -notin @("$env:WINDIR\System32", "$env:WINDIR\SysWOW64", $env:WINDIR)) { return }
        $signature = Get-AuthenticodeSignature -LiteralPath $process.Path
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Microsoft') { return }
    }
    $filename = Find-RhwpId $window '1001'
    $save = Find-Named $window ([System.Windows.Automation.ControlType]::Button) 'Save'
    if ((Is-EditControl $filename) -and $save) {
        return $window
    }
}

function Get-ComboSelection($combo) {
    if (-not $combo) { return }
    $pattern = $null
    if (-not $combo.TryGetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern, [ref]$pattern)) {
        return
    }
    $selected = @($pattern.Current.GetSelection())
    if ($selected.Count -eq 1) { return $selected[0].Current.Name }
}

function Select-Choice($window, [string] $id, [string] $choice) {
    $combo = Wait-Value "the active $id control" {
        $element = Find-RhwpId $window $id
        if ((Test-Visible $element) -and $element.Current.IsEnabled) { return $element }
    }
    if ((Get-ComboSelection $combo) -ne $choice) {
        $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $item = Wait-Value "the exact $id option" {
            $condition = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::NameProperty, $choice)
            $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
                Where-Object { (Test-Visible $_) -and $_.Current.ProcessId -eq $app.Id } |
                Select-Object -First 1
        }
        Click-Expected $item $app.Id
    }
    $null = Wait-Value "the exact selected $id option" {
        (Get-ComboSelection (Find-RhwpId $window $id)) -eq $choice
    }
}

function Get-ReadyPreview($window, [int] $number, [int] $count) {
    $label = Find-RhwpId $window 'PrintPreviewPageNumber'
    $image = Find-RhwpId $window 'PrintPreviewImage'
    $media = Find-RhwpId $window 'PrintPreviewPaper'
    if ($label -and $label.Current.Name -eq "$number / ${count}쪽" -and (Test-Visible $image) -and
        $media -and $media.Current.Name -match '^용지 [0-9.,]+ × [0-9.,]+ mm$') {
        return $media.Current.Name
    }
}

function Reveal-Preview($window) {
    $dialog = Find-RhwpId $window 'PrintPreviewDialog'
    if (-not $dialog) { return $false }
    $namedScroller = Find-RhwpId $dialog 'PrintPreviewScroll'
    $scrollers = if ($namedScroller) { @($namedScroller) } else { @(Find-RhwpClass $dialog 'ScrollViewer') }
    foreach ($scroller in $scrollers) {
        $pattern = $null
        if ($scroller.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and
            $pattern.Current.VerticallyScrollable -and $pattern.Current.VerticalScrollPercent -lt 100) {
            $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100)
            return $true
        }
    }
    return $false
}

$app = $null
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    applicationSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant()
    ctrlP = $false
    fileMenu = $false
    pageNavigation = $false
    canceledViaEscape = $false
    customRange = $false
    virtualOutput = 'unavailable'
}

try {
    $queue = $null
    if ((Get-Service -Name Spooler -ErrorAction SilentlyContinue).Status -eq 'Running') {
        $queue = Get-CimInstance -ClassName Win32_Printer -Filter "Name = 'Microsoft Print to PDF'" |
            Where-Object { $_.DriverName -eq 'Microsoft Print To PDF' -and $_.Local -and -not $_.Network -and
                $_.PortName -eq 'PORTPROMPT:' } | Select-Object -First 1
    }
    if ($queue) { $result.virtualQueue = @{ name = $queue.Name; driver = $queue.DriverName; port = $queue.PortName } }

    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'document first paint for printing' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $page = Find-RhwpId $w 'PagePosition'
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and $status -and
            [string]::IsNullOrEmpty($status.Current.Name) -and $page -and $page.Current.Name -match '1\s*/\s*2'
    } 35
    $cleanTitle = $app.MainWindowTitle
    $buttonType = [System.Windows.Automation.ControlType]::Button
    Set-RhwpForeground $app
    $visual = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$visual) -and
        $visual.Current.CanMaximize) {
        $visual.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        $null = Wait-Value 'the preview test window is maximized' {
            $visual.Current.WindowVisualState -eq [System.Windows.Automation.WindowVisualState]::Maximized
        }
    }
    $result.editorBounds = $window.Current.BoundingRectangle.ToString()
    Send-RhwpKeys $app @(0x11, 0x50)
    $result.initialPaper = Wait-Value 'Ctrl+P first-page print raster and paper size' { Get-ReadyPreview $window 1 2 } 28
    $result.ctrlP = $true
    Click-Expected (Find-RhwpId $window 'PrintPreviewNextPage') $app.Id
    $null = Wait-Value 'second-page print raster' { Get-ReadyPreview $window 2 2 } 18
    Click-Expected (Find-RhwpId $window 'PrintPreviewPreviousPage') $app.Id
    $null = Wait-Value 'first-page print raster after going back' { Get-ReadyPreview $window 1 2 } 18
    $result.pageNavigation = $true
    Send-RhwpKeys $app @(0x1B)
    $null = Wait-Value 'Escape dismissed the keyboard-opened print dialog without editing' {
        $app.Refresh()
        -not (Test-Visible (Find-RhwpId $window 'PrintPreviewDialog')) -and
            $app.MainWindowTitle -ceq $cleanTitle
    }
    $result.canceledViaEscape = $true

    Click-Expected (Find-RhwpId $window 'FileMenu') $app.Id
    $command = Wait-Value 'the File menu print preview command' {
        $item = Find-RhwpId $window 'PrintPreviewMenu'
        if ((Test-Visible $item) -and $item.Current.IsEnabled) { return $item }
    }
    Click-Expected $command $app.Id
    $null = Wait-Value 'File menu first-page print raster' { Get-ReadyPreview $window 1 2 } 20
    $result.fileMenu = $true
    if ($queue) {
        Select-Choice $window 'PrintPreviewPrinter' $queue.Name
        $result.virtualPaper = Wait-Value 'virtual printer first-page raster' { Get-ReadyPreview $window 1 2 } 20
    }
    Select-Choice $window 'PrintPreviewRange' '직접 지정'
    $field = Wait-Value 'the app print range field' {
        $item = Find-RhwpId $window 'PrintPreviewCustomRange'
        if (Test-Visible $item) { return $item }
    }
    Set-ExactValue $field '2'
    $result.rangeRendersAndEnablesPrint = $false
    if ($queue) {
        $null = Wait-Value 'the custom range raster is ready for printing' {
            $counter = Find-RhwpId $window 'PrintPreviewPageNumber'
            $print = Find-Named $window $buttonType '인쇄'
            $counter -and $counter.Current.Name -eq '2 / 2쪽' -and $print -and $print.Current.IsEnabled
        } 18
        $result.rangeRendersAndEnablesPrint = $true
    }
    $result.revealedPreviewByScrolling = $false
    $result.selectedRangePaper = Wait-Value 'the printed page 2 preview' {
        $ready = Get-ReadyPreview $window 2 2
        if ($ready) { return $ready }
        if (-not $result.revealedPreviewByScrolling) {
            $result.revealedPreviewByScrolling = Reveal-Preview $window
        }
    } 18
    if ((Find-RhwpId $window 'PrintPreviewNextPage').Current.IsEnabled -or
        (Find-RhwpId $window 'PrintPreviewPreviousPage').Current.IsEnabled) {
        throw 'Page navigation must stay within the selected one-page range.'
    }
    $result.customRange = $true

    if ($queue) {
        $result.submittedPrinter = Wait-Value 'the virtual queue remains selected on submission' {
            $selected = Get-ComboSelection (Find-RhwpId $window 'PrintPreviewPrinter')
            if ($selected -ceq $queue.Name) { return $selected }
        }
        $print = Find-Named $window $buttonType '인쇄'
        Click-Expected $print $app.Id
        $save = Wait-Value 'the output prompt for the verified virtual printer' { Get-PrintSaveDialog } 35
        $outputDir = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Evidence))
        $null = [IO.Directory]::CreateDirectory($outputDir)
        $output = Join-Path $outputDir ('printed-preview-page-2-' + [Guid]::NewGuid().ToString('N') + '.pdf')
        Set-ExactValue (Find-RhwpId $save '1001') $output
        Click-Expected (Find-Named $save $buttonType 'Save') $save.Current.ProcessId
        $null = Wait-RhwpState $app 'the GDI job from preview was sent to the virtual printer' {
            param($w)
            $status = Find-RhwpId $w 'DocumentStatus'
            $status -and $status.Current.Name -eq '인쇄 작업을 프린터로 보냈습니다.'
        } 45
        $file = Wait-Value 'the completed PDF from the selected preview page' {
            if (Test-Path -LiteralPath $output) {
                $content = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($output))
                if ($content.StartsWith('%PDF-') -and $content.TrimEnd().EndsWith('%%EOF')) {
                    Get-Item -LiteralPath $output
                }
            }
        } 20
        $content = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($file.FullName))
        $pageCount = [Regex]::Matches($content, '/Type\s*/Page(?!s)\b').Count
        if ($pageCount -ne 1) { throw 'The selected one-page range did not print exactly one page.' }
        $result.virtualOutput = 'PDF produced'
        $result.virtualPdf = @{ file = $file.Name; bytes = $file.Length; pageCount = $pageCount;
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    }
    else {
        Send-RhwpKeys $app @(0x1B)
    }

    $null = Wait-Value 'preview returned to the editor' {
        -not (Test-Visible (Find-RhwpId $window 'PrintPreviewImage'))
    }
    $app.Refresh()
    $result.documentUnchanged = $app.MainWindowTitle -ceq $cleanTitle -and
        (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $result.fixtureSha256
    if (-not $result.documentUnchanged) { throw 'Opening the print preview or printing changed the document.' }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($window) {
        try {
            $result.controls = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
                    $_.Current.AutomationId -like 'PrintPreview*' -or $_.Current.AutomationId -eq 'DocumentStatus'
                } | ForEach-Object {
                    @{ name = $_.Current.Name; id = $_.Current.AutomationId; visible = (Test-Visible $_)
                       enabled = $_.Current.IsEnabled; bounds = $_.Current.BoundingRectangle.ToString() }
                })
            $print = Find-Named $window $buttonType '인쇄'
            if ($print) { $result.printButtonEnabled = $print.Current.IsEnabled }
            $foreground = Get-ForegroundElement
            if ($foreground) {
                $result.foreground = @{ name = $foreground.Current.Name; class = $foreground.Current.ClassName
                    process = $foreground.Current.ProcessId }
            }
        }
        catch { $result.diagnosticError = $_.Exception.Message }
    }
    throw
}
finally {
    try {
        if ($app -and -not $app.HasExited -and $window -and $result.status -ne 'passed') {
            try {
                $preview = Find-RhwpId $window 'PrintPreviewDialog'
                if ((Test-Visible $preview) -and [RhwpAcceptanceInput]::GetForegroundWindow() -eq $app.MainWindowHandle) {
                    Send-RhwpKeys $app @(0x1B)
                    Start-Sleep -Milliseconds 220
                }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
    }
    finally {
        try { $result.cleanExit = Stop-RhwpProbe $app }
        finally { Write-RhwpEvidence $Evidence $result }
    }
}
