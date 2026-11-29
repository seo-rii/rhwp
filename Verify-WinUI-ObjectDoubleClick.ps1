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
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'NativeSavePicker.Helpers.ps1')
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
        $x = [int][Math]::Round($canvas.Left + $drawing.outline.x * $canvas.Width / $drawing.pageWidth)
        $y = [int][Math]::Round($canvas.Top + $drawing.outline.y * $canvas.Height / $drawing.pageHeight)
        $drawingProbe.centerPoint = [ordered]@{
            x = [int][Math]::Round($canvas.Left + $drawing.x * $canvas.Width / $drawing.pageWidth)
            y = [int][Math]::Round($canvas.Top + $drawing.y * $canvas.Height / $drawing.pageHeight)
        }
        $drawingProbe.screenPoint = [ordered]@{ x = $x; y = $y }
        $element = [System.Windows.Automation.AutomationElement]::FromPoint([System.Windows.Point]::new($x, $y))
        if ($element) {
            $drawingProbe.hitElement = [ordered]@{ id = $element.Current.AutomationId; class = $element.Current.ClassName }
        }

        Assert-RhwpForeground $app
        $center = $drawingProbe.centerPoint
        [RhwpAcceptanceInput]::Click($center.x, $center.y, $app.Id)
        $null = Wait-RhwpState $app 'a single click inside an empty shape selects the object without creating a text box' {
            param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '도형 선택됨' -and
                (Find-RhwpId $w 'DocumentMode').Current.Name -ceq '도형 선택' -and -not $app.MainWindowTitle.Contains(' * ')
        } 12
        $result.emptyShapeSingleClick = 'selected without a document change'
        Send-RhwpKeys $app @(0x1B)
        $null = Wait-RhwpState $app 'Escape clears the shape selection before checking its outline' {
            param($w) (Find-RhwpId $w 'DocumentMode').Current.Name -cne '도형 선택'
        } 10
        [RhwpAcceptanceInput]::Click($x, $y, $app.Id)
        $null = Wait-RhwpState $app 'clicking the rectangle outline selects it without changing the document' {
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

function Get-SettledFormScroll($pattern) {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    $prior = $pattern.Current.VerticalScrollPercent
    $stableSince = [DateTime]::UtcNow
    do {
        Start-Sleep -Milliseconds 90
        $value = $pattern.Current.VerticalScrollPercent
        if ([Math]::Abs($prior - $value) -gt 0.18) { $stableSince = [DateTime]::UtcNow }
        if (([DateTime]::UtcNow - $stableSince).TotalMilliseconds -ge 450) { return $value }
        $prior = $value
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The form's scroll position did not settle: $value%."
}

function Test-FormWheel($pattern, $visible, [double] $verticalFraction, [int] $delta) {
    $before = Get-SettledFormScroll $pattern
    if ($delta -eq 0) { $delta = if ($before -gt 50) { 360 } else { -360 } }
    $x = [int]($visible.Left + $visible.Width * .32)
    $y = [int]($visible.Top + $visible.Height * $verticalFraction)
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Wheel($x, $y, $app.Id, $delta)
    $after = Get-SettledFormScroll $pattern
    if (($after - $before) * [Math]::Sign(-$delta) -lt 1) { throw "Wheel $delta at $x,$y did not move the property form: $before% to $after%." }
    return [ordered]@{ x=$x; y=$y; delta=$delta; percentBefore=$before; percentAfter=$after }
}

function Move-FormToEdge($pattern, $visible, [bool] $bottom) {
    $delta = if ($bottom) { -1440 } else { 1440 }
    $x = [int]($visible.Left + $visible.Width * .32)
    $y = [int]($visible.Top + $visible.Height * .5)
    for ($attempt=0; $attempt -lt 8; $attempt++) {
        $value = Get-SettledFormScroll $pattern
        if (($bottom -and $value -ge 99) -or (-not $bottom -and $value -le 1)) { return $value }
        Assert-RhwpForeground $app
        [RhwpAcceptanceInput]::Wheel($x, $y, $app.Id, $delta)
    }
    throw "Physical wheel input could not reach the intended end of the property form: $value%."
}

function Find-VisibleFormField($pane, $clip, [string[]] $ids) {
    foreach ($id in $ids) {
        $field = Find-RhwpId $pane $id
        if (-not $field -or $field.Current.IsOffscreen -or -not $field.Current.IsEnabled) { continue }
        $rect = [System.Windows.Rect]::Intersect($field.Current.BoundingRectangle, $clip)
        if (-not $rect.IsEmpty -and $rect.Width -ge 4 -and $rect.Height -ge 4) {
            return [ordered]@{ id=$id; element=$field; bounds=$rect }
        }
    }
}

function Save-PropertyScreenshot([string] $label) {
    try {
        $app.Refresh()
        $hostWindow = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        $rect = $hostWindow.Current.BoundingRectangle
        $screen = [System.Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).Bounds
        $clip = [System.Windows.Rect]::Intersect($rect, [System.Windows.Rect]::new($screen.X,$screen.Y,$screen.Width,$screen.Height))
        if ($clip.IsEmpty -or $clip.Width -lt 1 -or $clip.Height -lt 1) { throw 'No visible editor bounds.' }
        $bitmap = [System.Drawing.Bitmap]::new([int]$clip.Width, [int]$clip.Height)
        try {
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            try { $graphics.CopyFromScreen([int]$clip.X, [int]$clip.Y, 0, 0, $bitmap.Size) }
            finally { $graphics.Dispose() }
            $path = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Evidence), "$label.png")
            $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
            $result.propertyScreenshots[$label] = [IO.Path]::GetFileName($path)
        } finally { $bitmap.Dispose() }
    } catch { $result.propertyScreenshots[$label] = $_.Exception.Message }
}

