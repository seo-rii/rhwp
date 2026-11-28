[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$stubRoot = Join-Path $env:RUNNER_TEMP ("rhwp-chat-stub-" + [Guid]::NewGuid().ToString('N'))
$proof = [ordered]@{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    checks = [ordered]@{}
}
$app = $null
$originalPath = $env:PATH

function Find-Visible($window, [string] $id) {
    $element = Find-RhwpId $window $id
    if ($element -and -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty) {
        return $element
    }
}

function Open-ChatPane($window) {
    Assert-RhwpForeground $app
    $menu = (Find-Visible $window 'LocalAgentMenu').Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($menu.Left + $menu.Width / 2), [int]($menu.Top + $menu.Height / 2), $app.Id)
    $window = Wait-RhwpState $app 'the AI chat command' {
        param($w)
        $entry = Find-Visible $w 'OpenLocalAgentChat'
        $entry -and $entry.Current.IsEnabled
    }
    (Find-RhwpId $window 'OpenLocalAgentChat').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return Wait-RhwpState $app 'the docked chat, input, and sharing controls' {
        param($w)
        (Find-Visible $w 'LocalAgentChat') -and (Find-Visible $w 'CloseLocalAgentChat') -and
            (Find-Visible $w 'LocalAgentChatScope') -and (Find-Visible $w 'LocalAgentChatInstruction')
    }
}

function Read-ChatLayout($window) {
    $view = (Find-Visible $window 'DocumentViewport').Current.BoundingRectangle
    $pane = (Find-Visible $window 'LocalAgentChat').Current.BoundingRectangle
    $close = (Find-Visible $window 'CloseLocalAgentChat').Current.BoundingRectangle
    if ($view.IsEmpty -or $pane.IsEmpty -or $close.IsEmpty -or $view.Right -gt $pane.Left + 2 -or
        -not $pane.Contains($close)) {
        throw 'The chat pane and its Close button must be beside the independent document viewport.'
    }
    return [PSCustomObject]@{ viewport = $view.ToString(); pane = $pane.ToString(); close = $close.ToString(); viewportWidth = $view.Width }
}

function Read-Transcript($window) {
    return (Find-Visible $window 'LocalAgentChatTranscript').GetCurrentPattern(
        [System.Windows.Automation.ValuePattern]::Pattern).Current.Value
}

function Click-DocumentWithChatOpen($window) {
    $view = (Find-Visible $window 'DocumentViewport').Current.BoundingRectangle
    $canvas = Find-Visible $window 'DocumentCanvas'
    $paragraphs = Find-RhwpClass $canvas 'DocumentParagraph'
    $text = $paragraphs | Where-Object { -not $_.Current.IsOffscreen -and $_.Current.Name.Contains('Hello') } |
        Select-Object -First 1
    if (-not $text) { throw 'The known visible document paragraph is unavailable alongside chat.' }
    $bounds = [System.Windows.Rect]::Intersect($view, $text.Current.BoundingRectangle)
    if ($bounds.IsEmpty -or $bounds.Width -lt 8 -or $bounds.Height -lt 8) { throw 'The visible document text is not hittable.' }
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2),
        [int]($bounds.Top + $bounds.Height / 2), $app.Id)
    return Wait-RhwpState $app 'the document receives direct edit focus while the pane remains open' {
        param($w)
        (Find-Visible $w 'LocalAgentChat') -and (Test-RhwpFocus $app 'DirectEditorInput')
    }
}

try {
    $null = New-Item -ItemType Directory -Path $stubRoot
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>codex</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $stubRoot 'FakeAgent.csproj') -Encoding utf8
    @'
using System.Text;
using System.Text.Json;

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
string input = Console.In.ReadToEnd();
int split = input.IndexOf("\n\n", StringComparison.Ordinal);
if (split == -1 || !args.Any(arg => arg.StartsWith("mcp_servers={rhwp=", StringComparison.Ordinal)))
    return 21;
using JsonDocument prompt = JsonDocument.Parse(input[(split + 2)..]);
using JsonDocument context = JsonDocument.Parse(File.ReadAllText("context.json"));
JsonElement page = context.RootElement;
if (page.GetProperty("Scope").GetString() != "page" || page.GetProperty("CanPropose").GetBoolean() ||
    !page.GetProperty("Text").GetString()!.Contains("Hello", StringComparison.Ordinal))
    return 22;
