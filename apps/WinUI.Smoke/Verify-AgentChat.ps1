[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$SmokePath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName WindowsBase
Add-Type @'
using System.Runtime.InteropServices;
public static class RhwpChatInput {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr extra);
}
'@

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$hostExe = (Resolve-Path -LiteralPath $SmokePath).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("rhwp-agent-review-" + [Guid]::NewGuid().ToString('N'))
$originalPath = $env:PATH
$originalFixture = $env:RHWP_GUI_AGENT_FIXTURE_APP
$process = $null
$uia = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$proof = [ordered]@{ status = 'failed'; executableSha256 = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant() }

function Find-ChatElement($window, [string]$id) {
    $query = [System.Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, $id)
    return $window.FindFirst($scope, $query)
}
function Read-LatestChatAnswer($window) {
    $query = [System.Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, 'LocalAgentChatAnswer')
    $answers = $window.FindAll($scope, $query)
    if ($answers.Count) { return $answers[$answers.Count-1].Current.Name }
    return ''
}
function Wait-Chat([string]$description, [scriptblock]$predicate) {
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "The editor exited while waiting for $description." }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = $uia::FromHandle($process.MainWindowHandle)
                if (& $predicate $window) { return $window }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 110
    } while ([DateTime]::UtcNow -lt $deadline)
    $status = if ($window) { (Find-ChatElement $window 'LocalAgentChatStatus').Current.Name }
    throw "Timeout waiting for $description. Chat status: $status"
}
function Invoke-Chat($window, [string]$id) {
    $control = Find-ChatElement $window $id
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Open-Chat {
    $window = Wait-Chat 'enabled chat menu' { param($w) (Find-ChatElement $w 'LocalAgentMenu').Current.IsEnabled }
    $null = [RhwpChatInput]::SetForegroundWindow($process.MainWindowHandle)
    $rect = (Find-ChatElement $window 'LocalAgentMenu').Current.BoundingRectangle
    $null = [RhwpChatInput]::SetCursorPos([int]($rect.Left+$rect.Width/2),[int]($rect.Top+$rect.Height/2))
    [RhwpChatInput]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    [RhwpChatInput]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
    $window = Wait-Chat 'Open chat' { param($w) (Find-ChatElement $w 'OpenLocalAgentChat').Current.IsEnabled }
    Invoke-Chat $window 'OpenLocalAgentChat'
    return Wait-Chat 'agent selection' { param($w) (Find-ChatElement $w 'LocalAgentChatProvider').Current.IsEnabled }
}
function Select-Provider($window, [string]$provider) {
    $combo = Find-ChatElement $window 'LocalAgentChatProvider'
    $selected = $combo.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($selected.Length -gt 0 -and $selected[0].Current.Name -ceq $provider) { return }
    $expand = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $query = [System.Windows.Automation.PropertyCondition]::new($uia::NameProperty, $provider)
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    do {
        $option = $combo.FindFirst($scope,$query)
        if ($option) {
            $option.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            if ($expand.Current.ExpandCollapseState -eq 'Expanded') { $expand.Collapse() }
            return
        }
        Start-Sleep -Milliseconds 80
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Missing provider $provider"
}
function Send-Turn($window,[string]$text) {
    $inputBox = Find-ChatElement $window 'LocalAgentChatInstruction'
    $inputBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text)
    $window = Wait-Chat 'send' { param($w) (Find-ChatElement $w 'LocalAgentChatSend').Current.IsEnabled }
    Invoke-Chat $window 'LocalAgentChatSend'
}

try {
    $null = New-Item -Type Directory -Path $work
    $testFile = Join-Path $work ('table' + [IO.Path]::GetExtension($Fixture))
    Copy-Item -LiteralPath $Fixture -Destination $testFile
    $hostDir = Split-Path -Parent $hostExe
    foreach ($suffix in @('.dll','.deps.json','.runtimeconfig.json')) {
        $hostFile = [IO.Path]::GetFileNameWithoutExtension($hostExe) + $suffix
        Copy-Item -LiteralPath (Join-Path $hostDir $hostFile) -Destination $work
    }
    foreach ($name in @('codex.exe','claude.exe')) { Copy-Item -LiteralPath $hostExe -Destination (Join-Path $work $name) }
    $env:PATH = "$work;$originalPath"
    $env:RHWP_GUI_AGENT_FIXTURE_APP = $exe
    $process = Start-Process -FilePath $exe -ArgumentList ('"' + $testFile + '"') -PassThru
    $window = Open-Chat
    Select-Provider $window 'Codex'
    $toggle = (Find-ChatElement $window 'LocalAgentChatAutoApprove').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne 'Off') { throw 'Automatic approvals must start off.' }
    Send-Turn $window 'REVIEW'
    $window = Wait-Chat 'a real partial reply and both live proposals' {
        param($w)
        (Read-LatestChatAnswer $w) -ceq '첫' -and
        (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled -and
        (Find-ChatElement $w 'LocalAgentChatReject2').Current.IsEnabled
    }
    Invoke-Chat $window 'LocalAgentChatReject2'
    Invoke-Chat $window 'LocalAgentChatApprove1'
    $window = Wait-Chat 'read-back of the accepted cell and preserved rejected cell' {
        param($w) (Read-LatestChatAnswer $w) -ceq '승인 한 칸과 거부 한 칸 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $proof.manualCodex = 'partial, two pending, second rejected, first applied, fresh native cell read'
    Invoke-Chat $window 'LocalAgentChatReset'
    $window = Wait-Chat 'new conversation' { param($w) (Find-ChatElement $w 'LocalAgentChatProvider').Current.IsEnabled }
    Select-Provider $window 'Claude Code'
    $toggle = (Find-ChatElement $window 'LocalAgentChatAutoApprove').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    Send-Turn $window 'AUTO'
    $window = Wait-Chat 'two pending Claude proposals before switching review mode' {
        param($w)
        (Read-LatestChatAnswer $w) -ceq '첫' -and (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled -and
            (Find-ChatElement $w 'LocalAgentChatApprove2').Current.IsEnabled
    }
    $toggle.Toggle()
    $window = Wait-Chat 'two auto-approved changes verified by rereading the native table' {
        param($w) (Read-LatestChatAnswer $w) -ceq '자동 승인 두 칸 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $proof.automaticClaude = 'TogglePattern enabled with two pending proposals, fresh native cell read confirms both'
    Send-Turn $window 'AUTO_NEXT'
    $window = Wait-Chat 'the next batch uses the current conversation approval setting' {
        param($w) (Read-LatestChatAnswer $w) -ceq '다음 요청 자동 승인 두 칸 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $proof.automaticNextTurn = 'both new proposals applied with the same conversation option'
    Invoke-Chat $window 'LocalAgentChatReset'
    $null = Wait-Chat 'automatic approval cleared for a new conversation' {
        param($w)
        $t = Find-ChatElement $w 'LocalAgentChatAutoApprove'
        (Find-ChatElement $w 'LocalAgentChatProvider').Current.IsEnabled -and
            $t.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'Off'
    }
    $proof.status = 'passed'
} catch {
    $proof.error = $_.Exception.Message
    throw
} finally {
    $env:PATH = $originalPath
    $env:RHWP_GUI_AGENT_FIXTURE_APP = $originalFixture
    if ($process -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $proof | ConvertTo-Json | Set-Content -LiteralPath $Evidence -Encoding UTF8
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
