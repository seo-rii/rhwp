[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Evidence,
    [ValidateSet('Open','Pdf','OpenCancel')][string]$Scenario='Open',
    [string]$Helpers,
    [switch]$RequirePdfProgress
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase, System.Drawing
$ae = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$receipt = [ordered]@{status='failed'; executableSha256=(Get-FileHash -LiteralPath $exe).Hash; fixture=[IO.Path]::GetFileName($document); scenario=$Scenario; stages=@(); ranges=@()}
$clock = [Diagnostics.Stopwatch]::StartNew()
$activations = [Collections.Generic.List[Diagnostics.Process]]::new()
$app = $null
$pdfFiles=@(1..2 | ForEach-Object {Join-Path ([IO.Path]::GetTempPath()) ('rhwp-status-'+[guid]::NewGuid().ToString('N')+'.pdf')})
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

# UI Automation can collapse a control between a visibility query and the next
# bounds read. Clip doubles to the monitor before creating integer screen coordinates.
function Get-ScreenArea($bounds, [Drawing.Rectangle]$screen) {
    if ($null -eq $bounds -or $bounds.IsEmpty -or $bounds.Width -le 0 -or $bounds.Height -le 0) { return }
    foreach ($value in @($bounds.Left,$bounds.Top,$bounds.Right,$bounds.Bottom,$bounds.Width,$bounds.Height)) {
        if ([double]::IsNaN($value) -or [double]::IsInfinity($value) -or
            $value -lt [int]::MinValue -or $value -gt [int]::MaxValue) { return }
    }
    $left=[Math]::Max([double]$screen.Left,$bounds.Left)
    $top=[Math]::Max([double]$screen.Top,$bounds.Top)
    $right=[Math]::Min([double]$screen.Right,$bounds.Right)
    $bottom=[Math]::Min([double]$screen.Bottom,$bounds.Bottom)
    if ($left -ge $right -or $top -ge $bottom) { return }
    $left=[int][Math]::Ceiling($left)
    $right=[int][Math]::Floor($right)
    if ($left -lt $right) {
        return [Drawing.Rectangle]::FromLTRB($left,[int][Math]::Floor($top),$right,[int][Math]::Ceiling($bottom))
    }
}

function Get-ScreenCenter($bounds, [IntPtr]$owner) {
    $area=Get-ScreenArea $bounds ([System.Windows.Forms.Screen]::FromHandle($owner).Bounds)
    if ($null -ne $area) {
        return [Drawing.Point]::new($area.Left+[int][Math]::Floor($area.Width/2),$area.Top+[int][Math]::Floor($area.Height/2))
    }
}

function Read-TrackPixels($area) {
    $bitmap=[Drawing.Bitmap]::new($area.Width,$area.Height)
    $graphics=[Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($area.X,$area.Y,0,0,$bitmap.Size)
        return ,@(for ($column=0; $column -lt $area.Width; $column+=4) {
            for ($row=0; $row -lt $area.Height; $row++) { $bitmap.GetPixel($column,$row).ToArgb() }
        })
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}

function Test-TrackVisible($area) {
    $middle=$area.Y+[int][Math]::Floor($area.Height/2)
    return ([RhwpPhysicalProbeWindow]::CanHit($app.MainWindowHandle,$area.X,$middle) -and
        [RhwpPhysicalProbeWindow]::CanHit($app.MainWindowHandle,$area.Right-1,$middle))
}

$paintSamples=[Collections.Generic.List[object]]::new()
$physicalCoordinates=[IntPtr]::Zero

function Measure-BusyTrack($bar) {
    $bounds=$bar.Current.BoundingRectangle
    $screen=[System.Windows.Forms.Screen]::FromHandle($app.MainWindowHandle).WorkingArea
    $area=Get-ScreenArea $bounds $screen
    if ($null -eq $area) { return }
    # UIA reports physical screen coordinates. Compare the full thickness, using
    # a centered segment clear of rounded corners and the edges of the monitor.
    $width=[Math]::Min(480,$area.Width-8)
    $receipt.lastBarBounds=@($bounds.Left,$bounds.Top,$bounds.Width,$bounds.Height)
    if ($width -lt 64 -or $area.Height -lt 1) { return }
    $x=$area.Left+[int][Math]::Floor(($area.Width-$width)/2)
    $area=[Drawing.Rectangle]::new($x,$area.Y,$width,$area.Height)
    if (-not (Test-TrackVisible $area)) { $receipt.coveredSamples++; return }
    $paintSamples.Add(@{area=$area; pixels=(Read-TrackPixels $area)})
    $receipt.busyTrackCaptures=$paintSamples.Count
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
            if ($Scenario -eq 'Open' -and $paintSamples.Count -lt 16) { Measure-BusyTrack $bar }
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
    if ($state.bar -and $state.label -and $state.work -match '^(파일 읽는 중…|문서 여는 중…|첫 쪽 표시 중…)') {
        if ($receipt.stages.label -notcontains $state.work) {
            $receipt.stages += [ordered]@{label=$state.work; observedMs=$clock.ElapsedMilliseconds}
        }
    }
}

function Test-OpenCancellation($before,[string]$targetName) {
    Open-Document $document
    $null=Wait-Status 'an enabled cancellation button during file opening' { param($state)
        if ($state.title.Contains($targetName)) {
            throw 'The report opened before the cancellation button could be invoked.'
        }
        if (-not ($state.bar -and $state.label -and $state.work -match '^(파일 읽는 중…|문서 여는 중…)')) {
            return $false
        }
        try {
            $window=$ae::FromHandle($app.MainWindowHandle)
            $button=Find-Visible $window 'CancelDocumentOpen'
            if (-not $button -or -not $button.Current.IsEnabled) { return $false }
            $invoke=$null
            if (-not $button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$invoke)) {
                throw 'The enabled open cancellation button does not expose the UI Automation Invoke pattern.'
            }
            $invoke.Invoke()
            $receipt.cancelRequestedDuring=$state.work
            return $true
        } catch [System.Windows.Automation.ElementNotAvailableException] { return $false }
    } 30

    $cancelled=Wait-Status 'open cancellation with the previous document and idle progress' { param($state)
        $state.status -ceq '문서 열기를 취소했습니다.' -and $state.title -ceq $before.title -and
            $state.pages -ceq $before.pages -and -not ($state.bar -or $state.label)
    } 45
    if (Find-Visible ($ae::FromHandle($app.MainWindowHandle)) 'CancelDocumentOpen') {
        throw 'The open cancellation button stayed visible after cancellation.'
    }
    $receipt.cancelledStatus=$cancelled.status
    $receipt.retainedPages=$cancelled.pages
}

function Test-PdfExport([int]$expectedPages) {
    if (-not $Helpers) { throw 'PDF UI interaction requires the native GUI probe helpers (-Helpers).' }
    . $Helpers
    . (Join-Path $PSScriptRoot 'NativeSavePicker.Helpers.ps1')
    . (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
    Add-Type -AssemblyName System.Windows.Forms, System.Runtime.WindowsRuntime
    $fileType = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
    $pdfType = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1 -and
            $_.GetParameters()[0].ParameterType.Name -ceq 'IAsyncOperation`1'
    } | Select-Object -First 1
    if (-not $asTask) { throw 'Windows PDF reader asynchronous bridge is unavailable.' }

    $hwnd=$app.MainWindowHandle
    Set-RhwpForeground $app $hwnd
    function Invoke-PdfCommand($item) {
        $invoke=$null
        if ($item.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$invoke)) {
            $invoke.Invoke()
            return
        }
        # The visible menu may still be sliding into position. Only click a point
        # that UI Automation maps back to this command or one of its visual children.
        $deadline=[DateTime]::UtcNow.AddSeconds(2)
        do {
            $point=Get-ScreenCenter $item.Current.BoundingRectangle $hwnd
            if ($null -ne $point) {
                $hit=$ae::FromPoint([System.Windows.Point]::new($point.X,$point.Y))
                for ($depth=0; $hit -and $depth -lt 8; $depth++) {
                    if ($item.Equals($hit) -and -not $item.Current.IsOffscreen -and $item.Current.IsEnabled -and
                        $item.Current.ProcessId -eq $app.Id -and [RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
                        [RhwpAcceptanceInput]::Click($point.X,$point.Y,$app.Id)
                        return
                    }
                    $hit=[System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($hit)
                }
            }
            Start-Sleep -Milliseconds 40
        } while ([DateTime]::UtcNow -lt $deadline)
        throw 'The enabled PDF menu item did not accept Invoke or a verified screen click.'
    }
    function Open-PdfPicker {
        $window=$ae::FromHandle($hwnd)
        Click-Control (Find-Visible $window 'FileMenu') $app.Id
        $window=Wait-RhwpState $app 'File / Export submenu' {param($w) Find-Visible $w 'FileExportMenu'} 15
        $group=Find-Visible $window 'FileExportMenu'
        $expand=$null
        if ($group.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$expand)) { $expand.Expand() }
        else { Click-Control $group $app.Id }
        $window=Wait-RhwpState $app 'enabled full-document PDF command' {param($w)
            $item=Find-Visible $w 'ExportDocumentPdf'
            $item -and $item.Current.IsEnabled -and $item.Current.Name -ceq 'PDF…'
        } 15
        $item=Find-Visible $window 'ExportDocumentPdf'
        Invoke-PdfCommand $item
        $deadline=[DateTime]::UtcNow.AddSeconds(18)
        $picker=$null
        $retry=$false
        $watch=[Diagnostics.Stopwatch]::StartNew()
        do {
            $app.Refresh()
            if ($app.HasExited) { throw "Editor exited $($app.ExitCode) while opening the PDF picker." }
            try {
                $picker=Get-NativeSavePicker $hwnd
                if (-not $picker -and -not $retry -and $watch.Elapsed.TotalSeconds -ge 2 -and
                    [RhwpFileExportPicker]::IsWindowEnabled($hwnd) -and [RhwpFileExportPicker]::Owned($hwnd).Length -eq 0) {
                    # Retry only when the original enabled command is still in its open menu.
                    $still=Find-Visible ($ae::FromHandle($hwnd)) 'ExportDocumentPdf'
                    if ($still -and $still.Current.IsEnabled -and $still.Current.Name -ceq 'PDF…') {
                        $retry=$true
                        Invoke-PdfCommand $still
                    }
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] { }
            if (-not $picker) { Start-Sleep -Milliseconds 80 }
        } while (-not $picker -and [DateTime]::UtcNow -lt $deadline)
        if (-not $picker) {
            $receipt.pickerDiagnostics=[ordered]@{
                editor=[RhwpFileExportPicker]::Describe($hwnd)
                foreground=[RhwpFileExportPicker]::Describe([RhwpAcceptanceInput]::GetForegroundWindow())
                owned=@([RhwpFileExportPicker]::Owned($hwnd) | ForEach-Object {[RhwpFileExportPicker]::Describe($_)})
                status=(Read-Status).status; repeatedEnabledCommand=$retry
            }
            throw 'No editor-owned native Save dialog opened for the enabled PDF command.'
        }
        if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $picker.Handle) {
            [void][RhwpAcceptanceInput]::SetForegroundWindow($picker.Handle)
            $raised=$false
            try {
                if (-not [RhwpPhysicalProbeWindow]::IsTopmost($picker.Handle)) {
                    $raised=[RhwpPhysicalProbeWindow]::SetTopmost($picker.Handle,$true)
                }
                $deadline=[DateTime]::UtcNow.AddSeconds(4)
                while ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $picker.Handle -and [DateTime]::UtcNow -lt $deadline) {
                    $point=Get-ScreenCenter $picker.FileName.Current.BoundingRectangle $picker.Handle
                    if ($null -ne $point -and [RhwpPhysicalProbeWindow]::CanHit($picker.Handle,$point.X,$point.Y)) {
                        [RhwpAcceptanceInput]::Click($point.X,$point.Y,$picker.Dialog.Current.ProcessId)
                    }
                    Start-Sleep -Milliseconds 100
                }
            } finally {
                if ($raised -and -not [RhwpPhysicalProbeWindow]::SetTopmost($picker.Handle,$false)) { throw 'Could not restore the Save picker Z-order.' }
            }
            if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $picker.Handle) {
                throw "The owned Save dialog did not receive foreground activation. $([RhwpFileExportPicker]::Describe($picker.Handle))"
            }
        }
        return $picker
    }

    function Cancel-PdfPicker {
        Set-RhwpForeground $app $hwnd
        $picker=Open-PdfPicker
        $receipt.cancelPicker=[ordered]@{dialog=[RhwpFileExportPicker]::Describe($picker.Handle); command='WM_COMMAND IDCANCEL'}
        [RhwpFileExportPicker]::CancelOwnedFileDialog($hwnd,$app.Id,$picker.Handle,$picker.Dialog.Current.ProcessId)
        $null=Wait-Status 'Save dialog closed, editor re-enabled and PDF cancellation idle' {param($s)
            -not [RhwpFileExportPicker]::IsWindow($picker.Handle) -and
                [RhwpFileExportPicker]::IsWindowEnabled($hwnd) -and $app.MainWindowHandle -eq $hwnd -and
                $s.status -ceq 'PDF 저장을 취소했습니다.' -and -not ($s.bar -or $s.label)
        }
        $receipt.cancelPicker.dialogDestroyed=$true
        $receipt.cancelPicker.editorEnabled=$true
        $receipt.hiddenAfterPickerCancel=$true
    }

    function Answer-Overwrite([string]$buttonName) {
        $window=Wait-RhwpState $app 'RHWP overwrite confirmation' {param($w) Find-Visible $w 'ConfirmExportOverwrite'} 15
        $dialog=Find-Visible $window 'ConfirmExportOverwrite'
        $button=$dialog.FindFirst($scope,[System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty,$buttonName),
            [System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button)))
        if (!$button -or !$button.Current.IsEnabled) {throw "Overwrite decision is unavailable: $buttonName"}
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }

    $receipt.pdfExports=@()
    foreach ($pdfFile in $pdfFiles) {
        Set-RhwpForeground $app $hwnd
        $replace=$receipt.pdfExports.Count -eq 1
        if ($replace) {
            $sentinel='Original PDF destination'
            [IO.File]::WriteAllText($pdfFile,$sentinel)
            $picker=Open-PdfPicker
            $null=Submit-PickerFileName $picker $pdfFile
            Answer-Overwrite '취소'
            $null=Wait-Status 'overwrite cancelled' {param($s) $s.status -ceq 'PDF 저장을 취소했습니다.' -and !$s.bar}
            if ([IO.File]::ReadAllText($pdfFile) -cne $sentinel) {throw 'Cancelling replacement modified the original.'}
            $receipt.overwriteCancelPreservedOriginal=$true
        }
        $picker=Open-PdfPicker
        $run=[ordered]@{picker=[RhwpFileExportPicker]::Describe($picker.Handle); destination=[IO.Path]::GetFileName($pdfFile); status='started'}
        $receipt.pdfExports+=$run
        $receipt.saveDialog=$picker.Dialog.Current.Name
        $entered=Submit-PickerFileName $picker $pdfFile
        if ($entered -cne $pdfFile) { throw 'The native Save dialog confirmed a different filename.' }
        if ($replace) { Answer-Overwrite '덮어쓰기'; $run.replacementConfirmed=$true }
        $receipt.pickerFileName=[IO.Path]::GetFileName($entered)
        $expected='PDF를 저장했습니다. '+[IO.Path]::GetFileName($pdfFile)
        $receipt.pdfStages=@()
        $receipt.pdfPageSamples=@()
        $null=Wait-Status 'published full document PDF and dismissed progress' {param($s)
            if ($s.bar -and $s.label -and $s.work -and $receipt.pdfStages.Count -lt 24 -and $receipt.pdfStages -notcontains $s.work) {
                $receipt.pdfStages+=$s.work
            }
            if ($s.bar -and $s.work -match '(\d+)\s*/\s*(\d+)\s*쪽') {
                $done=[int]$Matches[1]; $total=[int]$Matches[2]
                if ($total -ne $expectedPages -or $done -lt 0 -or $done -gt $total) { throw "Invalid PDF page progress: $($s.work)" }
                if ($receipt.pdfPageSamples -notcontains $done) { $receipt.pdfPageSamples+=$done }
            }
            if ($s.status.StartsWith('PDF 작업을 완료할 수 없습니다.') -or $s.status.StartsWith('선택한 경로에 파일이 있습니다.')) { throw $s.status }
            $s.status -ceq $expected -and -not ($s.bar -or $s.label) -and [IO.File]::Exists($pdfFile)
        } 150

        $receipt.pdfProgressObserved=$receipt.pdfStages.Count -gt 0
        $receipt.pdfPageProgressObserved=$receipt.pdfPageSamples.Count -gt 0
        $receipt.pdfIntermediatePageObserved=@($receipt.pdfPageSamples | Where-Object { $_ -gt 0 -and $_ -lt $expectedPages }).Count -gt 0
        $storage=$asTask.MakeGenericMethod($fileType).Invoke($null,@($fileType::GetFileFromPathAsync($pdfFile)))
        if (-not $storage.Wait(15000)) { throw 'Windows could not open the published PDF.' }
        $parse=$asTask.MakeGenericMethod($pdfType).Invoke($null,@($pdfType::LoadFromFileAsync($storage.Result)))
        if (-not $parse.Wait(20000)) { throw 'Windows PDF reader timed out.' }
        $receipt.pdfPages=[int]$parse.Result.PageCount
        if ($receipt.pdfPages -ne $expectedPages) { throw "Windows read $($receipt.pdfPages) PDF pages; expected $expectedPages." }
        $receipt.pdfBytes=(Get-Item -LiteralPath $pdfFile).Length
        $receipt.pdfSha256=(Get-FileHash -LiteralPath $pdfFile -Algorithm SHA256).Hash
        $receipt.hiddenAfterPdf=$true
        $run.status='verified'
        $run.pageSamples=$receipt.pdfPageSamples
        $run.intermediatePageObserved=$receipt.pdfIntermediatePageObserved
        $run.pages=$receipt.pdfPages
        $run.bytes=$receipt.pdfBytes
        $run.sha256=$receipt.pdfSha256
        $run.progressHidden=$true
        if ($receipt.pdfExports.Count -eq 1) { Cancel-PdfPicker }
    }
    if ($RequirePdfProgress -and -not @($receipt.pdfExports | Where-Object { $_.intermediatePageObserved }).Count) {
        throw 'Both PDFs were verified, but the native progress control never reported a page between 0 and the expected total.'
    }
}

