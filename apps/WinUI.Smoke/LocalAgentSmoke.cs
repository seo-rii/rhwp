using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    private const string Literal = "한글 🌱 \" & | % ^ $(no-shell)";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        DirectoryInfo workspace = Directory.CreateTempSubdirectory("rhwp-agent-smoke-");
        try
        {
            var scroll = new ChatScrollState();
            scroll.Observe(540, 540);
            scroll.Observe(540, 750);
            Assert(scroll.FollowsEnd, "stream growth before a layout pass keeps following");
            scroll.Observe(750, 750);
            scroll.Observe(610, 750);
            scroll.Observe(610, 950);
            scroll.Observe(800, 950);
            Assert(!scroll.FollowsEnd && scroll.LastOffset == 800, "history remains detached through streaming and partial return");
            scroll.Observe(950, 950);
            Assert(scroll.FollowsEnd, "only returning to the end restarts following");
            scroll.PauseFollowing();
            scroll.Observe(950, 1210);
            Assert(!scroll.FollowsEnd, "opening an earlier proposal holds the review location while the comparison expands");
            scroll.Observe(1210, 1210);
            Assert(scroll.FollowsEnd, "returning to the newest message resumes streaming follow after a comparison");
            CheckTranscriptOrder();
            CheckLauncherResolution(workspace.FullName);
            await CheckChatAndMcpAsync();
            await CheckPageProvidersAsync();
            string prompt = LocalAgentCli.CreatePrompt(Literal, "새 문단\n" + Literal, rewrite: true);
            ProcessStartInfo echo = Stub(workspace.FullName, "echo", "", Literal);
            string output = await LocalAgentCli.RunProcessAsync(echo, prompt, Timeout, CancellationToken.None);
            Assert(output == prompt, "UTF-8 input and literal arguments round-trip outside the caller's directory");
            using JsonDocument payload = JsonDocument.Parse(output[(output.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]);
            Assert(payload.RootElement.GetProperty("instruction").GetString() == Literal &&
                payload.RootElement.GetProperty("selectedText").GetString() == "새 문단\n" + Literal,
                "prompt and selection remain distinct JSON strings");

            foreach (string mode in new[] { "large-response", "large-stderr", "nontext" })
                await RejectAsync<InvalidDataException>(Stub(workspace.FullName, mode), "prompt", Timeout, CancellationToken.None);
            await RejectAsync<InvalidOperationException>(Stub(workspace.FullName, "failed"), "prompt", Timeout, CancellationToken.None);
            await RejectAsync<TimeoutException>(Stub(workspace.FullName, "wait"), "prompt",
                TimeSpan.FromMilliseconds(250), CancellationToken.None);

            string marker = Path.Combine(workspace.FullName, "ready");
            File.Delete(marker);
            using var request = new CancellationTokenSource();
            using var readiness = new CancellationTokenSource(Timeout);
            Task<string> canceled = LocalAgentCli.RunProcessAsync(Stub(workspace.FullName, "wait"), "prompt", Timeout, request.Token);
            while (!File.Exists(marker))
                await Task.Delay(10, readiness.Token);
            using Process child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker, readiness.Token)));
            request.Cancel();
            await RejectAsync<OperationCanceledException>(canceled);
            Assert(child.HasExited, "cancellation reaps the CLI process");
            Console.WriteLine("Local agent process contract passed.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static void CheckTranscriptOrder()
    {
        var transcript = new LocalAgentTranscript();
        var rows = new List<object>();
        void Text(string message, int block, string value, bool append)
        {
            transcript.Update(new(message, block, value, append), span =>
            {
                if (!rows.Contains(span)) rows.Add(span);
            });
        }
        void Tool(string name) { transcript.StartTool(); rows.Add(name); }
        string[] Visible() => rows.Select(row => row is LocalAgentTranscript.Span span ? span.Content.ToString() : (string)row)
            .Where(value => value.Length > 0).ToArray();

        Text("msg", 0, "첫 문장", true);
        Tool("수정안 1");
        Text("msg", 0, " 다음", true);
        Tool("수정안 2");
        Text("msg", 2, " 셋째", true);
        Text("msg", 0, "첫 문장 다음", false);
        Assert(Visible().SequenceEqual(new[] { "첫 문장", "수정안 1", " 다음", "수정안 2", " 셋째" }),
            "canonical Claude blocks and repeated Codex item IDs preserve both historical tool anchors");
        Text("msg", 0, "첫 문장 다음 🌱", false);
        Text("msg", 0, "첫 문장 다음 🌾", false);
        Text("msg", 2, "", false);
        Assert(Visible().SequenceEqual(new[] { "첫 문장", "수정안 1", " 다음", "수정안 2", " 🌾" }),
            "canonical corrections preserve earlier rows, remove empty spans and keep surrogate pairs intact");
    }

    private static async Task CheckChatAndMcpAsync()
    {
        const string selection = "문서의 한글 선택 범위 123";
        var context = LocalAgentContext.FromSelection(selection);
        var page = new LocalAgentContext("page", "다음 쪽", Truncated: false, CanPropose: false, PageNumber: 2);
        LocalAgentContext longSelection = LocalAgentContext.FromSelection(
            new string('a', LocalAgentCli.MaxSelectionLength - 1) + "🌱");
        Assert(longSelection is { Truncated: true, CanPropose: false } &&
            longSelection.Text.Length == LocalAgentCli.MaxSelectionLength - 1,
            "selection limits preserve surrogate pairs and prohibit rewriting truncated text");
        var session = new LocalAgentChatSession(LocalAgentProvider.Codex);
        await session.SendAsync("첫 질문", context, (_, prompt, attached, _) =>
        {
            Assert(ReferenceEquals(attached, context) && !prompt.Contains(selection, StringComparison.Ordinal) &&
                prompt.Contains("call the RHWP MCP read_context", StringComparison.Ordinal),
                "document text is accessible through MCP without being inserted into the prompt");
            return Task.FromResult(new LocalAgentReply("첫 대답"));
        }, CancellationToken.None);
        await session.SendAsync("둘째 질문", page, (_, prompt, attached, _) =>
        {
            using JsonDocument payload = JsonDocument.Parse(prompt[(prompt.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]);
            JsonElement first = payload.RootElement.GetProperty("history")[0];
            Assert(first.GetProperty("Instruction").GetString() == "첫 질문" &&
                first.GetProperty("Reply").GetString() == "첫 대답" &&
                payload.RootElement.GetProperty("instruction").GetString() == "둘째 질문",
                "the second message sees completed history in order");
            Assert(ReferenceEquals(attached, page) && !prompt.Contains(page.Text, StringComparison.Ordinal),
                "the next turn receives the latest page snapshot independently of history");
            return Task.FromResult(new LocalAgentReply("둘째 대답"));
        }, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await RejectAsync<OperationCanceledException>(CanceledTurnAsync());
        Assert(session.History.Count == 2, "canceled turns are not included in the transcript");

        async Task<string> CanceledTurnAsync() =>
            (await session.SendAsync("취소", context, (_, _, _, _) => throw new InvalidOperationException("Unexpected transport"),
                canceled.Token)).Text;

        string digest = context.ComputeHash();
        using var requests = new StringReader(string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_context","arguments":{}}}""",
            ProposalRequest(4, new string('0', 64)),
            ProposalRequest(5, digest),
            ProposalRequest(6, digest),
        ]));
        using var response = new StringWriter();
        var review = new LocalAgentReview(context);
        var calls = new List<(LocalAgentToolCall Tool, bool Running)>();
        review.ToolActivity += (tool, running) => calls.Add((tool, running));
        await LocalAgentMcpServer.RunAsync(requests, response, review, CancellationToken.None);
        var edit = review.Edits.Single();
        Assert(calls.Count == 8 && calls.Chunk(2).All(pair => pair[0].Running && !pair[1].Running &&
            ReferenceEquals(pair[0].Tool, pair[1].Tool)) && ReferenceEquals(edit.ToolCall, calls[4].Tool),
            "even repeated or failed MCP invocations have distinct lifetimes and the proposal belongs to its actual call");
        var otherTurn = new LocalAgentReview(context);
        otherTurn.Read();
        var laterEdit = otherTurn.Propose(edit.Proposal);
        Assert(!otherTurn.Begin(edit) && !review.Begin(laterEdit), "an identically numbered approval from another turn is never actionable");
        otherTurn.Finish(edit, LocalAgentEditStatus.Rejected);
        Assert(edit.Status == LocalAgentEditStatus.Pending && laterEdit.Status == LocalAgentEditStatus.Pending,
            "old callbacks cannot change either decision");
        var proposals = review.Edits.Select(e => e.Proposal).ToArray();
        JsonElement[] replies = response.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(ParseLine).ToArray();
        JsonElement document = ParseLine(replies[2].GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert(review.Discovered && replies.Length == 6 &&
            replies[0].GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-06-18" &&
            replies[1].GetProperty("result").GetProperty("tools").GetArrayLength() == 3 &&
            document.GetProperty("text").GetString() == selection && document.GetProperty("sha256").GetString() == digest &&
            replies[3].GetProperty("result").GetProperty("isError").GetBoolean() &&
            !replies[4].GetProperty("result").GetProperty("isError").GetBoolean() &&
            replies[5].GetProperty("result").GetProperty("isError").GetBoolean() &&
            proposals is [{ ContextSha256: var hash, Replacement: "새 문장" }] && hash == digest,
            "stdio discovery and read work, stale or duplicate proposals fail and a valid proposal is only recorded");

        const string app = @"C:\문서 도구\Rhwp.WinUI.exe";
        const string id = "12448574312c4a57a70fd6b5a46cff95";
        string[] codex = LocalAgentCli.ChatProviderArguments(LocalAgentProvider.Codex, app, id, context);
        string[] claude = LocalAgentCli.ChatProviderArguments(LocalAgentProvider.Claude, app, id, LocalAgentContext.NoDocument);
        var selectedModel = new LocalAgentModelOptions("provider/model-v1", "high");
        string[] customCodex = LocalAgentCli.ChatProviderArguments(LocalAgentProvider.Codex, app, id, context, selectedModel);
        string[] customClaude = LocalAgentCli.ChatProviderArguments(LocalAgentProvider.Claude, app, id, context, selectedModel);
        int modelIndex = Array.IndexOf(customCodex, "model=\"provider/model-v1\"");
        Assert(!codex.Any(value => value.StartsWith("model=", StringComparison.Ordinal)) &&
            !claude.Contains("--model") && !claude.Contains("--effort") &&
            modelIndex > 0 &&
            modelIndex < Array.IndexOf(customCodex, "app-server") && customCodex[modelIndex - 1] == "-c" &&
            customCodex.Contains("model_reasoning_effort=\"high\"") &&
            customClaude[Array.IndexOf(customClaude, "--model") + 1] == "provider/model-v1" &&
            customClaude[Array.IndexOf(customClaude, "--effort") + 1] == "high",
            "chat defaults inherit the CLI and explicit model/effort reach the selected provider");
        JsonElement claudeConfig = ParseLine(claude[Array.IndexOf(claude, "--mcp-config") + 1]);
        Assert(codex.Any(argument => argument.StartsWith("mcp_servers={rhwp=", StringComparison.Ordinal) &&
            argument.Contains(@"C:\\문서 도구\\Rhwp.WinUI.exe", StringComparison.Ordinal)) &&
            claudeConfig.GetProperty("mcpServers").GetProperty("rhwp").GetProperty("command").GetString() == app &&
            claude.Contains("--strict-mcp-config") && !claude.Any(argument => argument.Contains("propose_replacement", StringComparison.Ordinal)),
            "configured providers launch only the scoped stdio server, preserving paths with spaces");
        Console.WriteLine("Local agent chat and MCP contracts passed.");

        static string ProposalRequest(int id, string expectedSha256) => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id, method = "tools/call",
            @params = new { name = "propose_replacement", arguments = new { expectedSha256, replacement = "새 문장" } },
        });

        static JsonElement ParseLine(string line)
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }
    }

    private static void CheckLauncherResolution(string root)
    {
        string prefix = Directory.CreateDirectory(Path.Combine(root, "npm scripts & tools")).FullName;
        string[] entries = [".", $"\"{prefix}\""];
        File.WriteAllText(Path.Combine(prefix, "codex.cmd"), "Batch script fixture");
        Assert(LocalAgentCli.FindExecutable(LocalAgentProvider.Codex, entries, Architecture.X64) is null,
            "batch shims and relative search paths are ignored");

        string codexVendor = Directory.CreateDirectory(Path.Combine(prefix, "node_modules", "@openai",
            "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin")).FullName;
        string codex = Path.Combine(codexVendor, "codex.exe");
        File.WriteAllText(codex, "Native executable fixture");
        Assert(LocalAgentCli.FindExecutable(LocalAgentProvider.Codex, entries, Architecture.X64) == codex,
            "Codex npm resolves the packaged native executable");

        string claudeBin = Directory.CreateDirectory(Path.Combine(prefix, "node_modules", "@anthropic-ai",
            "claude-code", "bin")).FullName;
        string claude = Path.Combine(claudeBin, "claude.exe");
        File.WriteAllText(claude, "Native executable fixture");
        Assert(LocalAgentCli.FindExecutable(LocalAgentProvider.Claude, entries, Architecture.X64) == claude,
            "Claude Code npm resolves the packaged native executable");
    }

    private static ProcessStartInfo Stub(string workspace, params string[] stubArgs)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test host.");
        string[] launch = Path.GetFileNameWithoutExtension(executable) == "dotnet"
            ? [typeof(LocalAgentSmoke).Assembly.Location] : [];
        return LocalAgentCli.CreateStartInfo(executable, workspace, [.. launch, "--local-agent-stub", .. stubArgs]);
    }

    public static async Task RunStubAsync(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["mcp-provider", var streamedProvider, .. var providerFlags])
        {
            await RunPageProviderAsync(Enum.Parse<LocalAgentProvider>(streamedProvider), providerFlags);
            return;
        }
        string input = await Console.In.ReadToEndAsync();
        switch (args)
        {
            case ["echo", "", Literal]:
                Assert(Path.GetFileName(Environment.CurrentDirectory).StartsWith("rhwp-agent-smoke-", StringComparison.Ordinal),
                    "injected scratch working directory");
                await Console.Error.WriteAsync(new string('e', 90_000));
                await Console.Out.WriteLineAsync(input);
                return;
            case ["large-response"]:
                await Console.Out.WriteAsync(new string('x', LocalAgentCli.MaxResponseLength + 1));
                return;
            case ["large-stderr"]:
                await Console.Error.WriteAsync(new string('e', 150_000));
                return;
            case ["nontext"]:
                await Console.Out.WriteAsync("answer\0more");
                return;
            case ["failed"]:
                Environment.ExitCode = 7;
                return;
            case ["wait"]:
                await File.WriteAllTextAsync("ready.tmp", Environment.ProcessId.ToString());
                File.Move("ready.tmp", "ready", overwrite: true);
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan);
                return;
            default:
                throw new ArgumentException("Unexpected literal arguments.");
        }
    }

    private static Task RejectAsync<T>(ProcessStartInfo start, string prompt, TimeSpan timeout, CancellationToken cancellation)
        where T : Exception => RejectAsync<T>(LocalAgentCli.RunProcessAsync(start, prompt, timeout, cancellation));

    private static async Task RejectAsync<T>(Task<string> result) where T : Exception
    {
        try { await result; }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Assert(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
}
