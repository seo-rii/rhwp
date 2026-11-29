[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$DotnetPath,
    [Parameter(Mandatory)][string]$Evidence,
    [string]$Fixture
)
$ErrorActionPreference='Stop'
$image=(Resolve-Path -LiteralPath $AppPath).Path
$sdk=(Resolve-Path -LiteralPath $DotnetPath).Path
if ([IO.Path]::GetFileName($image) -ne 'Rhwp.WinUI.exe') { throw 'Only the exact standalone Rhwp.WinUI.exe is supported.' }
$output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Evidence)
$parent=Split-Path -Parent $output
$null=[IO.Directory]::CreateDirectory($parent)
$trace=[IO.Path]::ChangeExtension($output,([guid]::NewGuid().ToString('N')+'.managed.log'))
$temp=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-startup-diagnostic-'+[guid]::NewGuid().ToString('N'))
$null=[IO.Directory]::CreateDirectory($temp)
$receipt=[ordered]@{diagnostic='same executable with a .NET startup hook, only on failed acceptance';status='unavailable';events=@()}
$process=$null
$clock=[DateTime]::UtcNow
try {
    $source=Join-Path $PSScriptRoot 'diagnostics'
    Copy-Item -LiteralPath (Join-Path $source 'StartupHook.cs'),(Join-Path $source 'Rhwp.StartupDiagnostics.csproj') -Destination $temp
    $build=Join-Path $temp 'out'
    & $sdk build (Join-Path $temp 'Rhwp.StartupDiagnostics.csproj') -c Release -o $build | Out-Host
    if ($LASTEXITCODE -ne 0) {throw "Startup hook build exited $LASTEXITCODE"}
    $start=[Diagnostics.ProcessStartInfo]::new()
    $start.FileName=$image
    if ($Fixture) {
        $path=(Resolve-Path -LiteralPath $Fixture).Path
        $start.Arguments='"'+$path+'"'
    }
    $start.WorkingDirectory=Split-Path -Parent $image
    $start.UseShellExecute=$false
    $start.EnvironmentVariables['DOTNET_STARTUP_HOOKS']=Join-Path $build 'Rhwp.StartupDiagnostics.dll'
    $start.EnvironmentVariables['RHWP_STARTUP_DIAGNOSTIC_IMAGE']=$image
    $start.EnvironmentVariables['RHWP_STARTUP_DIAGNOSTIC_FILE']=$trace
    $process=[Diagnostics.Process]::Start($start)
    $receipt.pid=$process.Id
    $deadline=[DateTime]::UtcNow.AddSeconds(60)
    do {
        $process.Refresh()
        if ($process.HasExited) { $receipt.status='exited';break }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle) {
            if (-not $Fixture -or $process.MainWindowTitle.Contains([IO.Path]::GetFileName($path))) {
                $receipt.status='windowVisible';break
            }
        }
        Start-Sleep -Milliseconds 160
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($receipt.status -eq 'unavailable') { $receipt.status='timedOut' }
    if (-not $process.HasExited) {
        $null=$process.CloseMainWindow()
        if (-not $process.WaitForExit(3000)) { $process.Kill();$null=$process.WaitForExit(5000) }
    }
    if ($process.HasExited) { $receipt.exitCode=$process.ExitCode }
    $receipt.managedHookStarted=(Test-Path -LiteralPath $trace -PathType Leaf)
    if ($receipt.managedHookStarted) { $receipt.managedTrace=[IO.Path]::GetFileName($trace) }
    try {
        $name=[IO.Path]::GetFileName($image)
        foreach ($event in @(Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000,1001,1026; StartTime=$clock} -MaxEvents 24 -ErrorAction SilentlyContinue)) {
            $description=$event.Message
            if ($description -and $description.IndexOf($name,[StringComparison]::OrdinalIgnoreCase) -ge 0) {
                if ($description.Length -gt 4000) { $description=$description.Substring(0,4000) }
                $receipt.events+=@{id=$event.Id;utc=$event.TimeCreated.ToUniversalTime().ToString('o');provider=$event.ProviderName;description=$description}
            }
        }
    } catch { $receipt.eventLogError=$_.Exception.Message }
} catch {
    $receipt.status='unavailable'
    $receipt.error=$_.Exception.Message
} finally {
    if ($process) {try {if (-not $process.HasExited) { $process.Kill(); $null=$process.WaitForExit(5000) }} finally { $process.Dispose() }}
    [IO.File]::WriteAllText($output,($receipt | ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
    if ([IO.Directory]::Exists($temp)) { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }
}
