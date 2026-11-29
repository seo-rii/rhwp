using System.Text.Json;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    private static async Task CheckAgentWritingAsync(NativeWorkerDispatcher worker, CancellationToken token)
    {
        PageInfo page = await worker.NewAsync(token, discardChanges: true);
        bool explicitPaste = await worker.SupportsAgentExplicitPasteAsync(token);
        string temp = Path.Combine(Path.GetTempPath(), $"rhwp-mcp-writing-{Guid.NewGuid():N}.hwpx");
        try
        {
            var blank = await Capture();
            var rejected = await Propose(blank, "insert_text", new { text = "거부", expectedSha256 = blank.ComputeHash() });
            rejected.Review.Finish(rejected.Entry, LocalAgentEditStatus.Rejected);
            Assert((await Capture()).Text == "" && !(await worker.GetDocumentInfoAsync(page.Target, token)).IsDirty,
                "rejecting a write keeps the real blank document pristine");
            await MustRefuse(blank, "insert_text", new { text = "old", expectedSha256 = new string('0', 64) });
            await MustRefuse(blank, "insert_text", new { text = "x", expectedSha256 = blank.ComputeHash(), other = true });

            await Write("insert_text", new { text = "가🌱나" });
            var one = await Capture();
            Assert(one.Text == "가🌱나", "the first accepted write reaches a new blank document");
            var first = one.Targets!.Single(t => t.Range is not null);
            await Write("insert_text", new { text = "!", targetId = first.Id, offset = 2 });
            Assert((await Capture()).Text == "가🌱!나", "explicit offsets count Unicode scalars, including non-BMP text");
            await Write("split_paragraph", new { });
            Assert((await Capture()).Text == "가🌱!\n나", "a split at the native caret creates a real second paragraph");
            await Write("insert_text", new { text = "새\r\n둘" });
            Assert((await Capture()).Text == "가🌱!\n새\n둘나", "a multi-paragraph insertion is normalized and inserted at the caret");

            var after = await Capture();
            var currentSelection = (await worker.GetDocumentInfoAsync(page.Target, token)).Selection!;
            var insertAfter = await Propose(after, "insert_paragraphs", new { expectedSha256 = after.ComputeHash(),
                position = "after", after = "가🌱!", paragraphs = new[] { "A", "B" } });
            var range = after.RangeFor(insertAfter.Entry.Proposal)!;
            if (explicitPaste)
            {
                await Apply(insertAfter);
                Assert((await Capture()).Text == "가🌱!\nA\nB\n새\n둘나", "two explicit paragraphs outside the user's caret are one accepted mutation");
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                Assert(Same(undo.Outcome.Selection.Anchor, currentSelection.Anchor) && Same(undo.Outcome.Selection.Focus, currentSelection.Focus) &&
                    (await Capture()).Text == after.Text, "one Undo restores both original content and original caret");
                var redo = await worker.RedoAsync(page.Target, token);
                page = page with { Target = redo.Target };
                var stale = after with { };
                try
                {
                    await insertAfter.Entry.Proposal.Operation!.ApplyAsync(worker, page with { Target = stale.Source! },
                        stale, range, token);
                    throw new Exception("stale native target accepted");
                }
                catch (NativeRequestException ex) when (ex.Code is "staleRevision" or "documentMismatch") { }
            }
            else
            {
                try { await Apply(insertAfter); throw new Exception("unsupported off-caret legacy paste accepted"); }
                catch (NotSupportedException) { }
                Assert((await Capture()).Text == after.Text && Same((await worker.GetDocumentInfoAsync(page.Target, token)).Selection!.Focus,
                    currentSelection.Focus), "an older DLL preserves the live caret and document when explicit multiline paste is unavailable");
            }

            // Whole-document boundaries are native revision-bound information. Older binaries
            // can also prove the two ends of a single complete paragraph.
            var global = await Capture();
            if (global.LastBody is not null)
            {
                await Write("insert_paragraphs", new { position = "end", paragraphs = new[] { "끝", "다음 끝" } });
                Assert((await Capture()).Text.EndsWith("끝\n다음 끝", StringComparison.Ordinal), "global append is anchored to the final body paragraph");
                await Write("insert_paragraphs", new { position = "start", paragraphs = new[] { "서문" } });
                Assert((await Capture()).Text.StartsWith("서문\n", StringComparison.Ordinal), "global prepend preserves existing body text");
                var duplicate = await Capture();
                await MustRefuse(duplicate, "replace_text", new { find = "끝", replace = "종", expectedSha256 = duplicate.ComputeHash() });
                await Write("replace_text", new { find = "끝", replace = "종", occurrence = 2 });
                Assert((await Capture()).Text.EndsWith("끝\n다음 종", StringComparison.Ordinal), "an explicit occurrence edits only the requested match");
                if (global.CanReplaceAll)
                {
                    await Write("replace_all", new { find = "종", replace = "끝" });
                    var repeated = await Capture();
                    var change = await Propose(repeated, "replace_all", new { find = "끝", replace = "마침", expectedSha256 = repeated.ComputeHash() });
                    Assert(change.Entry.Proposal.Operation is AgentReplaceAll { Search.Matches.Length: 2 } &&
                        change.Entry.Proposal.Operation.Label.Contains("2곳"), "all native matches are counted before approval");
                    await Apply(change);
                    Assert((await Capture()).Text.EndsWith("마침\n다음 마침", StringComparison.Ordinal), "whole-document replacement changes both matches");
                    var undo = await worker.UndoAsync(page.Target, token);
                    page = page with { Target = undo.Target };
                    Assert((await Capture()).Text == repeated.Text, "one undo restores all matches");
                }
                if (global.CanDeleteBodyParagraph)
                {
                    await Write("delete_paragraph", new { find = "다음 끝" });
                    Assert((await Capture()).Text.EndsWith("\n끝", StringComparison.Ordinal), "delete removes the complete final paragraph and protects its predecessor");
                }
            }
            var beforeSave = await Capture();
            var save = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
            await File.WriteAllBytesAsync(temp, save.Bytes, token);
            await worker.CancelSaveAsync(save);
            page = await worker.OpenAsync(temp, token, discardChanges: true);
            Assert((await Capture()).Text == beforeSave.Text, "native MCP writing persists through HWPX save and reopen");
            Console.WriteLine($"Native MCP blank typing, Unicode offsets, split/multiline paragraphs, rejection, stale protection and HWPX reopen passed (explicit paste={explicitPaste}, boundaries={global.LastBody is not null}, delete={global.CanDeleteBodyParagraph}).");
        }
        finally { File.Delete(temp); }

        async Task<LocalAgentContext> Capture()
        {
            var info = await worker.GetDocumentInfoAsync(page.Target, token);
            TextPosition? caret = info.Selection is { } selection && Same(selection.Anchor, selection.Focus) ? selection.Focus : null;
            return await worker.ReadAgentWritingContextAsync(page, caret, token);
        }

        async Task Write(string name, object fields)
        {
            var context = await Capture();
            var args = JsonSerializer.SerializeToElement(fields).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            args["expectedSha256"] = JsonSerializer.SerializeToElement(context.ComputeHash());
            await Apply(await Propose(context, name, args));
        }

        async Task Apply((LocalAgentReview Review, LocalAgentEdit Entry) pending)
        {
            var (review, entry) = pending;
            Assert(review.Begin(entry), "only an outstanding proposal can be approved");
            var context = review.Context;
            if (!LocalAgentReview.TryResolve(entry, context, out var proposal)) throw new Exception("proposal lost its captured target");
            var applied = await proposal.Operation!.ApplyAsync(worker, page, context, context.RangeFor(proposal)!, token);
            page = page with { Target = applied.Target };
            review.Finish(entry, LocalAgentEditStatus.Applied, await Capture());
        }

        async Task<(LocalAgentReview Review, LocalAgentEdit Entry)> Propose(LocalAgentContext context, string name, object arguments)
        {
            var (review, error) = await Call(context, name, arguments);
            if (error is not null) throw new Exception(name + ": " + error);
            Assert(review.Edits.Length == 1 && review.Edits[0].Status == LocalAgentEditStatus.Pending, "MCP returns a pending proposal before writing");
            return (review, review.Edits[0]);
        }

        async Task MustRefuse(LocalAgentContext c, string name, object args)
        {
            var (review, error) = await Call(c, name, args);
            Assert(error is not null && review.Edits.Length == 0, name + " rejected invalid input before entering review");
        }

        async Task<(LocalAgentReview, string?)> Call(LocalAgentContext c, string name, object args)
        {
            var review = new LocalAgentReview(c)
            {
                ReadDocument = (r, tool, context, arguments, cancellation) => r.IsCurrent(context) && context.Source == page.Target
                    ? tool.Read!(worker, page, context, arguments, cancellation) : throw new InvalidOperationException("stale"),
            };
            using var input = new StringReader(string.Join('\n', new[]
            {
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_context","arguments":{}}}""",
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name, arguments = args } }),
            }));
            using var output = new StringWriter();
            await LocalAgentMcpServer.RunAsync(input, output, review, token);
            var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert(replies[1].GetProperty("result").GetProperty("tools").EnumerateArray().Any(t => t.GetProperty("name").GetString() == name),
                "the native MCP advertised " + name);
            var result = replies[^1].GetProperty("result");
            return (review, result.TryGetProperty("isError", out var e) && e.GetBoolean()
                ? result.GetProperty("content")[0].GetProperty("text").GetString() : null);
        }

        static bool Same(TextPosition a, TextPosition b) => LocalAgentDocumentTools.SameTextLeaf(a, b) && a.ScalarOffset == b.ScalarOffset;
    }
}
