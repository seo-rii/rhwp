using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    private const string CellText = "빈칸 🌱 채움";

    private static async Task CheckPageProvidersAsync()
    {
        var cell = new TextPosition(0, 2, 0, [new(0, 3, 0)]);
        var snapshot = new DocumentAutomationSnapshot(
        [
            new("cell", "", true, [new("table", "cell", 1, 2)], []) { Range = new(cell, cell) },
            new("clipped", "일부", false, [], []),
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
                LocalAgentReply reply = await LocalAgentCli.ExchangeChatAsync(provider, start, "빈 칸을 채워 주세요.",
                    context, timeout.Token);
                Assert(reply.Proposal is { TargetId: "cell", Replacement: CellText } p && context.Accepts(p),
                    $"{provider} child/stdio transport returns its reviewed target through the production exchange");
            }
            finally { Directory.Delete(workspace, recursive: true); }
        }
        Console.WriteLine("Codex and Claude stdio subprocesses discovered, read and proposed an addressed empty cell.");
    }

    private static async Task RunPageProviderAsync(LocalAgentProvider provider, string[] flags)
    {
        string command;
        string[] args;
        string[] allowed;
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
        Assert(command == Environment.ProcessPath && args is [LocalAgentMcpServer.Command, _] &&
            args[1] == Path.GetFileName(Environment.CurrentDirectory) &&
            allowed.SequenceEqual(new[] { "read_context", "propose_page_edit" }), "actual provider command and scoped allowlist");
        string[] launch = Path.GetFileNameWithoutExtension(command) == "dotnet" ? [typeof(LocalAgentSmoke).Assembly.Location] : [];
        using var child = Process.Start(LocalAgentCli.CreateStartInfo(command, Environment.CurrentDirectory, [.. launch, .. args]))
            ?? throw new InvalidOperationException("Could not start MCP child.");
        using var timeout = new CancellationTokenSource(Timeout);
        int id = 0;
        await Send("initialize", new { protocolVersion = "2025-11-25" });
        JsonElement tools = await Send("tools/list", new { });
        Assert(tools.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).SequenceEqual(allowed),
            "server discovery matches the CLI allowlist");
        JsonElement read = await Call("read_context", new { });
        using var doc = JsonDocument.Parse(read.GetProperty("content")[0].GetProperty("text").GetString()!);
        string sha = doc.RootElement.GetProperty("sha256").GetString()!;
        string target = doc.RootElement.GetProperty("targets").EnumerateArray().Single(t =>
            t.GetProperty("text").GetString() == "" && t.GetProperty("editable").GetBoolean()).GetProperty("id").GetString()!;
        Assert((await Propose(target, new string('0', 64))).GetProperty("isError").GetBoolean() &&
            (await Propose("unknown", sha)).GetProperty("isError").GetBoolean() &&
            (await Propose("clipped", sha)).GetProperty("isError").GetBoolean(), "stale, unknown, incomplete targets rejected");
        Assert(!(await Propose(target, sha)).GetProperty("isError").GetBoolean() &&
            (await Propose(target, sha)).GetProperty("isError").GetBoolean(), "one reviewable proposal per turn");
        child.StandardInput.Close();
        await child.WaitForExitAsync(timeout.Token);
        Assert(child.ExitCode == 0, "MCP child closed cleanly");
        await Console.Out.WriteAsync("검토할 변경을 제안했습니다.");

        Task<JsonElement> Propose(string targetId, string expectedSha256) =>
            Call("propose_page_edit", new { expectedSha256, targetId, replacement = CellText });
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
        try
        {
            PageInfo page = await worker.OpenAsync(fixture, token);
            LocalAgentContext context = LocalAgentContext.FromPage(page, await worker.GetAgentPageAsync(page, token));
            LocalAgentPageTarget cell = context.Targets!.First(t => t.Length == 0 && t.Range?.Anchor.CellPath.Length > 0);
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

            PageInfo blank = await worker.NewAsync(token);
            var bodyContext = LocalAgentContext.FromPage(blank, await worker.GetAgentPageAsync(blank, token));
            var body = bodyContext.Targets!.Single(t => t.Range?.Anchor.CellPath.Length == 0);
            EditResult text = await worker.ApplyAgentPageEditAsync(blank, bodyContext,
                new(bodyContext.ComputeHash(), "본문 수정", body.Id), token);
            Assert((await worker.ReadImeEditContextAsync(text.Target, token)).Context.Text == "본문 수정",
                "addressed body editing also works before the user selects any text");
            Console.WriteLine("Native MCP page edits: empty table cell, body, stale revision, Undo and saved HWPX passed.");

            async Task<DocumentAutomationParagraph> ReadCell(PageInfo current)
            {
                var tree = await worker.GetAgentPageAsync(current, token);
                TextPosition anchor = cell.Range!.Anchor;
                return tree!.Paragraphs.Single(p => p.Range?.Anchor is { } a && a.Section == anchor.Section &&
                    a.Paragraph == anchor.Paragraph && a.CellPath.SequenceEqual(anchor.CellPath));
            }
        }
        finally
        {
            File.Delete(copy);
            await worker.CloseAsync();
        }
    }
}
