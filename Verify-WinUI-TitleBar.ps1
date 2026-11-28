[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Drawing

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

    $titleBounds = (Find-RhwpId $window 'EditorTitleBar').Current.BoundingRectangle
    $initial = $window.Current.BoundingRectangle
    $dragX = [int]($titleBounds.Left + $titleBounds.Width * 0.52)
    $dragY = [int]($titleBounds.Top + $titleBounds.Height * 0.5)
    $dx = if ($initial.Left -ge 90) { -64 } else { 64 }
    $dy = if ($initial.Top -ge 70) { -42 } else { 42 }
    if ($dragX -lt $menuBounds.Right + 16) { throw 'Could not establish the blank caption drag region.' }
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
