[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Evidence,
    [Parameter(Mandatory)][string]$ProbeTools,
    [ValidateRange(1,15)][int]$Trials=5,
    [string]$TwoPageFixture
)
$ErrorActionPreference='Stop'
$source=(Resolve-Path -LiteralPath $ProbeTools).Path
$temp=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-key-paint-'+[guid]::NewGuid().ToString('N'))
$null=[IO.Directory]::CreateDirectory($temp)
try {
    # Use the existing keyboard and desktop-pixel sampler verbatim for candidate and baseline.
    # Its helper path is relative to the measurement script, so put the foreground setup beside it.
    foreach ($file in @('Verify-NativeKeyPaint.ps1','NativeKeyPaintSampler.cs')) {
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $temp
    }
    Copy-Item -LiteralPath (Join-Path $source 'NativeGuiProbe.Helpers.ps1') -Destination (Join-Path $temp 'OriginalProbeHelpers.ps1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1') -Destination $temp
    $shim = @'
. (Join-Path $PSScriptRoot 'OriginalProbeHelpers.ps1')
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
'@
    [IO.File]::WriteAllText((Join-Path $temp 'NativeGuiProbe.Helpers.ps1'),$shim,[Text.Encoding]::ASCII)
    $options=@{AppPath=$AppPath; Evidence=$Evidence; Trials=$Trials}
    if ($TwoPageFixture) { $options.TwoPageFixture=$TwoPageFixture }
    $LASTEXITCODE=0
    & (Join-Path $temp 'Verify-NativeKeyPaint.ps1') @options
    $code=$LASTEXITCODE
    if (-not (Test-Path -LiteralPath $Evidence -PathType Leaf)) { throw 'No key-to-ink evidence was written.' }
    $measurement=Get-Content -LiteralPath $Evidence -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($code -ne 0 -or $measurement.status -ne 'passed') { throw "No verified physical key-to-ink sample: $($measurement.error)" }
} finally {
    if ([IO.Directory]::Exists($temp)) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
