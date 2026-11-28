[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Hwp,
    [Parameter(Mandatory)][string] $Hwpx,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $UseExplorer
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -Path (Join-Path $PSScriptRoot 'RhwpShellFileDrop.cs') `
    -ReferencedAssemblies @('System.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll')

function Invoke-ExplorerFileDrop([string] $filePath, [IntPtr] $editorHandle, [int] $editorProcess, [int] $x, [int] $y) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        throw 'Run the Explorer file drag only on an isolated Windows runner desktop.'
    }
    $directory = [IO.Path]::GetDirectoryName($filePath)
    $fileName = [IO.Path]::GetFileName($filePath)
    $fileStem = [IO.Path]::GetFileNameWithoutExtension($filePath)
    $explorer = Join-Path $env:WINDIR 'explorer.exe'
    $shell = New-Object -ComObject 'Shell.Application'
    $folder = $null
    try {
        Start-Process -FilePath $explorer -ArgumentList ('/select,"{0}"' -f $filePath)
        $deadline = [DateTime]::UtcNow.AddSeconds(12)
        do {
            foreach ($candidate in $shell.Windows()) {
                try {
                    if ($candidate.Document.Folder.Self.Path -ieq $directory) { $folder = $candidate; break }
                }
                catch [System.Runtime.InteropServices.COMException] {}
            }
            if ($folder) { break }
            Start-Sleep -Milliseconds 150
        } while ([DateTime]::UtcNow -lt $deadline)
        if (-not $folder) { throw 'Explorer did not open the disposable fixture folder.' }

        $handle = [IntPtr]$folder.HWND
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
        $shellProcess = Get-Process -Id $window.Current.ProcessId
        if ($shellProcess.Path -ine $explorer) { throw 'The Shell fixture window is not the system Explorer process.' }
        $result.explorerAuthority = Get-ProcessAuthority $shellProcess.Id
        $screen = [System.Windows.Forms.Screen]::FromPoint([System.Drawing.Point]::new($x, $y)).WorkingArea
        $xPosition = if ($x -gt $screen.Left + 512) { $screen.Left } else { $screen.Right - 470 }
        if (-not [RhwpShellFileDrop]::MoveWindow($handle, $xPosition, $screen.Top, 460, [Math]::Min(550, $screen.Height), $true)) {
            throw 'Explorer did not accept the side-by-side test placement.'
        }
        $selection = $folder.Document.Folder.ParseName($fileName)
        $folder.Document.SelectItem($selection, 0x1d)
        $null = [RhwpShellFileDrop]::SetForegroundWindow($handle)

        $deadline = [DateTime]::UtcNow.AddSeconds(12)
        do {
            $item = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
                -not $_.Current.IsOffscreen -and -not $_.Current.BoundingRectangle.IsEmpty -and
                    @($fileName, $fileStem) -ccontains $_.Current.Name -and
                    $_.Current.ControlType -in @([System.Windows.Automation.ControlType]::ListItem,
                        [System.Windows.Automation.ControlType]::DataItem)
            } | Select-Object -First 1
            if ($item -and [RhwpShellFileDrop]::GetForegroundWindow() -eq $handle) { break }
            Start-Sleep -Milliseconds 150
        } while ([DateTime]::UtcNow -lt $deadline)
        if (-not $item) { throw 'The selected fixture is not a visible Explorer file row.' }
        $bounds = $item.Current.BoundingRectangle
        $originX = [int]($bounds.Left + [Math]::Min(67, $bounds.Width / 2))
        $originY = [int]($bounds.Top + $bounds.Height / 2)
        [RhwpShellFileDrop]::DragFromExplorer($handle, $shellProcess.Id, $originX, $originY, $editorHandle, $editorProcess, $x, $y)
        return 'Explorer'
    }
    finally {
        if ($folder) { $folder.Quit() }
        $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }
}

function Get-ProcessAuthority([int] $processId) {
    try { return [RhwpShellFileDrop]::ReadProcessAuthority($processId) }
    catch { return [ordered]@{ error = $_.Exception.GetBaseException().Message } }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$documents = @(
    @{ path = (Resolve-Path -LiteralPath $Hwp).Path; extension = '.hwp' },
    @{ path = (Resolve-Path -LiteralPath $Hwpx).Path; extension = '.hwpx' }
)
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    appSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    transfer = if ($UseExplorer) { 'Physical file drag from Windows Explorer' } else { 'OLE drag using a native Windows Shell file IDataObject; Copy' }
    documents = @()
    attempts = @()
    harnessAuthority = Get-ProcessAuthority $PID
}
$app = $null
$temp = $null
try {
    $temp = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-shell-drop-' + [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($temp)
    $app = Start-RhwpProbe $exe
    $result.receiverAuthority = Get-ProcessAuthority $app.Id
    $window = Wait-RhwpState $app 'editor ready before a dropped document' {
        param($w)
        $viewport = Find-RhwpId $w 'DocumentViewport'
        $newDocument = Find-RhwpId $w 'NewDocument'
        $viewport -and -not $viewport.Current.IsOffscreen -and $newDocument -and
            $newDocument.Current.IsEnabled -and (Find-RhwpId $w 'PagePosition').Current.Name -match '^1\s*/'
    }
    $editorHandle = $app.MainWindowHandle
    foreach ($document in $documents) {
        if ([IO.Path]::GetExtension($document.path) -ne $document.extension) {
            throw "Expected an existing $($document.extension) fixture."
        }
        $copy = Join-Path $temp ('드롭 확인 ' + $document.extension.TrimStart('.') + $document.extension)
        Copy-Item -LiteralPath $document.path -Destination $copy
        $expectedHash = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash.ToLowerInvariant()
        $expectedTitle = [IO.Path]::GetFileName($copy)
        $app.Refresh()
        if ($app.MainWindowTitle.Contains($expectedTitle)) { throw 'Fixture was open before its drag.' }

        Set-RhwpForeground $app
        $viewport = Find-RhwpId $window 'DocumentViewport'
        $bounds = $viewport.Current.BoundingRectangle
        if ($bounds.IsEmpty -or $bounds.Width -lt 140 -or $bounds.Height -lt 120) {
            throw 'The receiver viewport is too small for a guarded physical file drag.'
        }
        $x = [int]($bounds.Left + $bounds.Width * 0.60)
        $y = [int]($bounds.Top + $bounds.Height * 0.45)
        $effect = if ($UseExplorer) { Invoke-ExplorerFileDrop $copy $editorHandle $app.Id $x $y } else {
            [RhwpShellFileDrop]::Drop($editorHandle, $app.Id, $x, $y, [string[]]@($copy))
        }
        $attempt = [ordered]@{ extension = $document.extension; effect = $effect; documentOpened = $false }
        $result.attempts += $attempt
        $window = Wait-RhwpState $app "first opened page of $expectedTitle after the shell file drop" {
            param($w)
            $status = Find-RhwpId $w 'DocumentStatus'
            $page = Find-RhwpId $w 'PagePosition'
            $app.MainWindowHandle -eq $editorHandle -and $app.MainWindowTitle.Contains($expectedTitle) -and
                $status -and [string]::IsNullOrEmpty($status.Current.Name) -and $page -and
                $page.Current.Name -match '^1\s*/\s*[1-9]' -and
                @(Read-RhwpParagraphs $w | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -gt 0
        } 35
        $attempt.documentOpened = $true
        if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash.ToLowerInvariant() -cne $expectedHash) {
            throw 'Opening the dropped fixture changed its input file.'
        }
        $result.documents += [PSCustomObject]@{
            extension = $document.extension
            fixtureSha256 = $expectedHash
            receiverHandle = $editorHandle.ToInt64()
            title = $app.MainWindowTitle
            pageStatus = (Find-RhwpId $window 'PagePosition').Current.Name
            effect = $effect
        }
    }
    if (-not (Stop-RhwpProbe $app)) { throw 'The receiver process did not close cleanly.' }
    $app = $null
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    if ($app) { try { $null = Stop-RhwpProbe $app } catch {} }
    Write-RhwpEvidence $Evidence $result
    if ($temp -and [IO.Directory]::Exists($temp)) { [IO.Directory]::Delete($temp, $true) }
}
