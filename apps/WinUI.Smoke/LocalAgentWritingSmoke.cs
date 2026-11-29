using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    private static async Task CheckAgentWritingAsync(NativeWorkerDispatcher worker, string fixture, CancellationToken token)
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
                catch (InvalidOperationException ex) when (ex is NativeRequestException { Code: "staleRevision" or "documentMismatch" }
                    || ex.Message == "문서가 바뀌었습니다.") { }
                Assert((await Capture()).Text == "가🌱!\nA\nB\n새\n둘나", "the rejected stale write does not mutate the approved document");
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
            var reopened = await Capture();
            Assert(reopened.Text == beforeSave.Text, "native MCP writing persists through HWPX save and reopen: " +
                JsonSerializer.Serialize(new { before = beforeSave.Text, beforeSave.DocumentPageCount, after = reopened.Text,
                    reopened.PageNumber, pages = page.PageCount }));
            if (global.CanSearchDocumentLeaf)
            {
                page = await worker.NewAsync(token, discardChanges: true);
                await Write("insert_paragraphs", new { position = "end", paragraphs = new[] { "첫 쪽 중복", "사이", "다음 쪽 🌱 중복" } });
                var paged = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                await File.WriteAllBytesAsync(temp, paged.Bytes, token);
                await worker.CancelSaveAsync(paged);
                using (var package = ZipFile.Open(temp, ZipArchiveMode.Update))
                using (var stream = package.GetEntry("Contents/section0.xml")!.Open())
                {
                    var xml = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
                    xml.Root!.Elements().Last(p => p.Name.LocalName == "p").SetAttributeValue("pageBreak", "1");
                    stream.Position = 0;
                    stream.SetLength(0);
                    xml.Save(stream, SaveOptions.DisableFormatting);
                }
                page = await worker.OpenAsync(temp, token, discardChanges: true);
                var visible = await Capture();
                Assert(page.PageCount >= 2 && !visible.Text.Contains("다음 쪽"), "target fixture has content outside the active page");
                var origin = visible.Targets!.First(t => t.Range?.Anchor.CellPath.Length == 0).Range!.Anchor;
                await worker.BeginEditAsync(page.Target, new(origin, origin), token);
                visible = await Capture();
                await MustRefuse(visible, "replace_text", new { find = "중복", replace = "Z", expectedSha256 = visible.ComputeHash() });
                var append = await Propose(visible, "insert_paragraphs", new { position = "after", after = "중복", occurrence = 2,
                    paragraphs = new[] { "첫 문단", "둘째 문단" }, expectedSha256 = visible.ComputeHash() });
                Assert(append.Entry.Proposal.Remote?.Page.Page == 1, "new paragraphs resolve to the requested occurrence on page two");
                await Apply(append);
                var inserted = await worker.AgentInspectAsync(page.Target, new { kind = "paragraphs", section = 0, from = 3, count = 2 }, token);
                Assert(inserted.GetProperty("paragraphs").EnumerateArray().Select(p => p.GetProperty("text").GetString())
                    .SequenceEqual(new[] { "첫 문단", "둘째 문단" }), "one approved proposal appends both consecutive paragraphs in order");
                var revertAppend = await worker.UndoAsync(page.Target, token);
                page = page with { Target = revertAppend.Target };
                visible = await Capture();
                var remote = await Propose(visible, "replace_text", new { find = "중복", replace = "바뀜", occurrence = 2, expectedSha256 = visible.ComputeHash() });
                Assert(remote.Entry.Proposal.Remote?.Page.Page == 1 && remote.Entry.Location.Contains("2쪽"), "the second occurrence has a real named off-page address");
                var mark = await worker.ReadAgentPreviewAsync(page, remote.Review, remote.Entry, token);
                Assert(mark.Marks.Length != 0 && mark.Marks.All(m => m.Page == 1), "the remote proposal preview is drawn on the native second page");
                await Apply(remote);
                var later = await worker.GetPageAsync(page, 1, token);
                var second = await worker.ReadAgentWritingContextAsync(later, null, token);
                Assert(second.Text.Contains("다음 쪽 🌱 바뀜") && (await Capture()).Text == visible.Text, "an off-page MCP change preserves the visible page");
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                Assert(Same(undo.Outcome.Selection.Focus, origin), "undo restores the original caret on page one");
                var selected = LocalAgentContext.FromSelection("첫") with { Source = page.Target, FontGeneration = page.FontGeneration,
                    SelectedRange = new(origin, origin with { ScalarOffset = 1 }), CanSearchDocumentLeaf = true };
                await MustRefuse(selected, "replace_text", new { find = "다음 쪽", replace = "X", expectedSha256 = selected.ComputeHash() });
            }
            if (global.CanInsertBodyParagraphs)
            {
                page = await worker.OpenAsync(fixture, token, discardChanges: true);
                var originalForm = await TableContents();
                Assert(originalForm.Length > 0, "the form contains real HWPX table cells");
                var noCaret = await Capture();
                Assert(noCaret.Caret is null, "a freshly opened form has no active caret");
                var append = await Propose(noCaret, "insert_text", new { text = "표 뒤 새 본문", expectedSha256 = noCaret.ComputeHash() });
                Assert(append.Entry.Location.Contains("문서 끝") && append.Entry.Proposal.Operation is AgentBodyParagraphs,
                    "untargeted typing on a form proposes a new body paragraph outside the table");
                await Apply(append);
                var boundaries = await worker.AgentInspectAsync(page.Target, new { kind = "info" }, token);
                var atEnd = boundaries.GetProperty("lastBody");
                var last = await worker.AgentInspectAsync(page.Target, new { kind = "textLeaf", position = atEnd }, token);
                Assert(last.GetProperty("text").GetString() == "표 뒤 새 본문" && (await TableContents()).SequenceEqual(originalForm),
                    "append creates actual body text and preserves every cell");
                var edge = atEnd.Deserialize<TextPosition>(JsonSerializerOptions.Web)!;
                var catalog = await worker.GetParagraphStylesAsync(page.Target, new(edge, edge), token);
                var style = catalog.Styles.FirstOrDefault(s => s.Id != catalog.CurrentStyleId && s.Name.Length != 0)
                    ?? catalog.Styles.First(s => s.Name.Length != 0);
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                await Write("insert_paragraphs", new { position = "start", paragraphs = new[] { "표 앞 첫 줄", "🌱" }, style = style.Name });
                var prepended = await worker.AgentInspectAsync(page.Target, new { kind = "paragraphs", section = 0, from = 0, count = 2 }, token);
                Assert(prepended.GetProperty("paragraphs").EnumerateArray().Select(p => p.GetProperty("text").GetString()).SequenceEqual(new[] { "표 앞 첫 줄", "🌱" }) &&
                    (await TableContents()).SequenceEqual(originalForm), "prepend creates two body paragraphs before the existing unchanged table");
                var result = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                await File.WriteAllBytesAsync(temp, result.Bytes, token);
                await worker.CancelSaveAsync(result);
                using (var package = ZipFile.OpenRead(temp))
                using (var stream = package.GetEntry("Contents/section0.xml")!.Open())
                {
                    var styleIds = XDocument.Load(stream).Root!.Elements().Where(e => e.Name.LocalName == "p")
                        .Take(2).Select(p => (int?)p.Attribute("styleIDRef"));
                    Assert(styleIds.SequenceEqual(new int?[] { style.Id, style.Id }),
                        "both saved body paragraphs carry the approved style");
                }
                page = await worker.OpenAsync(temp, token, discardChanges: true);
                var recovered = await worker.AgentInspectAsync(page.Target, new { kind = "paragraphs", section = 0, from = 0, count = 2 }, token);
                Assert(recovered.GetProperty("paragraphs")[0].GetProperty("text").GetString() == "표 앞 첫 줄" &&
                    recovered.GetProperty("paragraphs")[1].GetProperty("text").GetString() == "🌱" &&
                    (await TableContents()).SequenceEqual(originalForm), "styled body and unchanged form cells survive another HWPX open");
            }
            if (global.CanWriteCellParagraphs)
            {
                page = await worker.OpenAsync(fixture, token, discardChanges: true);
                var original = await Capture();
                var cell = original.Targets!.First(t => t.Range?.Anchor.CellPath.Length > 0 && t.Length == 0);
                await Write("insert_paragraphs", new { position = "after", targetId = cell.Id, paragraphs = new[] { "첫 줄", "또 🌱" } });
                var current = await worker.GetDocumentInfoAsync(page.Target, token);
                await worker.SetSelectionAsync(page.Target, new(cell.Range!.Anchor, current.Selection!.Focus), token);
                Assert((await worker.CopySelectionAsync(page.Target, token)).PlainText == "\n첫 줄\n또 🌱",
                    "the actual addressed cell contains two inserted paragraphs");
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                Assert((await Capture()).Text == original.Text, "one undo restores the whole form and cell paragraphs");
            }
            Console.WriteLine($"Native MCP blank typing, Unicode offsets, split/multiline paragraphs, rejection, stale protection and HWPX reopen passed (explicit paste={explicitPaste}, boundaries={global.LastBody is not null}, delete={global.CanDeleteBodyParagraph}, documentMatch={global.CanSearchDocumentLeaf}, cellParagraphs={global.CanWriteCellParagraphs}, bodyInsertion={global.CanInsertBodyParagraphs}).");
        }
        finally { File.Delete(temp); }

        async Task<string[]> TableContents()
        {
            var prepared = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
            try
            {
                using var bytes = new MemoryStream(prepared.Bytes);
                using var zip = new ZipArchive(bytes, ZipArchiveMode.Read);
                using var xml = zip.GetEntry("Contents/section0.xml")!.Open();
                return XDocument.Load(xml).Descendants().Where(e => e.Name.LocalName == "tc").Select(cell =>
                    string.Join("\n", cell.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value))).ToArray();
            }
            finally { await worker.CancelSaveAsync(prepared); }
        }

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
            var applied = await proposal.Operation!.ApplyAsync(worker, proposal.Remote?.Page ?? page, proposal.Remote?.Context ?? context,
                context.RangeFor(proposal)!, token);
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
