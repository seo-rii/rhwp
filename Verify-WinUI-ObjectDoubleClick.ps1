[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Geometry,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $Helpers = (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
)

$ErrorActionPreference = 'Stop'
. $Helpers
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpObjectDoubleClick
{
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();

    public static IntPtr Owner(IntPtr window) { return GetWindow(window, 4); }
}
'@

function Find-TableCell($window, [int] $index, [string] $text) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.Name -ceq $text -and $_.Current.AutomationId -match ":t[0-9]+:c${index}:p0$" -and
                -not $_.Current.IsOffscreen
        } | Select-Object -First 1
    }
}

function Locate-ScreenPoint($window, [double] $x, [double] $y) {
    $cell = Find-TableCell $window 0 '1'
    if (-not $cell) { throw 'The verified native table text bounds are unavailable.' }
    $rect = $cell.Current.BoundingRectangle
    $scale = $rect.Height / $geometryData.cell.height
    if ($rect.IsEmpty -or $scale -le 0) { throw 'The visible table cell has invalid bounds.' }
    [PSCustomObject]@{
        x = [int][Math]::Round($rect.Left + ($x - $geometryData.cell.x) * $scale)
        y = [int][Math]::Round($rect.Top + ($y - $geometryData.cell.y) * $scale)
    }
}

function Send-DoubleClick([int] $x, [int] $y) {
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click($x, $y, $app.Id)
    Start-Sleep -Milliseconds 80
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click($x, $y, $app.Id)
}

function Check-ObjectProperties($point, [string] $title, [string] $status, [string[]] $controls) {
    $editorHandle = $app.MainWindowHandle
    [RhwpAcceptanceInput]::Click($point.x, $point.y, $app.Id)
    $null = Wait-RhwpState $app "a single click selects $title without opening a dialog" {
        param($w)
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $editorHandle -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $status -and
            -not $app.MainWindowTitle.Contains(' * ')
    } 15
    Start-Sleep -Milliseconds ([RhwpObjectDoubleClick]::GetDoubleClickTime() + 50)

    Send-DoubleClick $point.x $point.y
    $null = Wait-RhwpState $app "a double click opens the owned $title property window" {
        $foreground = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ([RhwpObjectDoubleClick]::Owner($foreground) -ne $editorHandle) { return $false }
        $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($foreground)
        if ($dialog.Current.ProcessId -ne $app.Id -or $dialog.Current.Name -cne $title) { return $false }
        foreach ($control in $controls + @('PropertyClose', 'PropertyApply')) {
            $field = Find-RhwpId $dialog $control
            if (-not $field -or -not $field.Current.IsEnabled) { return $false }
        }
        return $true
    } 15

    $dialogHandle = [RhwpAcceptanceInput]::GetForegroundWindow()
    $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($dialogHandle)
    $close = Find-RhwpId $dialog 'PropertyClose'
    $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-RhwpState $app "cancel restores the selected object for $title" {
        param($w)
        -not [RhwpObjectDoubleClick]::IsWindow($dialogHandle) -and
            [RhwpAcceptanceInput]::GetForegroundWindow() -eq $editorHandle -and
            (Find-RhwpId $w 'NewDocument').Current.IsEnabled -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $status -and
            (Test-RhwpFocus $app 'DocumentCanvas') -and -not $app.MainWindowTitle.Contains(' * ')
    } 15
    [PSCustomObject]@{ title = $title; selectedStatus = $status; controls = $controls; canceled = $true; point = $point }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$source = (Resolve-Path -LiteralPath $Fixture).Path
$geometryData = Get-Content -LiteralPath $Geometry -Raw | ConvertFrom-Json
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-object-double-click-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$result = [ordered]@{
    status = 'failed'
    applicationSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    sourceRevision = $env:RHWP_APP_SOURCE
    fixtureSha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
}

try {
    Copy-Item -LiteralPath $source -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the fixture opens with visible table cell text' {
        param($w)
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and
            (Find-TableCell $w 0 '1') -and (Find-RhwpId $w 'DocumentStatus').Current.Name -eq ''
    } 35
    Set-RhwpForeground $app

    $table = $geometryData.table
    $cell = $geometryData.cell
    $border = Locate-ScreenPoint $window ($table.x + 1) ($cell.y + $cell.height / 2)
    $result.table = Check-ObjectProperties $border '표 속성' '표 전체 선택됨 (1행 × 2열)' @(
        'TableObjectPageBreak', 'TableObjectRepeatHeader'
    )

    $picture = $geometryData.picture
    $center = Locate-ScreenPoint $window ($picture.x + $picture.width / 2) ($picture.y + $picture.height / 2)
    $result.picture = Check-ObjectProperties $center '그림 속성' '그림 선택됨' @('PictureWidth', 'PictureHeight', 'PictureKeepAspect')

    $neighbor = Find-TableCell $window 1 '이웃'
    if (-not $neighbor) { throw 'The interior text of the second cell is unavailable.' }
    $rect = $neighbor.Current.BoundingRectangle
    if ($rect.IsEmpty) { throw 'The second cell text bounds are invalid.' }
    Send-DoubleClick ([int][Math]::Round($rect.Left + $rect.Width / 2)) ([int][Math]::Round($rect.Top + $rect.Height / 2))
    $null = Wait-RhwpState $app 'the cell double click activates text editing' {
        param($w) (Test-RhwpFocus $app 'DirectEditorInput') -and (Find-RhwpId $w 'NewDocument').Current.IsEnabled
    } 15

    $sentinel = 'rhwp-double-click-' + [Guid]::NewGuid().ToString('N')
    [System.Windows.Forms.Clipboard]::SetText($sentinel)
    try {
        Send-RhwpKeys $app @(0x11, 0x43)
        $null = Wait-RhwpState $app 'copy returns the word selected inside the table cell' {
            [System.Windows.Forms.Clipboard]::GetText() -ceq '이웃'
        } 15
        $result.selectedCellWord = [System.Windows.Forms.Clipboard]::GetText()
    }
    finally { [System.Windows.Forms.Clipboard]::Clear() }

    $result.savedFixtureUnchanged = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $result.fixtureSha256
    if (-not $result.savedFixtureUnchanged -or $app.MainWindowTitle.Contains(' * ')) {
        throw 'Selection gestures or cancel changed the document.'
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { $result.cleanExit = Stop-RhwpProbe $app }
    finally {
        Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $result
    }
}
