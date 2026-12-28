[CmdletBinding()]
param([Parameter(Mandatory)][string]$ProbeScript,[Parameter(Mandatory)][string]$AppPath,
      [Parameter(Mandatory)][string]$HwpFixture,[Parameter(Mandatory)][string]$HwpxFixture,
      [Parameter(Mandatory)][string]$Helpers,[Parameter(Mandatory)][string]$Evidence,
      [string]$NativeDll,[switch]$DisposableProfile,[switch]$AllowDisposableAccount)
$ErrorActionPreference='Stop'
if (!$DisposableProfile -or $env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitProcess) {throw 'Use in a disposable x64 Windows profile.'}
$hosted=($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted')
if ($AllowDisposableAccount -and !$hosted) {throw 'Account/desktop changes require an explicitly disposable GitHub-hosted Windows VM.'}
$utf8=[Text.UTF8Encoding]::new($false)
$probe=(Resolve-Path -LiteralPath $ProbeScript).Path
$asset=@{exe=(Resolve-Path -LiteralPath $AppPath).Path;hwp=(Resolve-Path -LiteralPath $HwpFixture).Path;
    hwpx=(Resolve-Path -LiteralPath $HwpxFixture).Path;helpers=(Resolve-Path -LiteralPath $Helpers).Path;native=''}
if ($NativeDll) {$asset.native=(Resolve-Path -LiteralPath $NativeDll).Path}
Add-Type -Path (Join-Path $PSScriptRoot 'StandardPreviewToken.cs')
if ($AllowDisposableAccount) {
    Add-Type -Path (Join-Path $PSScriptRoot 'DisposablePreviewDesktop.cs')
    Add-Type -Path (Join-Path $PSScriptRoot 'PreviewCaptureDesktop.cs')
}
$parent=[StandardPreviewToken]::ProcessFacts($PID)
$id=[Guid]::NewGuid().ToString('N')
$base=if ($AllowDisposableAccount) {[Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)} else {[IO.Path]::GetTempPath()}
$work=Join-Path $base ('rhwp-preview-standard-'+$id)
$psExe=Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
$attempts=[Collections.Generic.List[object]]::new()
$captureGuards=[Collections.Generic.List[object]]::new()
$final=$null;$cleanupErrors=@()
function Grant-TrialAccess([string]$path,$sid,[string]$rights) {
    # Only new per-trial directories created below are ever ACL targets.
    if ($path -ne $work -and !$path.StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'Refusing ACL change outside this trial.'}
    $acl=Get-Acl -LiteralPath $path
    $rule=[Security.AccessControl.FileSystemAccessRule]::new($sid,$rights,'ContainerInherit, ObjectInherit','None','Allow')
    $acl.AddAccessRule($rule);Set-Acl -LiteralPath $path -AclObject $acl
}
function Run-Trial([string]$mode,$sid,$credential) {
    $capture=$null
    if ($AllowDisposableAccount) {
        try {
            $capture=[PreviewCaptureDesktop]::new(('RhwpPreview_'+[Guid]::NewGuid().ToString('N')))
            $captureGuards.Add([pscustomobject]@{mode=$mode;desktop=$capture})
        } catch {
            $captureGuards.Add([pscustomobject]@{mode=$mode;setupFailure=$_.Exception.GetBaseException().Message})
        }
    }
    try {Run-TrialProcess $mode $sid $credential $capture}
    finally {
        if ($capture) {
            try {$capture.Dispose()} catch {$script:cleanupErrors+=$_.Exception.GetBaseException().Message}
        }
    }
}
function Run-TrialProcess([string]$mode,$sid,$credential,$capture) {
    $trial=Join-Path $work $mode
    $output=Join-Path $trial 'output'
    $null=[IO.Directory]::CreateDirectory($output)
    Grant-TrialAccess $output $sid 'Modify'
    $jobFile=Join-Path $trial 'job.json'
    $sources=$asset.Clone()
    $sources.helpers=Join-Path $work 'NativeGuiProbe.Helpers.ps1'
    if ($mode -eq 'disposableStandard') {
        $bin=Join-Path $work 'package';$null=[IO.Directory]::CreateDirectory($bin)
        $names=@{exe='Rhwp.WinUI.exe';hwp='sample.hwp';hwpx='sample.hwpx';native='rhwp_native_ffi.dll'}
        foreach ($item in $names.GetEnumerator()) {
            if (!$asset[$item.Key]) {continue}
            # Keep the separately verified comparison DLL outside the single-file executable directory.
            $destination=if ($item.Key -eq 'native') {Join-Path $work $item.Value} else {Join-Path $bin $item.Value}
            [IO.File]::Copy($asset[$item.Key],$destination,$false)
            if ((Get-FileHash -Algorithm SHA256 -LiteralPath $destination).Hash -ne (Get-FileHash -Algorithm SHA256 -LiteralPath $asset[$item.Key]).Hash) {throw 'Copied acceptance input differs.'}
            $sources[$item.Key]=$destination
        }
    }
    $sources.mode=$mode;$sources.sid=$sid.Value;$sources.id=$id;$sources.output=$output
    if ($capture) {$sources.captureDesktop=$capture.Requested}
    $sources.probe=Join-Path $work 'Verify-ExplorerPreview.ps1';$sources.session=$parent.Session
    [IO.File]::WriteAllText($jobFile,($sources | ConvertTo-Json),$utf8)
    $childScript=Join-Path $work 'Invoke-StandardExplorerChild.ps1'
    $attempt=[ordered]@{mode=$mode;expectedSid=$sid.Value;exitCode=$null}
    $attempts.Add($attempt)
    if ($mode -eq 'sameSidSafer') {
        try {
            $process=[StandardPreviewToken]::StartNormalUserProbe($childScript,$jobFile)
        } catch {
            if ($_.Exception.GetBaseException() -isnot [ComponentModel.Win32Exception]) {throw}
            $attempt.phase='normal-user-token-launch';$attempt.error=$_.Exception.GetBaseException().Message
            return [pscustomobject]@{allowAlternate=$true;original=$null;passed=$false}
        }
    } else {
        $params=@{FilePath=$psExe;WorkingDirectory=$work;PassThru=$true;WindowStyle='Hidden';
            ArgumentList=@('-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-Sta','-File',('"{0}"' -f $childScript),'-JobFile',('"{0}"' -f $jobFile))}
        if ($credential) {$params.Credential=$credential;$params.LoadUserProfile=$true}
        $process=Start-Process @params
    }
    try {
        # Retain the Windows handle while the credential-launched process is alive.
        # Process.ExitCode can stay unset when Start-Process initially returned only its ID.
        $processHandle=$process.Handle
        if ($processHandle -eq [IntPtr]::Zero) {throw 'Could not retain the probe process handle.'}
        $attempt.processId=$process.Id
        if (!$process.WaitForExit(240000)) {
            $process.Kill();$null=$process.WaitForExit(10000);throw "$mode child timed out."
        }
        $attempt.exitCode=[StandardPreviewToken]::CompletedProcessExitCode($processHandle)
        $attempt.exitCodeSource='GetExitCodeProcess on the retained child handle'
    } finally {$process.Dispose()}
    $token=Join-Path $output 'token.json';$source=Join-Path $output 'original.json'
    if (Test-Path -LiteralPath $token) {$attempt.token=Get-Content -Raw -Encoding UTF8 -LiteralPath $token | ConvertFrom-Json}
    $receipt=$null
    if (Test-Path -LiteralPath $source) {$receipt=Get-Content -Raw -Encoding UTF8 -LiteralPath $source | ConvertFrom-Json}
    if ($receipt) {$attempt.productStage=$receipt.stage;$attempt.productError=$receipt.error;$attempt.productHresult=$receipt.hresult}
    $existingProfile=($receipt.stage -eq 'disposable profile baseline' -and
        ($receipt.error -like 'The disposable profile already contains *. No test associations were written.' -or
         $receipt.error -in @('The disposable profile must start without an RHWP preview CLSID.','The disposable profile contains a prior RHWP preview registration.')))
    $alternate=($mode -eq 'sameSidSafer' -and
        ($attempt.exitCode -eq 78 -or $attempt.token.environmentBlock -eq 'editor-token' -or $existingProfile -or ($attempt.token.clrActivation -eq '0x80040154') -or
            ($receipt.stage -in @('real out-of-process preview, resize, switch and unload','real preview, resize, switch and unload',
                'Details pane thumbnails through the Windows Shell') -and $receipt.hresult -eq '0x80040154')))
    return [pscustomobject]@{allowAlternate=$alternate;original=$receipt;passed=($attempt.exitCode -eq 0 -and $attempt.token.phase -eq 'passed' -and $receipt.status -eq 'passed')}
}
try {
    if ([IO.Directory]::Exists($work)) {throw 'Trial folder already exists.'}
    $null=[IO.Directory]::CreateDirectory($work)
    $sid=[Security.Principal.SecurityIdentifier]::new($parent.Sid)
    Grant-TrialAccess $work $sid 'ReadAndExecute'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'StandardPreviewToken.cs'),(Join-Path $PSScriptRoot 'Invoke-StandardExplorerChild.ps1') -Destination $work
    if ($AllowDisposableAccount) {Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PreviewCaptureDesktop.cs') -Destination $work}
    Copy-Item -LiteralPath (Join-Path (Split-Path -LiteralPath $probe) 'ExplorerPreviewHost.ps1') -Destination $work
    Copy-Item -LiteralPath $asset.helpers -Destination (Join-Path $work 'NativeGuiProbe.Helpers.ps1')
    Copy-Item -LiteralPath $probe -Destination (Join-Path $work 'Verify-ExplorerPreview.ps1')
    if ((Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $work 'Verify-ExplorerPreview.ps1')).Hash) {
        throw 'The copied original Windows acceptance script differs.'
    }
    if (!$parent.AdminEnabled -and $parent.Integrity -ge 8192 -and $parent.Integrity -lt 12288) {
        $final=Run-Trial 'interactiveStandard' $sid $null
    } else {
        $final=Run-Trial 'sameSidSafer' $sid $null
    }
    if (!$final.passed -and $final.allowAlternate -and $AllowDisposableAccount) {
        $name='rhwpv'+$id.Substring(0,13);$user=$null;$lease=$null;$secret=$null
        try {
            if (Get-LocalUser -Name $name -ErrorAction SilentlyContinue) {throw 'Disposable account collision.'}
            $bytes=[byte[]]::new(30);$rng=[Security.Cryptography.RandomNumberGenerator]::Create()
            try {$rng.GetBytes($bytes)} finally {$rng.Dispose()}
            $secret=ConvertTo-SecureString ([Convert]::ToBase64String($bytes)+'aA9!') -AsPlainText -Force
            [Array]::Clear($bytes,0,$bytes.Length)
            $user=New-LocalUser -Name $name -Password $secret -AccountExpires ([DateTime]::Now.AddHours(1))
            $users=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
            if (!(Get-LocalGroupMember -SID $users | Where-Object {$_.SID -eq $user.SID})) {Add-LocalGroupMember -SID $users -Member $user}
            Grant-TrialAccess $work $user.SID 'ReadAndExecute'
            $lease=[DisposablePreviewDesktop]::new($user.SID.Value)
            $credential=[PSCredential]::new(($env:COMPUTERNAME+'\'+$name),$secret)
            $final=Run-Trial 'disposableStandard' $user.SID $credential
        } finally {
            if ($user) {
                # This SID was just created and could only have processes from the disposable trial.
                try {
                    foreach ($p in @(Get-Process | Where-Object {$_.SessionId -eq $parent.Session})) {
                        try {$f=[StandardPreviewToken]::ProcessFacts($p.Id)} catch {continue}
                        if ($f.Sid -eq $user.SID.Value) {try {$p.Kill();$null=$p.WaitForExit(5000)} catch {}}
                    }
                } catch {$cleanupErrors+=$_.Exception.Message}
                if ($lease) {try {$lease.Dispose()} catch {$cleanupErrors+=$_.Exception.Message}}
                try {
                    [DisposablePreviewDesktop]::DeleteTestProfile($user.SID.Value,$name)
                } catch {$cleanupErrors+=$_.Exception.GetBaseException().Message}
                try {Remove-LocalUser -SID $user.SID} catch {$cleanupErrors+=$_.Exception.GetBaseException().Message}
            }
            if ($secret) {$secret.Dispose()}
        }
    }
    if (!$final.passed) {throw 'The standard-user Explorer preview acceptance did not pass. See token, HRESULT and product-stage evidence.'}
} catch {$failure=$_.Exception.GetBaseException().Message}
finally {
    if ($work -and [IO.Directory]::Exists($work)) {
        try {Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop}
        catch {$cleanupErrors+=$_.Exception.GetBaseException().Message}
    }
    $result=if ($final -and $final.original) {$final.original} else {[pscustomobject]@{status='failed';executableSha256=(Get-FileHash -LiteralPath $asset.exe -Algorithm SHA256).Hash}}
    $details=[ordered]@{parent=$parent;originalProbeSha256=(Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash;attempts=$attempts;captureGuards=$captureGuards;cleanupErrors=$cleanupErrors}
    $result | Add-Member -NotePropertyName standardUser -NotePropertyValue $details -Force
    if ($failure -or $cleanupErrors.Count) {$result.status='failed';$result | Add-Member -NotePropertyName standardUserError -NotePropertyValue ($failure+' '+($cleanupErrors -join ' ')) -Force}
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($Evidence),($result | ConvertTo-Json -Depth 24),$utf8)
}
if ($result.status -ne 'passed') {throw $result.standardUserError}
