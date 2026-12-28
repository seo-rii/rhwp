using System.Text.Json;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    internal static async Task CheckLayoutReviewPolicyAsync()
    {
        var position = new TextPosition(0, 0, 0, []);
        var context = new LocalAgentContext("page", "first paragraph", false, true, 1)
        {
            Source = new(1, 1), FontGeneration = 1, DocumentPageCount = 1,
            Targets = [new("first", "paragraph", 0, 15, new(position, position with { ScalarOffset = 15 }))],
        };
        var small = new LocalAgentEdit(1, context, new("test", "short"));
        var large = small with { Proposal = new("test", new string('a', 800)) };
        var paragraphs = small with { Proposal = new("test", "") { Operation = new AgentBodyParagraphs(
            "end", new TextPosition(0, 0, 0, []), ["a", "b", "c", "d", "e"], null, false) } };
        Assert(!LocalAgentLayoutReview.IsLarge([small], 1) &&
            LocalAgentLayoutReview.IsLarge([large], 1) &&
            LocalAgentLayoutReview.IsLarge([small], 3) &&
            LocalAgentLayoutReview.IsLarge([paragraphs], 1),
            "large text, multi-page changes and five inserted paragraphs qualify for visual review");
        Assert(LocalAgentLayoutReview.SamplePages([5, 0, 2, 2, 3], 3).SequenceEqual(new uint[] { 0, 2, 5 }),
            "sample pages are unique, deterministic and include the ends");
        var baseline = new LocalAgentLayoutSignals(1, 0, 1, 0, 0, false);
        Assert(baseline.IncreasesFrom(baseline).Length == 0 &&
            (baseline with { TextOverlap = 1, EmptyPage = true }).IncreasesFrom(baseline).Length == 2,
            "previous layout issues are not attributed to the new edit");

        var review = new LocalAgentReview(context) { ImageOnly = true,
            ReadDocument = (_, _, _, _, _) => Task.FromResult<object>(new LocalAgentPageImage(1, 1, 1, [1])) };
        const string requests = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_context","arguments":{}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"propose_page_edit","arguments":{}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"read_page_image","arguments":{"page":1}}}
            """;
        using var input = new StringReader(requests);
        using var output = new StringWriter();
        await LocalAgentMcpServer.RunAsync(input, output, review, CancellationToken.None);
        var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToDictionary(r => r.GetProperty("id").GetInt32());
        var tools = responses[2].GetProperty("result").GetProperty("tools");
        Assert(tools.GetArrayLength() == 1 && tools[0].GetProperty("name").GetString() == "read_page_image" &&
            responses[3].GetProperty("result").GetProperty("isError").GetBoolean() &&
            responses[4].GetProperty("result").GetProperty("isError").GetBoolean() &&
            responses[5].GetProperty("result").GetProperty("content")[1].GetProperty("type").GetString() == "image" &&
            review.Edits.Length == 0,
            "the image review runtime exposes and accepts only the declared image tool");
        Console.WriteLine("WinUI AI layout review: edit thresholds, page bounds, warning deltas, and image-only MCP passed.");
    }

    internal static async Task CheckNativeLayoutReviewAsync()
    {
        var token = CancellationToken.None;
        var worker = new NativeWorkerDispatcher();
        try
        {
            var page = await worker.NewAsync(token);
            var start = new TextPosition(0, 0, 0, []);
            var changed = await worker.WriteAgentTextAsync(page, new(start, start), "native layout inspection", token);
            var changedPage = await worker.GetPageAsync(page with { Target = changed.Target }, 0, token);
            var before = await worker.GetDocumentInfoAsync(changedPage.Target, token);
            var layout = await LocalAgentLayoutReview.InspectAsync(worker, changedPage, [0, 1], token);
            var after = await worker.GetDocumentInfoAsync(changedPage.Target, token);
            Assert(layout.Count == 1 && layout[0] == LocalAgentLayoutSignals.Clear &&
                before.Target == after.Target && before.CanUndo == after.CanUndo && before.IsDirty == after.IsDirty &&
                JsonSerializer.Serialize(before.Selection) == JsonSerializer.Serialize(after.Selection),
                "native layout inspection ignores absent pages and preserves revision, dirty, selection and undo");
            await AssertNativeRejectsLayoutAsync(worker, page.Target, 0, token);
            await AssertNativeRejectsLayoutAsync(worker, changedPage.Target, 1, token);
            Console.WriteLine("WinUI native AI layout inspection: live page, stale revision and missing page passed.");
        }
        finally { await worker.CloseAsync(); }
    }

    private static async Task AssertNativeRejectsLayoutAsync(NativeWorkerDispatcher worker, DocumentTarget target,
        uint page, CancellationToken token)
    {
        try { await worker.AgentInspectAsync(target, new { kind = "layout", page }, token); }
        catch (NativeRequestException) { return; }
        throw new InvalidOperationException("A stale or absent layout page was accepted.");
    }

}
