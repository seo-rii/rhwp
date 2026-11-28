[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -Path (Join-Path $PSScriptRoot 'WinUITouchGestureProbe.cs')
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$proof = [ordered]@{ status = 'failed'; source = $env:RHWP_APP_SOURCE; sha256 = (Get-FileHash $exe).Hash; device = 'synthetic touchscreen' }
$app = $null

function Read-View($window) {
    $viewport = Find-RhwpId $window 'DocumentViewport'
    if (-not $viewport) { return }
    $scroll = $null
    if (-not $viewport.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll)) { return }
    $zoom = Find-RhwpId $window 'DocumentZoom'
    if (-not $zoom) {
        $zoom = Find-RhwpClass $window 'TextBlock' | Where-Object { $_.Current.Name -match '^\d+%$' } | Select-Object -First 1
    }
    if (-not $zoom -or $zoom.Current.Name -notmatch '^(\d+)%$') { return }
    [PSCustomObject]@{
        scale = [int]$Matches[1]
        vertical = $scroll.Current.VerticalScrollPercent
        viewport = $viewport.Current.BoundingRectangle
    }
}

function Stable-View($app, [string] $stage, [scriptblock] $when) {
    $samples = [System.Collections.Generic.List[object]]::new()
    $null = Wait-RhwpState $app $stage {
        param($w)
        $state = Read-View $w
        if ($state) {
            $samples.Add($state)
            if ($samples.Count -ge 3 -and (& $when $state)) {
                $before = $samples[$samples.Count - 3]
                return $before.scale -eq $state.scale -and [Math]::Abs($before.vertical - $state.vertical) -lt 1
            }
        }
        return $false
    } 18
    return $samples[$samples.Count - 1]
}

try {
    [WinUITouchGestureProbe]::Initialize()
    $app = Start-RhwpProbe $exe (Resolve-Path -LiteralPath $Fixture).Path
    $null = Wait-RhwpState $app '100% scrollable native document' {
        param($w)
        $state = Read-View $w
        $state -and $state.scale -eq 100 -and $state.vertical -ge 0
    } 45
    Set-RhwpForeground $app
    $base = Stable-View $app 'settled initial view' { param($view) $view.scale -eq 100 }
    $x = [int]($base.viewport.X + $base.viewport.Width / 2)
    $y = [int]($base.viewport.Y + $base.viewport.Height / 2)
    [RhwpAcceptanceInput]::Wheel($x, $y, $app.Id, -240)
    $proof.before = Stable-View $app 'wheel scroll before pinch' { param($view) $view.scale -eq 100 -and $view.vertical -gt 0 }

    Assert-RhwpForeground $app
    [WinUITouchGestureProbe]::Pinch($app.Id, $x, $y, 64, 108, 35)
    [RhwpAcceptanceInput]::Wheel($x, $y, $app.Id, -120)
    $proof.expanded = Stable-View $app 'one settled enlargement immediately after wheel motion' {
        param($view) $view.scale -ge 108 -and $view.scale -lt 225
    }

    [RhwpAcceptanceInput]::Wheel($x, $y, $app.Id, 360)
    $proof.scrolled = Stable-View $app 'scroll changes without another zoom' {
        param($view) $view.scale -eq $proof.expanded.scale -and $view.vertical -lt $proof.expanded.vertical
    }

    Assert-RhwpForeground $app
    [WinUITouchGestureProbe]::Pinch($app.Id, $x, $y, 106, 68, -32)
    [RhwpAcceptanceInput]::Wheel($x, $y, $app.Id, -120)
    $proof.reduced = Stable-View $app 'one settled reduction immediately after wheel motion' {
        param($view) $view.scale -ge 58 -and $view.scale -lt $proof.expanded.scale
    }
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    if ($app) { $null = Stop-RhwpProbe $app }
    $proof | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $Evidence -Encoding UTF8
}
