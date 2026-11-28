[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Geometry,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RhwpObjectDeletionWindow
{
    private const uint GwOwner = 4;

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);

    public static IntPtr Owner(IntPtr window) { return GetWindow(window, GwOwner); }
}
'@

function Read-Contents([string] $path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('Contents/section0.xml').Open())
        try { [xml]$section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $body = $section.SelectNodes("/*[local-name()='sec']/*[local-name()='p']/*[local-name()='run']/*[local-name()='t']")
        [PSCustomObject]@{
            tables = $section.SelectNodes("//*[local-name()='tbl']").Count
            pictures = $section.SelectNodes("//*[local-name()='pic']").Count
            body = ($body | ForEach-Object InnerText) -join ''
        }
    }
    finally { $zip.Dispose() }
}

function Get-FirstCell($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.Name -ceq '1' -and $_.Current.AutomationId -match ':t[0-9]+:c0:p0$' -and
                -not $_.Current.IsOffscreen
        } | Select-Object -First 1
    }
}

function Locate-ScreenPoint($window, [double] $x, [double] $y) {
    $cell = Get-FirstCell $window
    if (-not $cell) { throw 'The verified native table text bounds are unavailable.' }
    $rect = $cell.Current.BoundingRectangle
    $scale = $rect.Height / $geometryData.cell.height
    if ($rect.IsEmpty -or $scale -le 0) { throw 'The visible table cell has invalid bounds.' }
    [PSCustomObject]@{
        x = [int][Math]::Round($rect.Left + ($x - $geometryData.cell.x) * $scale)
        y = [int][Math]::Round($rect.Top + ($y - $geometryData.cell.y) * $scale)
    }
}

function Invoke-Save($window) {
    $previousHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash
    $save = Find-RhwpId $window 'SaveDocument'
    $save.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-RhwpState $app 'the exact updated document copy saves' {
        -not $app.MainWindowTitle.Contains(' * ') -and
            (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -cne $previousHash
    } 20
    return Read-Contents $copy
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$source = (Resolve-Path -LiteralPath $Fixture).Path
$geometryData = Get-Content -LiteralPath $Geometry -Raw | ConvertFrom-Json
$copy = Join-Path ([IO.Path]::GetTempPath()) ("rhwp-object-keys-" + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$result = [ordered]@{
    status = 'failed'
    applicationSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    sourceRevision = $env:RHWP_APP_SOURCE
    fixtureSha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
}

try {
    Copy-Item -LiteralPath $source -Destination $copy
    $before = Read-Contents $copy
    if ($before.tables -ne 1 -or $before.pictures -ne 1 -or $before.body -cne '앞뒤') {
        throw 'The expected object fixture did not contain one table, one picture, and the body text.'
    }

    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the fixture is visible with native table cell text' {
        param($w)
        $cell = Get-FirstCell $w
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and $cell -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -eq ''
    } 35

    Set-RhwpForeground $app
    $picture = $geometryData.picture
    $hit = Locate-ScreenPoint $window ($picture.x + $picture.width / 2) ($picture.y + $picture.height / 2)
    [RhwpAcceptanceInput]::Click($hit.x, $hit.y, $app.Id)
    $window = Wait-RhwpState $app 'the actual picture is selected by the physical click' {
        param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '그림 선택됨'
    } 15
    Send-RhwpKeys $app @(0x08)
    $window = Wait-RhwpState $app 'Backspace immediately deleted the selected picture' {
        param($w)
        $app.MainWindowTitle.Contains(' * ') -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '그림을 삭제했습니다.'
    } 15
    $result.pictureBackspace = Invoke-Save $window
    if ($result.pictureBackspace.pictures -ne 0 -or $result.pictureBackspace.tables -ne 1 -or
        $result.pictureBackspace.body -cne $before.body) {
        throw 'The saved picture deletion affected a different object or the document body.'
    }
    $pictureDeletionHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash

    $window = Wait-RhwpState $app 'the remaining table is available' { param($w) Get-FirstCell $w } 20
    $table = $geometryData.table
    $cell = $geometryData.cell
    $edge = Locate-ScreenPoint $window ($table.x + 1) ($cell.y + $cell.height / 2)
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click($edge.x, $edge.y, $app.Id)
    $window = Wait-RhwpState $app 'the physical left table border selects the whole table' {
        param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -match '표.*선택' -and
            -not $app.MainWindowTitle.Contains(' * ')
    } 15
    $result.borderSelection = (Find-RhwpId $window 'DocumentStatus').Current.Name
    $editorHandle = $app.MainWindowHandle
    [RhwpAcceptanceInput]::RightClick($edge.x, $edge.y, $app.Id)
    $window = Wait-RhwpState $app 'the selected border offers enabled Object Properties' {
        param($w)
        $properties = Find-RhwpId $w 'ContextTableObjectProperties'
        $properties -and $properties.Current.IsEnabled -and -not $properties.Current.IsOffscreen
    } 15
    $properties = Find-RhwpId $window 'ContextTableObjectProperties'
    $result.objectProperties = $properties.Current.Name
    $properties.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-RhwpState $app 'the context command opens the owned Table Properties window' {
        $foreground = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ([RhwpObjectDeletionWindow]::Owner($foreground) -ne $editorHandle) { return $false }
        $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($foreground)
        $close = Find-RhwpId $dialog 'PropertyClose'
        $dialog.Current.ProcessId -eq $app.Id -and $dialog.Current.Name -ceq '표 속성' -and
            (Find-RhwpId $dialog 'TableObjectPageBreak') -and
            (Find-RhwpId $dialog 'TableObjectRepeatHeader') -and
            $close -and $close.Current.IsEnabled -and -not $close.Current.IsOffscreen
    } 15
    $dialogHandle = [RhwpAcceptanceInput]::GetForegroundWindow()
    $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($dialogHandle)
    $result.propertyDialog = $dialog.Current.Name
    $close = Find-RhwpId $dialog 'PropertyClose'
    $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $window = Wait-RhwpState $app 'cancel restores the editor with the same whole table selection' {
        param($w)
        -not [RhwpObjectDeletionWindow]::IsWindow($dialogHandle) -and
            [RhwpAcceptanceInput]::GetForegroundWindow() -eq $editorHandle -and
            (Find-RhwpId $w 'NewDocument').Current.IsEnabled -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $result.borderSelection -and
            (Test-RhwpFocus $app 'DocumentCanvas') -and -not $app.MainWindowTitle.Contains(' * ')
    } 15
    if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -cne $pictureDeletionHash) {
        throw 'Canceling Table Properties changed the saved document.'
    }
    $result.propertyDialogCanceled = $true

    Send-RhwpKeys $app @(0x2E)
    $window = Wait-RhwpState $app 'Delete immediately deleted the selected table' {
        param($w)
        $app.MainWindowTitle.Contains(' * ') -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '표를 삭제했습니다.'
    } 15
    $result.tableDelete = Invoke-Save $window
    if ($result.tableDelete.tables -ne 0 -or $result.tableDelete.pictures -ne 0 -or
        $result.tableDelete.body -cne $before.body) {
        throw 'The saved table deletion affected a different object or the document body.'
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
