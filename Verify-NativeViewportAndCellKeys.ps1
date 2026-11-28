[CmdletBinding(DefaultParameterSetName = 'Full')]
param(
    [Parameter(Mandatory)]
    [string] $AppPath,

    [Parameter(Mandatory)]
    [string] $MultipageHwp,

    [Parameter(Mandatory, ParameterSetName = 'Full')]
    [string] $CellFixture,

    [Parameter(Mandatory, ParameterSetName = 'ViewportOnly')]
    [switch] $ViewportOnly,

    [Parameter(ParameterSetName = 'Full')]
    [switch] $CellOnly,

    [Parameter(ParameterSetName = 'Full')]
    [switch] $IncludeCellSelection,

    [Parameter(Mandatory)]
    [string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')

$result = [ordered] @{
    status = 'in-progress'
    sourceRevision = $env:RHWP_APP_SOURCE
    lastCheck = 'resolve inputs'
    noArguments = [ordered] @{}
    wheel = [ordered] @{}
    nestedCell = [ordered] @{}
}
$app = $null
$scratch = $null

function Read-RhwpPosition($window) {
    $node = Find-RhwpId $window 'PagePosition'
    if ($node -and $node.Current.Name -match '^(\d+)\s*/\s*(\d+)') {
        [PSCustomObject] @{ Page = [int]$Matches[1]; Count = [int]$Matches[2]; Name = $node.Current.Name }
    }
}

function Find-RhwpViewportPoint($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return }

    $doc = $canvas.Current.BoundingRectangle
    $screen = $window.Current.BoundingRectangle
    $left = [Math]::Max($doc.Left, $screen.Left + 8)
    $right = [Math]::Min($doc.Right, $screen.Right - 24)
    $top = [Math]::Max($doc.Top, $screen.Top + 70)
    $bottom = [Math]::Min($doc.Bottom, $screen.Bottom - 45)
    if ($right - $left -ge 30 -and $bottom - $top -ge 30) {
        [PSCustomObject] @{
            X = [int](($left + $right) / 2)
            Y = [int]($top + [Math]::Min(140, ($bottom - $top) / 2))
        }
    }
}

function Find-NextPageMenuItem($window) {
    $automation = [System.Windows.Automation.AutomationElement]
    $name = [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, '다음 쪽')
    $kind = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::MenuItem)
    $condition = [System.Windows.Automation.AndCondition]::new($name, $kind)
    return $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Find-VisibleNestedParagraph($window, [string] $label) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (-not $canvas) { return }

    $clip = [System.Windows.Rect]::Intersect($canvas.Current.BoundingRectangle, $window.Current.BoundingRectangle)
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    foreach ($candidate in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        if ($candidate.Current.Name -cne $label) { continue }
        $rect = [System.Windows.Rect]::Intersect($candidate.Current.BoundingRectangle, $clip)
        if ($rect.IsEmpty -or $rect.Width -lt 6 -or $rect.Height -lt 6) { continue }

        $depth = 0
        $ancestor = $walker.GetParent($candidate)
        while ($ancestor -and $ancestor.Current.AutomationId -ne 'DocumentCanvas') {
            if ($ancestor.Current.ClassName -eq 'DocumentCell') { $depth++ }
            $ancestor = $walker.GetParent($ancestor)
        }
        return [PSCustomObject] @{
            AutomationDepth = $depth
            AutomationId = $candidate.Current.AutomationId
            Rect = $rect.ToString()
            X = [int]($rect.Left + [Math]::Min(20, $rect.Width / 3))
            Y = [int]($rect.Top + $rect.Height / 2)
        }
    }
}

function Assert-NestedFixtureLabel([string] $path, [string] $label) {
    # WinUI's ControlViewWalker is allowed to omit grouping peers. Prove the
    # selected paragraph really belongs to a nested cell from the exact HWPX.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $doc = [System.IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($doc.GetEntry('Contents/section0.xml').Open())
        try { [xml]$section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $nodes = @($section.SelectNodes("//*[local-name()='t']") | Where-Object InnerText -CEQ $label)
        if ($nodes.Count -ne 2) { throw 'The HWPX fixture does not have exactly two known nested-cell labels.' }
        foreach ($node in $nodes) {
            if ($node.SelectNodes("ancestor::*[local-name()='tc']").Count -ne 2) {
                throw 'A matching HWPX label is outside the expected second-level table cell.'
            }
        }
    }
    finally { $doc.Dispose() }
}

