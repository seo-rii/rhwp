using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    private const string CellText = "빈칸 🌱 채움";

    private static void CheckPageEditGeometry()
    {
        var page = new PageInfo(new(42, 7), 1, 2, 4, 540, 720);
        var at = new TextPosition(0, 97, 0, []);
        var caret = new PageCaret(page.Page, 40, 60, 12, null, false);

        DocumentAutomationParagraph Read(uint? pageScope, string? status, PageCaret? start, PageCaret? end, bool editable = true)
        {
            var response = JsonSerializer.SerializeToElement(new
            {
                kind = "accessibility", target = page.Target,
                snapshot = new { revision = page.Target.Revision, page.FontGeneration, scope = "bodyAndTableCellText",
                    page = pageScope, complete = true, truncated = false, nodes = new[] {
                        new { key = "p", role = "bodyParagraph", start = at, end = at, text = "", textComplete = true, editable,
                            geometry = new { status, startCaret = start, endCaret = end } } } },
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return NativeWorkerDispatcher.ReadAutomationDocument(response, page, pageScope, editRanges: true).Paragraphs.Single();
        }

        Assert(Read(null, "complete", caret, caret, editable: false).Range is null, "protected cells remain read-only");
        Assert(Read(null, "complete", caret, caret).Range is not null, "complete empty scalar endpoints are writable");
        foreach (var status in new string?[] { null, "unsupported", "unavailable", "limited" })
            Assert(Read(null, status, caret, caret).Range is null, "limited or unsupported geometry is read-only");
        Assert(Read(null, "complete", null, caret).Range is null && Read(null, "complete", caret, null).Range is null &&
            Read(null, "complete", caret, caret with { Page = 3 }).Range is null, "both endpoints must belong to this page");
        var visible = Read(page.Page, null, null, null);
        Assert(visible.Address?.Paragraph == 97 && visible.Range is null &&
            Read(page.Page, "complete", caret, caret).Range is null,
            "page-scoped reads keep the structural address used to find logical records on later pages");
    }

    private static async Task CheckTrailingEmptyTableAsync()
    {
        var page = new PageInfo(new(42, 7), 1, 2, 4, 540, 720);
        var text = new TextPosition(3, 97, 0, []);
        var address = new TextPosition(3, 98, 0, [new(0, 0, 0)]);
        var visible = new DocumentAutomationSnapshot(
            [new("text", "본문", true, [], []) { Address = text }], false);
        var cell = new DocumentAutomationParagraph("empty", "", true, [new("table", "cell", 0, 0)], [])
        {
            Address = address, Range = new(address, address), StartPage = page.Page, EndPage = page.Page,
        };
        var trailing = new DocumentAutomationSnapshot(
        [
            cell with { Key = "owner", CellPath = [], Address = address with { CellPath = [] } },
            cell with { Key = "different-page", StartPage = page.Page + 1, EndPage = page.Page + 1 },
            cell with { Key = "crossing", EndPage = page.Page + 1 },
            cell with { Key = "incomplete", Range = null },
            cell,
        ], false);
        var reads = new List<NativeWorkerDispatcher.AgentParagraphRange>();
        var result = await NativeWorkerDispatcher.ReadAgentPageRangesAsync(page, visible, range =>
        {
            reads.Add(range ?? throw new Exception("A painted page must not scan the whole document."));
            return Task.FromResult<DocumentAutomationSnapshot?>(reads.Count == 1 ? visible : trailing);
        });
        Assert(reads.Count == 2 && reads[0] == new NativeWorkerDispatcher.AgentParagraphRange(3, 97, 98) &&
            reads[1] == new NativeWorkerDispatcher.AgentParagraphRange(3, 98, 99),
            "the only extra read is the owner immediately after the final painted paragraph");
        LocalAgentContext context = LocalAgentContext.FromPage(page, result);
        Assert(result.Paragraphs.Count == 2 && context.Targets!.Single(t => t.Id == "empty").Range == cell.Range &&
            context.Accepts(new(context.ComputeHash(), CellText, "empty")),
            "only the complete empty cell on this page becomes an edit target");

        var last = await NativeWorkerDispatcher.ReadAgentPageRangesAsync(page, visible, range =>
            range?.StartParagraph == 97 ? Task.FromResult<DocumentAutomationSnapshot?>(visible) :
                throw new NativeRequestException("invalidArgument", "accessibility paragraph range is invalid"));
        Assert(last.Paragraphs.Single().Key == "text" && !last.Truncated,
            "a final section paragraph needs no following owner");
        try
        {
            await NativeWorkerDispatcher.ReadAgentPageRangesAsync(page, visible, range =>
                range?.StartParagraph == 97 ? Task.FromResult<DocumentAutomationSnapshot?>(visible) :
                    throw new NativeRequestException("invalidArgument", "document changed"));
            throw new Exception("An unrelated request failure was swallowed.");
        }
        catch (NativeRequestException error) when (error.Code == "invalidArgument") { }
    }

    private static async Task CheckPageProvidersAsync()
    {
        CheckPageEditGeometry();
        await CheckTrailingEmptyTableAsync();
        var cell = new TextPosition(0, 2, 0, [new(0, 3, 0)]);
        var snapshot = new DocumentAutomationSnapshot(
        [
            new("cell", "", true, [new("table", "cell", 1, 2)], []) { Range = new(cell, cell) },
            new("clipped", "일부", false, [], []),
            new("neighbor", "", true, [new("table", "cell-next", 1, 3)], [])
            { Range = new(cell with { CellPath = [new(0, 4, 0)] }, cell with { CellPath = [new(0, 4, 0)] }) },
        ], Truncated: true);
        var page = new PageInfo(new(42, 7), 1, 0, 1, 540, 720);
        LocalAgentContext context = LocalAgentContext.FromPage(page, snapshot);
        Assert(context.IsValid && context.CanPropose && context.Truncated,
            "a complete empty cell is editable alongside a truncated read-only paragraph");
        Assert(context.ComputeHash() != LocalAgentContext.FromPage(page with { Target = new(43, 7) }, snapshot).ComputeHash(),
            "same page text in a different document has a different digest");

        string app = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable.");
        foreach (var provider in Enum.GetValues<LocalAgentProvider>())
        {
            string session = Guid.NewGuid().ToString("N");
            string workspace = Directory.CreateDirectory(Path.Combine(LocalAgentMcpServer.WorkspaceRoot(), session)).FullName;
            try
            {
                string[] flags = LocalAgentCli.ChatProviderArguments(provider, app, session, context);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var start = Stub(workspace, ["mcp-provider", provider.ToString(), .. flags]);
                var review = new LocalAgentReview(context);
                var firstText = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var twoProposals = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                review.EditChanged += e => { if (e.Id == 2) twoProposals.TrySetResult(); };
                Task<LocalAgentReply> exchange = LocalAgentCli.ExchangeChatAsync(provider, start, "빈 칸을 채워 주세요.", review,
                    text => { if (text == "첫") firstText.TrySetResult(); }, timeout.Token);
                try
                {
                    await Task.WhenAll(firstText.Task, twoProposals.Task).WaitAsync(timeout.Token);
                    Assert(!exchange.IsCompleted && review.Edits is [{ Status: LocalAgentEditStatus.Pending }, { Status: LocalAgentEditStatus.Pending }],
                        "both editable cells and a genuine partial assistant reply are available while the CLI is active");
                    var first = review.Edits[0];
                    var second = review.Edits[1];
                    Assert(first.ToolCall is { Name: "propose_page_edit" } firstCall && second.ToolCall is { Name: "propose_page_edit" } secondCall &&
                        firstCall.Id < secondCall.Id, "both live proposals retain their distinct MCP invocations across the named pipe");
                    Assert(first.Proposal is { TargetId: "cell", Replacement: CellText } && second.Proposal.TargetId == "neighbor",
                        "distinct table targets cross the real stdio and named-pipe bridge");
                    review.Finish(second, LocalAgentEditStatus.Rejected);
                    Assert(review.Begin(first), "approving first selects just that edit");
                    review.Finish(first, LocalAgentEditStatus.Applied);
                    LocalAgentReply reply = await exchange;
                    Assert(reply.Text == "첫\n\n둘째 칸을 확인합니다.\n\n첫 답변", "distinct interstitial messages and the corrected final message are reconciled without duplication");
                }
                finally
                {
                    timeout.Cancel();
                    try { await exchange; } catch (OperationCanceledException) { }
                }
            }
            finally { await LocalAgentCli.DeleteWorkspaceAsync(workspace); }
        }
        string cancelSession = Guid.NewGuid().ToString("N");
        string cancelPath = Directory.CreateDirectory(Path.Combine(LocalAgentMcpServer.WorkspaceRoot(), cancelSession)).FullName;
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var review = new LocalAgentReview(context);
            var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            review.EditChanged += e => { if (e.Id == 2) queued.TrySetResult(); };
            string[] flags = LocalAgentCli.ChatProviderArguments(LocalAgentProvider.Codex, app, cancelSession, context);
            var exchange = LocalAgentCli.ExchangeChatAsync(LocalAgentProvider.Codex, Stub(cancelPath,
                ["mcp-provider", "Codex", .. flags]), "중지", review, _ => { }, cancel.Token);
            await queued.Task.WaitAsync(cancel.Token);
            int[] pids = (await File.ReadAllLinesAsync(Path.Combine(cancelPath, "provider-pids.txt"), cancel.Token)).Select(int.Parse).ToArray();
            await cancel.CancelAsync();
            review.Invalidate();
            try { await exchange; throw new InvalidOperationException("A canceled streamed turn was accepted."); }
            catch (OperationCanceledException) { }
            Assert(review.Edits.All(e => e.Status == LocalAgentEditStatus.Stale), "cancel invalidates every pending edit");
            foreach (int pid in pids)
            {
                try
                {
                    using var old = Process.GetProcessById(pid);
                    // Unix child processes can remain visible to GetProcessById while a container init reaps them.
                    if (!old.HasExited && OperatingSystem.IsLinux() &&
                        File.ReadAllText($"/proc/{pid}/stat").Split(") ")[1].StartsWith('Z')) continue;
                    await old.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert(old.HasExited, "cancel stops both the provider and the document bridge");
                }
                catch (ArgumentException) { }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        finally { await LocalAgentCli.DeleteWorkspaceAsync(cancelPath); }
        Console.WriteLine("Streamed Codex and Claude replies, two independent native MCP proposals, wait/review/resume and process-tree cancellation passed.");
    }

    internal static async Task RunPageProviderAsync(LocalAgentProvider provider, string[] flags, string? editorExe = null)
    {
        string command;
        string[] args;
        string[] allowed;
        const string thread = "stream-thread";
        string prompt;
        string? timelineGate = Environment.GetEnvironmentVariable("RHWP_GUI_AGENT_TIMELINE_GATE");
        async Task WaitForTimelineProbe(string stage)
        {
            if (editorExe is null || timelineGate is null || provider != LocalAgentProvider.Codex) return;
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (!File.Exists(Path.Combine(timelineGate, stage))) await Task.Delay(25, timer.Token);
        }
        if (provider == LocalAgentProvider.Codex)
        {
            string config = flags.Single(flag => flag.StartsWith("mcp_servers={rhwp=", StringComparison.Ordinal));
            args = ReadList("args");
            allowed = ReadList("enabled_tools");
            command = JsonSerializer.Deserialize<string>(Regex.Match(config, """command=("(?:\\.|[^"\\])*")""").Groups[1].Value)!;
            string[] ReadList(string key) =>
                JsonSerializer.Deserialize<string[]>(Regex.Match(config, key + """=(\[[^\]]*\])""").Groups[1].Value)!;
        }
        else
        {
            using var json = JsonDocument.Parse(flags[Array.IndexOf(flags, "--mcp-config") + 1]);
            JsonElement server = json.RootElement.GetProperty("mcpServers").GetProperty("rhwp");
            command = server.GetProperty("command").GetString()!;
            args = server.GetProperty("args").Deserialize<string[]>()!;
            allowed = flags[Array.IndexOf(flags, "--allowedTools") + 1].Split(',')
                .Select(t => t.Replace("mcp__rhwp__", "", StringComparison.Ordinal)).ToArray();
        }
        if (provider == LocalAgentProvider.Codex)
        {
            JsonElement init = await Input("initialize");
            await Emit(new { id = init.GetProperty("id").GetInt32(), result = new { } });
            await Input("initialized");
            await Input("thread/start");
            await Emit(new { id = 2, result = new { thread = new { id = thread } } });
            await Input("mcpServerStatus/list");
            await Emit(new { id = 3, result = new { data = new[] { new { name = "rhwp", tools = allowed.ToDictionary(n => n, _ => new { }) } } } });
            var turn = await Input("turn/start");
            prompt = turn.GetProperty("params").GetProperty("input")[0].GetProperty("text").GetString()!;
            await Emit(new { id = 4, result = new { turn = new { id = "t" } } });
            await WaitForTimelineProbe("model-ready");
            await Emit(new { method = "item/agentMessage/delta", @params = new { threadId = thread, itemId = "msg", delta = "첫" } });
        }
        else
        {
            prompt = await Console.In.ReadToEndAsync();
            await Emit(new { type = "stream_event", @event = new { type = "message_start", message = new { id = "msg" } } });
            await Emit(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "text_delta", text = "첫" } } });
        }
        bool readImages = prompt.TrimEnd() == PageImageInstruction;
        string[] requiredTools = readImages ? ["read_context", "read_page_image"] : ["read_context", "propose_page_edit", "review_edits"];
        Assert(command == (editorExe ?? Environment.ProcessPath) && args is [LocalAgentMcpServer.Command, _] &&
            args[1] == Path.GetFileName(Environment.CurrentDirectory) &&
            requiredTools.All(n => allowed.Contains(n)) &&
            allowed.Distinct().Count() == allowed.Length, "actual provider command and scoped allowlist");
        string[] launch = Path.GetFileNameWithoutExtension(command) == "dotnet" ? [typeof(LocalAgentSmoke).Assembly.Location] : [];
        using var child = Process.Start(LocalAgentCli.CreateStartInfo(command, Environment.CurrentDirectory, [.. launch, .. args]))
            ?? throw new InvalidOperationException("Could not start MCP child.");
        if (editorExe is null)
            await File.WriteAllLinesAsync("provider-pids.txt", [Environment.ProcessId.ToString(), child.Id.ToString()]);
        using var timeout = new CancellationTokenSource(editorExe is null && !readImages ? Timeout : TimeSpan.FromSeconds(90));
        int id = 0;
        await Send("initialize", new { protocolVersion = "2025-11-25" });
        JsonElement tools = await Send("tools/list", new { });
        Assert(tools.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).SequenceEqual(allowed),
            "server discovery matches the CLI allowlist");
        JsonElement read = await Call("read_context", new { });
        using var doc = JsonDocument.Parse(read.GetProperty("content")[0].GetProperty("text").GetString()!);
        string sha = doc.RootElement.GetProperty("sha256").GetString()!;
        using var turnInput = editorExe is null ? null : JsonDocument.Parse(prompt[(prompt.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]);
        string? instruction = readImages ? PageImageInstruction : turnInput?.RootElement.GetProperty("instruction").GetString();
        bool tableTurn = instruction is null or "REVIEW" or "AUTO" or "AUTO_NEXT";
        const string nextCell = "둘째 칸을 확인합니다.";
        string finalItem = tableTurn ? "result" : "msg";
        string finalText = instruction switch
        {
            "WRITE_BODY" => await WriteBlankDocument(),
            "CANCEL_PICTURE" => await CancelPicture(),
            PageImageInstruction => await ReadProviderPageImagesAsync(provider, Call, Emit, thread),
            _ => await ReviewTableCells(),
        };
        child.StandardInput.Close();
        await child.WaitForExitAsync(timeout.Token);
        Assert(child.ExitCode == 0, "MCP child closed cleanly");
        if (provider == LocalAgentProvider.Codex)
        {
            await Emit(new { method = "item/agentMessage/delta", @params = new { threadId = thread, itemId = finalItem, delta = " 답변" } });
            await Emit(new { method = "item/completed", @params = new { threadId = thread, item = new { type = "agentMessage", id = finalItem, text = finalText } } });
            await Emit(new { method = "turn/completed", @params = new { threadId = thread, turn = new { status = "completed" } } });
        }
        else
        {
            if (tableTurn) await Emit(new { type = "stream_event", @event = new { type = "message_start", message = new { id = finalItem } } });
            await Emit(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "text_delta", text = " 답변" } } });
            await Emit(new { type = "assistant", message = new { id = finalItem, content = new[] { new { type = "text", text = finalText } } } });
            await Emit(new { type = "result", subtype = "success", result = finalText, is_error = false });
        }

        async Task<string> CancelPicture()
        {
            var picture = await Call("insert_picture", new { expectedSha256 = sha, position = "end", widthMm = 25.4 });
            Assert(!picture.GetProperty("isError").GetBoolean(), "picture proposal without purpose awaits user review");
            var pictureDecision = await Call("review_edits", new { wait = true });
            using var statuses = JsonDocument.Parse(pictureDecision.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert(statuses.RootElement.GetArrayLength() == 1 && statuses.RootElement[0].GetProperty("status").GetString() == "rejected",
                "canceling the approved native file picker rejects the pending picture");
            var readBack = await Call("get_document_info", new { });
            Assert(!readBack.GetProperty("isError").GetBoolean(), "the original native document revision is still readable after cancellation");
            var fresh = await Call("read_context",new { });
            using var digest = JsonDocument.Parse(fresh.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert(digest.RootElement.GetProperty("sha256").GetString() == sha, "the exact document context survives chooser cancellation");
            return "그림 선택 취소와 문서 원본 확인";
        }

        async Task<string> WriteBlankDocument()
        {
            Assert(doc.RootElement.GetProperty("text").GetString() == "" && allowed.Contains("insert_paragraphs"),
                "new tab exposes writing on a blank document");
            string[] lines = ["새 글의 첫 문단", "두 번째 문단 🌱"];
            var proposed = await Call("insert_paragraphs", new { expectedSha256 = sha, position = "end", paragraphs = lines });
            Assert(!proposed.GetProperty("isError").GetBoolean(), "GUI submits a structural writing proposal");
            var decision = await Call("review_edits", new { wait = true });
            using var items = JsonDocument.Parse(decision.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert(items.RootElement.GetArrayLength() == 1 && items.RootElement[0].GetProperty("status").GetString() == "applied",
                "the GUI approved the writing in this tab");
            Assert(!(await Call("read_context", new { })).GetProperty("isError").GetBoolean(), "refresh approved revision");
            var readback = await Call("read_paragraphs", new { section = 0, from = 0, count = 5 });
            using var data = JsonDocument.Parse(readback.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert(data.RootElement.GetProperty("paragraphs").EnumerateArray().Select(p => p.GetProperty("text").GetString()).SequenceEqual(lines),
                "MCP reads both real Korean paragraphs from the open editor");
            return "빈 문서에 두 문단 작성 확인";
        }

        async Task<string> ReviewTableCells()
        {
            var editable = doc.RootElement.GetProperty("targets").EnumerateArray().Where(t =>
                t.GetProperty("editable").GetBoolean() && t.GetProperty("location").GetString()!.Contains("번 표", StringComparison.Ordinal))
                .OrderBy(t => t.GetProperty("text").GetString()!.Length).Take(2).ToArray();
            Assert(editable.Length == 2, "there are two distinct editable table cell paragraphs");
            string target = editable[0].GetProperty("id").GetString()!;
            string neighbor = editable[1].GetProperty("id").GetString()!;
            bool automatic = false;
            bool nextTurn = false;
            string firstValue = CellText;
            string secondValue = "이웃 칸 텍스트";
            if (editorExe is not null)
            {
                nextTurn = instruction == "AUTO_NEXT";
                automatic = nextTurn || instruction == "AUTO";
                if (nextTurn)
                {
                    var history = turnInput!.RootElement.GetProperty("history");
                    Assert(history.GetArrayLength() == 1 && history[0].GetProperty("Decisions")
                        .EnumerateArray().All(d => d.GetProperty("Status").GetString() == "applied"),
                        "the next model turn remembers the actual decisions for the previous batch");
                }
                Assert(automatic || instruction == "REVIEW", "expected the interactive agent fixture instruction");
                firstValue += instruction;
                secondValue += instruction;
            }
            Assert((await Propose(target, new string('0', 64), firstValue)).GetProperty("isError").GetBoolean() &&
                (await Propose("unknown", sha, firstValue)).GetProperty("isError").GetBoolean(), "stale and unknown targets rejected");
            if (editorExe is null)
                Assert((await Propose("clipped", sha, firstValue)).GetProperty("isError").GetBoolean(), "incomplete targets rejected");
            Assert(!(await Propose(target, sha, firstValue)).GetProperty("isError").GetBoolean() &&
                (await Propose(target, sha, firstValue)).GetProperty("isError").GetBoolean(), "the first cell queues once");
            if (provider == LocalAgentProvider.Codex)
                await Emit(new { method = "item/agentMessage/delta", @params = new { threadId = thread, itemId = "progress", delta = nextCell } });
            else
            {
                await Emit(new { type = "stream_event", @event = new { type = "message_start", message = new { id = "progress" } } });
                await Emit(new { type = "stream_event", @event = new { type = "content_block_delta", index = 1, delta = new { type = "text_delta", text = nextCell } } });
            }
            await WaitForTimelineProbe("second-cell");
            Assert(!(await Propose(neighbor, sha, secondValue)).GetProperty("isError").GetBoolean(), "the independent second cell queues");
            var check = await Call("review_edits", new { wait = true });
            using var decisions = JsonDocument.Parse(check.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert(decisions.RootElement.EnumerateArray().Select(e => e.GetProperty("status").GetString())
                .SequenceEqual(new[] { "applied", automatic ? "applied" : "rejected" }), "agent receives both actual decisions before finishing");
            var freshRead = await Call("read_context", new { });
            Assert(!freshRead.GetProperty("isError").GetBoolean(), "agent can continue calling tools after review");
            string answer = "첫 답변";
            if (editorExe is not null)
            {
                using var fresh = JsonDocument.Parse(freshRead.GetProperty("content")[0].GetProperty("text").GetString()!);
                string At(int index)
                {
                    string location = editable[index].GetProperty("location").GetString()!;
                    return fresh.RootElement.GetProperty("targets").EnumerateArray().Single(t =>
                        t.GetProperty("location").GetString() == location).GetProperty("text").GetString()!;
                }
                Assert(At(0) == firstValue && At(1) == (automatic ? secondValue : editable[1].GetProperty("text").GetString()),
                    "subsequent MCP read sees truly applied cells and preserves a rejected cell");
                answer = nextTurn ? "다음 요청 자동 승인 두 칸 확인" : automatic ? "자동 승인 두 칸 확인" : "승인 한 칸과 거부 한 칸 확인";
            }
            return answer;
        }

        static async Task Emit(object value)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value));
            await Console.Out.FlushAsync();
        }
        static async Task<JsonElement> Input(string method)
        {
            using var doc = JsonDocument.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException());
            Assert(doc.RootElement.GetProperty("method").GetString() == method, $"expected app-server {method}");
            return doc.RootElement.Clone();
        }

        Task<JsonElement> Propose(string targetId, string expectedSha256, string replacement) =>
            Call("propose_page_edit", new { expectedSha256, targetId, replacement });
        Task<JsonElement> Call(string name, object arguments) => Send("tools/call", new { name, arguments });
        async Task<JsonElement> Send(string method, object parameters)
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters }));
            await child.StandardInput.FlushAsync();
            string response = await child.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
            using var message = JsonDocument.Parse(response);
            return message.RootElement.GetProperty("result").Clone();
        }
    }

    public static async Task CheckPageWorkerAsync(string fixture)
    {
        var worker = new NativeWorkerDispatcher();
        CancellationToken token = CancellationToken.None;
        string copy = Path.Combine(Path.GetTempPath(), $"rhwp-agent-cell-{Guid.NewGuid():N}.hwpx");
        string pagedCopy = Path.Combine(Path.GetTempPath(), $"rhwp-agent-pages-{Guid.NewGuid():N}.hwpx");
        try
        {
            PageInfo page = await worker.OpenAsync(fixture, token);
            await LocalAgentObjectSmoke.CheckStudioCatalogAsync(worker, page, token);
            CheckPageEditGeometry();
            var tree = await worker.GetAgentPageAsync(page, token) ?? throw new Exception("Missing accessibility snapshot.");
            LocalAgentContext context = LocalAgentContext.FromPage(page, tree);
            CellPathEntry[] ownerPath = [new(0, 1, 1)];
            CellPathEntry[] leafPath = [.. ownerPath, new(0, 1, 0)];
            var nested = tree.Paragraphs.FirstOrDefault(p => p.Address is { Section: 0, Paragraph: 1 } a &&
                a.CellPath.SequenceEqual(leafPath) && p.Text.Length == 0);
            if (Path.GetFileName(fixture).Contains("3191107_leave_request_form", StringComparison.OrdinalIgnoreCase))
                Assert(nested is not null, "the leave-request form contains the nested empty leaf");
            if (nested is not null)
            {
                var owner = tree.Paragraphs.Single(p => p.Address is { Section: 0, Paragraph: 1 } a &&
                    a.CellPath.SequenceEqual(ownerPath));
                var host = context.Targets!.Single(t => t.Id == owner.Key);
                Assert(owner.Text.Length == 0 && host.Range is not null && nested.Range is not null,
                    "the inline table's leading text boundary and its nested cell each have complete carets");
                var hostReview = new LocalAgentReview(context);
                var (_, hostDigest) = hostReview.Read();
                var prefix = hostReview.Propose(new(hostDigest, "표 앞 🌱", host.Id));
                await using var preview = await worker.PrepareAgentBatchAsync(page, context, [prefix], token);
                var changed = await preview.Worker.GetAgentPageAsync(preview.After, token);
                Assert(changed!.Paragraphs.Single(p => SameAddress(p, owner)).Text == prefix.Proposal.Replacement &&
                    changed.Paragraphs.Single(p => SameAddress(p, nested)).Text == nested.Text,
                    "writing at the inline table's leading boundary preserves the addressed nested cell");
                var original = await worker.GetAgentPageAsync(page, token);
                Assert(original!.Paragraphs.Single(p => SameAddress(p, owner)).Text.Length == 0,
                    "previewing the host paragraph leaves the open form untouched");
                uint comparedPage = preview.AffectedPages.First();
                PageFrame originalPixels = await worker.RenderAgentPageAsync(preview.Before, comparedPage, token);
                PageFrame proposedPixels = await preview.Worker.RenderAgentPageAsync(preview.After, comparedPage, token);
                Assert(originalPixels.PixelWidth == proposedPixels.PixelWidth && originalPixels.PixelHeight == proposedPixels.PixelHeight &&
                    !originalPixels.Bgra.AsSpan().SequenceEqual(proposedPixels.Bgra), "the chat compares two different rendered pages before approval");
            }
            LocalAgentPageTarget cell = nested is null ?
                context.Targets!.First(t => t.Length == 0 && t.Range?.Anchor.CellPath.Length > 0) :
                context.Targets!.Single(t => t.Id == nested.Key);
            var proposed = new LocalAgentProposal(context.ComputeHash(), CellText, cell.Id);
            NativeDocumentInfo before = await worker.GetDocumentInfoAsync(page.Target, token);
            Assert(!before.IsDirty && context.Accepts(proposed), "creating a proposal leaves the native document clean");
            foreach (var changed in new[] { page with { Page = page.Page + 1 }, page with { FontGeneration = page.FontGeneration + 1 } })
            {
                try
                {
                    await worker.ApplyAgentPageEditAsync(changed, context, proposed, token);
                    throw new Exception("Stale page or font generation was accepted.");
                }
                catch (InvalidOperationException) { }
            }
            EditResult edited = await worker.ApplyAgentPageEditAsync(page, context, proposed, token);
            Assert(edited.Outcome.HistoryChanged, "applying an addressed cell creates an undo step");
            try
            {
                await worker.ApplyAgentPageEditAsync(page, context, proposed, token);
                throw new Exception("Stale native document revision was accepted.");
            }
            catch (InvalidOperationException) { }
            var saved = await worker.PrepareSaveAsync(edited.Target, DocumentFormat.Hwpx, token);
            await File.WriteAllBytesAsync(copy, saved.Bytes, token);
            await worker.CancelSaveAsync(saved);
            EditResult undone = await worker.UndoAsync(edited.Target, token);
            Assert((await ReadCell(page with { Target = undone.Target })).Text == "", "Undo restores the exact original empty cell");
            PageInfo reopened = await worker.OpenAsync(copy, token, discardChanges: true);
            Assert((await ReadCell(reopened)).Text == CellText, "saved HWPX reopens with text at the captured cell address");

            if (nested is not null)
            {
                // Keep the exact same nested object graph and place its host paragraph on page two.
                // This also exercises builds which can read page breaks but cannot insert them.
                File.Copy(copy, pagedCopy);
                using (var package = ZipFile.Open(pagedCopy, ZipArchiveMode.Update))
                {
                    var entry = package.GetEntry("Contents/section0.xml")!;
                    using var content = entry.Open();
                    var xml = XDocument.Load(content, LoadOptions.PreserveWhitespace);
                    var owner = xml.Root!.Elements().Where(p => p.Name.LocalName == "p")
                        .ElementAt(checked((int)cell.Range!.Anchor.Paragraph));
                    owner.SetAttributeValue("pageBreak", "1");
                    content.Position = 0;
                    content.SetLength(0);
                    xml.Save(content, SaveOptions.DisableFormatting);
                }
                var split = await worker.OpenAsync(pagedCopy, token);
                Assert(split.PageCount >= 2, "the same form is now on a later physical page");
                await CheckPageImagesAsync(worker, split, token);
                var later = await worker.GetPageAsync(split, 1, token);
                var laterTree = await worker.GetAgentPageAsync(later, token);
                var leaf = laterTree!.Paragraphs.Single(p => p.Address?.CellPath.SequenceEqual(leafPath) == true);
                var laterContext = LocalAgentContext.FromPage(later, laterTree);
                Assert(leaf.Text == CellText && leaf.Range is not null &&
                    laterTree.Paragraphs.Where(p => p.Address?.CellPath.SequenceEqual(ownerPath) == true).All(p => p.Text.Length == 0),
                    "writing the later-page leaf keeps its parent paragraph and its nested table distinct");
                var second = await worker.ApplyAgentPageEditAsync(later, laterContext,
                    new(laterContext.ComputeHash(), "둘째 쪽 🌱", leaf.Key), token);
                var restored = await worker.UndoAsync(second.Target, token);
                var recovered = await worker.GetAgentPageAsync(later with { Target = restored.Target }, token);
                Assert(recovered!.Paragraphs.Single(p => p.Address?.CellPath.SequenceEqual(leafPath) == true).Text == CellText,
                    "Undo restores the same leaf on page two");
                await worker.OpenAsync(copy, token, discardChanges: true);
                Console.WriteLine("Inline table host and nested leaf remained independent; Hangul, emoji and Undo reached the leaf on both pages.");
            }

            PageInfo blank = await worker.NewAsync(token);
            var bodyContext = LocalAgentContext.FromPage(blank, await worker.GetAgentPageAsync(blank, token));
            var body = bodyContext.Targets!.Single(t => t.Range?.Anchor.CellPath.Length == 0);
            var blankReview = new LocalAgentReview(bodyContext);
            var (_, blankDigest) = blankReview.Read();
            var insert = blankReview.Propose(new(blankDigest, "본문 수정", body.Id));
            var insertion = await worker.ReadAgentPreviewAsync(blank, blankReview, insert, token);
            Assert(insertion.Marks is [{ Page: 0, Bounds: { Width: > 0, Height: > 0 } }] && insertion.Cell is null,
                "empty body proposal uses the real insertion caret");
            EditResult text = await worker.ApplyAgentPageEditAsync(blank, bodyContext,
                new(bodyContext.ComputeHash(), "본문 수정", body.Id), token);
            var changedPage = blank with { Target = text.Target };
            var reread = LocalAgentContext.FromPage(changedPage, await worker.GetAgentPageAsync(changedPage, token));
            var range = reread.Targets!.Single(t => t.Range?.Anchor.CellPath.Length == 0).Range!;
            var selected = LocalAgentContext.FromSelection("본문 수정") with
                { Source = text.Target, FontGeneration = blank.FontGeneration, SelectedRange = range };
            var review = new LocalAgentReview(selected);
            var (_, digest) = review.Read();
            var replacement = review.Propose(new(digest, "제안"));
            var display = await worker.ReadAgentPreviewAsync(changedPage, review, replacement, token);
            Assert(display.Marks.Length > 0 && display.Marks.All(m => m.Page == 0 && m.Bounds.Width > 0),
                "a nonempty body selection uses its actual native line rectangles");
            review.Finish(replacement, LocalAgentEditStatus.Rejected);
            Assert((await worker.ReadAgentPreviewAsync(changedPage, review, replacement, token)).Marks.Length == 0,
                "a rejected selection has no preview");

            Assert((await worker.ReadImeEditContextAsync(text.Target, token)).Context.Text == "본문 수정",
                "addressed body editing also works before the user selects any text");
            await CheckIndependentCellsAsync(worker, await worker.OpenAsync(fixture, token, discardChanges: true), token);
            await CheckAgentWritingAsync(worker, fixture, token);
            Console.WriteLine("Native MCP page edits: empty table cell, body, stale revision, Undo and saved HWPX passed.");

            async Task<DocumentAutomationParagraph> ReadCell(PageInfo current)
            {
                var tree = await worker.GetAgentPageAsync(current, token);
                TextPosition anchor = cell.Range!.Anchor;
                return tree!.Paragraphs.Single(p => p.Range?.Anchor is { } a && a.Section == anchor.Section &&
                    a.Paragraph == anchor.Paragraph && a.CellPath.SequenceEqual(anchor.CellPath));
            }
            static bool SameAddress(DocumentAutomationParagraph a, DocumentAutomationParagraph b) =>
                a.Address is { } left && b.Address is { } right && LocalAgentDocumentTools.SameTextLeaf(left, right);
        }
        finally
        {
            File.Delete(copy);
            File.Delete(pagedCopy);
            await worker.CloseAsync();
        }
    }

    private static async Task CheckIndependentCellsAsync(NativeWorkerDispatcher worker, PageInfo page, CancellationToken token)
    {
        async Task<LocalAgentContext> Read(PageInfo at) =>
            LocalAgentContext.FromPage(at, await worker.GetAgentPageAsync(at, token));
        var original = await Read(page);
        var cells = original.Targets!.Where(t => t.Range?.Anchor.CellPath.Length > 0).OrderBy(t => t.Length).Take(3).ToArray();
        if (cells.Length < 2) throw new InvalidDataException("The agent table fixture needs at least two editable cells.");
        var review = new LocalAgentReview(original);
        var (_, digest) = review.Read();
        var first = review.Propose(new(digest, "첫 칸 🌱", cells[0].Id));
        var second = review.Propose(new(digest, "둘째 칸", cells[1].Id));
        var beforePreview = await worker.GetDocumentInfoAsync(page.Target, token);
        var firstPreview = await worker.ReadAgentPreviewAsync(page, review, first, token);
        var secondPreview = await worker.ReadAgentPreviewAsync(page, review, second, token);
        Assert(firstPreview.Cell is { Bounds: { Width: > 0, Height: > 0 } } &&
            secondPreview.Cell is { Bounds: { Width: > 0, Height: > 0 } } &&
            firstPreview.Cell != secondPreview.Cell && firstPreview.Marks.Length != 0 && secondPreview.Marks.Length != 0,
            "pending cell labels have different actual native page bounds, including an empty cell");
        var afterPreview = await worker.GetDocumentInfoAsync(page.Target, token);
        Assert(beforePreview.Target == afterPreview.Target && beforePreview.IsDirty == afterPreview.IsDirty &&
            beforePreview.CanUndo == afterPreview.CanUndo && beforePreview.Editing == afterPreview.Editing &&
            JsonSerializer.Serialize(beforePreview.Selection) == JsonSerializer.Serialize(afterPreview.Selection),
            "reading proposal geometry preserves document, revision, selection and undo");
        Assert((await worker.ReadAgentPreviewAsync(page with { FontGeneration = page.FontGeneration + 1 }, review, first, token)).Marks.Length == 0,
            "stale font generation never leaves a proposal highlight");
        if (cells.Length > 2)
            review.Finish(review.Propose(new(digest, "거부할 값", cells[2].Id)), LocalAgentEditStatus.Rejected);

        foreach (var pending in new[] { second, first })
        {
            Assert(review.Begin(pending), "the reviewer may approve distinct cells in either order");
            var latest = review.Context;
            Assert(LocalAgentReview.TryResolve(pending, latest, out var change), "an unrelated accepted cell can be safely rebased");
            var edit = await worker.ApplyAgentPageEditAsync(page, latest, change, token);
            page = page with { Target = edit.Target };
            review.Finish(pending, LocalAgentEditStatus.Applied, await Read(page));
        }
        Assert(Value(review.Context, cells[0]) == "첫 칸 🌱" && Value(review.Context, cells[1]) == "둘째 칸" &&
            (cells.Length < 3 || Value(review.Context, cells[2]) == original.TextAt(cells[2])), "only the individually approved native cells changed");
        Assert(!LocalAgentReview.TryResolve(first, review.Context, out _), "a changed target cannot replay its previous proposal");
        var undo = await worker.UndoAsync(page.Target, token);
        page = page with { Target = undo.Target };
        var mid = await Read(page);
        Assert(Value(mid, cells[0]) == original.TextAt(cells[0]) && Value(mid, cells[1]) == "둘째 칸", "each approval is exactly one native undo step");
        undo = await worker.UndoAsync(page.Target, token);
        var restored = await Read(page with { Target = undo.Target });
        Assert(Value(restored, cells[0]) == original.TextAt(cells[0]) && Value(restored, cells[1]) == original.TextAt(cells[1]), "both original cell contents are restored");

        static string Value(LocalAgentContext context, LocalAgentPageTarget key)
        {
            var start = key.Range!.Anchor;
            var match = context.Targets!.Single(t => t.Range?.Anchor is { } a && a.Section == start.Section &&
                a.Paragraph == start.Paragraph && a.CellPath.SequenceEqual(start.CellPath));
            return context.TextAt(match);
        }
    }
}
