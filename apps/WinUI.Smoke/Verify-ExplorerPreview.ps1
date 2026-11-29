[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $HwpFixture,
    [Parameter(Mandatory)][string] $HwpxFixture,
    [Parameter(Mandatory)][string] $Helpers,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $NativeDll,
    [switch] $DisposableProfile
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
$id=[Guid]::NewGuid().ToString('N')
$folder=Join-Path ([IO.Path]::GetTempPath()) "rhwp-explorer-preview-$id"
$files=@{'.hwp'=(Join-Path $folder 'binary.hwp');'.hwpx'=(Join-Path $folder 'xml.hwpx')}
$owners=@{}; $associations=@{}; $defaultSnapshot=@{}; $choices=@{}
$foreign=[Guid]::NewGuid().ToString('B')
$settings=Join-Path $env:LOCALAPPDATA 'rhwp\WinUI\settings.json'
$settingsExisted=[IO.File]::Exists($settings)
if ($settingsExisted) {$oldSettings=[IO.File]::ReadAllBytes($settings)}
$app=$null; $dialog=$null; $folderCreated=$false
$changes=[Collections.Generic.List[object]]::new()
$testWrites=@{}
$emptyCandidates=[Collections.Generic.List[string]]::new()
$report=[ordered]@{status='failed'; stage='disposable profile baseline'; executableSha256=(Get-FileHash $exe -Algorithm SHA256).Hash; probeIntegrity=[RhwpExplorerPreviewProbe]::IntegrityLevel($PID)}
$ae=[System.Windows.Automation.AutomationElement]

function Read-Value([string]$path,[string]$name='') {
    $k=$hk.OpenSubKey($path)
    try {
        if ($k -and $k.GetValueNames() -contains $name) {
            return [pscustomobject]@{path=$path;name=$name;exists=$true;kind=$k.GetValueKind($name);value=$k.GetValue($name,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)}
        }
        return [pscustomobject]@{path=$path;name=$name;exists=$false;kind=$null;value=$null}
    } finally {if ($k) {$k.Dispose()}}
}
function Remember-EmptyAncestors([string]$path) {
    while ($path -and $path -ne 'Software') {
        $k=$hk.OpenSubKey($path)
        if ($k) {$k.Dispose(); break}
        if (!$emptyCandidates.Contains($path)) {$emptyCandidates.Add($path)}
        $path=[IO.Path]::GetDirectoryName($path)
    }
}
function Write-TestValue([string]$path,[string]$name,[string]$value) {
    if (!($changes | Where-Object {$_.path -eq $path -and $_.name -eq $name})) {
        $changes.Add((Read-Value $path $name)); Remember-EmptyAncestors $path
    }
    $k=$hk.CreateSubKey($path)
    try {$k.SetValue($name,$value,[Microsoft.Win32.RegistryValueKind]::String)} finally {$k.Dispose()}
    $key="$path|$name"; $testWrites[$key]=@($testWrites[$key])+@($value)
}
function User-Choice([string]$extension) {
    $path="Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$extension\UserChoice"
    return @((Read-Value $path 'ProgId'),(Read-Value $path 'Hash')) | ConvertTo-Json -Compress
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
function Invoke-Control($control) {
    $pattern=$null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) {$pattern.Invoke();return}
    if (!$control.Current.IsEnabled -or ![RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {throw 'Expected foreground editor control is unavailable.'}
    $r=$control.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($r.Left+$r.Width/2),[int]($r.Top+$r.Height/2),$app.Id)
}
function Get-Toggle {
    $t=Visible $dialog 'ExplorerPreviewEnabled'
    if ($t -and $t.Current.IsEnabled) {return $t.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)}
}
function Set-Preview([bool]$on) {
    $pattern=Wait-For 'enabled Explorer preview setting' {Get-Toggle}
    $wanted=if($on){'On'}else{'Off'}
    if ($pattern.Current.ToggleState.ToString() -ne $wanted) {$pattern.Toggle()}
    $null=Wait-For "Explorer preview setting $wanted" { $t=Get-Toggle; $t -and $t.Current.ToggleState.ToString() -eq $wanted }
}
function Wait-Owners($expected,$shellExpected=$expected) {
    $null=Wait-For 'registry and Shell association array' {
        foreach ($ext in $files.Keys) {
            if ((Read-Value $associations[$ext]).value -ine $expected[$ext] -or [RhwpExplorerPreviewProbe]::Resolve($files[$ext]) -ine $shellExpected[$ext]) {return $false}
        }
        return $true
    }
    Assert-Defaults
}
# An interrupted UI run may leave its newly registered provider. The random original CLSIDs in
# its receipt identify this run. Preserve any value which another process replaced meanwhile.
function Clear-TrialRegistration {
    $value=Read-Value $receipt 'Registration'
    if (!$value.exists) {return}
    $record=$value.value | ConvertFrom-Json
    foreach ($ext in $files.Keys) {
        if (!$owners[$ext] -or $record.Previous.$ext.Text -ine $owners[$ext]) {throw 'A different registration owns this receipt.'}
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
    $proof=[ordered]@{windowOpened=$false; firstFileSelected=$false; previewPixelsObserved=$false}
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
        $proof.hwpx=[RhwpExplorerPreviewProbe]::ExplorerFrame($window,$proof.hwp.Signature)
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
    foreach ($path in @("$class\InprocServer32",$handlers,$receipt)) {Remember-EmptyAncestors $path}
    $null=[IO.Directory]::CreateDirectory($folder);$folderCreated=$true
    Copy-Item -LiteralPath $HwpFixture -Destination $files['.hwp']
    Copy-Item -LiteralPath $HwpxFixture -Destination $files['.hwpx']
    $report.fixtures=@{hwp=(Get-FileHash $files['.hwp']).Hash;hwpx=(Get-FileHash $files['.hwpx']).Hash}
    foreach ($ext in $files.Keys) {
        $choices[$ext]=User-Choice $ext
        $base=Read-Value "$classes\$ext"
        if (!$base.exists) {
            $prog="RHWP.PreviewAcceptance.$id$ext"
            Write-TestValue "$classes\$prog" '' 'Disposable default application'
            Write-TestValue "$classes\$ext" '' $prog
        }
        $defaultSnapshot[$ext]=(Read-Value "$classes\$ext").value
        $associations[$ext]="$classes\$ext\shellex\$iid"
        $owners[$ext]=[Guid]::NewGuid().ToString('B')
        Write-TestValue $associations[$ext] '' $owners[$ext]
    }
    [RhwpExplorerPreviewProbe]::NotifyAssociations()
    # A fabricated prior provider has no binary. A shell version may return its CLSID
    # or report that no provider implements it. Restore the actual pre-opt-in resolution.
    $originalShell=@{}
    foreach ($ext in $files.Keys) {$originalShell[$ext]=[RhwpExplorerPreviewProbe]::Resolve($files[$ext])}
    Wait-Owners $owners $originalShell
    $report.previousShell=$originalShell
    $report.stage='default setting in packaged app'
    $app=Start-RhwpProbe $exe $files['.hwpx']
    $report.appIntegrity=[RhwpExplorerPreviewProbe]::IntegrityLevel($app.Id)
    $w=Wait-RhwpState $app 'File menu after opening the fixture' {param($v) (Visible $v 'FileMenu') -and @(Read-RhwpParagraphs $v).Count -gt 0} 20
    Set-RhwpForeground $app
    $menu=Visible $w 'FileMenu'
    $expand=$null
    if ($menu.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$expand)) {$expand.Expand()} else {Invoke-Control $menu}
    $w=Wait-RhwpState $app 'settings menu item' {param($v) Visible $v 'EditorSettings'} 12
    Invoke-Control (Visible $w 'EditorSettings')
    $dialog=Wait-For 'owned settings window with file options' {
        $handle=[RhwpAcceptanceInput]::GetForegroundWindow()
        if ([RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
            $root=$ae::FromHandle($handle)
            if ((Visible $root 'SettingsFilesTab') -or (Visible $root 'OpenDocumentsInTabs')) {return $root}
        }
    }
    $tab=Visible $dialog 'SettingsFilesTab'
    if (!$tab) {
        $q=[System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty,'파일'),
            [System.Windows.Automation.PropertyCondition]::new($ae::IsSelectionItemPatternAvailableProperty,$true))
        $tab=$dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$q)
    }
    if (!$tab) {throw 'The file preferences tab was not available.'}
    $select=$null
    if ($tab.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$select)) {$select.Select()} else {Invoke-Control $tab}
    $initial=Wait-For 'ExplorerPreviewEnabled' {Get-Toggle}
    if ($initial.Current.ToggleState.ToString() -ne 'Off') {throw 'A clean profile did not start with opt-in disabled.'}
    $report.defaultOff=$true
    $report.stage='enable, resolve both associations and verify registered image'
    Set-Preview $true
    $enabled=@{'.hwp'=$cls;'.hwpx'=$cls}
    Wait-Owners $enabled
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
    $report.stage='real out-of-process preview, resize, switch and unload'
    Write-RhwpEvidence $Evidence $report
    $report.com=@([RhwpExplorerPreviewProbe]::Run($files['.hwp'],$files['.hwpx']))
    $report.stage='interactive Explorer folder'
    $report.explorer=Try-Explorer
    $report.stage='disable and restore both prior providers'
    Set-Preview $false
    Wait-Owners $owners $originalShell
    $report.restoredBoth=$true
    $report.stage='disable after an independent provider change'
    Set-Preview $true;Wait-Owners $enabled
    Write-TestValue $associations['.hwpx'] '' $foreign
    [RhwpExplorerPreviewProbe]::NotifyAssociations()
    $replaced=Wait-For 'an external association replacing RHWP' {
        $resolved=[RhwpExplorerPreviewProbe]::Resolve($files['.hwpx']);if ($resolved -ine $cls) {return $resolved}
    } 8
    Set-Preview $false
    Wait-Owners @{'.hwp'=$owners['.hwp'];'.hwpx'=$foreign} @{'.hwp'=$originalShell['.hwp'];'.hwpx'=$replaced}
    if ((Read-Value "$class\InprocServer32").exists -or (Read-Value $handlers $cls).exists -or (Read-Value $receipt 'Registration').exists) {throw 'Disabling retained the RHWP preview registration.'}
    $report.preservedReplacement=$true
    $report.defaultAppsPreserved=$true
    $report.status='passed'
} catch {
    $report.error=$_.Exception.Message
    $report.line=$_.InvocationInfo.ScriptLineNumber
    $report.cause=$_.Exception.GetBaseException().Message
    $report.hresult='0x{0:X8}' -f $_.Exception.GetBaseException().HResult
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
                    if (!$current.exists -or ($ours -notcontains $current.value -and !($associations.Values -contains $slot.path -and $current.value -ieq $cls))) {continue}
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
            finally {$hk.Dispose();Write-RhwpEvidence $Evidence $report}
        }
    }
}