function Confirm-Paragraph($app, [string] $text) {
    $result.lastCheck = 'committed paragraph ' + $text
    $null = Wait-RhwpState $app $result.lastCheck {
        param($window)
        return $app.MainWindowTitle.Contains(' * ') -and @(Read-RhwpParagraphs $window) -ccontains $text
    } 12
}

function Read-NestedGuiDiagnostics($app) {
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $inputBox = Find-RhwpId $window 'DirectEditorInput'
    $valuePattern = $null
    $value = if ($inputBox -and $inputBox.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$valuePattern)) {
        $valuePattern.Current.Value
    }
    $all = @(Find-RhwpClass $canvas 'DocumentParagraph' | ForEach-Object {
        [PSCustomObject]@{ Id = $_.Current.AutomationId; Name = $_.Current.Name; Bounds = $_.Current.BoundingRectangle.ToString() }
    })
    return [PSCustomObject]@{
        InputValue = $value
        FocusedId = [System.Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
        Paragraphs = $all
        DocumentStatus = (Find-RhwpId $window 'DocumentStatus').Current.Name
    }
}

function Confirm-ParagraphDragSelection($process, [string] $first, [string] $second) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        throw 'Run the physical clipboard test only on the disposable Windows runner.'
    }
    Add-Type -AssemblyName System.Windows.Forms
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $a = Find-VisibleNestedParagraph $window $first
    $b = Find-VisibleNestedParagraph $window $second
    if (-not $a -or -not $b -or $a.AutomationDepth -ne 2 -or $b.AutomationDepth -ne 2 -or
        ($a.AutomationId -replace ':p[0-9]+$', '') -cne ($b.AutomationId -replace ':p[0-9]+$', '')) {
        throw 'The probe could not locate the two adjacent paragraphs in the same nested cell.'
    }
    $start = [System.Windows.Rect]::Parse($a.Rect)
    $end = [System.Windows.Rect]::Parse($b.Rect)
    $x = [int][Math]::Ceiling($start.Left)
    $y = [int]($start.Top + $start.Height / 2)
    $endX = [int][Math]::Floor($end.Right)
    $endY = [int]($end.Top + $end.Height / 2)
    $sentinel = 'rhwp-before-cell-selection-' + [Guid]::NewGuid().ToString('N')
    $expected = "$first`n$second"
    try {
        [System.Windows.Forms.Clipboard]::SetText($sentinel)
        Assert-RhwpForeground $process
        [RhwpAcceptanceInput]::Drag($x, $y, $process.Id, ($endX - $x), ($endY - $y))
        Start-Sleep -Milliseconds 250
        Send-RhwpKeys $process @(0x11, 0x43)
        $deadline = [DateTime]::UtcNow.AddSeconds(6)
        do {
            Start-Sleep -Milliseconds 100
            $copied = [System.Windows.Forms.Clipboard]::GetText().Replace("`r`n", "`n")
        } while ($copied -ceq $sentinel -and [DateTime]::UtcNow -lt $deadline)
        $selectedText = if ($copied -cne $sentinel) { $copied }
        $selection = [PSCustomObject]@{
            firstAutomationId = $a.AutomationId
            secondAutomationId = $b.AutomationId
            copied = $selectedText
            complete = ($copied -ceq $expected)
        }
        return $selection
    }
    finally { [System.Windows.Forms.Clipboard]::Clear() }
}

