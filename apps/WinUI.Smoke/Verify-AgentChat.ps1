[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$SmokePath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Evidence,
    [switch]$PicturePicker
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName WindowsBase
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$hostExe = (Resolve-Path -LiteralPath $SmokePath).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("rhwp-agent-review-" + [Guid]::NewGuid().ToString('N'))
$originalPath = $env:PATH
$originalFixture = $env:RHWP_GUI_AGENT_FIXTURE_APP
$originalGate = $env:RHWP_GUI_AGENT_TIMELINE_GATE
$process = $null
$editorHandle = [IntPtr]::Zero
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
function Read-ChatOrder($window) {
    $transcript = Find-ChatElement $window 'LocalAgentChatTranscript'
    foreach ($element in $transcript.FindAll($scope, [System.Windows.Automation.Condition]::TrueCondition)) {
        $id = $element.Current.AutomationId
        if ($id -eq 'LocalAgentChatAnswer') { "text=$($element.Current.Name)" }
        elseif ($id -match '^LocalAgentChatApprove(\d+)$') { "approve=$($Matches[1])" }
        elseif ($id -match '^LocalAgentChatDecision(\d+)$') { "decision=$($Matches[1]):$($element.Current.Name)" }
    }
}
function Wait-Chat([string]$description, [scriptblock]$predicate, [switch]$ReturnMatch) {
    $proof.stage = $description
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "The editor exited while waiting for $description." }
        $handle = if ($editorHandle -ne [IntPtr]::Zero) { $editorHandle } else { $process.MainWindowHandle }
        if ($handle -ne [IntPtr]::Zero) {
            try {
                $window = $uia::FromHandle($handle)
                $match = & $predicate $window
                if ($match) {
                    $script:editorHandle = $handle
                    if ($ReturnMatch) { return $match }
                    return $window
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
        Start-Sleep -Milliseconds 110
    } while ([DateTime]::UtcNow -lt $deadline)
    $status = if ($window) { (Find-ChatElement $window 'LocalAgentChatStatus').Current.Name }
    throw "Timeout waiting for $description. Chat status: $status"
}
function Get-ChatPattern([string]$id, $pattern) {
    return Wait-Chat "enabled $id with $($pattern.ProgrammaticName)" {
        param($w)
        $element = Find-ChatElement $w $id
        if (!$element -or !$element.Current.IsEnabled) { return }
        $result = $null
        if ($element.TryGetCurrentPattern($pattern,[ref]$result)) { return $result }
    } -ReturnMatch
}
function Invoke-Chat([string]$id) {
    $invoke = Get-ChatPattern $id ([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
}
function Wait-ComparisonPages {
    Wait-Chat 'the original and proposed page pixels before approval' {
        param($w)
        $left = Find-ChatElement $w 'LocalAgentCompareBefore'
        $right = Find-ChatElement $w 'LocalAgentCompareAfter'
        $approve = Find-ChatElement $w 'LocalAgentComparisonApprove'
        $back = Find-ChatElement $w 'LocalAgentComparisonBack'
        $left -and $right -and $left.Current.Name -ceq '원본 1쪽' -and $right.Current.Name -ceq '수정안 1쪽' -and
            !$left.Current.IsOffscreen -and !$right.Current.IsOffscreen -and
            $left.Current.BoundingRectangle.Width -gt 16 -and $left.Current.BoundingRectangle.Height -gt 16 -and
            $right.Current.BoundingRectangle.Width -gt 16 -and $right.Current.BoundingRectangle.Height -gt 16 -and
            $approve.Current.IsEnabled -and !$approve.Current.IsOffscreen -and $back.Current.IsEnabled -and !$back.Current.IsOffscreen
    }
}
function Open-Chat([switch]$Blank) {
    $window = Wait-Chat 'loaded document and visible AI menu' {
        param($w)
        $menu = Find-ChatElement $w 'LocalAgentMenu'
        $canvas = Find-ChatElement $w 'DocumentCanvas'
        if (!$menu -or $menu.Current.IsOffscreen -or $menu.Current.BoundingRectangle.IsEmpty -or !$canvas) { return $false }
        if ($Blank) { return $menu.Current.IsEnabled -and $process.MainWindowTitle -ceq '새 문서 — RHWP' }
        $paragraph = [System.Windows.Automation.PropertyCondition]::new($uia::ClassNameProperty, 'DocumentParagraph')
        return $null -ne $canvas.FindFirst($scope,$paragraph)
    }
    $menu = Find-ChatElement $window 'LocalAgentMenu'
    if ($menu.Current.IsKeyboardFocusable) { $menu.SetFocus() }
    $expand = $menu.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -ne 'Expanded') { $expand.Expand() }
    $window = Wait-Chat 'Open chat' { param($w) (Find-ChatElement $w 'OpenLocalAgentChat').Current.IsEnabled }
    Invoke-Chat 'OpenLocalAgentChat'
    return Wait-Chat 'agent selection' { param($w) (Find-ChatElement $w 'LocalAgentChatProvider').Current.IsEnabled }
}
function Select-ChatOption([string]$provider, [string]$controlId='LocalAgentChatProvider') {
    $selectionPattern = [System.Windows.Automation.SelectionPattern]::Pattern
    $expandPattern = [System.Windows.Automation.ExpandCollapsePattern]::Pattern
    $selection = Get-ChatPattern $controlId $selectionPattern
    $selected = $selection.Current.GetSelection()
    if (!$selected.Count -or $selected[0].Current.Name -cne $provider) {
        $expand = Get-ChatPattern $controlId $expandPattern
        $expand.Expand()
        $query = [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($uia::NameProperty, $provider),
            [System.Windows.Automation.PropertyCondition]::new($uia::IsSelectionItemPatternAvailableProperty, $true))
        $option = Wait-Chat "$controlId option $provider" { param($w) $w.FindFirst($scope,$query) } -ReturnMatch
        $option.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        try {
            if ($expand.Current.ExpandCollapseState -ne 'Collapsed') { $expand.Collapse() }
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
    }

    # ComboBox selection is posted to the UI thread. During light dismissal the popup can
    # temporarily be the only subtree exposed by WinUI, even after Select() returned.
    $null = Wait-Chat "$provider selected, list collapsed and composer visible" {
        param($w)
        $box = Find-ChatElement $w $controlId
        if (!$box) { return $false }
        $list = $box.GetCurrentPattern($expandPattern)
        if ($list.Current.ExpandCollapseState -ne 'Collapsed') { $list.Collapse(); return $false }
        $chosen = $box.GetCurrentPattern($selectionPattern).Current.GetSelection()
        $composer = Find-ChatElement $w 'LocalAgentChatInstruction'
        return $chosen.Count -eq 1 -and $chosen[0].Current.Name -ceq $provider -and
            $composer -and $composer.Current.IsEnabled -and !$composer.Current.IsOffscreen
    }
}
function Send-Turn([string]$text) {
    $inputValue = Get-ChatPattern 'LocalAgentChatInstruction' ([System.Windows.Automation.ValuePattern]::Pattern)
    $inputValue.SetValue($text)
    Invoke-Chat 'LocalAgentChatSend'
}
function Get-ChatDiagnostics {
    if ($editorHandle -eq [IntPtr]::Zero -or $process.HasExited) { return }
    $window = $uia::FromHandle($editorHandle)
    $state = [ordered]@{}
    foreach ($id in @('LocalAgentChatProvider', 'LocalAgentChatInstruction', 'LocalAgentChatAutoApprove',
        'LocalAgentChatSend', 'LocalAgentChatReset', 'LocalAgentChatStatus', 'LocalAgentComparisonStatus',
        'LocalAgentCompareBefore', 'LocalAgentCompareAfter', 'LocalAgentComparisonBack', 'LocalAgentComparisonApprove')) {
        $element = Find-ChatElement $window $id
        if (!$element) { $state[$id] = 'absent'; continue }
        $state[$id] = "enabled=$($element.Current.IsEnabled), offscreen=$($element.Current.IsOffscreen)"
        if ($id -eq 'LocalAgentChatProvider') {
            $selected = $element.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
            if ($selected.Count) { $state.provider = $selected[0].Current.Name }
            $state.popup = $element.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState.ToString()
        }
        if ($id -eq 'LocalAgentChatStatus') { $state.status = $element.Current.Name }
        if ($id -eq 'LocalAgentComparisonStatus') { $state.comparison = $element.Current.Name }
        if ($id -in @('LocalAgentCompareBefore', 'LocalAgentCompareAfter')) {
            $r = $element.Current.BoundingRectangle
            $state[$id] = "$($element.Current.Name) $($r.Width)x$($r.Height), offscreen=$($element.Current.IsOffscreen)"
        }
    }
    return $state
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
    $env:RHWP_GUI_AGENT_TIMELINE_GATE = $work
    $process = Start-Process -FilePath $exe -ArgumentList ('"' + $testFile + '"') -PassThru
    $window = Open-Chat
    Select-ChatOption 'Codex'
    $toggle = Get-ChatPattern 'LocalAgentChatAutoApprove' ([System.Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne 'Off') { throw 'Automatic approvals must start off.' }
    Send-Turn 'REVIEW'
    $null = Wait-Chat 'model activity before its first token' {
        param($w)
        (Find-ChatElement $w 'LocalAgentChatStatus').Current.Name -ceq '모델이 응답을 준비하는 중…' -and
            !(Read-LatestChatAnswer $w)
    }
    [IO.File]::WriteAllText((Join-Path $work 'model-ready'), '')
    $null = Wait-Chat 'first proposal followed by the next assistant message' {
        param($w)
        (Read-LatestChatAnswer $w) -ceq '둘째 칸을 확인합니다.' -and
            (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled
    }
    [IO.File]::WriteAllText((Join-Path $work 'second-cell'), '')
    $window = Wait-Chat 'a real partial reply and both live proposals' {
        param($w)
        (Read-LatestChatAnswer $w) -ceq '둘째 칸을 확인합니다.' -and
        (Find-ChatElement $w 'LocalAgentChatStatus').Current.Name -ceq '수정안 2개 승인 대기' -and
        (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled -and
        (Find-ChatElement $w 'LocalAgentChatReject2').Current.IsEnabled
    }
    $order = @(Read-ChatOrder $window)
    $expected = @('text=첫','approve=1','text=둘째 칸을 확인합니다.','approve=2')
    $visible = @($order | Where-Object { $_ -in $expected })
    if (($visible -join '|') -cne ($expected -join '|')) { throw "Unexpected transcript order: $($order -join '|')" }
    $proof.manualTranscript = $order
    Invoke-Chat 'LocalAgentChatReject2'
    Invoke-Chat 'LocalAgentPageComparison1'
    $compared = Wait-ComparisonPages
    $proof.renderedComparison = @((Find-ChatElement $compared 'LocalAgentCompareBefore').Current.Name,
        (Find-ChatElement $compared 'LocalAgentCompareAfter').Current.Name)
    $proof.comparisonBounds = @(foreach ($id in @('LocalAgentCompareBefore', 'LocalAgentCompareAfter')) {
        $bounds = (Find-ChatElement $compared $id).Current.BoundingRectangle
        @{ id = $id; width = $bounds.Width; height = $bounds.Height }
    })
    Invoke-Chat 'LocalAgentComparisonBack'
    $null = Wait-Chat 'the pending proposal after returning from comparison' {
        param($w)
        (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled -and
            (Find-ChatElement $w 'LocalAgentChatDecision2').Current.Name -ceq '거부됨' -and
            !(Find-ChatElement $w 'LocalAgentCompareBefore')
    }
    Invoke-Chat 'LocalAgentPageComparison1'
    $null = Wait-ComparisonPages
    Invoke-Chat 'LocalAgentComparisonApprove'
    $window = Wait-Chat 'read-back of the accepted cell and preserved rejected cell' {
        param($w) (Read-LatestChatAnswer $w) -ceq '승인 한 칸과 거부 한 칸 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $decisions = @(Read-ChatOrder $window)
    $expected = @('text=첫','decision=1:적용됨','text=둘째 칸을 확인합니다.','decision=2:거부됨','text=승인 한 칸과 거부 한 칸 확인')
    $visible = @($decisions | Where-Object { $_ -in $expected })
    if (($visible -join '|') -cne ($expected -join '|')) { throw "Decisions moved in the transcript: $($decisions -join '|')" }
    $proof.reviewedTranscript = $decisions
    $proof.manualCodex = 'partial, two pending, second rejected, first applied, fresh native cell read'
    Invoke-Chat 'LocalAgentChatReset'
    $window = Wait-Chat 'new conversation' { param($w) (Find-ChatElement $w 'LocalAgentChatProvider').Current.IsEnabled }
    Select-ChatOption 'Claude Code'
    Select-ChatOption 'sonnet' 'LocalAgentChatModel'
    Select-ChatOption 'high' 'LocalAgentChatEffort'
    $proof.claudeModel='sonnet'
    $proof.claudeEffort='high'
    $proof.selectedClaude = $true
    Send-Turn 'AUTO'
    $window = Wait-Chat 'two pending Claude proposals before switching review mode' {
        param($w)
        (Read-LatestChatAnswer $w) -ceq '둘째 칸을 확인합니다.' -and (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled -and
            (Find-ChatElement $w 'LocalAgentChatApprove2').Current.IsEnabled
    }
    $toggle = Get-ChatPattern 'LocalAgentChatAutoApprove' ([System.Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne 'Off') { throw 'Claude proposals must still require review before enabling automatic approvals.' }
    $toggle.Toggle()
    $window = Wait-Chat 'two auto-approved changes verified by rereading the native table' {
        param($w) (Read-LatestChatAnswer $w) -ceq '자동 승인 두 칸 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $proof.automaticClaude = 'TogglePattern enabled with two pending proposals, fresh native cell read confirms both'
    Send-Turn 'AUTO_NEXT'
    $window = Wait-Chat 'the next batch uses the current conversation approval setting' {
        param($w) (Read-LatestChatAnswer $w) -ceq '다음 요청 자동 승인 두 칸 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $history = @(Read-ChatOrder $window)
    $decisions = @($history | Where-Object { $_ -like 'decision=*' })
    if (($decisions -join '|') -cne 'decision=1:적용됨|decision=2:적용됨|decision=1:적용됨|decision=2:적용됨') {
        throw "Each turn must retain its own two decisions: $($history -join '|')"
    }
    $proof.twoTurnDecisions = $decisions
    $proof.automaticNextTurn = 'both new proposals applied with the same conversation option'
    Invoke-Chat 'LocalAgentChatReset'
    $null = Wait-Chat 'automatic approval cleared for a new conversation' {
        param($w)
        $t = Find-ChatElement $w 'LocalAgentChatAutoApprove'
        $t -and (Find-ChatElement $w 'LocalAgentChatProvider').Current.IsEnabled -and
            $t.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'Off'
    }
    if ($PicturePicker) {
        . (Join-Path $PSScriptRoot 'NativeSavePicker.Helpers.ps1')
        Select-ChatOption 'Codex'
        Send-Turn 'CANCEL_PICTURE'
        $null = Wait-Chat 'picture proposal' { param($w) (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled }
        Invoke-Chat 'LocalAgentChatApprove1'
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        $dialog = $null
        $dialogHandle = [IntPtr]::Zero
        $proof.stage = 'owned Open file dialog for the approved picture'
        do {
            foreach ($h in [RhwpFileExportPicker]::Owned($editorHandle)) {
                try {
                    $d = $uia::FromHandle($h)
                    if ($d.Current.ClassName -ne '#32770' -or $d.Current.IsOffscreen -or [RhwpFileExportPicker]::IsWindowEnabled($editorHandle)) { continue }
                    $open = Find-ChatElement $d '1'
                    $candidate = Find-ChatElement $d '2'
                    if ($open -and $open.Current.Name.Replace('&','') -in @('Open','열기','열기(O)') -and $candidate -and $candidate.Current.IsEnabled) {
                        $dialog = $d
                        $dialogHandle = $h
                        break
                    }
                } catch [System.Windows.Automation.ElementNotAvailableException] { }
            }
            if (!$dialog) { Start-Sleep -Milliseconds 80 }
        } while (!$dialog -and [DateTime]::UtcNow -lt $deadline)
        if (!$dialog) { throw 'Did not observe the real owned Open file dialog with Open and Cancel actions.' }
        $proof.stage = 'cancel the confirmed Open file dialog'
        $proof.picturePicker = [ordered]@{ window = [RhwpFileExportPicker]::Describe($dialogHandle); action='WM_COMMAND IDCANCEL'; status='opened' }
        [RhwpFileExportPicker]::CancelOwnedFileDialog($editorHandle,$process.Id,$dialogHandle,$dialog.Current.ProcessId)
        $null = Wait-Chat 'picker closed and same document revision after image cancellation' {
            param($w)
            -not [RhwpFileExportPicker]::IsWindow($dialogHandle) -and [RhwpFileExportPicker]::IsWindowEnabled($editorHandle) -and
                (Read-LatestChatAnswer $w) -ceq '그림 선택 취소와 문서 원본 확인' -and
                (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
        }
        $proof.picturePicker.status = 'closed, proposal rejected, document revision and context retained'
    }
    Invoke-Chat 'NewDocument'
    $window = Open-Chat -Blank
    Select-ChatOption 'Codex'
    Send-Turn 'WRITE_BODY'
    $window = Wait-Chat 'blank document has a pending structural body proposal' {
        param($w)
        (Find-ChatElement $w 'LocalAgentChatApprove1').Current.IsEnabled
    }
    Invoke-Chat 'LocalAgentChatApprove1'
    $window = Wait-Chat 'approved Korean paragraphs read back from the real document' {
        param($w)
        (Read-LatestChatAnswer $w) -ceq '빈 문서에 두 문단 작성 확인' -and
            (Find-ChatElement $w 'LocalAgentChatReset').Current.IsEnabled
    }
    $proof.blankBodyWriting = 'new document tab, real provider stdio, explicit approval, both native paragraphs read back'
    $proof.status = 'passed'
} catch {
    $proof.error = $_.Exception.Message
    $proof.line = $_.InvocationInfo.ScriptLineNumber
    try { $proof.controls = Get-ChatDiagnostics } catch { $proof.diagnosticsError = $_.Exception.Message }
    throw
} finally {
    $env:PATH = $originalPath
    $env:RHWP_GUI_AGENT_FIXTURE_APP = $originalFixture
    $env:RHWP_GUI_AGENT_TIMELINE_GATE = $originalGate
    try {
        if ($process -and -not $process.HasExited) {
            # A failed live turn can still own a provider and its MCP child.
            $null = & (Join-Path $env:SystemRoot 'System32\taskkill.exe') /PID $process.Id /T /F
            if (!$process.WaitForExit(10000)) { throw 'The fixture editor process tree did not terminate.' }
        }
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    } catch {
        $proof.cleanupError = $_.Exception.Message
        if ($proof.status -eq 'passed') { $proof.status = 'failed'; throw }
    } finally {
        $proof | ConvertTo-Json | Set-Content -LiteralPath $Evidence -Encoding UTF8
    }
}
