[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [Parameter(Mandatory)][string] $Helpers
)
$ErrorActionPreference = 'Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
. (Join-Path $PSScriptRoot 'ChromeMotionProbe.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-live-props-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$result = [ordered]@{ status = 'failed'; executableSha256 = (Get-FileHash -LiteralPath $exe).Hash }

function Find-VisibleControl($scope, $condition) {
    if (!$scope) { return }
    foreach ($item in $scope.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
        try {
            $current = $item.Current
            if ($current.ProcessId -eq $app.Id -and $current.IsEnabled -and !$current.IsOffscreen -and
                !$current.BoundingRectangle.IsEmpty -and $current.BoundingRectangle.Width -gt 0 -and
                $current.BoundingRectangle.Height -gt 0) { return $item }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
    }
}
function App-PopupRoots {
    $process = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$app.Id)
    [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $process)
}
function Find-FlyoutControl($window, $condition) {
    $item = Find-VisibleControl $window $condition
    if ($item) { return $item }
    # A WinUI popup can be a sibling HWND of the editor in the desktop UIA tree.
    foreach ($popup in App-PopupRoots) {
        if ($popup.Current.NativeWindowHandle -eq $app.MainWindowHandle.ToInt64()) { continue }
        $item = Find-VisibleControl $popup $condition
        if ($item) { return $item }
    }
}
function Visible($window, [string] $id, [switch] $Flyout) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    if ($Flyout) { Find-FlyoutControl $window $condition }
    else { Find-VisibleControl $window $condition }
}
function Open-FlyoutButton($button) {
    if (!$button) { throw 'The visible button for this flyout was not found.' }
    $pattern = $null
    if ($button.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$pattern) -and
        $pattern.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::LeafNode) {
        if ($pattern.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::Expanded) {
            $pattern.Expand()
        }
        return 'ExpandCollapse'
    }
    if ($button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
        return 'Invoke'
    }
    $button.SetFocus()
    Assert-RhwpForeground $app
    Send-RhwpKeys $app @(0x0D)
    return 'Enter'
}
function Control-Path($control) {
    $parts = @()
    try {
        while ($control -and $parts.Length -lt 8 -and $control.Current.ProcessId -eq $app.Id) {
            $parts += "$($control.Current.ClassName)[$($control.Current.AutomationId)]"
            $control = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($control)
        }
    } catch [System.Windows.Automation.ElementNotAvailableException] { }
    $parts -join ' <- '
}
function Visible-MenuTree {
    $type = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)
    foreach ($root in App-PopupRoots) {
        "Window $($root.Current.ClassName) $($root.Current.NativeWindowHandle)"
        foreach ($item in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $type)) {
            if (!$item.Current.IsOffscreen -and !$item.Current.BoundingRectangle.IsEmpty) {
                "$($item.Current.Name) $(Control-Path $item)"
            }
        }
    }
}
function Invoke-Property($window, [string] $id) {
    $el = Visible $window $id
    if (!$el) { throw "The native control $id is unavailable." }
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Find-TablePropertyWindow([IntPtr] $owner) {
    $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
    if ($handle -eq [IntPtr]::Zero -or [RhwpPhysicalProbeWindow]::OwnerWindow($handle) -ne $owner) { return }
    $candidate = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    if ($candidate.Current.ProcessId -eq $app.Id -and (Visible $candidate 'ObjectPropertiesDock') -and
        (Visible $candidate 'TableObjectRepeatHeader')) {
        return $candidate
    }
}
function Test-PropertyWindowRoundTrip($window) {
    $owner = [IntPtr]$window.Current.NativeWindowHandle
    $toggle = [System.Windows.Automation.TogglePattern]::Pattern
    $initialAnimations = [RhwpChromePixels]::AnimationsEnabled()
    $hosted = $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows'
    $enableAnimations = $hosted -and !$initialAnimations
    $proof = [ordered]@{ animationsInitiallyEnabled = $initialAnimations; rounds = @() }
    $result.propertyWindowRoundTrip = $proof
    try {
        if ($enableAnimations) { [RhwpChromePixels]::SetSessionAnimations($true) }
        $proof.animationsEnabled = [RhwpChromePixels]::AnimationsEnabled()
        if ($hosted -and !$proof.animationsEnabled) { throw 'The hosted desktop did not enable client-area animations.' }

        foreach ($round in 1..2) {
            $panel = Visible $window 'ObjectPropertiesPane'
            $state = (Visible $panel 'TableObjectRepeatHeader').GetCurrentPattern($toggle).Current.ToggleState
            Invoke-Property $panel 'ObjectPropertiesPopOut'
            $null = Wait-RhwpState $app "pop-out $round opens the owned table property window" {
                param($w) (Find-TablePropertyWindow $owner) -and !(Visible $w 'ObjectPropertiesPopOut')
            } 12
            $dialog = Find-TablePropertyWindow $owner
            $handle = [IntPtr]$dialog.Current.NativeWindowHandle
            if ((Visible $dialog 'TableObjectRepeatHeader').GetCurrentPattern($toggle).Current.ToggleState -ne $state) {
                throw 'Opening the property window changed the table header setting.'
            }

            Invoke-Property $dialog 'ObjectPropertiesDock'
            $window = Wait-RhwpState $app "dock $round returns table fields to the editor and closes the owned window" {
                param($w)
                $panel = Visible $w 'ObjectPropertiesPane'
                (Visible $panel 'ObjectPropertiesPopOut') -and (Visible $panel 'TableObjectRepeatHeader') -and
                    [RhwpPhysicalProbeWindow]::Owner($handle) -ne $app.Id
            } 12
            $panel = Visible $window 'ObjectPropertiesPane'
            if ((Visible $panel 'TableObjectRepeatHeader').GetCurrentPattern($toggle).Current.ToggleState -ne $state -or
                $app.MainWindowTitle.Contains(' * ')) {
                throw 'Moving the property form changed the table header setting or dirtied the document.'
            }
            $proof.rounds += [ordered]@{ ownerHwnd = $owner.ToInt64(); propertyHwnd = $handle.ToInt64(); headerState = $state.ToString() }
        }
        return $window
    } finally {
        if ($enableAnimations) {
            [RhwpChromePixels]::SetSessionAnimations($initialAnimations)
            $proof.animationsRestored = [RhwpChromePixels]::AnimationsEnabled() -eq $initialAnimations
            if (!$proof.animationsRestored) { throw 'The hosted desktop did not restore client-area animations.' }
        }
    }
}
function Cell($window, [int] $index = 0) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.AutomationId -match ":t[0-9]+:c${index}:p0$" -and -not $_.Current.IsOffscreen -and $_.Current.Name
        } | Select-Object -First 1
    }
}
function Click-Element($element, [switch] $Right) {
    $rect = $element.Current.BoundingRectangle
    $x = [int]($rect.Left + $rect.Width / 2); $y = [int]($rect.Top + $rect.Height / 2)
    Assert-RhwpForeground $app
    if ($Right) { [RhwpAcceptanceInput]::RightClick($x, $y, $app.Id) } else { [RhwpAcceptanceInput]::Click($x, $y, $app.Id) }
}
function Open-TableProperties($window, [string]$command = 'ContextTableObjectProperties', [string]$field = 'TableObjectRepeatHeader') {
    Click-Element (Cell $window) -Right
    $w = Wait-RhwpState $app 'native table properties command' { param($w) Visible $w $command } 12
    Invoke-Property $w $command
    Wait-RhwpState $app 'modeless table property panel' { param($w) (Find-RhwpId $w $field) -and !(Visible $w 'PropertyApply') } 12
}
function Read-TableFile {
    $zip = [IO.Compression.ZipFile]::OpenRead($copy)
    try {
        $xml = @()
        foreach ($part in @('Contents/section0.xml','Contents/header.xml')) {
            $reader = [IO.StreamReader]::new($zip.GetEntry($part).Open())
            try { $xml += ,([xml]$reader.ReadToEnd()) } finally { $reader.Dispose() }
        }
        $tbl = $xml[0].SelectSingleNode("//*[local-name()='tbl']")
        $edges = @()
        $boxes = @()
        foreach ($c in $tbl.SelectNodes("./*[local-name()='tr']/*[local-name()='tc']")) {
            $address = $c.SelectSingleNode("./*[local-name()='cellAddr']")
            $span = $c.SelectSingleNode("./*[local-name()='cellSpan']")
            $row = [int]$address.GetAttribute('rowAddr'); $col = [int]$address.GetAttribute('colAddr')
            $boxes += [pscustomobject]@{ top=$row; left=$col; bottom=$row+[int]$span.GetAttribute('rowSpan');
                right=$col+[int]$span.GetAttribute('colSpan') }
            $id = $c.GetAttribute('borderFillIDRef')
            $fill = $xml[1].SelectSingleNode("//*[local-name()='borderFill' and @id='$id']")
            $edges += ,(@('topBorder','bottomBorder','leftBorder','rightBorder') | ForEach-Object {
                $fill.SelectSingleNode("./*[local-name()='$_']").GetAttribute('type')
            })
        }
        [pscustomobject]@{ repeat = $tbl.GetAttribute('repeatHeader'); cells = $edges; boxes = $boxes;
            width = [int]$tbl.SelectSingleNode("./*[local-name()='sz']").GetAttribute('width');
            text = (@($tbl.SelectNodes(".//*[local-name()='t']") | ForEach-Object InnerText) -join '|') }
    } finally { $zip.Dispose() }
}
function Check-BorderEdit($before, $saved, [string]$wireStyle) {
    if ($saved.cells.Length -ne $before.cells.Length) { throw 'Formatting changed the cell count.' }
    for ($i = 0; $i -lt $before.cells.Length; $i++) {
        $cell = $before.boxes[$i]
        $selected = $i -lt 2
        $edited = @($selected, $selected, $selected, $selected)
        # In a HWP table the same line is stored on both cells' facing edges.
        foreach ($target in $before.boxes[0..1]) {
            if ($cell.left -lt $target.right -and $cell.right -gt $target.left) {
                if ($cell.top -eq $target.bottom) { $edited[0] = $true }
                if ($cell.bottom -eq $target.top) { $edited[1] = $true }
            }
            if ($cell.top -lt $target.bottom -and $cell.bottom -gt $target.top) {
                if ($cell.left -eq $target.right) { $edited[2] = $true }
                if ($cell.right -eq $target.left) { $edited[3] = $true }
            }
        }
        $edges = @($saved.cells[$i])
        if ($edges.Length -ne 4) { throw "Cell $i has $($edges.Length) saved edges." }
        for ($side = 0; $side -lt 4; $side++) {
            $value = if ($edited[$side]) { $wireStyle } else { $before.cells[$i][$side] }
            if ($edges[$side] -ine $value) { throw "Cell $i edge $side expected $value, saw $($edges[$side])." }
        }
    }
}
function Save-Live([string]$description) {
    $w = Wait-RhwpState $app "$description has a native dirty document" {
        param($w) $app.MainWindowTitle.Contains(' * ') -and (Visible $w 'SaveDocument')
    } 15
    $previousHash = (Get-FileHash -LiteralPath $copy).Hash
    Invoke-Property $w 'SaveDocument'
    $null = Wait-RhwpState $app "$description saved to the open file" {
        !$app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy).Hash -ne $previousHash
    } 15
    Read-TableFile
}
function Close-LiveProperties {
    $w = Wait-RhwpState $app 'close button on the current property form' { param($w) Visible $w 'PropertyClose' } 12
    Invoke-Property $w 'PropertyClose'
    Wait-RhwpState $app 'visible cells after the property pane closes' { param($w) (Cell $w) -and !(Visible $w 'PropertyClose') } 12
}
function Open-SelectedCellBorders {
    $w = Wait-RhwpState $app 'current two cell peers before selecting them' { param($w) (Cell $w) -and (Cell $w 1) } 12
    Click-Element (Cell $w)
    $null = Wait-RhwpState $app 'cell caret' { param($w) Visible $w 'TableSplitCells' } 12
    Send-RhwpKeys $app @(0x74)
    $null = Wait-RhwpState $app 'first cell selected' { param($w) (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '셀 1개 선택됨' } 12
    Send-RhwpKeys $app @(0x10,0x27)
    $w = Wait-RhwpState $app 'two selected cells' { param($w) Visible $w 'TableMergeCells' } 12
    if (!$result.Contains('verifiedTableOverflow')) {
        $more = Visible (Find-RhwpId $w 'TableContextToolbar') 'MoreButton'
        $null = Open-FlyoutButton $more
        $w = Wait-RhwpState $app 'table properties and size in the overflow' { param($w)
            (Visible $w 'TableToolbarProperties' -Flyout) -and (Visible $w 'TableToolbarSize' -Flyout)
        } 12
        $result.verifiedTableOverflow = $true
        Send-RhwpKeys $app @(0x1B)
        $w = Wait-RhwpState $app 'table overflow dismissed' { param($w) !(Visible $w 'TableToolbarProperties' -Flyout) } 12
    }
    $button = Visible (Find-RhwpId $w 'TableContextToolbar') 'TableCellAppearance'
    $result.tableFormatOverflow = $false
    if (!$button) {
        $result.tableFormatOverflow = $true
        $result.overflowAction = Open-FlyoutButton (Visible (Find-RhwpId $w 'TableContextToolbar') 'MoreButton')
        $w = Wait-RhwpState $app 'table styling in the open overflow' { param($w) Visible $w 'TableCellAppearance' -Flyout } 12
        $button = Visible $w 'TableCellAppearance' -Flyout
    }
    $result.tableFormatButton = Control-Path $button
    $result.tableFormatAction = Open-FlyoutButton $button
    $borderVisible = { param($w) Visible $w 'TableCellFormat-borders' -Flyout }
    try {
        $w = Wait-RhwpState $app 'expanded cell style flyout' $borderVisible 4
    } catch {
        if ($app.HasExited -or $_.Exception.Message -notlike 'Timed out checking*') { throw }
        $result.firstMenuTree = @(Visible-MenuTree)
        if (Visible $w 'TableCellFormat-cell' -Flyout) { throw 'The open cell formatting menu is missing its border action.' }
        # Some overflow peers expose Invoke before the new popup has finished attaching.
        # Use the normal keyboard entry point once, on the freshly resolved formatting command.
        $button = Visible $w 'TableCellAppearance' -Flyout
        if (!$button) { throw 'The formatting command disappeared before it could open its menu.' }
        $button.SetFocus()
        $null = Wait-RhwpState $app 'focus reaches the native cell formatting command' {
            ([System.Windows.Automation.AutomationElement]::FocusedElement).Current.AutomationId -eq 'TableCellAppearance'
        } 4
        Send-RhwpKeys $app @(0x0D)
        $result.tableFormatAction += ' then Enter'
        $w = Wait-RhwpState $app 'cell style menu after keyboard activation' $borderVisible 8
    }
    $item = Visible $w 'TableCellFormat-borders' -Flyout
    $result.borderMenu = Control-Path $item
    $menuIds = foreach ($suffix in 'cell','fill','borders','all') {
        $entry = Visible $w ("TableCellFormat-" + $suffix) -Flyout
        if ($entry) { $entry.Current.AutomationId }
    }
    if (!$result.Contains('tableMenus')) { $result.tableMenus = @() }
    $result.tableMenus += [ordered]@{ overflow=$result.tableFormatOverflow; openedWith=$result.tableFormatAction;
        borderPeer=$result.borderMenu; visibleItems=@($menuIds) }
    if (@($menuIds).Length -ne 4) { throw "The styling flyout has unexpected visible items [$($menuIds -join ', ')]." }
    $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-RhwpState $app 'one style control for all four visible edges' {
        param($w) (Visible $w 'CellAppearance-borderStyle') -and !(Visible $w 'PropertyApply')
    } 12
}
function Find-DashOption($window) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, '파선'),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::ListItem))
    Find-FlyoutControl $window $condition
}
function Open-DashOption($w) {
    $combo = Visible $w 'CellAppearance-borderStyle'
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $w = Wait-RhwpState $app 'dashed style in the visible list' {
        param($w) Find-DashOption $w
    } 12
    Find-DashOption $w
}
function Close-DashOptions {
    $w = Wait-RhwpState $app 'border form after the style selection' { param($w) Visible $w 'CellAppearance-borderStyle' } 12
    $expand = (Visible $w 'CellAppearance-borderStyle').GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $expand.Collapse() }
}
function Invoke-ClearBorderPreset {
    $id = 'CellAppearance-preset-none'
    $trace = [ordered]@{ id = $id }
    $result.clearBorderPreset = $trace
    $w = Wait-RhwpState $app 'the same property pane remains open after saving the borders' {
        param($w) $form = Visible $w 'ObjectPropertiesPane'
        $trace.title = $form.Current.Name
        $trace.title -ceq '셀 테두리' -and (Visible $form 'PropertyClose') -and (Visible $form 'ObjectPropertiesScroll')
    } 12
    $viewport = Visible $w 'ObjectPropertiesScroll'
    $button = Visible $viewport $id
    $trace.initiallyVisible = [bool]$button
    if (!$button) {
        $peer = Find-RhwpId $viewport $id
        $trace.peerFound = [bool]$peer
        if ($peer) { $trace.peerOffscreen = $peer.Current.IsOffscreen; $trace.peerEnabled = $peer.Current.IsEnabled }
        $item = $null
        if ($peer -and $peer.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$item)) {
            $item.ScrollIntoView()
            $button = Visible $viewport $id
        }
    }
    if (!$button) {
        $scroll = $viewport.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        $trace.initialScrollPercent = $scroll.Current.VerticalScrollPercent
        if (!$scroll.Current.VerticallyScrollable) { throw "The open property pane cannot scroll to $id." }
        $scroll.SetScrollPercent(-1, 0)
        $w = Wait-RhwpState $app 'clear border preset in the scrolled property pane' {
            param($w) $pane = Visible $w 'ObjectPropertiesScroll'
            if (!$pane) { return $false }
            if (Visible $pane $id) { return $true }
            $scroll = $pane.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
            $trace.scrollPercent = $scroll.Current.VerticalScrollPercent
            if ($trace.scrollPercent -lt 100) {
                $scroll.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, [System.Windows.Automation.ScrollAmount]::SmallIncrement)
            }
            return $false
        } 12
        $button = Visible (Visible $w 'ObjectPropertiesScroll') $id
    }
    $trace.button = Control-Path $button
    $trace.name = $button.Current.Name
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
try {
    Copy-Item -LiteralPath $Fixture -Destination $copy
    $before = Read-TableFile
    if ($before.cells.Length -lt 3) { throw 'This probe requires the editable multi-cell HWPX fixture.' }
    $app = Start-RhwpProbe $exe $copy
    $w = Wait-RhwpState $app 'visible first and second cell' { param($w) (Cell $w) -and (Cell $w 1) } 30
    Set-RhwpForeground $app
    $w = Open-TableProperties $w
    if ($app.MainWindowTitle.Contains(' * ')) { throw 'Opening the form mutated the document.' }
    Click-Element (Visible $w 'LocalAgentMenu')
    $w = Wait-RhwpState $app 'AI command while the table form is open' { param($w) Visible $w 'OpenLocalAgentChat' } 12
    Invoke-Property $w 'OpenLocalAgentChat'
    $w = Wait-RhwpState $app 'both side tabs with the chat active' {param($w)
        (Visible $w 'SideTabChat') -and (Visible $w 'SideTabProperties') -and (Visible $w 'LocalAgentChatInstruction') -and
            !(Visible $w 'TableObjectRepeatHeader')
    } 12
    $draft = Visible $w 'LocalAgentChatInstruction'
    $draft.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('panel draft')
    Click-Element (Visible $w 'SideTabProperties')
    $w = Wait-RhwpState $app 'same table tab restored' {param($w) Visible $w 'TableObjectRepeatHeader'} 12
    Click-Element (Visible $w 'SideTabChat')
    $w = Wait-RhwpState $app 'retained chat input' {param($w)
        $v=Visible $w 'LocalAgentChatInstruction'
        $v -and $v.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -eq 'panel draft'
    } 12
    Invoke-Property $w 'CloseLocalAgentChat'
    $w = Wait-RhwpState $app 'closing chat returns to the live table form' {param($w) Visible $w 'TableObjectRepeatHeader'} 12
    $result.sidePanelTabs = 'properties-chat-properties-chat-close'
    $w = Test-PropertyWindowRoundTrip $w
    $repeat = Find-RhwpId $w 'TableObjectRepeatHeader'
    $repeat.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $first = Save-Live 'first header toggle'
    if ($first.repeat -eq $before.repeat) { throw 'The toggle was not saved directly.' }
    $w = Wait-RhwpState $app 'table panel remains open for the second edit' { param($w) Find-RhwpId $w 'TableObjectRepeatHeader' } 12
    (Find-RhwpId $w 'TableObjectRepeatHeader').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $second = Save-Live 'return header setting to its original value'
    if ($second.repeat -ne $before.repeat) { throw 'Reverting a live control was lost.' }
    $result.repeatHeader = @($before.repeat, $first.repeat, $second.repeat)
    $w = Open-TableProperties $w 'ContextResizeTableObject' 'TableObjectWidth'
    $width = Visible $w 'TableObjectWidth'
    $edits = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Edit)
    $edit = Find-VisibleControl $width $edits
    if (!$edit) { throw 'The visible table width NumberBox has no editable text field.' }
    $draft = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $range = $width.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
    $mm = [Math]::Max(1, [int][Math]::Floor($before.width * 25.4 / 7200) - 3)
    $expected = [int][Math]::Round($mm * (7200.0 / 25.4), [MidpointRounding]::AwayFromZero)
    $widthEdit = [ordered]@{ initialUnits = $before.width; initialMm = $range.Current.Value;
        expectedMm = $mm; expectedUnits = $expected; initialText = $draft.Current.Value }
    $result.widthEdit = $widthEdit
    $edit.SetFocus()
    $null = Wait-RhwpState $app 'keyboard focus on the table width text field' {
        $widthEdit.focus = Control-Path ([System.Windows.Automation.AutomationElement]::FocusedElement)
        $edit.Current.HasKeyboardFocus
    } 8
    # Set the inner TextBox draft. Setting RangeValue on the NumberBox itself would skip the Enter commit.
    $text = $mm.ToString([Globalization.CultureInfo]::InvariantCulture)
    $draft.SetValue($text)
    $null = Wait-RhwpState $app 'the complete, uncommitted width in the focused text field' {
        $widthEdit.draftText = $draft.Current.Value
        $widthEdit.beforeEnterMm = $range.Current.Value
        $widthEdit.draftText -ceq $text -and $edit.Current.HasKeyboardFocus
    } 8
    if ($widthEdit.beforeEnterMm -ne $widthEdit.initialMm -or $app.MainWindowTitle.Contains(' * ')) {
        throw "The table width changed before Enter (draft [$text], committed [$($widthEdit.beforeEnterMm)] mm)."
    }
    Send-RhwpKeys $app @(0x0D)
    $null = Wait-RhwpState $app "Enter commits $mm mm in the table width NumberBox" {
        $widthEdit.committedMm = $range.Current.Value
        $widthEdit.committedMm -eq $mm
    } 12
    $size = Save-Live 'numeric table width by Enter'
    $widthEdit.savedUnits = $size.width
    if ($size.width -ne $expected) { throw "Saving $mm mm should write $expected HWP units, found $($size.width)." }
    $result.width = @($before.width, $size.width)
    $w = Close-LiveProperties
    $w = Open-SelectedCellBorders
    $item = Open-DashOption $w
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Close-DashOptions
    $dashed = Save-Live 'dashed edges on two cells'
    # HWPX LineType2 serializes the model's HWP5 dash (code 2) as DOT.
    Check-BorderEdit $before $dashed 'DOT'
    Invoke-ClearBorderPreset
    $empty = Save-Live 'clear preset in the existing panel'
    Check-BorderEdit $before $empty 'NONE'
    $w = Close-LiveProperties
    Set-RhwpForeground $app
    Send-RhwpKeys $app @(0x11,0x5A)
    $undo = Save-Live 'a single undo of the preset'
    if ($undo.text -cne $before.text -or (ConvertTo-Json $undo.cells -Compress) -cne (ConvertTo-Json $dashed.cells -Compress)) {
        throw 'Undo did not restore the two cells together or changed table text.'
    }
    $w = Open-SelectedCellBorders
    $item = Open-DashOption $w
    if (!$item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Reopening the two-cell border form after undo did not select the saved dashed style.'
    }
    Close-DashOptions
    $null = Close-LiveProperties
    $null = Wait-RhwpState $app 'no remaining property controls in the window or owned popups' {
        param($w) !(Visible $w 'PropertyClose' -Flyout) -and !(Visible $w 'CellAppearance-borderStyle' -Flyout) -and
            !(Visible $w 'EditorSidePanels') -and !$app.MainWindowTitle.Contains(' * ')
    } 12
    $result.reopenedAfterUndo = 'two cells, dashed selected, closed cleanly'
    $result.firstTwoBorders = @($dashed.cells[0],$empty.cells[0],$undo.cells[0])
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    if ($app -and !$app.HasExited) {
        try { $result.visibleMenuTree = @(Visible-MenuTree) } catch { $result.menuTreeError = $_.Exception.Message }
    }
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally { Remove-Item $copy -ErrorAction SilentlyContinue; Write-RhwpEvidence $Evidence $result }
}