function Save-NestedGuiScreenshot($app, [string] $name) {
    Add-Type -AssemblyName System.Drawing
    Add-Type -AssemblyName System.Windows.Forms
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $bounds = $root.Current.BoundingRectangle
    $windowArea = [System.Drawing.Rectangle]::new([int]$bounds.Left, [int]$bounds.Top, [int]$bounds.Width, [int]$bounds.Height)
    $display = [System.Windows.Forms.Screen]::FromRectangle($windowArea).Bounds
    $area = [System.Drawing.Rectangle]::Intersect($display, $windowArea)
    $frame = [System.Drawing.Bitmap]::new($area.Width, $area.Height)
    try {
        $drawing = [System.Drawing.Graphics]::FromImage($frame)
        try { $drawing.CopyFromScreen($area.Left, $area.Top, 0, 0, $frame.Size) }
        finally { $drawing.Dispose() }
        $directory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Evidence))
        [void][IO.Directory]::CreateDirectory($directory)
        $frame.Save((Join-Path $directory $name), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $frame.Dispose() }
}

try {
    $exe = (Resolve-Path -LiteralPath $AppPath).Path
    $hwp = (Resolve-Path -LiteralPath $MultipageHwp).Path
    $result.executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
    $hwpHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $hwp).Hash
    $result.hwpFixtureSha256 = $hwpHash
    if (-not $ViewportOnly) {
        $hwpx = (Resolve-Path -LiteralPath $CellFixture).Path
        $hwpxHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $hwpx).Hash
        $result.hwpxFixtureSha256 = $hwpxHash
    }

    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-input-acceptance-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($scratch)
    $pagesCopy = Join-Path $scratch 'multipage-wheel.hwp'
    Copy-Item -LiteralPath $hwp -Destination $pagesCopy

    if (-not $CellOnly) {
        $result.lastCheck = 'start native application without arguments'
        $app = Start-RhwpProbe $exe
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $position = Read-RhwpPosition $window
            $app.MainWindowTitle.StartsWith('새 문서', [StringComparison]::Ordinal) -and
                $position -and $position.Page -eq 1 -and $position.Count -eq 1
        } 90
        $result.noArguments.title = $app.MainWindowTitle
        $result.noArguments.pagePosition = (Read-RhwpPosition $window).Name

        Set-RhwpForeground $app
        $null = Wait-RhwpState $app 'blank document receives native editing focus on launch' {
            Test-RhwpFocus $app 'DirectEditorInput'
        }
        $result.noArguments.initialEditingFocus = $true
        Send-RhwpDigits $app '7429'
        Confirm-Paragraph $app '7429'
        $result.noArguments.committedText = '7429'
        $closed = Stop-RhwpProbe $app
        $app = $null
        if (-not $closed) { throw 'Blank document did not close cleanly after discarding the probe edit.' }

        $result.lastCheck = 'multipage HWP at page one'
        $app = Start-RhwpProbe $exe $pagesCopy
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $position = Read-RhwpPosition $window
            $position -and $position.Page -eq 1 -and $position.Count -gt 1 -and
                (Find-RhwpViewportPoint $window)
        } 90
        $result.wheel.before = (Read-RhwpPosition $window).Name
        Set-RhwpForeground $app
        $result.lastCheck = 'physical wheel changes active page without any click'
        for ($wheel = 1; $wheel -le 26; $wheel++) {
            Assert-RhwpForeground $app
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $point = Find-RhwpViewportPoint $window
            if (-not $point) { throw 'The visible document viewport has no in-window pointer target.' }
            [RhwpAcceptanceInput]::Wheel($point.X, $point.Y, $app.Id, -120)
            Start-Sleep -Milliseconds 180
            $position = Read-RhwpPosition $window
            if ($position -and $position.Page -gt 1) { break }
        }
        $window = Wait-RhwpState $app $result.lastCheck {
            param($window)
            $position = Read-RhwpPosition $window
            $position -and $position.Page -gt 1
        } 12
        $result.wheel.after = (Read-RhwpPosition $window).Name
        $result.wheel.wheelNotches = $wheel

        $result.lastCheck = 'native View menu advances to the next page'
        $pageBeforeMenu = (Read-RhwpPosition $window).Page
        $viewBounds = (Find-RhwpId $window 'ViewMenu').Current.BoundingRectangle
        Assert-RhwpForeground $app
        [RhwpAcceptanceInput]::Click([int]($viewBounds.Left + $viewBounds.Width / 2),
            [int]($viewBounds.Top + $viewBounds.Height / 2), $app.Id)
        $window = Wait-RhwpState $app 'View menu shows next page' {
            param($w)
            $next = Find-NextPageMenuItem $w
            return $next -and $next.Current.IsEnabled -and -not $next.Current.IsOffscreen
        } 10
        $next = Find-NextPageMenuItem $window
        $invoke = $next.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
        $window = Wait-RhwpState $app $result.lastCheck {
            param($w)
            $position = Read-RhwpPosition $w
            return $position -and $position.Page -eq ($pageBeforeMenu + 1)
        } 12
        $result.wheel.afterNextPageMenu = (Read-RhwpPosition $window).Name

        $closed = Stop-RhwpProbe $app
        $app = $null
        if (-not $closed) { throw 'Multipage document did not close cleanly after the wheel probe.' }
    }

    if (-not $ViewportOnly) {
        $cellCopy = Join-Path $scratch 'nested-cell-keys.hwpx'
        Copy-Item -LiteralPath $hwpx -Destination $cellCopy
        $label = '생년월일'
        Assert-NestedFixtureLabel $cellCopy $label
        $result.nestedCell.fixtureTableDepth = 2
        $result.lastCheck = 'select a visible paragraph inside the nested HWPX table'
        $app = Start-RhwpProbe $exe $cellCopy
        $window = Wait-RhwpState $app 'the nested HWPX page is rendered' {
            param($window)
            $status = Find-RhwpId $window 'DocumentStatus'
            return $app.MainWindowTitle.Contains('nested-cell-keys.hwpx') -and $status -and
                [string]::IsNullOrEmpty($status.Current.Name) -and (Find-RhwpViewportPoint $window)
        } 30
        Set-RhwpForeground $app
        $windowPattern = $null
        if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$windowPattern)) {
            if ($windowPattern.Current.CanMaximize) {
                $windowPattern.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
                Start-Sleep -Milliseconds 600
                $result.nestedCell.probeMaximizedWindow = $true
            }
        }
        $point = $null
        for ($wheel = 0; $wheel -le 20; $wheel++) {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $point = Find-VisibleNestedParagraph $window $label
            if ($point) { break }
            Assert-RhwpForeground $app
            $viewport = Find-RhwpViewportPoint $window
            if (-not $viewport) { break }
            [RhwpAcceptanceInput]::Wheel($viewport.X, $viewport.Y, $app.Id, -120)
            Start-Sleep -Milliseconds 430
        }
        if (-not $point) {
            $canvas = Find-RhwpId $window 'DocumentCanvas'
            $result.nestedCell.automationParagraphs = @((Find-RhwpClass $canvas 'DocumentParagraph') |
                Select-Object -First 30 | ForEach-Object {
                    [PSCustomObject]@{
                        Name = $_.Current.Name
                        Bounds = $_.Current.BoundingRectangle.ToString()
                        Id = $_.Current.AutomationId
                        IsOffscreen = $_.Current.IsOffscreen
                    }
                })
            throw 'The nested HWPX fixture label is absent from the reachable Windows viewport.'
        }
        Start-Sleep -Milliseconds 300
        $point = Find-VisibleNestedParagraph $window $label
        if (-not $point) { throw 'Nested HWPX label changed location before the guarded click.' }
        $result.nestedCell.label = $label
        $result.nestedCell.automationDepth = $point.AutomationDepth
        $result.nestedCell.automationId = $point.AutomationId
        $result.nestedCell.wheelNotchesToTarget = $wheel
        $result.nestedCell.mouseClick = $point
        Assert-RhwpForeground $app
        Save-NestedGuiScreenshot $app 'nested-target-before-click.png'
        [RhwpAcceptanceInput]::Click($point.X, $point.Y, $app.Id)
        try { $null = Wait-RhwpState $app 'nested cell native input focus' { Test-RhwpFocus $app 'DirectEditorInput' } 5 }
        finally {
            $result.nestedCell.afterClick = Read-NestedGuiDiagnostics $app
            Save-NestedGuiScreenshot $app 'nested-target-after-click.png'
        }

        Send-RhwpKeys $app @(0x24) # Home
        Start-Sleep -Milliseconds 350
        $result.nestedCell.afterHome = Read-NestedGuiDiagnostics $app
        Send-RhwpDigits $app '4186'
        try { Confirm-Paragraph $app ('4186' + $label) }
        finally { $result.nestedCell.afterTyping = Read-NestedGuiDiagnostics $app }
        foreach ($key in @(0x25, 0x25, 0x08, 0x27, 0x2E)) { # Left, Left, Backspace, Right, Delete.
            Send-RhwpKeys $app @([UInt16]$key)
            Start-Sleep -Milliseconds 90
        }
        Confirm-Paragraph $app ('48' + $label)
        $result.nestedCell.horizontal = 'Left, Right, Backspace and Delete produced 48'

        Assert-RhwpForeground $app
        if (-not [RhwpAcceptanceInput]::SelectLeft(1)) { throw 'The runner could not hold Shift for selection.' }
        Send-RhwpDigits $app '7'
        Confirm-Paragraph $app ('47' + $label)
        $result.nestedCell.extendSelection = 'Shift+Left replaced the last prefix digit'

        $result.nestedCell.beforeEnter = Read-NestedGuiDiagnostics $app
        Send-RhwpKeys $app @(0x0D) # Enter creates another paragraph in this same cell.
        try {
            $null = Wait-RhwpState $app 'new nested cell paragraph' {
                param($window)
                $paragraphs = @(Read-RhwpParagraphs $window)
                $paragraphs -ccontains '47' -and $paragraphs -ccontains $label
            } 12
        }
        finally {
            $result.nestedCell.afterEnter = Read-NestedGuiDiagnostics $app
            Save-NestedGuiScreenshot $app 'nested-target-after-enter.png'
        }
        Send-RhwpDigits $app '93'
        Confirm-Paragraph $app ('93' + $label)
        Send-RhwpKeys $app @(0x26) # Up
        Send-RhwpKeys $app @(0x24) # Home
        Send-RhwpDigits $app '5'
        Confirm-Paragraph $app '547'
        Send-RhwpKeys $app @(0x28) # Down
        Send-RhwpKeys $app @(0x24) # Home
        Send-RhwpDigits $app '6'
        Confirm-Paragraph $app ('693' + $label)
        $result.nestedCell.vertical = 'Up and Down reached the expected separate cell paragraphs'
        if ($IncludeCellSelection) {
            $result.lastCheck = 'physical drag selects two paragraphs in the same nested cell'
            $result.nestedCell.multiParagraphSelection = Confirm-ParagraphDragSelection $app '547' ('693' + $label)
            if (-not $result.nestedCell.multiParagraphSelection.complete) {
                throw 'Native copy did not preserve the complete physically selected multi-paragraph cell range.'
            }
        }
        $closed = Stop-RhwpProbe $app
        $app = $null
        if (-not $closed) { throw 'Nested cell document did not close cleanly after discarding the probe edits.' }
        $result.nestedCell.status = 'passed'
    }
    else {
        $result.nestedCell.status = 'not-selected'
    }

    $result.originalFixturesUnchanged = (Get-FileHash -Algorithm SHA256 -LiteralPath $hwp).Hash -eq $hwpHash
    if (-not $ViewportOnly) {
        $result.originalFixturesUnchanged = $result.originalFixturesUnchanged -and
            (Get-FileHash -Algorithm SHA256 -LiteralPath $hwpx).Hash -eq $hwpxHash
    }
    if (-not $result.originalFixturesUnchanged) { throw 'A supplied fixture changed during the probe.' }
    $result.status = 'passed'
    Write-Output 'RHWP Windows blank launch and physical wheel probe passed.'
    if (-not $ViewportOnly) { Write-Output 'RHWP Windows nested-cell keyboard probe passed.' }
}
catch {
    $result.status = 'failed'
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) { $result.failureCleanupClosedCleanly = Stop-RhwpProbe $app }
        if ($scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
    }
    finally { Write-RhwpEvidence $Evidence $result }
}
