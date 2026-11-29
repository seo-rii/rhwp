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
    return Wait-RhwpState $app 'the docked chat, input, and document MCP indicator' {
        param($w)
        (Find-Visible $w 'LocalAgentChat') -and (Find-Visible $w 'CloseLocalAgentChat') -and
            (Find-Visible $w 'LocalAgentChatContext') -and (Find-Visible $w 'LocalAgentChatInstruction')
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
    $transcript = Find-RhwpId $window 'LocalAgentChatTranscript'
    if (-not $transcript) { return '' }
    $pattern = $null
    if ($transcript.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        return $pattern.Current.Value
    }
    if ($transcript.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) {
        return $pattern.DocumentRange.GetText(-1)
    }
    return ''
}

function Select-ChatProvider($window, [string] $provider) {
    $field = Find-Visible $window 'LocalAgentChatProvider'
    $selectionPattern = $field.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    if ($selectionPattern.Current.GetSelection()[0].Current.Name -ceq $provider) { return }
    $expand = $field.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $provider)
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    do {
        $option = $field.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if ($option) {
            $option.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            if ($expand.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) {
                $expand.Collapse()
            }
            return
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Could not select the agent $provider."
}

function Send-ChatTurn([string] $instruction) {
    # Reset and provider changes can briefly invalidate the pane's Automation peers.
    $null = Wait-RhwpState $app "the chat input accepts [$instruction]" {
        param($w)
        $field = Find-Visible $w 'LocalAgentChatInstruction'
        $value = $null
        if (-not $field -or -not $field.Current.IsEnabled -or
            -not $field.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value) -or
            $value.Current.IsReadOnly) { return $false }
        $value.SetValue($instruction)
        $value.Current.Value -ceq $instruction
    } 12
    $window = Wait-RhwpState $app 'the chat Send action becomes available' {
        param($w)
        (Find-Visible $w 'LocalAgentChatSend').Current.IsEnabled
    }
    (Find-Visible $window 'LocalAgentChatSend').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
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
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
string input = Console.In.ReadToEnd();
int split = input.IndexOf("\n\n", StringComparison.Ordinal);
using JsonDocument prompt = JsonDocument.Parse(input[(split + 2)..]);
JsonElement data = prompt.RootElement;
string instruction = data.GetProperty("instruction").GetString()!;
JsonElement history = data.GetProperty("history");
if (instruction == "DISCONNECTED")
{
    Console.WriteLine("Disconnected reply should never be accepted");
    return 0;
}

int claudeConfigIndex = Array.IndexOf(args, "--mcp-config");
bool claude = claudeConfigIndex >= 0;
string command;
string[] mcpArguments;
if (claude)
{
    using JsonDocument config = JsonDocument.Parse(args[claudeConfigIndex + 1]);
    JsonElement server = config.RootElement.GetProperty("mcpServers").GetProperty("rhwp");
    if (server.GetProperty("type").GetString() != "stdio" || !args.Contains("--strict-mcp-config"))
        return 20;
    command = server.GetProperty("command").GetString()!;
    mcpArguments = server.GetProperty("args").Deserialize<string[]>()!;
}
else
{
    string config = args.Single(arg => arg.StartsWith("mcp_servers={rhwp=", StringComparison.Ordinal));
    Match entry = Regex.Match(config, """command=(?<command>"(?:[^"\\]|\\.)*"),args=(?<args>\[[^\]]+\])""");
    if (!entry.Success)
        return 21;
    command = JsonSerializer.Deserialize<string>(entry.Groups["command"].Value)!;
    mcpArguments = JsonSerializer.Deserialize<string[]>(entry.Groups["args"].Value)!;
}
if (!Path.IsPathFullyQualified(command) || mcpArguments is not ["--rhwp-local-agent-mcp", _])
    return 22;

var start = new ProcessStartInfo(command)
{
    UseShellExecute = false,
    CreateNoWindow = true,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    StandardInputEncoding = Console.InputEncoding,
    StandardOutputEncoding = Console.OutputEncoding,
};
foreach (string argument in mcpArguments)
    start.ArgumentList.Add(argument);
using Process mcp = Process.Start(start)!;
Task<string> stderr = mcp.StandardError.ReadToEndAsync();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
try
{
    JsonElement initialized = await CallAsync(1, "initialize", new
    {
        protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "RhwpGuiProbe", version = "1" },
    });
    if (initialized.GetProperty("protocolVersion").GetString() != "2025-11-25")
        return 23;
    await mcp.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    JsonElement listed = (await CallAsync(2, "tools/list")).GetProperty("tools");
    string[] tools = listed.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).ToArray();
    JsonElement result = await CallAsync(3, "tools/call", new { name = "read_context", arguments = new { } });
    if (result.GetProperty("isError").GetBoolean())
        return 24;
    using JsonDocument context = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
    JsonElement view = context.RootElement;
    string? scope = view.GetProperty("scope").GetString();
    string document = view.GetProperty("text").GetString()!;
    if (!document.Contains("Hello", StringComparison.Ordinal) || input.Contains(document, StringComparison.Ordinal))
        return 25;
    mcp.StandardInput.Close();
    await mcp.WaitForExitAsync(timeout.Token);
    if (mcp.ExitCode != 0 || !string.IsNullOrWhiteSpace(await stderr))
        return 26;

    string? reply = instruction switch
    {
        "FIRST" when !claude && scope == "page" && view.GetProperty("page").GetInt32() == 1 &&
            tools is ["read_context", "propose_page_edit"] &&
            view.GetProperty("targets").EnumerateArray().Any(t => t.GetProperty("editable").GetBoolean() &&
                t.GetProperty("id").GetString() is { Length: > 0 } && t.GetProperty("text").GetString()!.Contains("Hello")) &&
            history.GetArrayLength() == 0 => "Codex MCP read the current page",
        "SECOND" when !claude && scope == "selection" && tools is ["read_context", "propose_replacement"] &&
            history.GetArrayLength() == 1 && history[0].GetProperty("Instruction").GetString() == "FIRST" &&
            history[0].GetProperty("Reply").GetString() == "Codex MCP read the current page" => "Codex MCP read the new selection",
        "CLAUDE" when claude && scope == "selection" && tools is ["read_context", "propose_replacement"] &&
            args.Contains("mcp__rhwp__read_context,mcp__rhwp__propose_replacement") && history.GetArrayLength() == 0 =>
            "Claude MCP read the new selection",
        _ => null,
    };
    if (reply is null)
        return 27;
    Console.WriteLine(reply);
    return 0;
}
finally
{
    if (!mcp.HasExited)
    {
        mcp.Kill(entireProcessTree: true);
        await mcp.WaitForExitAsync();
    }
}