try {
    if (Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue) { throw 'The acceptance scenario requires its own running editor.' }
    if ([IO.Path]::GetExtension($document) -ine '.hwpx') { throw 'Pass a multi-page HWPX fixture.' }
    if ($Scenario -ne 'Pdf') {
        Add-Type -AssemblyName System.Windows.Forms
        . (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
        if ($Helpers) { . $Helpers }
        $physicalCoordinates=[RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
        if ($physicalCoordinates -eq [IntPtr]::Zero) { throw 'Per-monitor physical screen coordinates unavailable.' }
        if ($Scenario -eq 'Open') {
            $receipt.coveredSamples=0
            $receipt.busyTrackCaptures=0
        }
    }
    $app=Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -PassThru
    $blank=Wait-Status 'ready blank document and idle progress' { param($s)
        $s.title.StartsWith('새 문서') -and $s.pages -match '^1\s*/\s*1' -and -not ($s.bar -or $s.label)
    }
    $receipt.blankWasIdle=$true
    if ($Scenario -ne 'Pdf') {
        # Small hosted desktops can otherwise place the bottom of the initial
        # window outside the monitor even when UI Automation exposes its footer.
        $window=$ae::FromHandle($app.MainWindowHandle)
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState(
            [System.Windows.Automation.WindowVisualState]::Maximized)
        if ($Helpers) { Set-RhwpForeground $app $app.MainWindowHandle }
        $null=Wait-Status 'maximized blank document' { param($s) $s.pages -match '^1\s*/\s*1' }
        [void][RhwpPhysicalProbeWindow]::DwmFlush()
    }
    $name=[IO.Path]::GetFileName($document)
    if ($Scenario -eq 'OpenCancel') { Test-OpenCancellation $blank $name }
    Open-Document $document
    $ready=Wait-Status 'report pages and completion of its first-page work' { param($s)
        Record-Progress $s
        $s.title.Contains($name) -and $s.pages -match '^\s*1\s*/\s*(\d+)\s*(?:쪽)?\s*$' -and
            [int]$Matches[1] -gt 1 -and -not ($s.bar -or $s.label) -and [string]::IsNullOrWhiteSpace($s.status)
    } 120
    if ($Scenario -eq 'Open' -and $receipt.stages.Count -eq 0) { throw 'The report opened, but the physical native progress control and its open-stage label were never visible together.' }
    $receipt.reportPages=$ready.pages
    $receipt.hiddenAfterOpen=$true

    if ($Scenario -eq 'Pdf') {
        $pageCount=[int]([regex]::Match($ready.pages,'/\s*(\d+)').Groups[1].Value)
        Test-PdfExport $pageCount
    } elseif ($Scenario -eq 'Open') {
        # UIA can report Collapsed before the desktop compositor presents the idle frame.
        [void][RhwpPhysicalProbeWindow]::DwmFlush()
        $maxChanged=0
        foreach ($sample in $paintSamples) {
            $area=$sample.area
            if (-not (Test-TrackVisible $area)) { continue }
            $idle=Read-TrackPixels $area
            $changed=0
            for ($i=0; $i -lt $idle.Length; $i+=$area.Height) {
                for ($row=0; $row -lt $area.Height; $row++) {
                    if ($sample.pixels[$i+$row] -ne $idle[$i+$row]) { $changed++; break }
                }
            }
            $maxChanged=[Math]::Max($maxChanged,$changed)
        }
        $receipt.changedTrackSamples=$maxChanged
        if ($maxChanged -lt 12) { throw "The progress track changed $maxChanged physical columns across $($paintSamples.Count) editor-owned desktop captures." }
        # A bad HWPX exercises the normal worker failure and restores the initial report.
        [IO.File]::WriteAllBytes($invalid,[Text.Encoding]::ASCII.GetBytes('Not a ZIP or HWP document.'))
        Open-Document $invalid
        $failed=Wait-Status 'native file-open error with the existing report still active and progress dismissed' { param($s)
            $s.title.Contains($name) -and $s.pages -eq $ready.pages -and $s.status.Contains('문서 요청을 처리할 수 없습니다') -and -not ($s.bar -or $s.label)
        }
        $receipt.hiddenAfterError=$true
        $receipt.openError=$failed.status
    }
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
    foreach ($pdfFile in $pdfFiles) {
        if (-not [IO.File]::Exists($pdfFile)) { continue }
        try { [IO.File]::Delete($pdfFile) }
        catch [IO.IOException] {
            [GC]::Collect(); [GC]::WaitForPendingFinalizers()
            try { [IO.File]::Delete($pdfFile) }
            catch [IO.IOException] { $receipt.pdfCleanupError=$_.Exception.Message }
        }
    }
    if ([IO.File]::Exists($invalid)) { [IO.File]::Delete($invalid) }
    if ($physicalCoordinates -ne [IntPtr]::Zero) {
        [void][RhwpPhysicalProbeWindow]::SetThreadDpiAwarenessContext($physicalCoordinates)
    }
    $receipt.elapsedMs=$clock.ElapsedMilliseconds
    [IO.File]::WriteAllText($Evidence,($receipt | ConvertTo-Json -Depth 7),[Text.UTF8Encoding]::new($false))
}
