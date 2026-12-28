# Read the current host, its action and the live field within Wait-RhwpState's UIA retry boundary.
function Get-TablePropertyFrame($window, [IntPtr] $owner, [IntPtr] $released, [bool] $floating) {
    if ([IntPtr]$window.Current.NativeWindowHandle -ne $owner) { return }
    if ($floating) {
        $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ($handle -eq [IntPtr]::Zero -or [RhwpPhysicalProbeWindow]::OwnerWindow($handle) -ne $owner) { return }
        $scope = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
        if ($scope.Current.ProcessId -ne $app.Id -or (Visible $window 'ObjectPropertiesPopOut')) { return }
        $button = Visible $scope 'ObjectPropertiesDock'
    } else {
        if ($released -ne [IntPtr]::Zero -and [RhwpPhysicalProbeWindow]::Owner($released) -eq $app.Id) { return }
        $scope = Visible $window 'ObjectPropertiesPane'
        $handle = $owner
        $button = Visible $scope 'ObjectPropertiesPopOut'
    }
    $header = Visible $scope 'TableObjectRepeatHeader'
    if (!$button -or !$header) { return }
    $toggle = $header.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    [pscustomobject]@{
        toggle = $toggle; button = $button; handle = $handle
        peer = $header.GetRuntimeId() -join '.'
        bounds = $header.Current.BoundingRectangle; state = $toggle.Current.ToggleState.ToString()
    }
}

function Wait-TablePropertyFrame([IntPtr] $owner, [string] $stage, [string] $expectedHeader,
    $trace, [IntPtr] $released = [IntPtr]::Zero, [switch] $Floating) {
    $capture = @{ frame = $null }
    $null = Wait-RhwpState $app $stage {
        param($w)
        # A disappearing peer, including ElementNotAvailableException, breaks the pair.
        $previous = $capture.frame
        $capture.frame = $null
        $trace.dirty = $app.MainWindowTitle.Contains(' * ')
        if ($trace.dirty) { throw "$stage marked the document dirty." }
        $frame = Get-TablePropertyFrame $w $owner $released $Floating.IsPresent
        if (!$frame) { return $false }
        $capture.frame = $frame
        if (!$trace.firstHeader) {
            $trace.firstHeader = $frame.state
            $trace.firstBounds = $frame.bounds.ToString()
        }
        $trace.samples = [int]$trace.samples + 1
        $trace.headerState = $frame.state
        $trace.hostHwnd = $frame.handle.ToInt64()
        $trace.bounds = $frame.bounds.ToString()
        # The panel can be visible during the slide. Check the first stationary pair, even on failure.
        if (!$previous -or $previous.handle -ne $frame.handle -or $previous.peer -ne $frame.peer -or
            !$previous.bounds.Equals($frame.bounds)) {
            return $false
        }
        if ($expectedHeader -and $frame.state -ne $expectedHeader) {
            throw "$stage changed the table header setting (expected $expectedHeader, saw $($frame.state))."
        }
        return $true
    } 12
    return $capture.frame
}
