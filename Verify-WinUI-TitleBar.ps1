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

function Read-ScreenPixel([int] $x, [int] $y) {
    $pixel = [System.Drawing.Bitmap]::new(1, 1)
    try {
        $context = [System.Drawing.Graphics]::FromImage($pixel)
        try { $context.CopyFromScreen($x, $y, 0, 0, $pixel.Size) }
        finally { $context.Dispose() }
        $color = $pixel.GetPixel(0, 0)
        return [PSCustomObject]@{ Red = [int]$color.R; Green = [int]$color.G; Blue = [int]$color.B }
    }
    finally { $pixel.Dispose() }
}

function Measure-HeaderBackdrop($app, $area, [int] $x, [int] $y) {
    # Hold the editor still and vary only a known underlay behind its compositor.
    $underlay = [System.Windows.Forms.Form]::new()
    try {
        $underlay.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
        $underlay.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
        $underlay.Bounds = [System.Drawing.Rectangle]::Inflate($area, 28, 28)
        $underlay.ShowInTaskbar = $false
        $display = [System.Windows.Forms.Screen]::FromRectangle($area).Bounds
        $controlX = if ($area.Left - 12 -ge $display.Left) { $area.Left - 12 } else { $area.Right + 12 }
        if ($controlX -ge $display.Right) { throw 'No screen margin is available to verify the underlay color change.' }
        $underlay.Show()
        [System.Windows.Forms.Application]::DoEvents()
        Set-RhwpForeground $app
        $colors = @(foreach ($background in @([System.Drawing.Color]::Red, [System.Drawing.Color]::Blue)) {
            $underlay.BackColor = $background
            $underlay.Refresh()
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 450
            Assert-RhwpForeground $app
            [PSCustomObject]@{
                Underlay = $background.Name
                AdjacentUnderlay = Read-ScreenPixel $controlX $y
                Header = Read-ScreenPixel $x $y
                Editor = Read-ScreenPixel $x ($y + 136)
            }
        })
        $headerDifference = [Math]::Abs($colors[0].Header.Red - $colors[1].Header.Red) +
            [Math]::Abs($colors[0].Header.Blue - $colors[1].Header.Blue)
        $editorDifference = [Math]::Abs($colors[0].Editor.Red - $colors[1].Editor.Red) +
            [Math]::Abs($colors[0].Editor.Blue - $colors[1].Editor.Blue)
        $red = $colors[0].AdjacentUnderlay
        $blue = $colors[1].AdjacentUnderlay
        $underlayVerified = ($red.Red -ge 225 -and $red.Blue -le 30 -and $blue.Blue -ge 225 -and $blue.Red -le 30)
        return [PSCustomObject]@{
            Samples = $colors
            UnderlayColorChangeVerified = $underlayVerified
            HeaderColorDifference = $headerDifference
            EditorColorDifference = $editorDifference
            ObservedDesktopTranslucency = ($underlayVerified -and $headerDifference -ge 8 -and $editorDifference -le 2)
        }
    }
    finally { $underlay.Dispose() }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$evidenceDirectory = (Resolve-Path -LiteralPath $Evidence).Path
$transparency = Get-ItemPropertyValue -LiteralPath 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Themes/Personalize' `
    -Name EnableTransparency -ErrorAction SilentlyContinue
$result = [ordered] @{
    sourceRevision = $env:RHWP_APP_SOURCE
    status = 'failed'
    transparencySetting = $transparency
    isRemoteSession = [bool]($env:SESSIONNAME -match '^RDP')
}
$app = Start-RhwpProbe $exe $document
try {
    $window = Wait-RhwpState $app 'the document and custom native title bar' {
        param($w)
        $title = Find-RhwpId $w 'EditorTitleBar'
        $canvas = Find-RhwpId $w 'DocumentCanvas'
        $status = Find-RhwpId $w 'DocumentStatus'
        return $title -and $canvas -and $status -and -not $title.Current.IsOffscreen -and
            [string]::IsNullOrEmpty($status.Current.Name) -and $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document))
    }
    $result.windowTitle = $app.MainWindowTitle
    $title = Find-RhwpId $window 'EditorTitleBar'
    $menu = Find-RhwpId $title 'EditMenu'
    if (-not $menu -or $menu.Current.IsOffscreen) {
        throw 'The Edit menu is missing from the native custom title bar.'
    }

    Set-RhwpForeground $app
    Start-Sleep -Milliseconds 300
    $bounds = $window.Current.BoundingRectangle
    $area = [System.Drawing.Rectangle]::new([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Width, [int]$bounds.Height)
    $image = [System.Drawing.Bitmap]::new($area.Width, $area.Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($image)
        try { $graphics.CopyFromScreen($area.Left, $area.Top, 0, 0, $area.Size) }
        finally { $graphics.Dispose() }
        $image.Save((Join-Path $evidenceDirectory 'native-title-bar.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $image.Dispose() }

    $menuBounds = $menu.Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($menuBounds.Left + $menuBounds.Width / 2),
        [int]($menuBounds.Top + $menuBounds.Height / 2), $app.Id)
    $window = Wait-RhwpState $app 'clicking Edit opens its menu' {
        param($w)
        $find = Find-RhwpId $w 'FindInDocument'
        return $find -and -not $find.Current.IsOffscreen
    } 10
    $result.mouseMenuOpened = $true
    Send-RhwpKeys $app @(0x1B)

    $initial = $window.Current.BoundingRectangle
    $lastMenu = (Find-RhwpId $window 'ViewMenu').Current.BoundingRectangle
    $dragX = [int]($initial.Left + $initial.Width * 0.52)
    $dragY = [int]($menuBounds.Top + $menuBounds.Height * 0.5)
    $dx = if ($initial.Left -ge 90) { -64 } else { 64 }
    $dy = if ($initial.Top -ge 70) { -42 } else { 42 }
    $result.dragStart = [PSCustomObject]@{ X = $dragX; Y = $dragY }
    if ($dragX -lt $lastMenu.Right + 16 -or $dragX -gt $initial.Right - 140) {
        throw 'Could not establish the blank caption drag region between the menu and caption buttons.'
    }
    try { $result.backdropProbe = Measure-HeaderBackdrop $app $area $dragX $dragY }
    catch { $result.backdropProbeError = $_.Exception.Message }
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Drag($dragX, $dragY, $app.Id, $dx, $dy)
    $window = Wait-RhwpState $app 'dragging the title bar moves the window' {
        param($w)
        $current = $w.Current.BoundingRectangle
        return (([Math]::Abs($current.Left - $initial.Left) + [Math]::Abs($current.Top - $initial.Top)) -gt 16)
    } 5
    $result.nativeCaptionDrag = $true
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    $result.closed = Stop-RhwpProbe $app
    Write-RhwpEvidence (Join-Path $evidenceDirectory 'gui-title-bar.json') $result
}
