[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $OutputPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Find-AutomationId($element, [string] $id) {
    $property = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $id)
    $element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-ForDocumentRender($app) {
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while ([DateTime]::UtcNow -lt $deadline) {
        $app.Refresh()
        if ($app.HasExited) { throw "Editor exited with code $($app.ExitCode)." }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
                $canvas = Find-AutomationId $window 'DocumentCanvas'
                $status = Find-AutomationId $window 'DocumentStatus'
                $position = Find-AutomationId $window 'PagePosition'
                if ($canvas -and $status -and $position -and
                    -not $canvas.Current.IsOffscreen -and
                    [string]::IsNullOrEmpty($status.Current.Name) -and $position.Current.Name -match '1\s*/\s*\d+') {
                    return
                }
            }
            catch [System.Windows.Automation.ElementNotAvailableException] { }
        }
        Start-Sleep -Milliseconds 150
    }
    throw 'First page did not finish rendering for the memory measurement.'
}

function Measure-App([string] $executable, [string] $document) {
    $exe = (Resolve-Path -LiteralPath $executable).Path
    $app = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -ArgumentList ('"{0}"' -f $document) -PassThru
    try {
        Wait-ForDocumentRender $app
        $samples = @(foreach ($index in 1..7) {
            Start-Sleep -Milliseconds 500
            $app.Refresh()
            if ($app.HasExited) { throw "Editor exited with code $($app.ExitCode)." }
            [PSCustomObject]@{
                WorkingSetBytes = $app.WorkingSet64
                PrivateBytes = $app.PrivateMemorySize64
            }
        })
        [PSCustomObject]@{
            ExeBytes = (Get-Item -LiteralPath $exe).Length
            WorkingSetMedianBytes = ($samples.WorkingSetBytes | Sort-Object)[3]
            PrivateMedianBytes = ($samples.PrivateBytes | Sort-Object)[3]
            Samples = $samples
        }
    }
    finally {
        if (-not $app.HasExited) {
            [void]$app.CloseMainWindow()
            if (-not $app.WaitForExit(5000)) { $app.Kill() }
        }
        $app.Dispose()
    }
}

$path = (Resolve-Path -LiteralPath $Fixture).Path
$hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
$before = Measure-App $Baseline $path
$after = Measure-App $Candidate $path
if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hash) {
    throw 'The shared measurement fixture changed.'
}
[PSCustomObject]@{
    Baseline = $before
    Candidate = $after
    FixtureSha256 = $hash
    Scenario = 'Seven samples at 500ms intervals after the same document rendered its first page on the same runner'
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutputPath -Encoding utf8
