[CmdletBinding()]
param([Parameter(Mandatory)][string]$JobFile)
$ErrorActionPreference='Stop'
# Windows PowerShell needs its own inbox modules when the enclosing runner used pwsh.
$inbox=Join-Path $PSHOME 'Modules'
if (($env:PSModulePath -split ';') -notcontains $inbox) {$env:PSModulePath=$inbox+';'+$env:PSModulePath}
$job=Get-Content -Raw -LiteralPath $JobFile | ConvertFrom-Json
$receipt=Join-Path $job.output 'original.json'
$tokenFile=Join-Path $job.output 'token.json'
function Save-Token($record) {
    [IO.File]::WriteAllText($tokenFile,($record | ConvertTo-Json -Depth 9),[Text.UTF8Encoding]::new($false))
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
    $result=Get-Content -Raw -LiteralPath $receipt | ConvertFrom-Json
    if ($result.status -ne 'passed' -or !$result.defaultOff -or !$result.restoredBoth -or !$result.preservedReplacement -or
        !$result.defaultAppsPreserved -or !$result.closed -or @($result.com).Count -ne 2 -or
        $global:RhwpStandardPreviewContext.clrActivation -ne '0x00000000') {throw 'The original registration, COM, or restoration evidence is incomplete.'}
    $global:RhwpStandardPreviewContext.phase='surrogate'
    $global:RhwpStandardPreviewContext.surrogates=@()
    foreach ($item in $result.com) {
        if ($item.Server -ine 'prevhost' -or !$item.Initial -or !$item.Resized -or
            $item.ServerIntegrity -notmatch '^S-1-16-([0-9]+)$' -or [int]$Matches[1] -gt 8192) {throw 'Missing physical low/medium-integrity Prevhost evidence.'}
        $surrogate=$global:RhwpPreviewSurrogates.FactsFor([int]$item.ServerPid)
        if ($surrogate.Name -ine 'prevhost' -or $surrogate.Sid -ne $job.sid -or $surrogate.Session -ne $job.session -or
            $surrogate.Integrity -gt 8192 -or $surrogate.AdminEnabled) {throw 'Preview HWND belongs to a different or privileged surrogate.'}
        $global:RhwpStandardPreviewContext.surrogates+=@{extension=$item.Extension;token=$surrogate}
    }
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
