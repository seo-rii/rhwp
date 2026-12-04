<#
.SYNOPSIS
Measures the final Space key to committed UI Automation text in the body and a nested table cell.
.DESCRIPTION
Use an interactive Windows PowerShell test account with one Korean input profile. Activate that IME
before starting. The existing Windows probe supplies physical Dubeolsik input, confirms the text and
records each trial. This measures the UI Automation endpoint, which can update independently of screen paint.
.EXAMPLE
.\Measure-KoreanIme.ps1 -AppPath .\Rhwp.WinUI.exe -ProbeTools .\windows-probes -CellFixture .\samples\issue5599_oracle\3191107_leave_request_form.hwpx -EvidenceDirectory .\ime-body-cell
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$ProbeTools,
    [Parameter(Mandatory)][string]$CellFixture,
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [ValidateRange(20, 200)][int]$Trials = 20
)
$ErrorActionPreference = 'Stop'

function Read-CommitTiming($record) {
    $samples = @($record.commitTiming | Where-Object { $null -ne $_.firstExactKoreanMs })
    if ($samples.Count -ne 1 -or $record.committedText -cne $record.expectedText -or
        !$record.editorLayout.foreground -or $record.editorLayout.language -ne 0x0412) {
        throw 'Expected one verified physical Korean commit in the focused editor.'
    }
    $sample = $samples[0]
    $ms = [double]$sample.firstExactKoreanMs
    if ($ms -le 0 -or [double]::IsNaN($ms) -or [double]::IsInfinity($ms) -or $sample.sampleCount -lt 1) {
        throw 'The commit timing or polling count is invalid.'
    }
    return $ms
}

function Get-Distribution([double[]]$values) {
    $sorted = @($values | Sort-Object)
    return [ordered]@{
        count = $sorted.Count
        p50Ms = $sorted[[int][Math]::Ceiling(0.50 * $sorted.Count) - 1]
        p95Ms = $sorted[[int][Math]::Ceiling(0.95 * $sorted.Count) - 1]
        maxMs = $sorted[-1]
    }
}

$probe = (Resolve-Path -LiteralPath (Join-Path $ProbeTools 'Verify-KoreanIme.ps1')).ProviderPath
$exe = (Resolve-Path -LiteralPath $AppPath).ProviderPath
$fixture = (Resolve-Path -LiteralPath $CellFixture).ProviderPath
$directory = [IO.Path]::GetFullPath($EvidenceDirectory)
if (Test-Path -LiteralPath $directory) { throw 'Choose a new evidence directory for this run.' }
$profilePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'rhwp\WinUI'
if (@(Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue).Count -or
    ((Test-Path -LiteralPath $profilePath) -and @(Get-ChildItem -LiteralPath $profilePath -Force).Count)) {
    throw 'Use an isolated test account with an empty editor profile.'
}
$null = New-Item -Path $directory -ItemType Directory
$report = [ordered]@{
    status = 'failed'
    metric = 'physical final Space to first exact committed UI Automation paragraph'
    percentileMethod = 'nearest rank'
    executableSha256 = (Get-FileHash -LiteralPath $exe).Hash
    cellFixtureSha256 = (Get-FileHash -LiteralPath $fixture).Hash
    probeSha256 = (Get-FileHash -LiteralPath $probe).Hash
    os = [Environment]::OSVersion.VersionString
    requestedTrials = $Trials
    completedTrials = 0
    configuredKoreanInputTip = $null
}
$bodyTimes = [Collections.Generic.List[double]]::new()
$cellTimes = [Collections.Generic.List[double]]::new()
try {
    for ($i = 1; $i -le $Trials; $i++) {
        $path = Join-Path $directory ('trial-{0:D3}.json' -f $i)
        $LASTEXITCODE = 0
        & $probe -AppPath $exe -CellFixture $fixture -Evidence $path -MeasureCommitLatency
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Trial $i produced no evidence." }
        $trial = Get-Content -LiteralPath $path -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $trial.status -ne 'passed' -or $trial.nestedCell.status -ne 'passed' -or
            !$trial.windowsReferencePassed -or !$trial.koreanIMETested -or !$trial.closedCleanly -or
            !$trial.nestedCell.originalFixtureUnchanged -or $trial.executableSha256 -ne $report.executableSha256 -or
            $trial.nestedCell.fixtureSha256 -ne $report.cellFixtureSha256) {
            throw "Trial $i did not verify the same executable, fixture and committed text. Inspect $path."
        }
        $tips = @($trial.configuredKoreanTips | Sort-Object -Unique)
        if ($tips.Count -ne 1 -or [string]$tips[0] -notmatch '^0412:.+' -or
            ($i -gt 1 -and $tips[0] -ne $report.configuredKoreanInputTip)) {
            throw 'Use one consistent Korean IME per distribution. Inspect the configured input profiles in the trial.'
        }
        $report.configuredKoreanInputTip = $tips[0]
        $bodyMs = Read-CommitTiming $trial
        $cellMs = Read-CommitTiming $trial.nestedCell
        $bodyTimes.Add($bodyMs)
        $cellTimes.Add($cellMs)
        $report.completedTrials++
    }
    $report.body = Get-Distribution $bodyTimes.ToArray()
    $report.nestedCell = Get-Distribution $cellTimes.ToArray()
    $report.status = 'passed'
}
catch {
    $report.error = $_.Exception.Message
    throw
}
finally {
    [IO.File]::WriteAllText((Join-Path $directory 'summary.json'), ($report | ConvertTo-Json -Depth 5),
        [Text.UTF8Encoding]::new($false))
}
