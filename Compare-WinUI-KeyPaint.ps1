[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$output = (Resolve-Path -LiteralPath $Evidence).Path
$benchmark = Join-Path $PSScriptRoot 'Verify-NativeKeyPaint.ps1'
$rounds = @(
    @{ Name = 'baseline-first'; Family = 'baseline'; Path = $Baseline },
    @{ Name = 'candidate-first'; Family = 'candidate'; Path = $Candidate },
    @{ Name = 'candidate-second'; Family = 'candidate'; Path = $Candidate },
    @{ Name = 'baseline-second'; Family = 'baseline'; Path = $Baseline }
)
$comparison = [ordered] @{
    baselineSource = '72b551a2d704b719ab9e26f10fedc526fcf97eb1'
    candidateSource = $env:RHWP_APP_SOURCE
    trialsPerRound = 4
    results = @()
}
$measurements = @{ baseline = @(); candidate = @() }
foreach ($round in $rounds) {
    $receipt = Join-Path $output ('ink-' + $round.Name + '.json')
    $originalSource = $env:RHWP_APP_SOURCE
    try {
        if ($round.Family -eq 'baseline') { $env:RHWP_APP_SOURCE = $comparison.baselineSource }
        powershell.exe -NoLogo -NoProfile -Sta -File $benchmark -AppPath $round.Path `
            -Evidence $receipt -Trials $comparison.trialsPerRound
        $status = $LASTEXITCODE
    }
    finally { $env:RHWP_APP_SOURCE = $originalSource }
    $probe = Get-Content -Raw -LiteralPath $receipt | ConvertFrom-Json
    $comparison.results += [PSCustomObject] @{
        round = $round.Name
        executableSha256 = $probe.executableSha256
        probeExitCode = $status
        probeStatus = $probe.status
        firstInkMilliseconds = @($probe.trials | Where-Object { $null -ne $_.paint.FirstInkMs } |
            ForEach-Object { [double]$_.paint.FirstInkMs })
    }
    if ($status -eq 0) {
        $measurements[$round.Family] += $comparison.results[-1].firstInkMilliseconds
    }
}

function Get-Median([double[]] $values) {
    $sorted = @($values | Sort-Object)
    $midpoint = [int][Math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$midpoint] }
    return [Math]::Round(($sorted[$midpoint - 1] + $sorted[$midpoint]) / 2, 2)
}

if ($comparison.results.probeExitCode -ne 0) {
    $comparison.status = 'incomplete'
}
else {
    $comparison.status = 'measured'
    $comparison.baselineMedianMs = Get-Median $measurements.baseline
    $comparison.candidateMedianMs = Get-Median $measurements.candidate
    $comparison.medianChangeMs = [Math]::Round($comparison.candidateMedianMs - $comparison.baselineMedianMs, 2)
    "Physical key to sustained visible ink median: $($comparison.baselineMedianMs) ms to $($comparison.candidateMedianMs) ms." >> $env:GITHUB_STEP_SUMMARY
}
$comparison | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $output 'physical-key-paint-comparison.json') -Encoding utf8
if ($comparison.results.probeExitCode -contains 1) { throw 'A physical Windows input probe failed.' }
