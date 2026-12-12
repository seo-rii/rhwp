[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $HwpFixture,
    [Parameter(Mandatory)][string] $HwpxFixture,
    [Parameter(Mandatory)][string] $Helpers,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $NativeDll,
    [switch] $DisposableProfile,
    [scriptblock] $ObserveContext,
    [scriptblock] $RunPreview
)
$ErrorActionPreference='Stop'
if (!$DisposableProfile -or ![Environment]::Is64BitProcess -or $env:OS -ne 'Windows_NT') {
    throw 'Run with -DisposableProfile in a disposable x64 Windows test profile.'
}
. $Helpers
. (Join-Path $PSScriptRoot 'ExplorerPreviewHost.ps1')
$exe=(Resolve-Path -LiteralPath $AppPath).Path
$cls='{E9B092C1-CAFB-4F07-8F2E-9058990E8526}'
$iid='{8895b1c6-b41f-4c1c-a562-0d564250836f}'
$classes='Software\Classes'
$class="$classes\CLSID\$cls"
$handlers='Software\Microsoft\Windows\CurrentVersion\PreviewHandlers'
$receipt='Software\rhwp\ExplorerPreview'
$appId='{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}'
$hk=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)
$merged=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::ClassesRoot,[Microsoft.Win32.RegistryView]::Registry64)
$machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
$id=[Guid]::NewGuid().ToString('N')
$prog="RHWP.PreviewAcceptance.HwpDocs.$id"
$progSlot="$classes\$prog\shellex\$iid"
$extensions=@('.hwp','.hwpx')
$folder=Join-Path ([IO.Path]::GetTempPath()) "rhwp-explorer-preview-$id"
$files=@{'.hwp'=(Join-Path $folder 'binary.hwp');'.hwpx'=(Join-Path $folder 'xml.hwpx')}
$owners=@{}; $associations=@{}; $defaultSnapshot=@{}; $choices=@{}
$trialRoles=@($progSlot)
$settings=Join-Path $env:LOCALAPPDATA 'rhwp\WinUI\settings.json'
$settingsExisted=[IO.File]::Exists($settings)
if ($settingsExisted) {$oldSettings=[IO.File]::ReadAllBytes($settings)}
$app=$null; $dialog=$null; $folderCreated=$false
$changes=[Collections.Generic.List[object]]::new()
$testWrites=@{}
$emptyCandidates=[Collections.Generic.List[string]]::new()
$report=[ordered]@{status='failed'; stage='disposable profile baseline'; executableSha256=(Get-FileHash $exe -Algorithm SHA256).Hash; probeIntegrity=[RhwpExplorerPreviewProbe]::IntegrityLevel($PID)}
$report.associationChecks=[Collections.Generic.List[object]]::new()
$ae=[System.Windows.Automation.AutomationElement]

