# Exercise the capture contract without a Windows desktop or the RHWP process.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PropertyWindowProbe.ps1')

function Wait-RhwpState($app, $description, $probe, $seconds) {
    foreach ($sample in $samples) {
        $app.MainWindowTitle = if ($sample.dirty) { 'test.hwpx * — RHWP' } else { 'test.hwpx — RHWP' }
        if (& $probe $sample) { return $sample }
    }
    throw "Timed out checking $description."
}
function Get-TablePropertyFrame($window, $owner, $released, $floating) {
    if ($window.bounds) { return $window }
}
function New-ProbeFrame($bounds, $state = 'On', $handle = 17, $dirty = $false, $peer = 'a') {
    [pscustomobject]@{ bounds = $bounds; state = $state; handle = [IntPtr]$handle; dirty = $dirty; peer = $peer }
}
function Test-ProbeFrames($samples, $failure) {
    $app = [pscustomobject]@{ MainWindowTitle = '' }
    $trace = [ordered]@{}
    try {
        $frame = Wait-TablePropertyFrame ([IntPtr]17) 'dock 1' 'On' $trace
    } catch {
        if (!$failure -or $_.Exception.Message -notlike "*$failure*") { throw }
        return $trace
    }
    if ($failure) { throw "Missing failure for $failure." }
    if (![object]::ReferenceEquals($frame, $samples[-1])) { throw 'Accepted an unsettled or stale frame.' }
    return $trace
}

$trace = Test-ProbeFrames @((New-ProbeFrame 100 Off), (New-ProbeFrame 75 Off), (New-ProbeFrame 50), (New-ProbeFrame 50)) ''
if ($trace.samples -ne 4 -or $trace.firstHeader -ne 'Off' -or $trace.headerState -ne 'On' -or
    $trace.firstBounds -eq $trace.bounds) { throw 'Missing transition evidence.' }
$null = Test-ProbeFrames @((New-ProbeFrame 50 On 16), (New-ProbeFrame 50), (New-ProbeFrame 50)) ''
$null = Test-ProbeFrames @((New-ProbeFrame 50 -peer 'b'), (New-ProbeFrame 50), (New-ProbeFrame 50)) ''
$null = Test-ProbeFrames @((New-ProbeFrame 50), (New-ProbeFrame $null), (New-ProbeFrame 50), (New-ProbeFrame 50)) ''
$null = Test-ProbeFrames @((New-ProbeFrame 100), (New-ProbeFrame 50)) 'Timed out'
$trace = Test-ProbeFrames @((New-ProbeFrame 50 Off), (New-ProbeFrame 50 Off), (New-ProbeFrame 50)) 'expected On, saw Off'
if ($trace.headerState -ne 'Off' -or $trace.dirty) { throw 'Missing incorrect header evidence.' }
$trace = Test-ProbeFrames @((New-ProbeFrame 50 On 17 $true), (New-ProbeFrame 50), (New-ProbeFrame 50)) 'dirty'
if (!$trace.dirty) { throw 'Missing dirty document evidence.' }
Write-Output 'Property window capture distinguishes moving, replaced and missing controls from persistent edits.'
