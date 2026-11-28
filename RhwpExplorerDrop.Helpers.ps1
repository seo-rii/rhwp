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
