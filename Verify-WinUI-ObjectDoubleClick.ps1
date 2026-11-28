[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Geometry,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $Helpers
)

$ErrorActionPreference = 'Stop'
if (-not $Helpers) { $Helpers = Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1' }
. $Helpers
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class RhwpObjectDoubleClick
{
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    private delegate bool EnumWindow(IntPtr window, IntPtr state);

    public static IntPtr Owner(IntPtr window) { return GetWindow(window, 4); }
    public static IntPtr[] OwnedWindows(IntPtr owner)
    {
        var windows = new List<IntPtr>();
        EnumWindows((window, state) =>
        {
            if (IsWindowVisible(window) && Owner(window) == owner)
                windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows.ToArray();
    }
    public static string Title(IntPtr window)
    {
        var title = new StringBuilder(256);
        GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }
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

function Select-DrawnRectangle($window, $drawing) {
    $drawingProbe = [ordered]@{ geometry = $drawing; status = ''; mode = '' }
    $result.drawingProbe = $drawingProbe
    $fit = Find-RhwpId $window 'StatusFitPage'
    $fit.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    try {
        $window = Wait-RhwpState $app 'the complete first page is visible after Fit Page' {
            param($w)
            $canvas = (Find-RhwpId $w 'DocumentCanvas').Current.BoundingRectangle
            $viewport = (Find-RhwpId $w 'DocumentViewport').Current.BoundingRectangle
            $drawingProbe.canvas = $canvas.ToString()
            $drawingProbe.viewport = $viewport.ToString()
            $drawingProbe.zoom = (Find-RhwpId $w 'ZoomValue').Current.Name
            $widthScale = $canvas.Width / $drawing.pageWidth
            $heightScale = $canvas.Height / $drawing.pageHeight
            $widthScale -gt 0 -and [Math]::Abs($widthScale - $heightScale) -lt 0.01 -and
                $canvas.Left -ge ($viewport.Left - 2) -and $canvas.Right -le ($viewport.Right + 2) -and
                $canvas.Top -ge ($viewport.Top - 2) -and $canvas.Bottom -le ($viewport.Bottom + 2)
        } 10
        $canvas = (Find-RhwpId $window 'DocumentCanvas').Current.BoundingRectangle
        $x = [int][Math]::Round($canvas.Left + $drawing.x * $canvas.Width / $drawing.pageWidth)
        $y = [int][Math]::Round($canvas.Top + $drawing.y * $canvas.Height / $drawing.pageHeight)
        $drawingProbe.screenPoint = [ordered]@{ x = $x; y = $y }
        $element = [System.Windows.Automation.AutomationElement]::FromPoint([System.Windows.Point]::new($x, $y))
        if ($element) {
            $drawingProbe.hitElement = [ordered]@{ id = $element.Current.AutomationId; class = $element.Current.ClassName }
        }

        Assert-RhwpForeground $app
        [RhwpAcceptanceInput]::Click($x, $y, $app.Id)
        $null = Wait-RhwpState $app 'the rectangle is selected with no document mutation' {
            param($w)
            $drawingProbe.status = (Find-RhwpId $w 'DocumentStatus').Current.Name
            $drawingProbe.mode = (Find-RhwpId $w 'DocumentMode').Current.Name
            $drawingProbe.status -ceq '도형 선택됨' -and $drawingProbe.mode -ceq '도형 선택' -and
                -not $app.MainWindowTitle.Contains(' * ')
        } 15
    }
    catch {
        try {
            $viewport = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
            $image = [System.Drawing.Bitmap]::new([int]$viewport.Width, [int]$viewport.Height)
            try {
                $graphics = [System.Drawing.Graphics]::FromImage($image)
                try { $graphics.CopyFromScreen([int]$viewport.Left, [int]$viewport.Top, 0, 0, $image.Size) }
                finally { $graphics.Dispose() }
                $screenshot = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Evidence), 'drawing.png')
                $image.Save($screenshot, [System.Drawing.Imaging.ImageFormat]::Png)
                $drawingProbe.screenshot = [IO.Path]::GetFileName($screenshot)
            }
            finally { $image.Dispose() }
        }
        catch { $drawingProbe.screenshotError = $_.Exception.Message }
        throw
    }
}

function Send-DoubleClick([int] $x, [int] $y) {
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click($x, $y, $app.Id)
    Start-Sleep -Milliseconds 80
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click($x, $y, $app.Id)
}

function Select-ObjectWithDoubleClick($point, [string] $title, [string] $status) {
    $editorHandle = $app.MainWindowHandle
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($editorHandle)
    $before = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click($point.x, $point.y, $app.Id)
    $window = Wait-RhwpState $app "a single click selects $title without opening a dialog" {
        param($w)
        $pane = Find-RhwpId $w 'ObjectPropertiesPane'
        [RhwpAcceptanceInput]::GetForegroundWindow() -eq $editorHandle -and
            (-not $pane -or $pane.Current.IsOffscreen) -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $status -and
            -not $app.MainWindowTitle.Contains(' * ')
    } 15
    Start-Sleep -Milliseconds ([RhwpObjectDoubleClick]::GetDoubleClickTime() + 50)
    $after = (Find-RhwpId $window 'DocumentViewport').Current.BoundingRectangle
    $result.objectSelectionViewports += [ordered]@{
        title = $title
        screenPoint = $point
        before = $before.ToString()
        after = $after.ToString()
    }
    if ($before.IsEmpty -or $after.IsEmpty -or [Math]::Abs($after.Top - $before.Top) -gt 1) {
        throw "Selecting $title moved the document viewport from $before to $after."
    }
    Send-DoubleClick $point.x $point.y
}

function Test-PropertyFields($container, [string[]] $controls) {
    foreach ($control in $controls + @('PropertyClose', 'PropertyApply')) {
        $field = Find-RhwpId $container $control
        if (-not $field -or -not $field.Current.IsEnabled) { return $false }
    }
    return $true
}

function Wait-ObjectPane([string] $title, [string[]] $controls) {
    $window = Wait-RhwpState $app "the $title sidebar is visible with the editor still available" {
        param($w)
        $pane = Find-RhwpId $w 'ObjectPropertiesPane'
        $pane -and -not $pane.Current.IsOffscreen -and $pane.Current.Name -ceq $title -and
            (Test-PropertyFields $pane ($controls + @('ObjectPropertiesPopOut'))) -and
            (Find-RhwpId $w 'NewDocument').Current.IsEnabled -and
            [RhwpAcceptanceInput]::GetForegroundWindow() -eq $app.MainWindowHandle
    } 15
    return Find-RhwpId $window 'ObjectPropertiesPane'
}

function Wait-ObjectWindow([string] $title, [string[]] $controls) {
    $editorHandle = $app.MainWindowHandle
    $script:foundObjectWindow = $null
    $null = Wait-RhwpState $app "the owned $title property window is visible" {
        $result.lastOwnedWindows = @()
        foreach ($handle in [RhwpObjectDoubleClick]::OwnedWindows($editorHandle)) {
            $caption = [RhwpObjectDoubleClick]::Title($handle)
            $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            $ready = $dialog -and (Test-PropertyFields $dialog ($controls + @('ObjectPropertiesDock')))
            $result.lastOwnedWindows += [ordered]@{ title = $caption; fields = $ready }
            if ($caption -ceq $title -and $ready) {
                $script:foundObjectWindow = $dialog
                return $true
            }
        }
        $false
    } 15
    return $script:foundObjectWindow
}

function Invoke-ObjectPropertyControl($container, [string] $id) {
    $control = Find-RhwpId $container $id
    if (-not $control -or -not $control.Current.IsEnabled) { throw "$id is unavailable." }
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Wait-PropertiesClosed([string] $status) {
    return Wait-RhwpState $app 'cancel returns focus to the selected object with no document change' {
        param($w)
        $pane = Find-RhwpId $w 'ObjectPropertiesPane'
        (-not $pane -or $pane.Current.IsOffscreen) -and
            [RhwpAcceptanceInput]::GetForegroundWindow() -eq $app.MainWindowHandle -and
            (Find-RhwpId $w 'NewDocument').Current.IsEnabled -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq $status -and
            (Test-RhwpFocus $app 'DocumentCanvas') -and -not $app.MainWindowTitle.Contains(' * ')
    } 15
}

function Assert-PresentationPreference([int] $expected) {
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($null -eq $saved.ObjectProperties -or $saved.ObjectProperties -ne $expected) {
        throw "The object property presentation was not persisted as $expected."
    }
}

function Start-Fixture {
    $script:app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the fixture opens with visible table cell text' {
        param($w)
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and
            (Find-TableCell $w 0 '1') -and (Find-RhwpId $w 'DocumentStatus').Current.Name -eq ''
    } 35
    Set-RhwpForeground $app
    return $window
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$source = (Resolve-Path -LiteralPath $Fixture).Path
$geometryData = Get-Content -LiteralPath $Geometry -Raw | ConvertFrom-Json
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-object-double-click-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$settingsPath = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$oldSettings = if (Test-Path -LiteralPath $settingsPath) { [IO.File]::ReadAllBytes($settingsPath) }
$settingsPrepared = $false
$app = $null
$result = [ordered]@{
    status = 'failed'
    applicationSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    sourceRevision = $env:RHWP_APP_SOURCE
    fixtureSha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
    objectSelectionViewports = @()
}

try {
    Copy-Item -LiteralPath $source -Destination $copy
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($settingsPath))
    $settingsPrepared = $true
    [IO.File]::WriteAllText($settingsPath, '{"Theme":0,"DefaultAgent":0}')
    $window = Start-Fixture
    if ($geometryData.drawing) {
        $result.stage = 'select the drawn rectangle through a physical click'
        Select-DrawnRectangle $window $geometryData.drawing
        $result.drawingSelected = $true
        if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close after rectangle selection.' }
        $window = Start-Fixture
    }

    $result.stage = 'open the default table side pane and move its draft between both hosts'
    $table = $geometryData.table
    $cell = $geometryData.cell
    $border = Locate-ScreenPoint $window ($table.x + 1) ($cell.y + $cell.height / 2)
    $tableControls = @('TableObjectPageBreak', 'TableObjectRepeatHeader')
    $tableStatus = '표 전체 선택됨 (1행 × 2열)'
    Select-ObjectWithDoubleClick $border '표 속성' $tableStatus
    $pane = Wait-ObjectPane '표 속성' $tableControls
    $result.defaultPresentation = 'side'
    $repeat = (Find-RhwpId $pane 'TableObjectRepeatHeader').GetCurrentPattern(
        [System.Windows.Automation.TogglePattern]::Pattern)
    $initialToggle = $repeat.Current.ToggleState
    $repeat.Toggle()
    $draftToggle = $repeat.Current.ToggleState
    if ($draftToggle -eq $initialToggle) { throw 'The table draft checkbox did not change.' }
    Invoke-ObjectPropertyControl $pane 'ObjectPropertiesPopOut'
    $popup = Wait-ObjectWindow '표 속성' $tableControls
    Assert-PresentationPreference 1
    $toggled = (Find-RhwpId $popup 'TableObjectRepeatHeader').GetCurrentPattern(
        [System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState
    if ($toggled -ne $draftToggle) { throw 'The table draft was lost when opening the separate window.' }
    Invoke-ObjectPropertyControl $popup 'ObjectPropertiesDock'
    $pane = Wait-ObjectPane '표 속성' $tableControls
    Assert-PresentationPreference 0
    $toggled = (Find-RhwpId $pane 'TableObjectRepeatHeader').GetCurrentPattern(
        [System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState
    if ($toggled -ne $draftToggle) { throw 'The table draft was lost when returning to the sidebar.' }
    $result.tableDraftSurvivedBothMoves = $true

    $result.stage = 'persist the separate window across cancellation and restart'
    Invoke-ObjectPropertyControl $pane 'ObjectPropertiesPopOut'
    $popup = Wait-ObjectWindow '표 속성' $tableControls
    Assert-PresentationPreference 1
    Invoke-ObjectPropertyControl $popup 'PropertyClose'
    $null = Wait-PropertiesClosed $tableStatus
    if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close before checking the preference.' }
    $window = Start-Fixture
    $picture = $geometryData.picture
    $center = Locate-ScreenPoint $window ($picture.x + $picture.width / 2) ($picture.y + $picture.height / 2)
    $pictureControls = @('PictureWidth', 'PictureHeight', 'PictureKeepAspect')
    Select-ObjectWithDoubleClick $center '그림 속성' '그림 선택됨'
    $popup = Wait-ObjectWindow '그림 속성' $pictureControls
    $result.pictureAfterRestart = 'window'
    Invoke-ObjectPropertyControl $popup 'ObjectPropertiesDock'
    $pane = Wait-ObjectPane '그림 속성' $pictureControls
    Assert-PresentationPreference 0
    Invoke-ObjectPropertyControl $pane 'PropertyClose'
    $window = Wait-PropertiesClosed '그림 선택됨'
    $result.pictureReturnedToSide = $true

    $result.stage = 'verify that an interior table double click still selects a word'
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
        try {
            if ($settingsPrepared) {
                if ($null -eq $oldSettings) {
                    Remove-Item -LiteralPath $settingsPath -ErrorAction SilentlyContinue
                }
                else { [IO.File]::WriteAllBytes($settingsPath, [byte[]]$oldSettings) }
            }
            Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
        }
        finally { Write-RhwpEvidence $Evidence $result }
    }
}