function Test-PhysicalFormField($field, $clip) {
    $target = $field.element
    $edit = $target.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Edit))
    if ($edit -and -not $edit.Current.IsOffscreen) { $target = $edit }
    $r = [System.Windows.Rect]::Intersect($target.Current.BoundingRectangle, $clip)
    if ($r.IsEmpty -or $r.Height -lt 3) { throw "The field $($field.id) has no visible input target." }
    $x=$r.Left + $r.Width * .43; $y=$r.Top + $r.Height * .60
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]$x, [int]$y, $app.Id)
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        $cursor = [System.Windows.Automation.AutomationElement]::FocusedElement
        for ($i = 0; $cursor -and $i -lt 30; $i++) {
            if ($cursor.Current.AutomationId -eq $field.id) { return $true }
            $cursor = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($cursor)
        }
        Start-Sleep -Milliseconds 90
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Measure-ObjectPaneBody($pane, [string[]] $lowerIds, [string] $frameName) {
    $scroll = Find-RhwpId $pane 'ObjectPropertiesScroll'
    $header = Find-RhwpId $pane 'ObjectPropertiesPopOut'
    $close = Find-RhwpId $pane 'PropertyClose'
    $top, $bottom = $header.Current.BoundingRectangle, $close.Current.BoundingRectangle
    if (-not $scroll -or $top.IsEmpty -or $bottom.IsEmpty) { throw 'The property header, scrolling form, or footer is missing.' }
    $available = $bottom.Top - $top.Bottom
    $bounds = $scroll.Current.BoundingRectangle
    $paneBounds = $pane.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $available -le 0) { throw 'The object pane has no usable form bounds.' }
    $band = [System.Windows.Rect]::new($paneBounds.Left, $top.Bottom, $paneBounds.Width, $available)
    $visible = [System.Windows.Rect]::Intersect($bounds, $band)
    if ($visible.IsEmpty -or $visible.Height -lt $available * 0.78) { throw "The visible form is shorter than the header/footer space: $visible / $available." }
    $pattern = $null
    $canScroll = $scroll.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and $pattern.Current.VerticallyScrollable
    $measurement = [ordered]@{ body=$visible.ToString(); form=$bounds.ToString(); available=$available; scrollable=$canScroll }
    $result.lastFormProbe = $measurement
    if ($canScroll) {
        # UIA returns an un-clipped rectangle for some WinUI content. Use the form's own scroll
        # percentage to establish that actual input at both ends reaches this property pane.
        $measurement.upperHit = Test-FormWheel $pattern $visible .10 0
        $measurement.lowerHit = Test-FormWheel $pattern $visible .90 (-$measurement.upperHit.delta)
        $measurement.bottomPercent = Move-FormToEdge $pattern $visible $true
    } elseif ($bounds.Bottom -gt $bottom.Bottom + 2) { throw 'The long form has no operable vertical scroll provider.' }
    $lower = Find-VisibleFormField $pane $visible $lowerIds
    if (-not $lower) { throw ('No lower form field is visible at the end: ' + ($lowerIds -join ', ')) }
    if (-not (Test-PhysicalFormField $lower $visible) -or
        [Math]::Abs($header.Current.BoundingRectangle.Top - $top.Top) -gt 1 -or
        [Math]::Abs($close.Current.BoundingRectangle.Top - $bottom.Top) -gt 1) {
        throw "The lower field $($lower.id) must receive a physical mouse click while header and Cancel stay fixed."
    }
    $measurement.lowerField = $lower.id
    $measurement.footerRemainedFixed = $true
    Save-PropertyScreenshot "$frameName-bottom"
    if ($canScroll) { $null = Move-FormToEdge $pattern $visible $false }
    Start-Sleep -Milliseconds 300
    Save-PropertyScreenshot $frameName
    return $measurement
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

