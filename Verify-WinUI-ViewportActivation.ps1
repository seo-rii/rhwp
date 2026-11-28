[CmdletBinding(DefaultParameterSetName = 'Probe')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Probe')][string] $AppPath,
    [Parameter(Mandatory, ParameterSetName = 'Probe')][string] $BlankHwpx,
    [Parameter(Mandatory, ParameterSetName = 'Probe')][string] $Evidence,
    [Parameter(ParameterSetName = 'Probe')][switch] $VerifyFullScreen,
    [Parameter(Mandatory, ParameterSetName = 'Auxiliary')][switch] $Auxiliary
)

$ErrorActionPreference = 'Stop'
if ($Auxiliary) {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $form = [Windows.Forms.Form]::new()
    try {
        $form.Text = 'RHWP viewport probe auxiliary window'
        $form.StartPosition = [Windows.Forms.FormStartPosition]::Manual
        $form.Location = [Drawing.Point]::new(24, 24)
        $form.ClientSize = [Drawing.Size]::new(160, 55)
        $form.TopMost = $true
        [Windows.Forms.Application]::Run($form)
    }
    finally { $form.Dispose() }
    exit 0
}

. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpViewportWindow
{
    [DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr window);
}
'@

function New-ViewportFixture([string] $source, [string] $destination) {
    Copy-Item -LiteralPath $source -Destination $destination
    $document = [IO.Compression.ZipFile]::Open($destination, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $document.GetEntry('Contents/section0.xml')
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml] $section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $root = $section.DocumentElement
        $first = $root.FirstChild
        $paragraphNamespace = $first.NamespaceURI
        $namespaces = [Xml.XmlNamespaceManager]::new($section.NameTable)
        $namespaces.AddNamespace('hp', $paragraphNamespace)
        $first.SelectSingleNode('hp:run/hp:t', $namespaces).InnerText = '946270'
        [void] $first.RemoveChild($first.SelectSingleNode('hp:linesegarray', $namespaces))
        for ($index = 2; $index -le 6; $index++) {
            $paragraph = $first.CloneNode($false)
            $paragraph.SetAttribute('id', (3121190097 + $index).ToString())
            $paragraph.SetAttribute('pageBreak', '1')
            $run = $section.CreateElement('hp', 'run', $paragraphNamespace)
            $run.SetAttribute('charPrIDRef', '0')
            $text = $section.CreateElement('hp', 't', $paragraphNamespace)
            if ($index -eq 6) { $text.InnerText = '638551' }
            [void] $run.AppendChild($text)
            [void] $paragraph.AppendChild($run)
            [void] $root.AppendChild($paragraph)
        }
        $entry.Delete()
        $replacement = $document.CreateEntry('Contents/section0.xml')
        $stream = $replacement.Open()
        try { $section.Save($stream) }
        finally { $stream.Dispose() }
    }
    finally { $document.Dispose() }
}

function Read-Viewport($window) {
    $viewport = Find-RhwpId $window 'DocumentViewport'
    $position = Find-RhwpId $window 'PagePosition'
    if (-not $viewport -or -not $position -or $position.Current.Name -notmatch '^(\d+)\s*/\s*(\d+)') { return }
    $page = [int] $Matches[1]
    $count = [int] $Matches[2]
    $scroll = $null
    if (-not $viewport.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $scroll)) { return }
    $value = $scroll.Current
    if (-not $value.VerticallyScrollable -or $value.VerticalViewSize -le 0) { return }
    $rect = $viewport.Current.BoundingRectangle
    if ($rect.Height -le 0) { return }
    if ($script:extentEstimate -eq 0) {
        $script:extentEstimate = $rect.Height / ($value.VerticalViewSize / 100)
    }
    # Both ScrollPattern percentages use the actual scrollable viewport. The
    # bounding rectangle can include a horizontal scrollbar during resizing.
    $offsetPercent = (1 - $value.VerticalViewSize / 100) * $value.VerticalScrollPercent
    $top = $script:extentEstimate * $offsetPercent / 100
    [PSCustomObject] @{
        page = $page
        count = $count
        topPx = [Math]::Round($top, 2)
        verticalPercent = [Math]::Round($value.VerticalScrollPercent, 4)
        verticalViewSizePercent = [Math]::Round($value.VerticalViewSize, 4)
        offsetPercentOfExtent = [Math]::Round($offsetPercent, 4)
        viewportHeightPx = $rect.Height
        viewportWidthPx = $rect.Width
        x = [int] ($rect.Left + $rect.Width / 2)
        y = [int] ($rect.Top + $rect.Height / 2)
    }
}

