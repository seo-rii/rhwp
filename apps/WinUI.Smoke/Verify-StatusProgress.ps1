[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$ae = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$receipt = [ordered]@{status='failed'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash; fixture=[IO.Path]::GetFileName($document); stages=@(); ranges=@()}
$clock = [Diagnostics.Stopwatch]::StartNew()
$activations = [Collections.Generic.List[Diagnostics.Process]]::new()
$app = $null
$invalid = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-invalid-'+[guid]::NewGuid().ToString('N')+'.hwpx')

function Find-Visible($window,[string]$id) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id),
        [System.Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty,$false))
    $element=$window.FindFirst($scope,$condition)
    if ($element) {
        $bounds=$element.Current.BoundingRectangle
        if (-not $bounds.IsEmpty -and $bounds.Width -gt 0 -and $bounds.Height -gt 0) { return $element }
    }
}

function Read-Status {
    $app.Refresh()
    if ($app.HasExited) { throw "Editor exited with code $($app.ExitCode)." }
    if ($app.MainWindowHandle -eq [IntPtr]::Zero) { return }
    try {
        $window = $ae::FromHandle($app.MainWindowHandle)
        $bar = Find-Visible $window 'DocumentWorkProgress'
        $label = Find-Visible $window 'DocumentWorkStatus'
        $work = if ($label) { $label.Current.Name }
        $state = [pscustomobject]@{title=$app.MainWindowTitle; work=$work; bar=[bool]$bar; label=[bool]$label; pages=''; status=''}
        if (-not ($bar -or $label)) {
            $position = Find-Visible $window 'PagePosition'
            $status = Find-Visible $window 'DocumentStatus'
            if ($position) { $state.pages = $position.Current.Name }
            if ($status) { $state.status = $status.Current.Name }
        }
        if ($bar) {
            if ($bar.Current.ControlType -ne [System.Windows.Automation.ControlType]::ProgressBar) { throw 'Visible indicator is not a native UI Automation progress bar.' }
            $pattern=$null
            if ($bar.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern,[ref]$pattern)) {
                $value=$pattern.Current
                if ($value.Value -lt $value.Minimum -or $value.Value -gt $value.Maximum) { throw 'Out-of-range progress value.' }
                if (-not [double]::IsNaN($value.Value) -and -not [double]::IsInfinity($value.Value) -and $receipt.ranges.Count -lt 12 -and $receipt.ranges -notcontains $value.Value) { $receipt.ranges += $value.Value }
            }
        }
        return $state
    } catch [System.Windows.Automation.ElementNotAvailableException] { return }
}

function Wait-Status([string]$description,[scriptblock]$accept,[int]$seconds=45) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    $last = $null
    do {
        $current=Read-Status
        if ($current) {
            $last=$current
            if (& $accept $current) { return $current }
        }
        Start-Sleep -Milliseconds 18
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $description. Last observed state: $($last | ConvertTo-Json -Compress)."
}

function Open-Document([string]$path) {
    # A second ordinary shell activation forwards this file to the running WinUI process.
    $sender=Start-Process -FilePath $exe -ArgumentList ('"'+$path+'"') -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -PassThru
    $activations.Add($sender)
}

function Record-Progress($state) {
    if ($state.bar -and $state.label -and $state.work -in @('문서 여는 중…','첫 쪽 표시 중…')) {
        if ($receipt.stages.label -notcontains $state.work) {
            $receipt.stages += [ordered]@{label=$state.work; observedMs=$clock.ElapsedMilliseconds}
        }
    }
}

try {
    if (Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue) { throw 'The acceptance scenario requires its own running editor.' }
    if ([IO.Path]::GetExtension($document) -ine '.hwpx') { throw 'Pass a multi-page HWPX fixture.' }
    $app=Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -PassThru
    $null=Wait-Status 'ready blank document and idle progress' { param($s)
        $s.title.StartsWith('새 문서') -and $s.pages -match '^1\s*/\s*1' -and -not ($s.bar -or $s.label)
    }
    $receipt.blankWasIdle=$true
    Open-Document $document
    $name=[IO.Path]::GetFileName($document)
    $ready=Wait-Status 'report pages and completion of its first-page work' { param($s)
        Record-Progress $s
        $s.title.Contains($name) -and $s.pages -match '^\s*1\s*/\s*(\d+)\s*(?:쪽)?\s*$' -and
            [int]$Matches[1] -gt 1 -and -not ($s.bar -or $s.label) -and [string]::IsNullOrWhiteSpace($s.status)
    } 120
    if ($receipt.stages.Count -eq 0) { throw 'The report opened, but the physical native progress control and its open-stage label were never visible together.' }
    $receipt.reportPages=$ready.pages
    $receipt.hiddenAfterOpen=$true

    # A bad HWPX exercises the normal worker failure and restores the initial report.
    [IO.File]::WriteAllBytes($invalid,[Text.Encoding]::ASCII.GetBytes('Not a ZIP or HWP document.'))
    Open-Document $invalid
    $failed=Wait-Status 'native file-open error with the existing report still active and progress dismissed' { param($s)
        $s.title.Contains($name) -and $s.pages -eq $ready.pages -and $s.status.Contains('문서 요청을 처리할 수 없습니다') -and -not ($s.bar -or $s.label)
    }
    $receipt.hiddenAfterError=$true
    $receipt.openError=$failed.status
    foreach ($sender in $activations) {
        if (-not $sender.WaitForExit(5000) -or $sender.ExitCode -ne 0) { throw 'Shell file activation did not complete successfully in the original process.' }
    }
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or $app.ExitCode -ne 0) { throw 'Read-only fixture failed to close normally.' }
    $receipt.status='passed'
} catch {
    $receipt.error=$_.Exception.Message
    throw
} finally {
    foreach ($process in @($app)+@($activations.ToArray())) {
        if ($process) {
            try { if (-not $process.HasExited) { $process.Kill(); $null=$process.WaitForExit(8000) } }
            finally { $process.Dispose() }
        }
    }
    if ([IO.File]::Exists($invalid)) { [IO.File]::Delete($invalid) }
    $receipt.elapsedMs=$clock.ElapsedMilliseconds
    [IO.File]::WriteAllText($Evidence,($receipt | ConvertTo-Json -Depth 7),[Text.UTF8Encoding]::new($false))
}
