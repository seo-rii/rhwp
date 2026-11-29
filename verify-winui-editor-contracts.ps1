[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $SmokeDirectory,
    [Parameter(Mandatory)] [string] $PageFixture,
    [Parameter(Mandatory)] [string] $Evidence
)

$ErrorActionPreference = 'Stop'
$evidencePath = (New-Item -ItemType Directory -Path $Evidence -Force).FullName
$hostPath = (Get-Item -LiteralPath (Join-Path $SmokeDirectory 'Rhwp.WinUI.Smoke.exe')).FullName
$pagePath = (Get-Item -LiteralPath $PageFixture).FullName
$checks = [ordered]@{
    'table-object' = @('--table-object-contract-only')
    'pinch-and-keyboard-scroll' = @('--pinch-zoom-contract-only')
    'backup' = @('--document-backup-contract-only')
    'history' = @('--document-history-contract-only')
    'status-navigation' = @('--status-navigation-contract-only')
    'blank-tabs' = @('--blank-tab-contract-only')
    'launch-routing' = @('--launch-routing-contract-only')
    'drawing-and-original-picture' = @('--drawing-interaction-contract-only')
    'agent-stdio-providers' = @('--local-agent-contract-only')
    'agent-page-worker' = @('--local-agent-page-worker', $pagePath)
}
$results = [ordered]@{}
foreach ($entry in $checks.GetEnumerator()) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $log = Join-Path $evidencePath ('managed-' + $entry.Key + '.log')
    $arguments = $entry.Value
    try {
        $PSNativeCommandUseErrorActionPreference = $false
        & $hostPath @arguments 2>&1 | Tee-Object -FilePath $log
        $exitCode = $LASTEXITCODE
        if ($exitCode -ne 0) { throw "Exit $exitCode" }
        $results[$entry.Key] = @{ status = 'passed'; seconds = $timer.Elapsed.TotalSeconds }
    }
    catch {
        $results[$entry.Key] = @{ status = 'failed'; seconds = $timer.Elapsed.TotalSeconds; error = $_.Exception.Message }
        Write-Warning "$($entry.Key) failed: $($_.Exception.Message)"
    }
}
$proof = [ordered]@{
    source = $env:RHWP_APP_SOURCE
    nativeSha256 = $env:RHWP_SKIA_SHA256
    fixtureSha256 = (Get-FileHash $pagePath -Algorithm SHA256).Hash.ToLowerInvariant()
    checks = $results
}
$proof | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $evidencePath 'managed-editor-contracts.json') -Encoding utf8
$failed = @($results.Keys | Where-Object { $results[$_].status -ne 'passed' })
if ($failed.Count) { throw ('Managed editor contracts failed: ' + ($failed -join ', ')) }