function Open-ObjectContext($point, [string[]] $commands) {
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::RightClick($point.x, $point.y, $app.Id)
    return Wait-RhwpState $app 'the native object context menu offers all expected commands' {
        param($w)
        foreach ($id in $commands) {
            $item = Find-RhwpId $w $id
            if (-not (Test-Visible $item) -or -not $item.Current.IsEnabled) { return $false }
        }
        return $true
    } 12
}

function Confirm-PictureExport($center) {
    $w = Open-ObjectContext $center @('ContextSaveOriginalPicture', 'ContextPictureProperties')
    Invoke-ObjectPropertyControl $w 'ContextSaveOriginalPicture'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $picker = $null
    do {
        try { $picker = Get-NativeSavePicker $app.MainWindowHandle }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        if (-not $picker) { Start-Sleep -Milliseconds 100 }
    } while (-not $picker -and [DateTime]::UtcNow -lt $deadline)
    if (-not $picker) { throw 'Saving the original image did not open an owned Windows file picker.' }
    $png = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Evidence), 'original.png')
    $null = Submit-PickerFileName $picker $png
    $null = Wait-RhwpState $app 'the Windows picker writes the original PNG' {
        ($app.MainWindowHandle -eq [RhwpAcceptanceInput]::GetForegroundWindow()) -and
            (Test-Path -LiteralPath $png)
    } 18
    $package = [System.IO.Compression.ZipFile]::OpenRead($copy)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $parts = @($package.Entries | Where-Object { $_.FullName -match '^BinData/[^/]+\.png$' })
        if ($parts.Count -ne 1) { throw 'Expected one original PNG in the controlled HWPX fixture.' }
        $stream = $parts[0].Open()
        try { $expected = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $stream.Dispose() }
    }
    finally { $sha.Dispose(); $package.Dispose() }
    $result.originalImageSha256 = (Get-FileHash -LiteralPath $png -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($result.originalImageSha256 -ne $expected -or $app.MainWindowTitle.Contains(' * ')) {
        throw 'Saving the picture changed its bytes or altered the open document.'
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
    $shapeFailure = $null
    $result.formErrors = [ordered]@{}
    $result.propertyScreenshots = [ordered]@{}
    if ($geometryData.drawing) {
        try {
            $result.stage = 'select the drawn rectangle through a physical click'
            Select-DrawnRectangle $window $geometryData.drawing
            $result.drawingSelected = $true
            $w = Open-ObjectContext $result.drawingProbe.screenPoint @('ContextShapeProperties', 'ContextShapeText')
            Invoke-ObjectPropertyControl $w 'ContextShapeProperties'
            $pane = Wait-ObjectPane '도형 속성' @('Shape-width', 'Shape-height', 'ShapeSizeProtect')
            Invoke-ObjectPropertyControl $pane 'PropertyClose'
            $w = Wait-PropertiesClosed '도형 선택됨'
            $result.shapeProperties = 'size and placement in the native pane'
            $outline = $result.drawingProbe.screenPoint
            Send-DoubleClick $outline.x $outline.y
            $pane = Wait-ObjectPane '도형 속성' @('Shape-width', 'Shape-height', 'ShapeSizeProtect')
            Invoke-ObjectPropertyControl $pane 'PropertyClose'
            $null = Wait-PropertiesClosed '도형 선택됨'
            $result.shapeOutlineDoubleClick = $true
            $result.stage = 'activate the selected shape with F2 and enter its text'
            Send-RhwpKeys $app @(0x71)
            $null = Wait-RhwpState $app 'F2 routes the selected shape to the normal native text editor' {
                param($w) (Test-RhwpFocus $app 'DirectEditorInput')
            } 12
            $result.shapeTextFocus = 'DirectEditorInput'
            Send-RhwpDigits $app '73'
            Send-RhwpKeys $app @(0x24)
            Send-RhwpKeys $app @(0x10, 0x23)
            [System.Windows.Forms.Clipboard]::SetText('rhwp-shape-' + [Guid]::NewGuid().ToString('N'))
            try {
                Send-RhwpKeys $app @(0x11, 0x43)
                $null = Wait-RhwpState $app 'the normal text editor can type, select and copy the shape text' {
                    [System.Windows.Forms.Clipboard]::GetText() -ceq '73'
                } 12
                $result.shapeEditedText = '73'
            }
            finally { [System.Windows.Forms.Clipboard]::Clear() }
            if (-not (Stop-RhwpProbe $app)) { throw 'The editor did not close after editing shape text with F2.' }
            $window = Start-Fixture
            $result.stage = 'double-click the interior of an empty shape to start a separate text editing session'
            Select-DrawnRectangle $window $geometryData.drawing
            $center = $result.drawingProbe.centerPoint
            Send-DoubleClick $center.x $center.y
            $null = Wait-RhwpState $app 'the empty shape interior explicitly creates its editable text box' {
                (Test-RhwpFocus $app 'DirectEditorInput') -and $app.MainWindowTitle.Contains(' * ')
            } 12
            $result.shapeInteriorDoubleClick = 'native text focus and a new text box'
        }
        catch {
            $shapeFailure = $_
            $result.shapeError = $_.Exception.Message
            $result.shapeFailureStage = $result.stage
        }
        # Each scenario uses the on-disk fixture. A shape failure must not hide picture or cell regressions.
        if (-not (Stop-RhwpProbe $app)) { throw 'The shape probe did not close its disposable document.' }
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
    try { $result.tableBody = Measure-ObjectPaneBody $pane @('TableObjectOuterBottom', 'TableObjectOuterTop') 'table-properties' }
    catch {
        $result.formErrors['table'] = $_.Exception.Message
        Save-PropertyScreenshot 'table-measurement'
        $scroller = Find-RhwpId $pane 'ObjectPropertiesScroll'
        $pattern = $null
        if ($scroller.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) { $pattern.SetScrollPercent(-1.0, 0.0) }
    }
    $inline = Find-RhwpId $pane 'TableObjectTreatAsCharacter'
    if (-not $inline -or -not $inline.Current.IsEnabled) { throw 'The editable table placement control is missing.' }
    $inlinePattern = $inline.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $initialInline = $inlinePattern.Current.ToggleState
    $inlinePattern.Toggle()
    $draftInline = $inlinePattern.Current.ToggleState
    if ($initialInline -eq $draftInline) { throw 'Table inline placement did not toggle.' }
    $repeat = (Find-RhwpId $pane 'TableObjectRepeatHeader').GetCurrentPattern(
        [System.Windows.Automation.TogglePattern]::Pattern)
    $initialToggle = $repeat.Current.ToggleState
    $repeat.Toggle()
    $draftToggle = $repeat.Current.ToggleState
    if ($draftToggle -eq $initialToggle) { throw 'The table draft checkbox did not change.' }
    Invoke-ObjectPropertyControl $pane 'ObjectPropertiesPopOut'
    $popup = Wait-ObjectWindow '표 속성' $tableControls
    Assert-PresentationPreference 1
    $inline = Find-RhwpId $popup 'TableObjectTreatAsCharacter'
    if ($inline.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne $draftInline) {
        throw 'Table inline placement was lost when the property pane was detached.'
    }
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
    try { $result.pictureBody = Measure-ObjectPaneBody $pane @('PictureCaptionText', 'PicturePlacement', 'PictureKeepAspect') 'picture-properties' }
    catch {
        $result.formErrors['picture'] = $_.Exception.Message
        Save-PropertyScreenshot 'picture-measurement'
        $scroller = Find-RhwpId $pane 'ObjectPropertiesScroll'
        $pattern = $null
        if ($scroller.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) { $pattern.SetScrollPercent(-1.0, 0.0) }
    }
    Assert-PresentationPreference 0
    Invoke-ObjectPropertyControl $pane 'PropertyClose'
    $window = Wait-PropertiesClosed '그림 선택됨'
    $result.pictureReturnedToSide = $true
    $result.stage = 'export the original picture from its context menu'
    Confirm-PictureExport $center
    $result.stage = 'drag the selected inline picture body and undo exactly once'
    $window = Wait-RhwpState $app 'the selected picture remains movable' {
        param($w) (Find-RhwpId $w 'DocumentMode').Current.Name -ceq '그림 선택'
    } 12
    $targetCell = Find-TableCell $window 1 '이웃'
    $cellRect = $targetCell.Current.BoundingRectangle
    $targetX = [int]($cellRect.Left + $cellRect.Width / 2)
    $targetY = [int]($cellRect.Top + $cellRect.Height / 2)
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Drag($center.x, $center.y, $app.Id, ($targetX - $center.x), ($targetY - $center.y))
    $null = Wait-RhwpState $app 'a native picture drop changes the document' {
        param($w) $app.MainWindowTitle.Contains(' * ') -and (Find-RhwpId $w 'DocumentMode').Current.Name -ceq '그림 선택'
    } 15
    Send-RhwpKeys $app @(0x11, 0x5A)
    # A saved-file revision may stay dirty after undo. Hit the old location to verify the actual move.
    $null = Open-ObjectContext $center @('ContextSaveOriginalPicture', 'ContextPictureProperties')
    Send-RhwpKeys $app @(0x1B)
    $result.pictureMoveUndoneInOneStep = $true
    if (-not (Stop-RhwpProbe $app)) { throw 'The object-editing window could not discard the temporary edit.' }
    $window = Start-Fixture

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
    $result.pictureAndTableInteractionsPassed = $true
    if ($shapeFailure) { $result.stage = $result.shapeFailureStage; throw $shapeFailure }
    if ($result.formErrors.Count) { $result.stage = 'physical scrolling in the docked property forms'; throw ($result.formErrors.Values -join ' / ') }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    try {
        if ($app -and -not $app.HasExited -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
            $root = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $b = $root.Current.BoundingRectangle
            $desktop = [System.Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).Bounds
            $clip = [System.Windows.Rect]::Intersect($b, [System.Windows.Rect]::new($desktop.X, $desktop.Y, $desktop.Width, $desktop.Height))
            if (-not $clip.IsEmpty -and $clip.Width -gt 1 -and $clip.Height -gt 1) {
                $bitmap = [Drawing.Bitmap]::new([int]$clip.Width, [int]$clip.Height)
                try {
                    $graphics = [Drawing.Graphics]::FromImage($bitmap)
                    try { $graphics.CopyFromScreen([int]$clip.X, [int]$clip.Y, 0, 0, $bitmap.Size) } finally { $graphics.Dispose() }
                    $path = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Evidence), 'failure.png')
                    $bitmap.Save($path, [Drawing.Imaging.ImageFormat]::Png)
                    $result.failureScreenshot = [IO.Path]::GetFileName($path)
                }
                finally { $bitmap.Dispose() }
            }
        }
    } catch { $result.failureScreenshotError = $_.Exception.Message }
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
