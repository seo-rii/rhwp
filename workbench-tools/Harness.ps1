function Write-JsonFile([string]$Path,$Value) {
    [IO.File]::WriteAllText($Path,($Value | ConvertTo-Json -Depth 14),[Text.UTF8Encoding]::new($false))
}
function File-Sha([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Helper-Sha([string]$Path) {
    # text files may be checked out with CRLF by Git on Windows. Keep UTF-8 BOM and all other bytes intact.
    $utf8=[Text.UTF8Encoding]::new($false,$true)
    $canonical=$utf8.GetString([IO.File]::ReadAllBytes($Path)).Replace("`r`n","`n")
    $sha=[Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($canonical))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Save-Manifest {
    $script:manifest.updatedUtc=[DateTime]::UtcNow.ToString('o')
    Write-JsonFile (Join-Path $evidence 'acceptance.json') $script:manifest
}
function Invoke-Check([string]$Name,[scriptblock]$Action,[string[]]$Requires=@()) {
    $blocked=@($Requires | Where-Object { $script:manifest.checks[$_].status -ne 'passed' })
    $entry=[ordered]@{status='running';startedUtc=[DateTime]::UtcNow.ToString('o')}
    $script:manifest.checks[$Name]=$entry
    if ($blocked.Count) {
        $entry.status='blocked'
        $entry.reason='Prerequisite failures: '+($blocked -join ', ')
        Save-Manifest
        return
    }
    Save-Manifest
    $clock=[Diagnostics.Stopwatch]::StartNew()
    Write-Host "Starting $Name"
    try {
        & $Action
        $entry.status='passed'
    } catch {
        $entry.status='failed'
        $entry.error=$_.Exception.Message
        Write-Warning "$Name failed. $($entry.error)"
    } finally {
        $entry.seconds=[Math]::Round($clock.Elapsed.TotalSeconds,2)
        Save-Manifest
    }
}
function Quote-Argument([string]$Value) {
    # CommandLineToArgvW escaping, including trailing backslashes and literal double quotes.
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $Value=[regex]::Replace($Value,'(\\*)"','$1$1\"')
    '"'+[regex]::Replace($Value,'(\\+)$','$1$1')+'"'
}
function Run-Tool([string]$Label,[string]$Exe,[string[]]$Arguments,[int]$Seconds=180) {
    $process=[Diagnostics.Process]::new()
    $process.StartInfo.FileName=$Exe
    if ($Exe -eq $desktopPowerShell) {
        # PS7 and Windows PowerShell ship incompatible module directories.
        $modules=Join-Path (Split-Path -Parent $desktopPowerShell) 'Modules'
        $shared=Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules'
        $process.StartInfo.EnvironmentVariables['PSModulePath']=$modules+';'+$shared
    }
    $process.StartInfo.Arguments=(($Arguments | ForEach-Object {Quote-Argument $_}) -join ' ')
    $process.StartInfo.WorkingDirectory=$work
    $process.StartInfo.UseShellExecute=$false
    $process.StartInfo.RedirectStandardOutput=$true
    $process.StartInfo.RedirectStandardError=$true
    $log=Join-Path $evidence ($Label+'.log')
    $err=Join-Path $evidence ($Label+'.stderr.log')
    $stdout=[IO.File]::Create($log)
    $stderr=[IO.File]::Create($err)
    try {
        if (-not $process.Start()) { throw "Cannot start $Label." }
        $writeOut=$process.StandardOutput.BaseStream.CopyToAsync($stdout)
        $writeErr=$process.StandardError.BaseStream.CopyToAsync($stderr)
        if (-not $process.WaitForExit(1000*$Seconds)) {
            # The entire child tree belongs to this single test, including its CLI fixture.
            if (-not $process.HasExited) {
                & "$env:SystemRoot\System32\taskkill.exe" /PID $process.Id /T /F | Out-Null
                $null=$process.WaitForExit(10000)
            }
            throw "$Label exceeded $Seconds seconds."
        }
        if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($writeOut,$writeErr),15000)) {
            throw "$Label exited but its child still owns the log streams."
        }
        if ($process.ExitCode -ne 0) {
            throw "$Label exited $($process.ExitCode). See $Label.log and $Label.stderr.log."
        }
    } finally {
        $stdout.Dispose()
        $stderr.Dispose()
        $process.Dispose()
    }
}
function Trim-EvidenceLogs {
    foreach ($file in @(Get-ChildItem -LiteralPath $evidence -Filter '*.log' -File | Where-Object Length -gt 163840)) {
        $reader=[IO.BinaryReader]::new([IO.File]::OpenRead($file.FullName))
        try {
            $head=$reader.ReadBytes(16384)
            $reader.BaseStream.Position=$file.Length-131072
            $tail=$reader.ReadBytes(131072)
        } finally { $reader.Dispose() }
        $marker=[Text.Encoding]::ASCII.GetBytes("`r`n--- middle omitted from $($file.Length)-byte log ---`r`n")
        $dest=[IO.File]::Create($file.FullName)
        try {
            $dest.Write($head,0,$head.Length)
            $dest.Write($marker,0,$marker.Length)
            $dest.Write($tail,0,$tail.Length)
        } finally { $dest.Dispose() }
    }
}
function Confirm-Receipt([string]$Label,[string]$Exe) {
    $file=Join-Path $evidence ($Label+'.json')
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "$Label returned without a receipt." }
    $receipt=Get-Content -Raw -LiteralPath $file -Encoding UTF8 | ConvertFrom-Json
    if ($receipt.status -ne 'passed') { throw "$Label reported '$($receipt.status)'. $($receipt.error)" }
    if ($receipt.executableSha256 -and $receipt.executableSha256 -ne (File-Sha $Exe)) {
        throw "$Label tested a different executable."
    }
}
function Read-PE([string]$Path) {
    $reader=[IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Missing MZ header on $Path" }
        $reader.BaseStream.Position=0x3c
        $reader.BaseStream.Position=$reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "Not a Windows x64 PE: $Path"
        }
    } finally { $reader.Dispose() }
}
function With-ProbeProfile([scriptblock]$Action) {
    $running=@(Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue)
    if ($running.Count) { throw 'A previous editor process still owns the interactive profile.' }

    $appDir=Join-Path ([Environment]::GetFolderPath([System.Environment+SpecialFolder]::LocalApplicationData)) 'rhwp\WinUI'
    $prior=$appDir+'.before-rhwp-'+[guid]::NewGuid().ToString('N')
    $created=$false
    $preserved=$false
    try {
        if (Test-Path -LiteralPath $appDir) {
            [IO.Directory]::Move($appDir,$prior)
            $preserved=$true
        }
        $null=[IO.Directory]::CreateDirectory($appDir)
        $created=$true
        & $Action
    } finally {
        # An interrupted probe can leave its exact unpackaged editor running.
        foreach ($p in @(Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue)) {
            if ($p.Path -eq $candidate -or ($baseline -and $p.Path -eq $baseline)) {
                if (-not $p.WaitForExit(2500)) { $p.Kill(); $null=$p.WaitForExit(10000) }
            }
            $p.Dispose()
        }
        # Only the disposable directory created above is removed. Restore pre-test settings even after failure.
        if ($created -and [IO.Directory]::Exists($appDir)) {
            $generated=$appDir+'.probe-rhwp-'+[guid]::NewGuid().ToString('N')
            [IO.Directory]::Move($appDir,$generated)
        }
        if ($preserved) { [IO.Directory]::Move($prior,$appDir) }
        if ($created -and $generated -and [IO.Directory]::Exists($generated)) {
            Remove-Item -LiteralPath $generated -Recurse -Force
        }
    }
}
function Run-Gui([string]$Label,[string]$Script,[string]$Exe,[string[]]$Extra,[int]$TimeoutSeconds=300) {
    if (-not (Test-Path -LiteralPath $Script -PathType Leaf)) { throw "Missing physical probe $Script" }
    $receipt=Join-Path $evidence ($Label+'.json')
    $argv=@('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-Sta','-File',$Script,'-AppPath',$Exe,'-Evidence',$receipt)+$Extra
    With-ProbeProfile {
        Run-Tool $Label $desktopPowerShell $argv $TimeoutSeconds
        Confirm-Receipt $Label $Exe
    }
}
function Check-Standalone([string]$Fixture) {
    $bundle=[IO.Path]::GetFullPath($env:DOTNET_BUNDLE_EXTRACT_BASE_DIR)+[IO.Path]::DirectorySeparatorChar
    $p=Start-Process -FilePath $candidate -WorkingDirectory $client -ArgumentList (Quote-Argument $Fixture) -PassThru
    try {
        $deadline=[DateTime]::UtcNow.AddSeconds(75)
        $native=$null
        do {
            $p.Refresh()
            if ($p.HasExited) { throw "Standalone editor exited $($p.ExitCode) while opening the fixture." }
            $native=$p.Modules | Where-Object ModuleName -eq 'rhwp_native_ffi.dll' | Select-Object -First 1
            if ($native -and $p.MainWindowHandle -ne [IntPtr]::Zero -and $p.MainWindowTitle.Contains([IO.Path]::GetFileName($Fixture))) { break }
            Start-Sleep -Milliseconds 180
        } while ([DateTime]::UtcNow -lt $deadline)
        if (-not $native -or -not $p.MainWindowTitle.Contains([IO.Path]::GetFileName($Fixture))) {
            throw 'The standalone editor did not open the fixture and load its native DLL.'
        }
        if (-not $native.FileName.StartsWith($bundle,[StringComparison]::OrdinalIgnoreCase) -or
            (File-Sha $native.FileName) -ne $script:manifest.nativeSha256) {
            throw 'Native DLL in the running editor differs from the Cargo build or is outside the bundled runtime.'
        }
        $webNames=@($p.Modules | Where-Object ModuleName -match 'webview|chromium|msedge' | ForEach-Object ModuleName)
        $browsers=@(Get-CimInstance Win32_Process -Filter ("ParentProcessId="+$p.Id) | Where-Object Name -match 'msedge|chromium|chrome' | ForEach-Object Name)
        $forbidden=@(Get-ChildItem -LiteralPath $bundle -Recurse -File | Where-Object {
            $_.Name -match 'webview|chromium|msedge|\.wasm$' -or $_.FullName -match '[\\/]rhwp-studio[\\/]'
        } | ForEach-Object Name)
        Write-JsonFile (Join-Path $evidence 'standalone-runtime.json') ([ordered]@{
            executableSha256=(File-Sha $candidate); nativeSha256=(File-Sha $native.FileName); isolatedBundle=$true
            fixture=[IO.Path]::GetFileName($Fixture); module=$native.ModuleName
            webNamedBundleFiles=$forbidden; webNamedLoadedModules=$webNames; browserChildren=$browsers
        })
        if ($forbidden.Count -or $webNames.Count -or $browsers.Count) { throw 'Unexpected web runtime, WASM, or browser child in the native editor.' }
        if (-not $p.CloseMainWindow() -or -not $p.WaitForExit(15000) -or $p.ExitCode -ne 0) { throw 'Standalone fixture did not close normally.' }
    } finally {
        if (-not $p.HasExited) { $p.Kill(); $null=$p.WaitForExit(10000) }
        $p.Dispose()
    }
}
