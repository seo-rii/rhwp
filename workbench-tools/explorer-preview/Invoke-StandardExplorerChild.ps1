[CmdletBinding()]
param([Parameter(Mandatory)][string]$JobFile)
$ErrorActionPreference='Stop'
# Windows PowerShell needs its own inbox modules when the enclosing runner used pwsh.
$inbox=Join-Path $PSHOME 'Modules'
if (($env:PSModulePath -split ';') -notcontains $inbox) {$env:PSModulePath=$inbox+';'+$env:PSModulePath}
$job=Get-Content -Raw -Encoding UTF8 -LiteralPath $JobFile | ConvertFrom-Json
$receipt=Join-Path $job.output 'original.json'
$tokenFile=Join-Path $job.output 'token.json'
function Save-Token($record) {
    [IO.File]::WriteAllText($tokenFile,($record | ConvertTo-Json -Depth 15),[Text.UTF8Encoding]::new($false))
}
$global:RhwpStandardPreviewContext=[ordered]@{mode=$job.mode;phase='token';valid=$false;expectedSid=$job.sid}
function Confirm-Standard($facts) {
    return $facts.Sid -eq $job.sid -and !$facts.AdminEnabled -and $facts.Integrity -ge 8192 -and
        $facts.Integrity -lt 12288 -and $facts.Session -eq $job.session
}
function Confirm-ProbeApp([int]$processId) {
    $appFacts=[StandardPreviewToken]::ProcessFacts($processId)
    $global:RhwpStandardPreviewContext.application=$appFacts
    Save-Token $global:RhwpStandardPreviewContext
    if (!(Confirm-Standard $appFacts)) {
        $global:RhwpStandardPreviewContext.environmentBlock='editor-token'
        Save-Token $global:RhwpStandardPreviewContext
        throw 'The editor did not inherit the verified standard-user context.'
    }
}
function Observe-ExplorerWindow([IntPtr]$window) {
    try {
        $details=[StandardPreviewToken]::WindowFacts($window)
        $available=(Confirm-Standard $details) -and $details.Name -ieq 'explorer'
        return @{standard=$available;token=$details;window=$window.ToInt64()}
    } catch {return @{standard=$false;window=$window.ToInt64();error=$_.Exception.GetBaseException().Message}}
}
function Confirm-ManagedPreviewActivation {
    $cls=[Guid]'{E9B092C1-CAFB-4F07-8F2E-9058990E8526}'
    $k=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("Software\Classes\CLSID\$($cls.ToString('B'))\InprocServer32")
    if (!$k) {throw 'The interactive application did not register its preview DLL in this HKCU.'}
    try {$global:RhwpStandardPreviewContext.registeredServer=$k.GetValue('')} finally {$k.Dispose()}
    $global:RhwpStandardPreviewContext.registeredSha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $global:RhwpStandardPreviewContext.registeredServer).Hash
    $obj=$null
    try {
        $obj=[Activator]::CreateInstance([type]::GetTypeFromCLSID($cls,$true))
        if (!$obj -or ![Runtime.InteropServices.Marshal]::IsComObject($obj)) {throw 'CLR did not return a COM object for the per-user class.'}
        $global:RhwpStandardPreviewContext.clrActivation='0x00000000'
        $global:RhwpPreviewSurrogates=[StandardPreviewToken+PreviewSurrogates]::new()
    } catch {
        $global:RhwpStandardPreviewContext.clrActivation='0x{0:X8}' -f $_.Exception.GetBaseException().HResult
        throw
    } finally {
        if ($obj -and [Runtime.InteropServices.Marshal]::IsComObject($obj)) {$null=[Runtime.InteropServices.Marshal]::FinalReleaseComObject($obj)}
        Save-Token $global:RhwpStandardPreviewContext
    }
}
function Test-DesktopWindowFailure($documents) {
    $failed=@(foreach ($document in $documents) {$document.Operations | Where-Object {$_.Status -eq 'failed'}})
    if (!$failed.Count) {return $false}
    foreach ($op in $failed) {
        # A COM surrogate bound to Default cannot use a window on another desktop.
        if ($op.Name -notin @('IPreviewHandler.SetWindow','IPreviewHandler.DoPreview') -or
            $op.HResult -notin @('0x80070005','0x80070006','0x80070578','0x800705B3')) {return $false}
    }
    return $true
}
function Invoke-DesktopPreview([string]$hwp,[string]$hwpx,[string]$server) {
    $capture=$null
    $record=[ordered]@{requested=$job.captureDesktop;outcome='preparing'}
    $global:RhwpStandardPreviewContext.previewDesktop=$record
    try {
        $capture=[PreviewCaptureDesktop]::new($job.captureDesktop)
        $record.desktop=$capture
        $capture.Run([RhwpExplorerPreviewProbe],$hwp,$hwpx,$server)
        $record.outcome='completed on isolated input desktop'
    } catch {
        $cause=$_.Exception.GetBaseException()
        $record.error=$cause.Message
        $record.outcome='isolated attempt failed'
        if ($cause -is [TimeoutException]) {throw}
        if ($capture -and $capture.Calls) {
            $record.surrogate=@([RhwpExplorerPreviewProbe]::LastRun)
            $record.inProcessFrames=@([RhwpExplorerPreviewProbe]::LastInProcess)
            $record.captureMode=[RhwpExplorerPreviewProbe]::CaptureMode
            if (!(Test-DesktopWindowFailure $record.surrogate)) {throw}
        }
    } finally {
        try {if ($capture) {$capture.Dispose()}} finally {Save-Token $global:RhwpStandardPreviewContext}
    }
    if ($record.error) {
        if (($capture -and $capture.RestoreError) -or ![PreviewCaptureDesktop]::OnOriginalDesktop()) {
            throw 'Cannot retry the packaged probe without confirming restoration of the original input desktop.'
        }
        $record.outcome='running original probe on Default'
        try {
            $null=[RhwpExplorerPreviewProbe]::Run($hwp,$hwpx,$server)
            $record.outcome='completed original probe on Default after isolated desktop was unavailable'
        } catch {
            $record.outcome='original probe on Default failed';$record.defaultError=$_.Exception.GetBaseException().Message
            throw
        } finally {Save-Token $global:RhwpStandardPreviewContext}
    }
}
function Confirm-PreviewPixels($result,[string]$registeredServer,[string]$registeredSha256,[int]$clientPid) {
    $mode=$result.comCaptureMode
    $direct=$mode -ceq 'prevhost client pixels'
    $witnessed=$mode -ceq 'prevhost witnessed pixels compared with registered in-process pages'
    $partial=$mode -ceq 'prevhost lifecycle; registered in-process client pixels'
    if ((!$direct -and !$witnessed -and !$partial) -or $registeredSha256 -notmatch '^[0-9a-fA-F]{64}$' -or
        $result.server.path -ine $registeredServer -or $result.server.sha256 -ine $registeredSha256) {
        throw 'Capture mode or registered native DLL path/SHA-256 does not match the packaged probe.'
    }
    if (@($result.com).Count -ne 2 -or (!$direct -and @($result.inProcessFrames).Count -ne 2)) {
        throw 'Both HWP and HWPX pixel receipts are required.'
    }
    $observedWitness=$false;$missingRemote=$false
    foreach ($extension in @('.hwp','.hwpx')) {
        $remote=@($result.com | Where-Object {$_.Extension -eq $extension})
        if ($remote.Count -ne 1 -or (!$partial -and !$remote[0].Passed)) {throw "Incomplete Prevhost evidence for $extension."}
        if (!$direct) {
            $local=@($result.inProcessFrames | Where-Object {$_.Extension -eq $extension})
            if ($local.Count -ne 1 -or !$local[0].Passed -or !$local[0].LifecyclePassed -or !$local[0].WindowDestroyed -or
                !$local[0].PreviewWindow -or $local[0].ServerPid -ne $clientPid -or $local[0].LoadedServerPath -ine $registeredServer) {
                throw "The registered in-process handler did not supply both verified frames for $extension."
            }
        }
        foreach ($size in @('Initial','Resized')) {
            $frame=$remote[0].$size
            if (!$direct) {
                $reference=$local[0].$size
                if (!$reference.ShowsPage -or $reference.Window -ne $local[0].PreviewWindow) {throw "Missing registered handler pixels for $extension $size."}
            }
            if (!$frame -and $partial) {$missingRemote=$true;continue}
            if (!$frame.ShowsPage -or $frame.Window -ne $remote[0].PreviewWindow) {throw "Missing Prevhost page pixels for $extension $size."}
            if ($frame.Source -like '*witnessed*') {$observedWitness=$true}
            if (!$direct) {
                $expected=$frame.SimilarityToRegisteredPage;$other=$frame.SimilarityToOtherRegisteredPage
                if ($null -eq $expected -or $null -eq $other -or [double]::IsNaN($expected) -or [double]::IsNaN($other) -or
                    [double]::IsInfinity($expected) -or [double]::IsInfinity($other) -or $expected -lt 0.94 -or $expected -le $other) {
                    throw "Prevhost pixels do not match the registered $extension more closely than the other document at $size."
                }
            }
        }
    }
    if (($witnessed -and !$observedWitness) -or ($direct -and $observedWitness) -or ($partial -and !$missingRemote)) {
        throw 'The recorded capture source does not match the observed frames.'
    }
}
try {
    if ($job.mode -eq 'disposableStandard') {
        # CodeDom and .NET bundle extraction must use the new user's own loaded profile.
        $current=[Security.Principal.WindowsIdentity]::GetCurrent()
        try {if ($current.User.Value -cne $job.sid) {throw 'The alternate process belongs to a different account.'}} finally {$current.Dispose()}
        $profileKey=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey("SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$($job.sid)")
        if (!$profileKey) {throw 'The newly created user profile was not loaded.'}
        try {$env:USERPROFILE=$profileKey.GetValue('ProfileImagePath')} finally {$profileKey.Dispose()}
        $env:LOCALAPPDATA=[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
        if (!$env:USERPROFILE -or !$env:LOCALAPPDATA.StartsWith($env:USERPROFILE+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'The alternate user LocalAppData is outside its new profile.'}
        $env:TEMP=$env:TMP=Join-Path $env:LOCALAPPDATA 'Temp'
        $null=[IO.Directory]::CreateDirectory($env:TEMP)
        $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR=Join-Path $env:LOCALAPPDATA 'RhwpAcceptance\bundle'
    }
    Add-Type -ErrorAction Stop -Path (Join-Path $PSScriptRoot 'StandardPreviewToken.cs')
    $client=[StandardPreviewToken]::ProcessFacts($PID)
    $global:RhwpStandardPreviewContext.client=$client
    if (!(Confirm-Standard $client) -or ($job.mode -eq 'sameSidSafer' -and !$client.IsTokenRestricted -and !$client.HasRestrictions)) {
        throw 'The client does not have a non-administrative, medium-integrity primary token in the expected desktop session.'
    }
    # The native IsTokenRestricted predicate only detects a restricting SID list; SAFER may
    # instead disable administrative groups and privileges. Record both predicates unchanged.
    $marker="Software\rhwp\PreviewAcceptanceToken-$($job.id)"
    $hku=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::Users,[Microsoft.Win32.RegistryView]::Registry64)
    $hkcu=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)
    $existing=$hkcu.OpenSubKey($marker); if ($existing) {$existing.Dispose();throw 'Private HKCU proof marker collision.'}
    try {
        $key=$hkcu.CreateSubKey($marker); try {$key.SetValue('Trial',$job.id)} finally {$key.Dispose()}
        $key=$hku.OpenSubKey($job.sid+'\'+$marker)
        try {
            if (!$key -or $key.GetValue('Trial') -cne $job.id) {throw 'HKEY_CURRENT_USER is not the expected loaded user hive.'}
        } finally {if ($key) {$key.Dispose()}}
        $global:RhwpStandardPreviewContext.userHive=$job.sid
    } finally {$hkcu.DeleteSubKey($marker,$false);$hkcu.Dispose();$hku.Dispose()}
    $global:RhwpStandardPreviewContext.valid=$true;$global:RhwpStandardPreviewContext.phase='productProbe';Save-Token $global:RhwpStandardPreviewContext
    $env:LOCALAPPDATA=[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    $options=@{AppPath=$job.exe;HwpFixture=$job.hwp;HwpxFixture=$job.hwpx;Helpers=$job.helpers;Evidence=$receipt;DisposableProfile=$true}
    if ($job.native) {$options.NativeDll=$job.native}
    if ($job.captureDesktop) {
        Add-Type -ErrorAction Stop -Path (Join-Path $PSScriptRoot 'PreviewCaptureDesktop.cs')
        $options.RunPreview={param($hwp,$hwpx,$server) Invoke-DesktopPreview $hwp $hwpx $server}
    }
    $options.ObserveContext={
        param($event,$value)
        switch ($event) {
            'appStarted' {Confirm-ProbeApp ([int]$value)}
            'providerEnabled' {Confirm-ManagedPreviewActivation}
            'explorerWindow' {Observe-ExplorerWindow ([IntPtr]$value)}
            default {throw "Unknown original acceptance observation: $event"}
        }
    }
    & $job.probe @options
    $result=Get-Content -Raw -Encoding UTF8 -LiteralPath $receipt | ConvertFrom-Json
    if ($result.status -ne 'passed' -or !$result.defaultOff -or !$result.restoredBoth -or !$result.preservedReplacement -or
        !$result.defaultAppsPreserved -or !$result.closed -or @($result.com).Count -ne 2 -or
        $global:RhwpStandardPreviewContext.clrActivation -ne '0x00000000') {throw 'The original registration, COM, or restoration evidence is incomplete.'}
    $global:RhwpStandardPreviewContext.phase='surrogate'
    $global:RhwpStandardPreviewContext.surrogates=@()
    Confirm-PreviewPixels $result $global:RhwpStandardPreviewContext.registeredServer $global:RhwpStandardPreviewContext.registeredSha256 $PID
    foreach ($item in $result.com) {
        if ($item.Server -ine 'prevhost' -or !$item.LifecyclePassed -or !$item.WindowDestroyed -or !$item.PreviewWindow -or
            !$item.InitialClientSize -or !$item.ResizedClientSize -or
            $item.ServerIntegrity -notmatch '^S-1-16-([0-9]+)$' -or [int]$Matches[1] -gt 8192) {throw 'Missing low/medium-integrity Prevhost window, resize or unload evidence.'}
        $surrogate=$global:RhwpPreviewSurrogates.FactsFor([int]$item.ServerPid)
        if ($surrogate.Name -ine 'prevhost' -or $surrogate.Sid -ne $job.sid -or $surrogate.Session -ne $job.session -or
            $surrogate.Integrity -gt 8192 -or $surrogate.AdminEnabled) {throw 'Preview HWND belongs to a different or privileged surrogate.'}
        $global:RhwpStandardPreviewContext.surrogates+=@{extension=$item.Extension;token=$surrogate}
    }
    $global:RhwpStandardPreviewContext.pixelSource=$result.comCaptureMode
    if ($result.explorer.owner.standard -eq $true) {
        if (!$result.explorer.previewPixelsObserved -or !$result.explorer.hwp -or !$result.explorer.hwpx) {
            throw ('The standard-user Explorer folder was available but both physical previews were not observed. '+$result.explorer.observation)
        }
        $global:RhwpStandardPreviewContext.desktopExplorer='both file selections and document pixels observed'
    } else {
        $global:RhwpStandardPreviewContext.desktopExplorer='no independently verified standard-user Explorer folder'
    }
    $global:RhwpStandardPreviewContext.phase='passed';Save-Token $global:RhwpStandardPreviewContext;exit 0
} catch {
    $global:RhwpStandardPreviewContext.error=$_.Exception.GetBaseException().Message
    $global:RhwpStandardPreviewContext.hresult='0x{0:X8}' -f $_.Exception.GetBaseException().HResult
    Save-Token $global:RhwpStandardPreviewContext
    if (!$global:RhwpStandardPreviewContext.valid) {exit 78}
    exit 1
} finally {if ($global:RhwpPreviewSurrogates) {$global:RhwpPreviewSurrogates.Dispose()}}