function Wait-Viewport([string] $stage, [scriptblock] $when) {
    $samples = [Collections.Generic.List[object]]::new()
    $null = Wait-RhwpState $app $stage {
        param($window)
        $state = Read-Viewport $window
        if ($state) {
            $samples.Add($state)
            if ($samples.Count -ge 4 -and (& $when $state)) {
                $earlier = $samples[$samples.Count - 4]
                return $state.page -eq $earlier.page -and $state.viewportHeightPx -eq $earlier.viewportHeightPx -and
                    [Math]::Abs($state.topPx - $earlier.topPx) -le 1
            }
        }
        return $false
    } 20
    return $samples[$samples.Count - 1]
}

function Wait-Foreground($process) {
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -eq $process.MainWindowHandle) { return }
        Start-Sleep -Milliseconds 75
    }
    throw "Expected process $($process.Id) to own the foreground window."
}

function Read-FocusId {
    $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
    if ($focus -and $focus.Current.ProcessId -eq $app.Id) { return $focus.Current.AutomationId }
    return ''
}

function Get-Window($process) {
    return [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
}

function Scroll-ToBlankPage {
    $state = Wait-Viewport 'viewport available for wheel input' { param($v) $v.count -eq 6 }
    if ($state.page -ge 3 -and $state.page -le 4) { return $state }
    for ($index = 0; $index -lt 24; $index++) {
        Assert-RhwpForeground $app
        $delta = if ($state.page -gt 4) { 360 } else { -360 }
        [RhwpAcceptanceInput]::Wheel($state.x, $state.y, $app.Id, $delta)
        Start-Sleep -Milliseconds 180
        $state = Read-Viewport (Get-Window $app)
        if ($state.page -ge 3 -and $state.page -le 4) { break }
    }
    return Wait-Viewport 'settled physical scroll to an interior blank page' {
        param($v) $v.page -ge 3 -and $v.page -le 4
    }
}

function Compare-Viewport([string] $stage, $before, $after) {
    $drift = [Math]::Round($after.topPx - $before.topPx, 2)
    $same = $before.page -eq $after.page -and [Math]::Abs($drift) -le 8
    $proof.transitions.Add([PSCustomObject] @{
        stage = $stage
        before = $before
        after = $after
        driftPx = $drift
        preserved = $same
        focusAfter = (Read-FocusId)
    })
    if (-not $same) { $proof.failures.Add("$stage moved the viewport by $drift px") }
}

function Switch-ToAuxiliary {
    $bounds = (Get-Window $aux).Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int] ($bounds.Left + $bounds.Width / 2),
        [int] ($bounds.Top + $bounds.Height / 2), $aux.Id)
    Wait-Foreground $aux
}

function Change-WindowState([bool] $maximize) {
    $command = if ($maximize) { 3 } else { 9 }
    if (-not [RhwpViewportWindow]::ShowWindowAsync($app.MainWindowHandle, $command)) {
        throw 'ShowWindowAsync did not accept the requested window state.'
    }
    $null = Wait-RhwpState $app 'requested native window state' {
        ([RhwpViewportWindow]::IsZoomed($app.MainWindowHandle) -eq $maximize) -and
            -not [RhwpViewportWindow]::IsIconic($app.MainWindowHandle)
    } 10
    Wait-Foreground $app
}

