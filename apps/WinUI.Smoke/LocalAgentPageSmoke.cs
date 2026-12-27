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

        DocumentAutomationParagraph Read(uint? pageScope, string? status, PageCaret? start, PageCaret? end)
        {
            var response = JsonSerializer.SerializeToElement(new
            {
                kind = "accessibility", target = page.Target,
                snapshot = new { revision = page.Target.Revision, page.FontGeneration, scope = "bodyAndTableCellText",
                    page = pageScope, complete = true, truncated = false, nodes = new[] {
                        new { key = "p", role = "bodyParagraph", start = at, end = at, text = "", textComplete = true,
                            geometry = new { status, startCaret = start, endCaret = end } } } },
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return NativeWorkerDispatcher.ReadAutomationDocument(response, page, pageScope, editRanges: true).Paragraphs.Single();
        }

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
        string pagedCopy = Path.Combine(Path.GetTempPath(), $"rhwp-agent-pages-{Guid.NewGuid():N}.hwpx");
        try
        {
            PageInfo page = await worker.OpenAsync(fixture, token);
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
                var readOnly = context.Targets!.Single(t => t.Id == owner.Key);
                Assert(owner.Text.Length == 0 && readOnly.Range is null &&
                    !context.Accepts(new(context.ComputeHash(), CellText, readOnly.Id)),
                    "the nested-table host stays readable but cannot authorize a scalar edit");
                Assert(nested.Range is not null, "the nested leaf with two complete carets remains editable");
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
                var later = await worker.GetPageAsync(split, 1, token);
                var laterTree = await worker.GetAgentPageAsync(later, token);
                var leaf = laterTree!.Paragraphs.Single(p => p.Address?.CellPath.SequenceEqual(leafPath) == true);
                var laterContext = LocalAgentContext.FromPage(later, laterTree);
                Assert(leaf.Text == CellText && leaf.Range is not null &&
                    laterTree.Paragraphs.Where(p => p.Address?.CellPath.SequenceEqual(ownerPath) == true).All(p => p.Range is null),
                    "the later page includes the editable nested leaf and keeps any visible host read-only");
                var second = await worker.ApplyAgentPageEditAsync(later, laterContext,
                    new(laterContext.ComputeHash(), "둘째 쪽 🌱", leaf.Key), token);
                var restored = await worker.UndoAsync(second.Target, token);
                var recovered = await worker.GetAgentPageAsync(later with { Target = restored.Target }, token);
                Assert(recovered!.Paragraphs.Single(p => p.Address?.CellPath.SequenceEqual(leafPath) == true).Text == CellText,
                    "Undo restores the same leaf on page two");
                await worker.OpenAsync(copy, token, discardChanges: true);
                Console.WriteLine("Nested-only host stayed read-only; Hangul, emoji and Undo reached its editable leaf on pages one and two.");
            }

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
            File.Delete(pagedCopy);
            await worker.CloseAsync();
        }
    }
}