async Task<JsonElement> CallAsync(int id, string method, object? parameters = null)
{
    await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
    string line = await mcp.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException(method);
    using JsonDocument response = JsonDocument.Parse(line);
    if (response.RootElement.GetProperty("id").GetInt32() != id)
        throw new InvalidDataException(method);
    return response.RootElement.GetProperty("result").Clone();
}
'@ | Set-Content -LiteralPath (Join-Path $stubRoot 'Program.cs') -Encoding utf8
    $stubOut = Join-Path $stubRoot 'provider'
    dotnet build (Join-Path $stubRoot 'FakeAgent.csproj') -c Release -o $stubOut | Out-Host
    if (-not (Test-Path -LiteralPath (Join-Path $stubOut 'codex.exe'))) { throw 'The isolated Codex stub was not built.' }
    Copy-Item -LiteralPath (Join-Path $stubOut 'codex.exe') -Destination (Join-Path $stubOut 'claude.exe')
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
    if (Find-RhwpId $window 'LocalAgentChatScope') { throw 'The retired sharing selector remains exposed.' }
    $proof.checks.automaticDocumentMcp = $true
    Select-ChatProvider $window 'Codex'
    foreach ($turn in @(
        @{ instruction = 'FIRST'; expected = 'Codex MCP read the current page' }
        @{ instruction = 'SECOND'; expected = 'Codex MCP read the new selection' }
        @{ instruction = 'CLAUDE'; expected = 'Claude MCP read the new selection' }
    )) {
        if ($turn.instruction -ceq 'CLAUDE') {
            (Find-Visible $window 'LocalAgentChatReset').GetCurrentPattern(
                [System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            $window = Wait-RhwpState $app 'the agent is available for the new conversation' {
                param($w)
                (Find-Visible $w 'LocalAgentChatProvider').Current.IsEnabled
            }
            Select-ChatProvider $window 'Claude Code'
        }
        Send-ChatTurn $turn.instruction
        $window = Wait-RhwpState $app "stdio MCP returns [$($turn.expected)]" {
            param($w)
            $status = (Find-RhwpId $w 'LocalAgentChatStatus').Current.Name
            if ($status) { $proof.checks.lastStatus = $status }
            (Read-Transcript $w).Contains($turn.expected)
        } 55
        $proof.checks[$turn.instruction] = $true
        if ($turn.instruction -ceq 'FIRST') {
            $window = Click-DocumentWithChatOpen $window
            $proof.checks.documentFocusWithPane = $true
            Send-RhwpKeys $app @(0x11, 0x41) # Ctrl+A selects text in the document.
            $window = Wait-RhwpState $app 'the current text selection becomes the next MCP scope' {
                param($w)
                (Find-Visible $w 'LocalAgentChatContext').Current.Name -like '*선택한 텍스트*'
            }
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
    $lastTranscript = Read-Transcript $window
    Send-ChatTurn 'DISCONNECTED'
    $window = Wait-RhwpState $app 'a reply without MCP discovery is rejected' {
        param($w)
        (Find-Visible $w 'LocalAgentChatStatus').Current.Name -like '*RHWP MCP 연결*'
    }
    if ((Read-Transcript $window) -cne $lastTranscript) { throw 'A disconnected reply was appended to chat.' }
    $proof.checks.disconnectedReplyRejected = $true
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