function Read-Value([string]$path,[string]$name='',[Microsoft.Win32.RegistryKey]$root=$hk) {
    $k=$root.OpenSubKey($path)
    try {
        if ($k -and $k.GetValueNames() -contains $name) {
            return [pscustomobject]@{path=$path;name=$name;exists=$true;kind=$k.GetValueKind($name);value=$k.GetValue($name,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)}
        }
        return [pscustomobject]@{path=$path;name=$name;exists=$false;kind=$null;value=$null}
    } finally {if ($k) {$k.Dispose()}}
}
function Is-Amd64Server([string]$path) {
    $stream=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        $reader=[IO.BinaryReader]::new($stream)
        if ($stream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D) {return $false}
        $stream.Position=60
        $pe=$reader.ReadUInt32()
        if ($pe -lt 64 -or $pe -gt ($stream.Length - 6)) {return $false}
        $stream.Position=$pe
        return $reader.ReadUInt32() -eq 0x4550 -and $reader.ReadUInt16() -eq 0x8664
    } finally {$stream.Dispose()}
}
function Installed-Providers {
    $found=@{}
    foreach ($hive in @($machine,$hk)) {
        $list=$hive.OpenSubKey($handlers)
        if (!$list) {continue}
        try {
            foreach ($name in $list.GetValueNames()) {
                $guid=[Guid]::Empty
                if (![Guid]::TryParse($name,[ref]$guid)) {continue}
                $provider=$guid.ToString('B')
                if ($provider -ieq $cls -or $found.ContainsKey($provider)) {continue}
                try {$server=(Read-Value "CLSID\$provider\InprocServer32" '' $merged).value}
                catch [System.Security.SecurityException] {continue} catch [UnauthorizedAccessException] {continue}
                if ($server -isnot [string] -or !$server) {continue}
                $server=[Environment]::ExpandEnvironmentVariables($server.Trim('"'))
                if (![IO.Path]::IsPathRooted($server)) {$server=Join-Path ([Environment]::SystemDirectory) $server}
                if (![IO.File]::Exists($server)) {continue}
                try {if (!(Is-Amd64Server $server)) {continue}}
                catch [IO.IOException] {continue} catch [UnauthorizedAccessException] {continue}
                $found[$provider]=[pscustomobject]@{clsid=$provider; name=$list.GetValue($name); handlerList=$list.Name; server=$server; peMachine='AMD64'}
            }
        } finally {$list.Dispose()}
    }
    return @($found.Values | Sort-Object name,clsid)
}
function Remember-EmptyAncestors([string]$path) {
    while ($path -and $path -ne 'Software') {
        $k=$hk.OpenSubKey($path)
        if ($k) {$k.Dispose(); break}
        if (!$emptyCandidates.Contains($path)) {$emptyCandidates.Add($path)}
        $path=[IO.Path]::GetDirectoryName($path)
    }
}
function Remember-TrialSlot([string]$path,[string]$name='') {
    if (!($changes | Where-Object {$_.path -eq $path -and $_.name -eq $name})) {
        $changes.Add((Read-Value $path $name)); Remember-EmptyAncestors $path
    }
}
function Write-TestValue([string]$path,[string]$name,[string]$value) {
    Remember-TrialSlot $path $name
    $k=$hk.CreateSubKey($path)
    try {$k.SetValue($name,$value,[Microsoft.Win32.RegistryValueKind]::String)} finally {$k.Dispose()}
    $key="$path|$name"; $testWrites[$key]=@($testWrites[$key])+@($value)
}
function User-Choice([string]$extension) {
    foreach ($name in @('UserChoice','UserChoiceLatest')) {
        $k=$hk.OpenSubKey("Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$extension\$name")
        if ($k) {$k.Dispose();return $true}
    }
    return $false
}
function Assert-Defaults {
    foreach ($ext in $files.Keys) {
        $v=Read-Value "$classes\$ext"
        if (!$v.exists -or $v.value -cne $defaultSnapshot[$ext] -or (User-Choice $ext) -cne $choices[$ext]) {throw "Default app changed for $ext."}
    }
}
function Wait-For([string]$what,[scriptblock]$predicate,[int]$seconds=12) {
    $deadline=[DateTime]::UtcNow.AddSeconds($seconds)
    do {
        try {$result=& $predicate; if ($result) {return $result}}
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $what."
}
function Visible($w,[string]$automationId) {
    $q=[System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$automationId),
        [System.Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty,$false))
    $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$q)
}
function Editor-Windows {
    $app.Refresh()
    if ($app.HasExited) {throw "The editor exited with code $($app.ExitCode) while locating an automation control."}
    $owned=[System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,[int]$app.Id)
    $ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owned)
}
function Editor-Control([string]$id,[switch]$DocumentWindow,[switch]$IncludeOffscreen) {
    foreach ($window in (Editor-Windows)) {
        try {
            if ($window.Current.IsOffscreen) {continue}
            $control=if ($IncludeOffscreen) {Find-RhwpId $window $id} else {Visible $window $id}
            if (!$control -or $control.Current.ProcessId -ne $app.Id -or !$control.Current.IsEnabled) {continue}
            if ($DocumentWindow -and @(Read-RhwpParagraphs $window).Count -eq 0) {continue}
            return [pscustomobject]@{window=$window;control=$control}
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
    }
}
function Invoke-Control($control) {
    if (!$control -or $control.Current.ProcessId -ne $app.Id -or !$control.Current.IsEnabled) {throw 'The target editor control is unavailable.'}
    $pattern=$null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) {$pattern.Invoke();return}
    throw "The editor control $($control.Current.AutomationId) does not expose InvokePattern."
}
function Settings-Window {
    # Prefer the separately owned PropertyWindow when the WinUI provider also
    # exposes its subtree below the document window.
    $windows=@(Editor-Windows) | Sort-Object { [int]($_.Current.NativeWindowHandle -eq $report.settingsAutomation.documentWindow) }
    foreach ($window in $windows) {
        try {
            if ($window.Current.IsOffscreen -or !(Visible $window 'PropertyClose')) {continue}
            foreach ($id in @('ExplorerPreviewEnabled','OpenDocumentsInTabs','SettingsFilesTab','SettingsGeneralTab')) {
                $marker=Find-RhwpId $window $id
                if ($marker -and $marker.Current.ProcessId -eq $app.Id) {return $window}
            }
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
    }
}
function Get-Toggle {
    $t=Find-RhwpId $dialog 'ExplorerPreviewEnabled'
    if ($t -and $t.Current.ProcessId -eq $app.Id -and $t.Current.IsEnabled) {
        return $t.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    }
}
function Set-Preview([bool]$on) {
    $pattern=Wait-For 'enabled Explorer preview setting' {Get-Toggle}
    $wanted=if($on){'On'}else{'Off'}
    if ($pattern.Current.ToggleState.ToString() -ne $wanted) {$pattern.Toggle()}
    $null=Wait-For "Explorer preview setting $wanted" { $t=Get-Toggle; $t -and $t.Current.ToggleState.ToString() -eq $wanted }
}
function Role-Evidence([string]$type) {
    $role="$type\shellex\$iid"
    [ordered]@{key=$role; currentUser=(Read-Value "$classes\$role").value; effective=(Read-Value $role '' $merged).value}
}
function Association-Evidence {
    $e=[ordered]@{progId=$prog; progIdSlot=(Role-Evidence $prog); extensions=[ordered]@{}; shell=[ordered]@{}}
    foreach ($ext in $extensions) {
        $type=(Read-Value $ext 'PerceivedType' $merged).value
        $roles=[ordered]@{defaultProgId=(Read-Value $ext '' $merged).value; extension=(Role-Evidence $ext); systemFileAssociation=(Role-Evidence "SystemFileAssociations\$ext")}
        if ($type -and $type -notmatch '[\\/]') {$roles.perceivedTypeRole=Role-Evidence "SystemFileAssociations\$type"}
        try {$roles.shellProgId=[RhwpExplorerPreviewProbe]::ResolveProgId($files[$ext])}
        catch {$cause=$_.Exception.GetBaseException();$roles.shellProgId='0x{0:X8} {1}' -f $cause.HResult,$cause.Message}
        $e.extensions[$ext]=$roles
        try {$e.shell[$ext]=[RhwpExplorerPreviewProbe]::Resolve($files[$ext])}
        catch {$cause=$_.Exception.GetBaseException();$e.shell[$ext]='0x{0:X8} {1}' -f $cause.HResult,$cause.Message}
    }
    return $e
}
function Wait-Owners([string]$phase,$expected,$shellExpected,$expectedProg) {
    $check=[ordered]@{phase=$phase; expectedExtensionSlots=$expected; expectedShell=$shellExpected; expectedProgIdSlot=$expectedProg; passed=$false}
    $report.associationChecks.Add($check)
    $null=Wait-For "$phase registry and Shell association array" {
        $actual=Association-Evidence
        $check.actual=$actual
        if (@($expectedProg) -notcontains $actual.progIdSlot.currentUser) {return $false}
        foreach ($ext in $extensions) {
            if ($actual.extensions[$ext].extension.currentUser -ine $expected[$ext] -or
                @($shellExpected[$ext]) -notcontains $actual.shell[$ext]) {return $false}
        }
        return $true
    }
    Assert-Defaults
    $check.passed=$true
    return $check.actual.shell
}
# Match both saved providers and the run's unique default ProgID before cleaning an interrupted opt-in.
function Clear-TrialRegistration {
    $value=Read-Value $receipt 'Registration'
    if (!$value.exists) {return}
    $record=$value.value | ConvertFrom-Json
    foreach ($ext in $files.Keys) {
        if ((Read-Value "$classes\$ext").value -cne $prog -or $record.Previous.$ext.Text -ine $owners[$ext]) {throw 'A different registration owns this receipt.'}
    }
    $slots=@(
        @("$class\InprocServer32",'',$record.Server), @("$class\InprocServer32",'ThreadingModel','Apartment'),
        @($class,'','RHWP 한글 문서 미리 보기'), @($class,'AppID',$appId), @($handlers,$cls,'RHWP 한글 문서 미리 보기'),
        @($receipt,'Registration',$value.value))
    foreach ($slot in $slots) {
        if ((Read-Value $slot[0] $slot[1]).value -ceq $slot[2]) {
            $k=$hk.OpenSubKey($slot[0],$true)
            try {$k.DeleteValue($slot[1],$false)} finally {$k.Dispose()}
        }
    }
    $report.cleanedInterruptedRegistration=$true
}
function Try-Explorer {
    $proof=[ordered]@{windowOpened=$false; firstFileSelected=$false; previewPixelsObserved=$false; captureSource='desktop'}
    $report.explorer=$proof
    $shell=$null; $browser=$null; $toggleSent=$false
    try {
        try {
            $shell=New-Object -ComObject Shell.Application
            $prior=@($shell.Windows() | ForEach-Object {[long]$_.HWND})
            $shell.Explore($folder)
        } catch {
            $proof.observation='Explorer could not open a dedicated folder. '+$_.Exception.GetBaseException().Message
            return $proof
        }
        $deadline=[DateTime]::UtcNow.AddSeconds(8)
        do {
            foreach ($candidate in @($shell.Windows())) {
                try {
                    if ($prior -notcontains [long]$candidate.HWND -and $candidate.Document.Folder.Self.Path -eq $folder -and
                        [IO.Path]::GetFileName($candidate.FullName) -ieq 'explorer.exe') {$browser=$candidate;break}
                } catch [Runtime.InteropServices.COMException] {}
            }
            if (!$browser) {Start-Sleep -Milliseconds 150}
        } while (!$browser -and [DateTime]::UtcNow -lt $deadline)
        if (!$browser) {$proof.observation='No dedicated Explorer folder HWND was available.';return $proof}
        $window=[IntPtr]([long]$browser.HWND);$proof.windowOpened=$true
        if ($ObserveContext) {
            $owner=& $ObserveContext 'explorerWindow' $window
            if ($null -eq $owner -or $owner.standard -isnot [bool]) {throw 'Explorer context observation did not identify its owner.'}
            $proof.owner=$owner
            if (!$owner.standard) {$proof.observation='The dedicated Explorer folder belongs to another security context.';return $proof}
        }
        function Select-File([string]$p) {
            $item=$browser.Document.Folder.ParseName([IO.Path]::GetFileName($p))
            if (!$item) {throw 'Explorer could not find the copied fixture.'}
            $browser.Document.SelectItem($item,29)
            $null=Wait-For 'real Explorer selection' {
                $s=$browser.Document.SelectedItems();$s.Count -eq 1 -and $s.Item(0).Path -eq $p
            } 5
        }
        Select-File $files['.hwp'];$proof.firstFileSelected=$true
        $null=[RhwpExplorerPreviewProbe]::SetForegroundWindow($window)
        $deadline=[DateTime]::UtcNow.AddSeconds(3)
        while (![RhwpExplorerPreviewProbe]::Foreground($window) -and [DateTime]::UtcNow -lt $deadline) {Start-Sleep -Milliseconds 100}
        if (![RhwpExplorerPreviewProbe]::Foreground($window)) {$proof.observation='Explorer could not be brought to the foreground.';return $proof}
        $deadline=[DateTime]::UtcNow.AddSeconds(3)
        do {$pane=[RhwpExplorerPreviewProbe]::FindExplorerPane($window);if ($pane -ne [IntPtr]::Zero) {break};Start-Sleep -Milliseconds 150}
        while ([DateTime]::UtcNow -lt $deadline)
        if ($pane -eq [IntPtr]::Zero) {
            if (![RhwpExplorerPreviewProbe]::Foreground($window)) {$proof.observation='Explorer lost focus before opening the pane.';return $proof}
            [RhwpAcceptanceInput]::Press([UInt16[]]@(0x12,0x50));$toggleSent=$true
            $deadline=[DateTime]::UtcNow.AddSeconds(7)
            do {$pane=[RhwpExplorerPreviewProbe]::FindExplorerPane($window);if ($pane -ne [IntPtr]::Zero) {break};Start-Sleep -Milliseconds 150}
            while ([DateTime]::UtcNow -lt $deadline)
        }
        if ($pane -eq [IntPtr]::Zero) {$proof.observation='The interactive Explorer preview child was not observed.';return $proof}
        $proof.hwp=[RhwpExplorerPreviewProbe]::ExplorerFrame($window,$null)
        Select-File $files['.hwpx']
        $proof.secondFileSelected=$true
        $proof.hwpx=[RhwpExplorerPreviewProbe]::ExplorerFrame($window,$proof.hwp)
        if ($proof.hwp.Source -ne 'desktop' -or $proof.hwpx.Source -ne 'desktop') {throw 'Physical Explorer evidence needs two desktop captures.'}
        $proof.previewPixelsObserved=$true
    } finally {
        try {
            if ($toggleSent -and $browser) {
                $null=[RhwpExplorerPreviewProbe]::SetForegroundWindow($window)
                $null=Wait-For 'owned Explorer folder foreground before restoring its pane' {[RhwpExplorerPreviewProbe]::Foreground($window)} 4
                [RhwpAcceptanceInput]::Press([UInt16[]]@(0x12,0x50))
            }
        } finally {
            if ($browser) {$browser.Quit(); $null=[Runtime.InteropServices.Marshal]::ReleaseComObject($browser)}
            if ($shell) {$null=[Runtime.InteropServices.Marshal]::ReleaseComObject($shell)}
        }
    }
    return $proof
}

try {
    $existing=$hk.OpenSubKey($class)
    if ($existing) {$existing.Dispose();throw 'The disposable profile must start without an RHWP preview CLSID.'}
    if ((Read-Value $handlers $cls).exists -or (Read-Value $receipt 'Registration').exists) {throw 'The disposable profile contains a prior RHWP preview registration.'}
    # Check both extensions before changing either. Never replace a real user choice,
    # a profile's existing class registration, or an existing per-user preview role.
    $guard=@("$classes\$prog")
    foreach ($ext in $extensions) {
        $guard+=@("$classes\$ext","Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$ext",
            "$classes\SystemFileAssociations\$ext\shellex\$iid")
    }
    foreach ($path in $guard) {
        $existing=$hk.OpenSubKey($path)
        if ($existing) {$existing.Dispose();throw "The disposable profile already contains $path. No test associations were written."}
    }
    $existing=$merged.OpenSubKey($prog)
    if ($existing) {$existing.Dispose();throw 'The generated ProgID already exists in the merged classes hive.'}
    foreach ($path in @("$class\InprocServer32",$handlers,$receipt)) {Remember-EmptyAncestors $path}
    $null=[IO.Directory]::CreateDirectory($folder);$folderCreated=$true
    Copy-Item -LiteralPath $HwpFixture -Destination $files['.hwp']
    Copy-Item -LiteralPath $HwpxFixture -Destination $files['.hwpx']
    $report.fixtures=@{hwp=(Get-FileHash $files['.hwp']).Hash;hwpx=(Get-FileHash $files['.hwpx']).Hash}
    $providers=@(Installed-Providers)
    $report.installedProviders=$providers
    if ($providers.Count -eq 1) {
        $alias=[Guid]::NewGuid().ToString('B')
        $occupied=$merged.OpenSubKey("CLSID\$alias")
        if ($occupied) {$occupied.Dispose();throw 'The generated alias CLSID is already registered.'}
        Write-TestValue "$classes\CLSID\$alias" '' 'Disposable alias for an installed preview handler'
        Write-TestValue "$classes\CLSID\$alias\TreatAs" '' $providers[0].clsid
        Write-TestValue $handlers $alias 'Disposable alias for an installed preview handler'
        $result=[RhwpExplorerPreviewProbe]::VerifyAlias($alias,$providers[0].clsid)
        $report.providerAlias=@{clsid=$alias;target=$providers[0].clsid;activation=$result}
        if ($result -eq 'verified') {$providers+=@([pscustomobject]@{clsid=$alias})}
    }
    $distinct=$providers.Count -ge 2
    $progOwner=if ($providers.Count) {$providers[0].clsid}
    $extOwner=if ($distinct) {$providers[1].clsid} else {$progOwner}
    $foreign=$progOwner
    $foreignProg=$extOwner
    Write-TestValue "$classes\$prog" '' 'Disposable HWP and HWPX application'
    Write-TestValue "$classes\$prog\shell\open\command" '' ('"{0}" "%1"' -f $exe)
    Remember-TrialSlot $progSlot
    if ($progOwner) {Write-TestValue $progSlot '' $progOwner}
    foreach ($ext in $extensions) {
        $choices[$ext]=User-Choice $ext
        Write-TestValue "$classes\$ext" '' $prog
        $defaultSnapshot[$ext]=$prog
        $associations[$ext]="$classes\$ext\shellex\$iid"
        $sfa="$classes\SystemFileAssociations\$ext\shellex\$iid"
        $trialRoles+=@($associations[$ext],$sfa)
        Remember-TrialSlot $associations[$ext]
        Remember-TrialSlot $sfa
        $owners[$ext]=if ($ext -eq '.hwpx' -and $providers.Count -ge 3) {$providers[2].clsid} else {$extOwner}
    }
    if ($report.providerAlias -and $report.providerAlias.activation -eq 'verified') {
        Write-TestValue $progSlot '' $alias
        [RhwpExplorerPreviewProbe]::NotifyAssociations()
        $aliasShell=(Association-Evidence).shell
        $report.providerAlias.shell=$aliasShell
        # A Shell implementation might normalize a TreatAs alias to the underlying CLSID.
        # Such an alias cannot distinguish which association slot actually won.
        if ($aliasShell['.hwp'] -ine $alias -or $aliasShell['.hwpx'] -ine $alias) {
            $distinct=$false
            foreach ($ext in $extensions) {$owners[$ext]=$progOwner}
        }
        Write-TestValue $progSlot '' $progOwner
    }
    [RhwpExplorerPreviewProbe]::NotifyAssociations()
    $report.stage='resolve a shared ProgID without extension preview slots'
    if ($progOwner) {
        $null=Wait-Owners 'only the shared ProgID is present' @{'.hwp'=$null;'.hwpx'=$null} @{'.hwp'=$progOwner;'.hwpx'=$progOwner} $progOwner
    }
    $report.stage='measure precedence with different extension and ProgID providers'
    $possible=@{}
    $baseline=Association-Evidence
    foreach ($ext in $extensions) {
        if ($owners[$ext]) {
            Write-TestValue $associations[$ext] '' $owners[$ext]
            $possible[$ext]=@($owners[$ext],$progOwner)
        } else {$possible[$ext]=$baseline.shell[$ext]}
    }
    [RhwpExplorerPreviewProbe]::NotifyAssociations()
    $originalShell=Wait-Owners 'existing extension and shared ProgID providers' $owners $possible $progOwner
    $report.originalPriority=[ordered]@{}
    $activeProg=$progOwner
    foreach ($ext in $extensions) {
        $report.originalPriority[$ext]=if (!$distinct) {'undetermined'} elseif ($originalShell[$ext] -ieq $progOwner) {'ProgID'} else {'extension'}
        if ($report.originalPriority[$ext] -eq 'ProgID') {$activeProg=$cls}
    }
    if (!$distinct) {$activeProg=@($progOwner,$cls)}
    $report.expectedOptIn=[ordered]@{extensions=@{'.hwp'=$cls;'.hwpx'=$cls}; sharedProgId=$activeProg}
    $report.previousShell=$originalShell
    $report.stage='default setting in packaged app'
    $app=Start-RhwpProbe $exe $files['.hwpx']
    if ($ObserveContext) {$null=& $ObserveContext 'appStarted' $app.Id}
    $report.appIntegrity=[RhwpExplorerPreviewProbe]::IntegrityLevel($app.Id)
    $report.settingsAutomation=[ordered]@{pid=$app.Id; step='find FileMenu'}
    $file=Wait-For 'FileMenu in the owned document window' {Editor-Control 'FileMenu' -DocumentWindow} 20
    $menu=$file.control
    $report.settingsAutomation.documentWindow=$file.window.Current.NativeWindowHandle
    $report.settingsAutomation.step='expand FileMenu'
    $expand=$null
    if ($menu.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$expand)) {
        if ($expand.Current.ExpandCollapseState.ToString() -ne 'Expanded') {$expand.Expand()}
        $report.settingsAutomation.menuPattern='ExpandCollapse'
    } else {
        Invoke-Control $menu
        $report.settingsAutomation.menuPattern='Invoke'
    }
    $report.settingsAutomation.step='invoke EditorSettings'
    $entry=Wait-For 'EditorSettings in the owned document or menu flyout' {
        $visible=Editor-Control 'EditorSettings'
        if ($visible) {return $visible}
        Editor-Control 'EditorSettings' -IncludeOffscreen
    }
    $report.settingsAutomation.menuWindow=$entry.window.Current.NativeWindowHandle
    Invoke-Control $entry.control
    $report.settingsAutomation.step='find settings window'
    $dialog=Wait-For 'owned settings window with exact settings control IDs' {Settings-Window}
    $report.settingsAutomation.settingsWindow=$dialog.Current.NativeWindowHandle
    $report.settingsAutomation.step='find ExplorerPreviewEnabled'
    if (!(Visible $dialog 'ExplorerPreviewEnabled')) {
        $tab=Find-RhwpId $dialog 'SettingsFilesTab'
        $select=$null
        if (!$tab -or !$tab.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$select)) {
            # Some Pivot providers expose the header as a separate selectable peer.
            $q=[System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty,'파일'),
                [System.Windows.Automation.PropertyCondition]::new($ae::IsSelectionItemPatternAvailableProperty,$true))
            $tab=$dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$q)
            if ($tab) {$select=$tab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)}
        }
        if (!$select -or $tab.Current.ProcessId -ne $app.Id -or !$tab.Current.IsEnabled) {throw 'The owned file preferences tab has no selectable automation peer.'}
        if (!$select.Current.IsSelected) {$select.Select()}
        $report.settingsAutomation.fileTab='SelectionItem'
    } else {
        $report.settingsAutomation.fileTab='preview control already visible'
    }
    $initial=Wait-For 'ExplorerPreviewEnabled' {Get-Toggle}
    if ($initial.Current.ToggleState.ToString() -ne 'Off') {throw 'A clean profile did not start with opt-in disabled.'}
    $report.settingsAutomation.step='observed default toggle'
    $report.defaultOff=$true
    $report.stage='enable, resolve both associations and verify registered image'
    Set-Preview $true
    $enabled=@{'.hwp'=$cls;'.hwpx'=$cls}
    $null=Wait-Owners 'RHWP opted in' $enabled $enabled $activeProg
    $server=(Read-Value "$class\InprocServer32").value
    $directory=Join-Path $env:LOCALAPPDATA 'rhwp\ExplorerPreview'
    $name='rhwp_native_ffi.dll'
    $bundle=[IO.Path]::GetDirectoryName($server)
    if ((Read-Value $class 'AppID').value -ine $appId -or (Read-Value "$class\InprocServer32" 'ThreadingModel').value -ine 'Apartment' -or
        !(Read-Value $handlers $cls).exists -or !(Test-Path -LiteralPath $server) -or [IO.Path]::GetFileName($server) -ine $name -or
        [IO.Path]::GetDirectoryName($bundle) -ine $directory -or [IO.Path]::GetFileName($bundle) -cnotmatch '^[a-f0-9]{64}$') {throw 'Incomplete or unexpected per-user preview COM registration.'}
    if (!$NativeDll) {
        $app.Refresh()
        $NativeDll=$app.Modules | Where-Object {$_.ModuleName -ieq $name} | Select-Object -First 1 -ExpandProperty FileName
        if (!$NativeDll) {throw 'The packaged editor native DLL was not loaded. Supply -NativeDll with the accompanying build artifact.'}
    }
    $packaged=(Get-FileHash -LiteralPath $NativeDll).Hash
    if ((Get-FileHash $server).Hash -cne $packaged) {throw 'The registered server is not the packaged native DLL.'}
    $report.server=@{path=$server;sha256=$packaged;appId=(Read-Value $class 'AppID').value}
    $report.shellResolved=@{hwp=[RhwpExplorerPreviewProbe]::Resolve($files['.hwp']);hwpx=[RhwpExplorerPreviewProbe]::Resolve($files['.hwpx'])}
    $stageErrors=[Collections.Generic.List[object]]::new()
    $report.previewChecks=[Collections.Generic.List[object]]::new()
    function Invoke-PreviewCheck([string]$name,[scriptblock]$check) {
        $report.stage=$name
        Write-RhwpEvidence $Evidence $report
        try {
            & $check
            $report.previewChecks.Add([ordered]@{name=$name;status='completed'})
        } catch {
            $stageErrors.Add([pscustomobject]@{name=$name;failure=$_})
            $report.previewChecks.Add([ordered]@{name=$name;status='failed';error=$_.Exception.ToString();scriptStackTrace=$_.ScriptStackTrace})
        }
    }
    Invoke-PreviewCheck 'real preview, resize, switch and unload' {
        if ($ObserveContext) {$null=& $ObserveContext 'providerEnabled' $null}
        try {
            if ($RunPreview) {$null=& $RunPreview $files['.hwp'] $files['.hwpx'] $server}
            else {$null=[RhwpExplorerPreviewProbe]::Run($files['.hwp'],$files['.hwpx'],$server)}
        } finally {
            $report.com=@([RhwpExplorerPreviewProbe]::LastRun)
            $report.inProcessFrames=@([RhwpExplorerPreviewProbe]::LastInProcess)
            $report.comCaptureMode=[RhwpExplorerPreviewProbe]::CaptureMode
        }
    }
    Invoke-PreviewCheck 'Details pane thumbnails through the Windows Shell' {
        $report.thumbnails=@()
        try { $binary=[RhwpExplorerPreviewProbe]::Thumbnail($files['.hwp']) }
        finally { $report.thumbnails+=@([RhwpExplorerPreviewProbe]::LastThumbnail) }
        try { $xml=[RhwpExplorerPreviewProbe]::Thumbnail($files['.hwpx']) }
        finally { $report.thumbnails+=@([RhwpExplorerPreviewProbe]::LastThumbnail) }
        if ($binary.Extracted.Signature -ceq $xml.Extracted.Signature -or $binary.ShellImage.Signature -ceq $xml.ShellImage.Signature) {
            throw 'HWP and HWPX Shell thumbnails displayed the same pixels for two different first pages.'
        }
    }
    Invoke-PreviewCheck 'interactive Explorer folder' {$report.explorer=Try-Explorer}
    $folderCheck=$report.previewChecks[$report.previewChecks.Count-1]
    if ($folderCheck.status -eq 'completed' -and !$report.explorer.previewPixelsObserved) {
        $folderCheck.status='not observed'
        $folderCheck.observation=$report.explorer.observation
    }
    Invoke-PreviewCheck 'disable and restore both prior providers' {
        Set-Preview $false
        $null=Wait-Owners 'restored extension and shared ProgID providers' $owners $originalShell $progOwner
        $report.restoredBoth=$true
    }
    Invoke-PreviewCheck 'disable after an independent provider change' {
        if (!$distinct) {throw 'Two distinct working provider CLSIDs were unavailable to test an independent replacement.'}
        Set-Preview $true
        $null=Wait-Owners 'RHWP opted in again' $enabled $enabled $activeProg
        Write-TestValue $associations['.hwpx'] '' $foreign
        Write-TestValue $progSlot '' $foreignProg
        [RhwpExplorerPreviewProbe]::NotifyAssociations()
        $report.beforeExternalDisable=Association-Evidence
        Set-Preview $false
        $afterForeign=@{'.hwp'=$owners['.hwp'];'.hwpx'=$foreign}
        $foreignShell=@{}
        foreach ($ext in $extensions) {
            $foreignShell[$ext]=if ($report.originalPriority[$ext] -eq 'ProgID') {$foreignProg} else {$afterForeign[$ext]}
        }
        $null=Wait-Owners 'independent extension and shared ProgID replacements survived opt-out' $afterForeign $foreignShell $foreignProg
        if ((Read-Value "$class\InprocServer32").exists -or (Read-Value $handlers $cls).exists -or (Read-Value $receipt 'Registration').exists) {throw 'Disabling retained the RHWP preview registration.'}
        $report.preservedReplacement=$true
        $report.defaultAppsPreserved=$true
    }
    if ($stageErrors.Count) {
        $report.stage=$stageErrors[0].name
        throw $stageErrors[0].failure
    }
    $report.status='passed'
} catch {
    $report.error=$_.Exception.Message
    $report.line=$_.InvocationInfo.ScriptLineNumber
    $report.cause=$_.Exception.GetBaseException().Message
    $report.exception=$_.Exception.ToString()
    $report.scriptStackTrace=$_.ScriptStackTrace
    $report.hresult='0x{0:X8}' -f $_.Exception.GetBaseException().HResult
    if ($report.fixtures) {try {$report.failureAssociations=Association-Evidence} catch {$report.failureAssociationError=$_.Exception.Message}}
    if ($app -and !$app.HasExited) {
        try {
            $report.ownedEditorWindows=@(foreach ($window in (Editor-Windows)) {
                $ids=@(foreach ($id in @('FileMenu','EditorSettings','PropertyClose','SettingsFilesTab','OpenDocumentsInTabs','ExplorerPreviewEnabled')) {
                    if (Find-RhwpId $window $id) {$id}
                })
                [ordered]@{hwnd=$window.Current.NativeWindowHandle; offscreen=$window.Current.IsOffscreen; automationIds=$ids}
            })
        } catch {$report.editorWindowInspectionError=$_.Exception.Message}
    }
    if ($dialog) {try {$report.settingStatus=(Visible $dialog 'ExplorerPreviewStatus').Current.Name} catch {}}
    throw
} finally {
    try {
        if ($dialog -and $app -and !$app.HasExited) {
            $t=Get-Toggle
            if ($t -and $t.Current.ToggleState.ToString() -eq 'On') {Set-Preview $false}
            $close=Visible $dialog 'PropertyClose'
            if ($close) {Invoke-Control $close}
        }
    } finally {
        try {
            if ($app) {
                $report.closed=Stop-RhwpProbe $app
                if (!$report.closed) {$report.status='failed';throw 'The packaged editor failed to close cleanly.'}
            }
        } finally {
            try {
                if ($app) {Clear-TrialRegistration}
                for ($i=$changes.Count-1;$i -ge 0;$i--) {
                    $slot=$changes[$i]
                    $current=Read-Value $slot.path $slot.name
                    $ours=$testWrites["$($slot.path)|$($slot.name)"]
                    if (!$current.exists -or ($ours -notcontains $current.value -and !($trialRoles -contains $slot.path -and $current.value -ieq $cls))) {continue}
                    $k=$hk.OpenSubKey($slot.path,$true)
                    if ($k) {
                        try {
                            if ($slot.exists) {$k.SetValue($slot.name,$slot.value,$slot.kind)} else {$k.DeleteValue($slot.name,$false)}
                        } finally {$k.Dispose()}
                    }
                }
                foreach ($path in ($emptyCandidates | Sort-Object Length -Descending)) {
                    $k=$hk.OpenSubKey($path)
                    if ($k) {$empty=$k.SubKeyCount -eq 0 -and $k.ValueCount -eq 0;$k.Dispose();if ($empty) {$hk.DeleteSubKey($path,$false)}}
                }
                if ($changes.Count) {[RhwpExplorerPreviewProbe]::NotifyAssociations()}
                if ($app) {
                    if ($settingsExisted) {[IO.File]::WriteAllBytes($settings,$oldSettings)} else {[IO.File]::Delete($settings)}
                }
                if ($folderCreated -and (Test-Path -LiteralPath $folder)) {Remove-Item -LiteralPath $folder -Recurse -Force}
            } catch {$report.cleanupError=$_.Exception.Message; $report.status='failed';throw}
            finally {$machine.Dispose();$merged.Dispose();$hk.Dispose();Write-RhwpEvidence $Evidence $report}
        }
    }
}
