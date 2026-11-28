[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $ObserveOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This physical clipboard probe is for the disposable Windows runner only.'
}

$expected = '안녕 Hello 123'
$sentinel = 'rhwp-unmodified-probe-' + [Guid]::NewGuid().ToString('N')
$app = $null
$result = [ordered] @{
    status = 'failed'
    expected = $expected
    executableSha256 = (Get-FileHash -LiteralPath $AppPath -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Find-TestParagraph($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object { $_.Current.Name -ceq $expected } | Select-Object -First 1
    }
}

try {
    $resolved = (Resolve-Path -LiteralPath $Fixture).Path
    $app = Start-RhwpProbe ((Resolve-Path -LiteralPath $AppPath).Path) $resolved
    $window = Wait-RhwpState $app 'the known native fixture paragraph' { param($w) Find-TestParagraph $w } 30
    $pattern = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($pattern.Current.CanMaximize) {
        $pattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Milliseconds 400
    }
    Set-RhwpForeground $app
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $text = (Find-TestParagraph $window).Current.BoundingRectangle
    $page = (Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
    $viewport = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    $x = [int][Math]::Floor($text.Left)
    $y = [int][Math]::Round($text.Top + $text.Height / 2)
    $outside = [int][Math]::Min($page.Right + 30, $viewport.Right - 12)
    if ($text.IsEmpty -or $text.Width -lt 30 -or $outside -lt $page.Right + 10 -or
        $x -le $page.Left -or $y -le $viewport.Top -or $y -ge $viewport.Bottom) {
        throw 'The fixture paragraph and a deterministic physical margin beside the document are not exposed.'
    }
    $result.start = @{ x = $x; y = $y }
    $result.outsidePageX = $outside
    $result.canvasEdgeX = $page.Right

    [System.Windows.Forms.Clipboard]::SetText($sentinel)
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::JumpDrag($x, $y, $app.Id, $outside, $y)
    $null = Wait-RhwpState $app 'native document editing focus after captured drag' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 8
    Start-Sleep -Milliseconds 250
    Send-RhwpKeys $app @(0x11, 0x43) # Ctrl+C
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        Start-Sleep -Milliseconds 80
        $copied = [System.Windows.Forms.Clipboard]::GetText()
    } while ($copied -ceq $sentinel -and [DateTime]::UtcNow -lt $deadline)
    $result.clipboardUpdated = $copied -cne $sentinel
    $result.copied = if ($result.clipboardUpdated) { $copied }
    $result.status = if ($copied -ceq $expected) { 'passed' } else { 'selection-incomplete' }
    if (-not $ObserveOnly -and $result.status -ne 'passed') { throw 'The captured margin drag did not select the complete paragraph.' }
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    if ($app) { $result.closed = Stop-RhwpProbe $app }
    [System.Windows.Forms.Clipboard]::Clear()
    Write-RhwpEvidence $Evidence $result
}