JsonElement data = prompt.RootElement;
JsonElement history = data.GetProperty("history");
switch (data.GetProperty("instruction").GetString())
{
    case "FIRST" when history.GetArrayLength() == 0:
        Console.WriteLine("Stub first response from current page");
        return 0;
    case "SECOND" when history.GetArrayLength() == 1 && history[0].GetProperty("Instruction").GetString() == "FIRST"
        && history[0].GetProperty("Reply").GetString() == "Stub first response from current page":
        Console.WriteLine("Stub second response with first turn history");
        return 0;
    default:
        return 23;
}
'@ | Set-Content -LiteralPath (Join-Path $stubRoot 'Program.cs') -Encoding utf8
    $stubOut = Join-Path $stubRoot 'provider'
    dotnet build (Join-Path $stubRoot 'FakeAgent.csproj') -c Release -o $stubOut | Out-Host
    if (-not (Test-Path -LiteralPath (Join-Path $stubOut 'codex.exe'))) { throw 'The isolated Codex stub was not built.' }
    $env:PATH = "$stubOut;$originalPath"
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'a ready document and visible AI menu' {
        param($w)
        (Find-RhwpId $w 'LocalAgentMenu') -and @(Read-RhwpParagraphs $w).Count -gt 0
    }
    Set-RhwpForeground $app
    $unopenedWidth = (Find-Visible $window 'DocumentViewport').Current.BoundingRectangle.Width
    $window = Open-ChatPane $window
    $proof.checks.dockedPane = Read-ChatLayout $window
    if ($proof.checks.dockedPane.viewportWidth -ge $unopenedWidth - 40) {
        throw 'Opening chat did not reserve space alongside the document.'
    }
    $window = Wait-RhwpState $app 'the chat initially keeps document sharing off' {
        param($w)
        $field = Find-RhwpId $w 'LocalAgentChatScope'
        $pattern = $null
        if ($field -and $field.TryGetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern, [ref]$pattern)) {
            return @($pattern.Current.GetSelection() | ForEach-Object { $_.Current.Name }) -ccontains '공유 안 함'
        }
        return $false
    } 10
    $proof.checks.optInSharing = $true
    $scope = Find-RhwpId $window 'LocalAgentChatScope'
    $expand = $scope.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '1쪽의 텍스트')
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    $option = $null
    do {
        $option = $scope.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if ($option) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $option) { throw 'The current page scope was not exposed by the expanded selector.' }
    $option.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $expand.Collapse()
    $window = Wait-RhwpState $app 'explicit current page sharing' {
        param($w)
        $current = (Find-RhwpId $w 'LocalAgentChatScope').GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
        $current.Current.GetSelection()[0].Current.Name -ceq '1쪽의 텍스트'
    }
    foreach ($turn in @(
        @{ instruction = 'FIRST'; expected = 'Stub first response from current page' }
        @{ instruction = 'SECOND'; expected = 'Stub second response with first turn history' }
    )) {
        (Find-RhwpId $window 'LocalAgentChatInstruction').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($turn.instruction)
        $window = Wait-RhwpState $app 'the chat Send action becomes available' {
            param($w)
            (Find-RhwpId $w 'LocalAgentChatSend').Current.IsEnabled
        }
        (Find-RhwpId $window 'LocalAgentChatSend').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $window = Wait-RhwpState $app "the offline stub returns [$($turn.expected)]" {
            param($w)
            $status = (Find-RhwpId $w 'LocalAgentChatStatus').Current.Name
            if ($status) { $proof.checks.lastStatus = $status }
            $transcript = (Find-RhwpId $w 'LocalAgentChatTranscript').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            $transcript.Current.Value.Contains($turn.expected)
        }
        $proof.checks[$turn.instruction] = $true
        if ($turn.instruction -ceq 'FIRST') {
            $window = Click-DocumentWithChatOpen $window
            $proof.checks.documentFocusWithPane = $true
            $beforeClose = Read-Transcript $window
            if (-not $beforeClose.Contains($turn.expected)) { throw 'Focusing the document cleared the transcript.' }
            (Find-Visible $window 'CloseLocalAgentChat').GetCurrentPattern(
                [System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            $window = Wait-RhwpState $app 'closing chat returns its space to the document' {
                param($w)
                $view = Find-Visible $w 'DocumentViewport'
                $view -and -not (Find-Visible $w 'LocalAgentChat') -and -not (Find-Visible $w 'CloseLocalAgentChat') -and
                    [Math]::Abs($view.Current.BoundingRectangle.Width - $unopenedWidth) -le 8
            }
            $proof.checks.closedPane = $true
            $window = Open-ChatPane $window
            $null = Read-ChatLayout $window
            if ((Read-Transcript $window) -cne $beforeClose) { throw 'The first conversation turn was lost on reopen.' }
            $proof.checks.reopenedWithTranscript = $true
        }
    }
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    $env:PATH = $originalPath
    if ($app) { try { $null = Stop-RhwpProbe $app } catch {} }
    if (Test-Path -LiteralPath $stubRoot) { Remove-Item -LiteralPath $stubRoot -Recurse -Force }
    Write-RhwpEvidence $Evidence $proof
}