$proof = [ordered] @{
    status = 'setup-failed'
    source = $env:RHWP_APP_SOURCE
    transitions = [Collections.Generic.List[object]]::new()
    failures = [Collections.Generic.List[string]]::new()
}
$app = $null
$aux = $null
$scratch = $null
$script:extentEstimate = 0
try {
    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $proof.sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-viewport-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($scratch)
    $fixture = Join-Path $scratch 'viewport-focus-probe.hwpx'
    New-ViewportFixture (Resolve-Path -LiteralPath $BlankHwpx).Path $fixture
    $app = Start-RhwpProbe $exe $fixture
    $window = Wait-RhwpState $app 'first page of the controlled six-page fixture' {
        param($w)
        $state = Read-Viewport $w
        $state -and $state.page -eq 1 -and $state.count -eq 6 -and
            @(Read-RhwpParagraphs $w) -ccontains '946270'
    } 60
    Set-RhwpForeground $app
    Change-WindowState $false
    $window = Get-Window $app
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $text = Find-RhwpClass $canvas 'DocumentParagraph' |
        Where-Object { $_.Current.Name -ceq '946270' } | Select-Object -First 1
    $bounds = $text.Current.BoundingRectangle
    if ($bounds.Width -lt 8 -or $bounds.Height -lt 8) { throw 'First-page caret marker has no usable bounds.' }
    [RhwpAcceptanceInput]::Click([int] ($bounds.Left + $bounds.Width / 2),
        [int] ($bounds.Top + $bounds.Height / 2), $app.Id)
    $null = Wait-RhwpState $app 'direct editor owns the first-page edit caret' { Test-RhwpFocus $app 'DirectEditorInput' }
    $proof.initialCaretPage = 1
    $proof.initial = Wait-Viewport 'first-page editing settled' { param($v) $v.page -eq 1 }

    $aux = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList @(
        '-NoLogo', '-NoProfile', '-Sta', '-WindowStyle', 'Hidden', '-File', ('"{0}"' -f $PSCommandPath), '-Auxiliary'
    ) -WindowStyle Hidden -PassThru
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $aux.Refresh()
        if ($aux.HasExited) { throw "Auxiliary window process exited with code $($aux.ExitCode)." }
        if ($aux.MainWindowTitle -ceq 'RHWP viewport probe auxiliary window') { break }
        Start-Sleep -Milliseconds 100
    }
    if ($aux.MainWindowHandle -eq [IntPtr]::Zero) { throw 'Auxiliary window did not appear.' }
    Set-RhwpForeground $app

    for ($cycle = 1; $cycle -le 3; $cycle++) {
        $before = Scroll-ToBlankPage
        Switch-ToAuxiliary
        $away = Wait-Viewport "cycle $cycle deactivated" { param($v) $true }
        Compare-Viewport "cycle $cycle deactivated" $before $away
        [RhwpAcceptanceInput]::Press([UInt16[]] @(0x12, 0x09))
        Wait-Foreground $app
        $after = Wait-Viewport "cycle $cycle Alt+Tab reactivated" { param($v) $true }
        Compare-Viewport "cycle $cycle Alt+Tab reactivated" $before $after

        $before = Scroll-ToBlankPage
        Change-WindowState $true
        $after = Wait-Viewport "cycle $cycle maximized" {
            param($v) $v.viewportHeightPx -gt $before.viewportHeightPx + 30
        }
        Compare-Viewport "cycle $cycle maximized" $before $after

        $before = Scroll-ToBlankPage
        Switch-ToAuxiliary
        [RhwpAcceptanceInput]::Press([UInt16[]] @(0x12, 0x09))
        Wait-Foreground $app
        $after = Wait-Viewport "cycle $cycle Alt+Tab reactivated while maximized" { param($v) $true }
        Compare-Viewport "cycle $cycle Alt+Tab reactivated while maximized" $before $after

        $before = Scroll-ToBlankPage
        Change-WindowState $false
        $after = Wait-Viewport "cycle $cycle restored" {
            param($v) $v.viewportHeightPx -lt $before.viewportHeightPx - 30
        }
        Compare-Viewport "cycle $cycle restored" $before $after
    }

    if ($VerifyFullScreen) {
        $before = Scroll-ToBlankPage
        Send-RhwpKeys $app @(0x7A)
        $after = Wait-Viewport 'F11 enters full screen' {
            param($v) $v.viewportHeightPx -gt $before.viewportHeightPx + 30
        }
        Compare-Viewport 'F11 entered full screen' $before $after
        Send-RhwpKeys $app @(0x7A)
        $restored = Wait-Viewport 'F11 returns to the editor window' {
            param($v) [Math]::Abs($v.viewportHeightPx - $before.viewportHeightPx) -le 4
        }
        Compare-Viewport 'F11 returned to the editor window' $before $restored
    }

    $before = Scroll-ToBlankPage
    Send-RhwpKeys $app @(0x11, 0x46)
    $null = Wait-RhwpState $app 'Ctrl+F opens and focuses document search' {
        param($w)
        $query = Find-RhwpId $w 'SearchQuery'
        $query -and -not $query.Current.IsOffscreen -and (Test-RhwpFocus $app 'SearchQuery')
    } 10
    $after = Wait-Viewport 'document search open without a query' { param($v) $true }
    Compare-Viewport 'Ctrl+F opened document search' $before $after
    Send-RhwpKeys $app @(0x1B)
    $null = Wait-RhwpState $app 'Escape closes document search and returns editing focus' {
        param($w)
        $query = Find-RhwpId $w 'SearchQuery'
        (-not $query -or $query.Current.IsOffscreen) -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 10
    $after = Wait-Viewport 'document search closed without a query' { param($v) $true }
    Compare-Viewport 'Escape closed document search' $before $after

    $proof.beforeCaretFollow = Scroll-ToBlankPage
    if ((Read-FocusId) -cne 'DirectEditorInput') {
        $proof.failures.Add('The document editor did not regain keyboard focus.')
    }
    else {
        Send-RhwpDigits $app '8'
        try {
            $null = Wait-RhwpState $app 'typed digit committed' { $app.MainWindowTitle.Contains(' * ') } 10
            $proof.afterCaretFollow = Wait-Viewport 'view after explicit typing' { param($v) $true }
            $proof.typingRevealedCaret = $proof.afterCaretFollow.page -eq 1

            # Save to the disposable input to read the actual edit without assuming
            # where inside the first paragraph the pointer placed the caret.
            Send-RhwpKeys $app @(0x11, 0x53)
            $null = Wait-RhwpState $app 'saved scratch edit' { -not $app.MainWindowTitle.Contains(' * ') } 10
            $savedDocument = [IO.Compression.ZipFile]::OpenRead($fixture)
            try {
                $reader = [IO.StreamReader]::new($savedDocument.GetEntry('Contents/section0.xml').Open())
                try { [xml] $savedSection = $reader.ReadToEnd() }
                finally { $reader.Dispose() }
                $firstParagraph = $savedSection.DocumentElement.SelectSingleNode("*[local-name()='p']")
                $content = ($firstParagraph.SelectNodes(".//*[local-name()='t']") | ForEach-Object InnerText) -join ''
                $proof.editedParagraph = $content
                if ($content.Length -ne 7 -or $content.Replace('8', '') -cne '946270') {
                    throw "Typed digit did not land at the original first-page caret. Text: $content"
                }
            }
            finally { $savedDocument.Dispose() }
        }
        catch { $proof.failures.Add($_.Exception.Message) }
    }

    if ($proof.failures.Count -gt 0) {
        $proof.status = 'regression'
        throw ($proof.failures -join ', ')
    }
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    Write-RhwpEvidence $Evidence $proof
    if ($aux) {
        if (-not $aux.HasExited) {
            [void] $aux.CloseMainWindow()
            if (-not $aux.WaitForExit(3000)) { $aux.Kill() }
        }
        $aux.Dispose()
    }
    if ($app) { $null = Stop-RhwpProbe $app }
    if ($scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
