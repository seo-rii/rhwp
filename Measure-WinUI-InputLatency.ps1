[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $Baseline
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

function Wait-AsciiCommit($process, [string] $expectedText, [long] $sendTimestamp) {
    $frequency = [Diagnostics.Stopwatch]::Frequency
    $deadline = $sendTimestamp + 5 * $frequency
    $reads = 0
    while ([Diagnostics.Stopwatch]::GetTimestamp() -lt $deadline) {
        Assert-RhwpForeground $process
        $root = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        try {
            $reads++
            if (@(Read-RhwpParagraphs $root) -ccontains $expectedText) {
                $seen = [Diagnostics.Stopwatch]::GetTimestamp()
                return [PSCustomObject]@{
                    expected = $expectedText
                    sendTimestamp = $sendTimestamp
                    uiaObservedTimestamp = $seen
                    elapsedMilliseconds = [Math]::Round(1000.0 * ($seen - $sendTimestamp) / $frequency, 2)
                    automationReads = $reads
                }
            }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 12
    }
    throw "The active native document did not expose ASCII text [$expectedText] through UIA."
}

function Measure-AsciiInput([string] $path) {
    $exe = (Resolve-Path -LiteralPath $path).Path
    $app = Start-RhwpProbe $exe
    try {
        $null = Wait-RhwpState $app 'blank document has native editor focus' { Test-RhwpFocus $app 'DirectEditorInput' }
        Set-RhwpForeground $app
        $expected = ''
        foreach ($char in '791'.ToCharArray()) {
            $expected += $char
            $sent = [Diagnostics.Stopwatch]::GetTimestamp()
            Send-RhwpKeys $app @([UInt16]$char)
            [void](Wait-AsciiCommit $app $expected $sent)
        }
        $samples = @(foreach ($char in '83620748'.ToCharArray()) {
            $expected += $char
            $sent = [Diagnostics.Stopwatch]::GetTimestamp()
            Send-RhwpKeys $app @([UInt16]$char)
            Wait-AsciiCommit $app $expected $sent
        })
        $ordered = @($samples.elapsedMilliseconds | Sort-Object)
        [PSCustomObject]@{
            executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
            committedText = $expected
            medianMilliseconds = [Math]::Round(($ordered[3] + $ordered[4]) / 2.0, 2)
            maxMilliseconds = $ordered[-1]
            samples = $samples
        }
    }
    finally {
        if (-not (Stop-RhwpProbe $app)) { throw 'The latency probe did not discard its scratch document cleanly.' }
    }
}

$result = [ordered] @{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    sampleDefinition = 'Physical key injection through SendInput to first observed exact committed Native paragraph through UI Automation.'
    stopwatchFrequency = [Diagnostics.Stopwatch]::Frequency
    minimumWaitBetweenPollsMs = 12
}
try {
    if ($Baseline) { $result.baseline = Measure-AsciiInput $Baseline }
    $result.candidate = Measure-AsciiInput $AppPath
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally { Write-RhwpEvidence $Evidence $result }
