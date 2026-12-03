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
        XNamespace hp = "http://www.hancom.co.kr/hwpml/2011/paragraph";
        XName paragraphName = hp + "p";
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
                var selectedParagraphs = new TextSelection(cell.Range!.Anchor, current.Selection!.Focus);
                await worker.SetSelectionAsync(page.Target, selectedParagraphs, token);
                Assert(await worker.ReadAgentSelectionTextAsync(page.Target, selectedParagraphs, token) == "\n첫 줄\n또 🌱",
                    "the agent reads only the two inserted paragraphs and their original empty host, even alongside a nested table");
                await worker.SetSelectionAsync(page.Target, new(selectedParagraphs.Focus, selectedParagraphs.Focus), token);
                try
                {
                    await worker.ReadAgentSelectionTextAsync(page.Target, selectedParagraphs, token);
                    throw new Exception("An agent read the wrong selection at an unchanged revision.");
                }
                catch (InvalidOperationException) { }
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                Assert((await Capture()).Text == original.Text, "one undo restores the whole form and cell paragraphs");
            }
            if (global.CanInsertCellParagraphs)
            {
                await CheckStyledCell(1);
                if (global.NestedCellParagraphStyles) await CheckStyledCell(2);
            }
            else if (global.CanWriteCellParagraphs)
            {
                var fallback = await Capture();
                var leaf = fallback.Targets!.First(t => t.Range?.Anchor.CellPath.Length > 1);
                await MustRefuse(fallback, "insert_paragraphs", new { position = "after", targetId = leaf.Id, style = "본문",
                    paragraphs = new[] { "업데이트 필요" }, expectedSha256 = fallback.ComputeHash() });
                if (!global.NestedCellParagraphStyles)
                {
                    await MustRefuse(fallback, "apply_style", new { targetId = leaf.Id, style = "본문", expectedSha256 = fallback.ComputeHash() });
                    if (global.CanReadParagraphStyles) await MustRefuse(fallback, "get_paragraph_styles", new { targetId = leaf.Id });
                }
                Assert((await Capture()).Text == fallback.Text, "older libraries reject unsupported named styles before approval");
            }
            if (global.CanAuthorPages)
            {
                page = await worker.NewAsync(token, discardChanges: true);
                await Write("insert_paragraphs", new { position = "end", paragraphs = new[] { "원본 양식" } });
                await Write("insert_table", new { position = "end", columns = 2, cells = new[] { "학교", "성명", "", "" } });
                var observed = await Capture();
                var source = await worker.AgentInspectAsync(page.Target, new { kind = "tableStructure", table = 1, from = 0 }, token);
                object[] blocks = [new { kind = "paragraph", text = "새 양식" }, new { kind = "cloneTable", table = 1, changes = new[] { new { row = 1, column = 1, text = "학년" } } }, new { kind = "paragraph", text = "서명" }];
                var reject = await Propose(observed, "append_page", new { expectedSha256 = observed.ComputeHash(), blocks });
                reject.Review.Finish(reject.Entry, LocalAgentEditStatus.Rejected);
                Assert((await worker.GetDocumentInfoAsync(page.Target, token)).PageCount == 1, "rejecting the appended page preserves the original");
                await MustRefuse(observed, "append_page", new { expectedSha256 = observed.ComputeHash(), blocks = new[] { new { kind = "cloneTable", table = 1, changes = new[] { new { row = 99, column = 1, text = "범위 밖" } } } } });
                await Write("append_page", new { blocks });
                var editInfo = await worker.GetDocumentInfoAsync(page.Target, token);
                var copy = await worker.AgentInspectAsync(page.Target, new { kind = "tableStructure", table = 2, from = 0 }, token);
                Assert(editInfo.PageCount == 2 && copy.GetProperty("cells")[0].GetProperty("firstParagraphText").GetString() == "학년" &&
                    JsonElement.DeepEquals(source, await worker.AgentInspectAsync(page.Target, new { kind = "tableStructure", table = 1, from = 0 }, token)), "appending a page copies editable cells and preserves the original grid");
                var markup = await SavedSection();
                Assert(markup.Root!.Elements(paragraphName).Any(p => (string?)p.Attribute("pageBreak") == "1" && TextOf(p) == "새 양식"), "HWPX stores an explicit page break at the first new paragraph");
                var saved = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                await File.WriteAllBytesAsync(temp, saved.Bytes, token);
                await worker.CancelSaveAsync(saved);
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                Assert((await worker.GetDocumentInfoAsync(page.Target, token)).PageCount == 1 && (await SavedSection()).Descendants(hp + "tbl").Count() == 1, "one undo removes the entire appended page");
                page = await worker.OpenAsync(temp, token, discardChanges: true);
                Assert(page.PageCount == 2 && JsonElement.DeepEquals(copy, await worker.AgentInspectAsync(page.Target, new { kind = "tableStructure", table = 2, from = 0 }, token)), "reopening restores the editable grid on page two");
            }
            Console.WriteLine($"Native MCP blank typing, Unicode offsets, split/multiline paragraphs, rejection, stale protection and HWPX reopen passed (explicit paste={explicitPaste}, boundaries={global.LastBody is not null}, delete={global.CanDeleteBodyParagraph}, documentMatch={global.CanSearchDocumentLeaf}, cellParagraphs={global.CanWriteCellParagraphs}, bodyInsertion={global.CanInsertBodyParagraphs}, cellInsertion={global.CanInsertCellParagraphs}, nestedStyles={global.NestedCellParagraphStyles}).");
        }
        finally { File.Delete(temp); }

        async Task CheckStyledCell(int depth)
        {
            // The original 3191107 form has only 바탕글. Give our temporary copy a distinct
            // named style so both the persisted style ID and the later change are observable.
            File.Copy(fixture, temp, overwrite: true);
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Update))
            using (var stream = archive.GetEntry("Contents/header.xml")!.Open())
            {
                var header = XDocument.Load(stream);
                var styles = header.Descendants().Single(e => e.Name.LocalName == "styles");
                if (styles.Elements().Count() == 1)
                {
                    var alternate = new XElement(styles.Elements().Single());
                    alternate.SetAttributeValue("id", 1);
                    alternate.SetAttributeValue("name", "셀 확인 스타일");
                    styles.Add(alternate);
                    styles.SetAttributeValue("itemCnt", 2);
                    stream.SetLength(0);
                    stream.Position = 0;
                    header.Save(stream);
                }
            }
            page = await worker.OpenAsync(temp, token, discardChanges: true);
            var source = await Capture();
            var cell = source.Targets!.First(t => t.Range?.Anchor.CellPath.Length == depth &&
                (depth == 1 ? t.Length > 4 && source.Targets!.Count(n => source.TextAt(n) == source.TextAt(t)) == 1 : t.Length == 0));
            TextSelection anchor = cell.Range!;
            var originalXml = await SavedSection();
            var oldCaret = source.Targets!.First(t => t.Range is not null && t.Id != cell.Id).Range!.Anchor;
            await worker.BeginEditAsync(page.Target, anchor, token);
            var catalog = await worker.GetParagraphStylesAsync(page.Target, anchor, token);
            await worker.SetSelectionAsync(page.Target, new(oldCaret, oldCaret), token);
            source = await Capture();
            var style = catalog.Styles.First(s => s.Id != catalog.CurrentStyleId && s.Name.Length > 0);
            var previousStyle = catalog.Styles.Single(s => s.Id == catalog.CurrentStyleId);
            string[] paragraphs = ["새 셀 문단", "", "새 🌱"];
            var args = new Dictionary<string, object> { ["position"] = "after", ["style"] = style.Name,
                ["paragraphs"] = paragraphs, ["targetId"] = cell.Id, ["expectedSha256"] = source.ComputeHash() };
            if (depth == 1) args["after"] = source.TextAt(cell);
            var pending = await Propose(source, "insert_paragraphs", args);
            var operation = pending.Entry.Proposal.Operation as AgentCellParagraphs;
            Assert(operation is not null && Same(operation.Anchor, anchor.Focus) && operation.Style == style.Name &&
                pending.Entry.Location.Contains("문단") && pending.Entry.After.Contains("(빈 문단)"),
                "the approval card identifies the addressed cell paragraph, named style and blank paragraph");
            var mark = await worker.ReadAgentPreviewAsync(page, pending.Review, pending.Entry, token);
            var current = await worker.GetDocumentInfoAsync(page.Target, token);
            Assert(mark.Marks.Length > 0 && current.Target == source.Source && Same(current.Selection!.Focus, oldCaret),
                "cell preview locates the target without moving the original caret or editing the document");
            await Apply(pending);
            var placed = await worker.GetDocumentInfoAsync(page.Target, token);
            var destination = anchor.Focus with { ScalarOffset = (uint)paragraphs[^1].EnumerateRunes().Count(),
                CellPath = [..anchor.Focus.CellPath[..^1], anchor.Focus.CellPath[^1] with { Paragraph = anchor.Focus.CellPath[^1].Paragraph + (uint)paragraphs.Length }] };
            Assert(Same(placed.Selection!.Anchor, destination) && Same(placed.Selection.Focus, destination),
                "the native caret finishes inside the last new paragraph of the exact cell");
            VerifySaved(await SavedSection());

            var undo = await worker.UndoAsync(page.Target, token);
            page = page with { Target = undo.Target };
            Assert(Same(undo.Outcome.Selection.Anchor, oldCaret) && Same(undo.Outcome.Selection.Focus, oldCaret) &&
                FormParagraphs(await SavedSection()).SequenceEqual(FormParagraphs(originalXml)),
                "one undo restores all paragraphs, styles and the previous caret");
            var redo = await worker.RedoAsync(page.Target, token);
            page = page with { Target = redo.Target };
            var saved = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
            await File.WriteAllBytesAsync(temp, saved.Bytes, token);
            await worker.CancelSaveAsync(saved);
            page = await worker.OpenAsync(temp, token, discardChanges: true);
            VerifySaved(await SavedSection());

            if (depth > 1 && source.CanReadParagraphStyles)
            {
                var reopened = await Capture();
                var inserted = reopened.Targets!.Single(t => t.Range is not null && reopened.TextAt(t) == paragraphs[0]);
                var beforeRead = await worker.GetDocumentInfoAsync(page.Target, token);
                var (reader, error, reply) = await Call(reopened, "get_paragraph_styles", new { targetId = inserted.Id });
                if (error is not null) throw new Exception(error);
                var styleInfo = JsonSerializer.Deserialize<NativeParagraphStyleCatalog>(
                    reply.GetProperty("content")[0].GetProperty("text").GetString()!, JsonSerializerOptions.Web)!;
                var afterRead = await worker.GetDocumentInfoAsync(page.Target, token);
                Assert(!beforeRead.Editing && !afterRead.Editing && beforeRead.Target == afterRead.Target &&
                    beforeRead.IsDirty == afterRead.IsDirty && SameSelection(beforeRead.Selection, afterRead.Selection) && reader.Edits.Length == 0 &&
                    styleInfo.CurrentStyleId == style.Id && styleInfo.Styles.Any(s => s.Name == previousStyle.Name),
                    "reading the reopened nested paragraph catalog does not start editing, move the caret or change the revision");
                await Write("apply_style", new { targetId = inserted.Id, style = previousStyle.Name });
                Assert((await ReadStyle(inserted.Range!)).CurrentStyleId == previousStyle.Id,
                    "MCP changes an existing nested cell paragraph to another document style");
                var applied = await worker.UndoAsync(page.Target, token);
                page = page with { Target = applied.Target };
                Assert((await ReadStyle(inserted.Range!)).CurrentStyleId == style.Id,
                    "one undo restores the previous named style");

                var start = inserted.Range!.Anchor with { ScalarOffset = 2 };
                var selection = new TextSelection(start, start with { ScalarOffset = 3 });
                await worker.SetSelectionAsync(page.Target, selection, token);
                string selectedText = await worker.ReadAgentSelectionTextAsync(page.Target, selection, token);
                var selected = await worker.ReadAgentSelectionFeaturesAsync(LocalAgentContext.FromSelection(selectedText) with
                    { Source = page.Target, FontGeneration = page.FontGeneration, SelectedRange = selection }, token);
                var (selectedReader, readError, _) = await Call(selected, "get_paragraph_styles", new { });
                var afterSelectionRead = await worker.GetDocumentInfoAsync(page.Target, token);
                Assert(readError is null && selectedReader.Edits.Length == 0 && afterSelectionRead.Target == selected.Source &&
                    SameSelection(selection, afterSelectionRead.Selection), "reading a selected cell preserves the exact active range");
                var selectionArgs = new { position = "after", after = selectedText, paragraphs = new[] { "선택 문단 다음" },
                    expectedSha256 = selected.ComputeHash() };
                await MustRefuse(selected, "insert_paragraphs", new { position = "start", paragraphs, expectedSha256 = selected.ComputeHash() });
                await MustRefuse(selected, "insert_paragraphs", new { position = "after", after = "다른 셀", paragraphs, expectedSha256 = selected.ComputeHash() });
                var approved = await Propose(selected, "insert_paragraphs", selectionArgs);
                Assert(approved.Entry.Location.Contains("셀 문단") && approved.Entry.Location.Contains("→") &&
                    approved.Entry.Proposal.Operation is AgentCellParagraphs, "the selected-range approval shows its nested cell path");
                var preview = await worker.ReadAgentPreviewAsync(page, approved.Review, approved.Entry, token);
                var edge = await worker.CaretAsync(page.Target, inserted.Range!.Focus, token);
                Assert(edge is not null && preview.Cell is not null &&
                    preview.Marks.Any(m => m.Page == edge.Page && m.Bounds.X == edge.X && m.Bounds.Y == edge.Y && m.Bounds.Width == 2),
                    "the partial-selection preview marks the end of the entire cell paragraph before approval");
                await Apply(approved);
                var first = (await SavedSection()).Root!.Descendants(paragraphName).Single(p => TextOf(p) == paragraphs[0]);
                Assert(first.ElementsAfterSelf(paragraphName).First() is { } added && TextOf(added) == "선택 문단 다음" &&
                    (int?)added.Attribute("styleIDRef") == style.Id, "a partial selection inserts after the entire cell paragraph and inherits its named style");
            }

            void VerifySaved(XDocument doc)
            {
                var first = doc.Root!.Descendants(paragraphName).Single(p => TextOf(p) == paragraphs[0]);
                Assert(first.Ancestors(hp + "tc").Count() == depth && TextOf(first.ElementsBeforeSelf(paragraphName).Last()) == source.TextAt(cell),
                    "the saved paragraphs follow their original anchor inside the same table depth");
                var added = new[] { first }.Concat(first.ElementsAfterSelf(paragraphName).Take(paragraphs.Length - 1)).ToArray();
                Assert(added.Select(TextOf).SequenceEqual(paragraphs) && added.All(p => (int?)p.Attribute("styleIDRef") == style.Id),
                    "all three real HWPX paragraphs, including the empty paragraph, have the chosen named style");
                foreach (var p in added) p.Remove();
                Assert(FormParagraphs(doc).SequenceEqual(FormParagraphs(originalXml)),
                    "all original form cells, nested tables, paragraph texts and styles keep their order");
            }
        }

        async Task<NativeParagraphStyleCatalog> ReadStyle(TextSelection range) =>
            (await worker.AgentInspectAsync(page.Target, new { kind = "paragraphStyles", position = range.Anchor }, token))
            .Deserialize<NativeParagraphStyleCatalog>(JsonSerializerOptions.Web)!;

        async Task<XDocument> SavedSection()
        {
            var prepared = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
            try
            {
                using var bytes = new MemoryStream(prepared.Bytes);
                using var zip = new ZipArchive(bytes, ZipArchiveMode.Read);
                using var xml = zip.GetEntry("Contents/section0.xml")!.Open();
                return XDocument.Load(xml);
            }
            finally { await worker.CancelSaveAsync(prepared); }
        }

        string TextOf(XElement p) => string.Concat(p.Elements(hp + "run").Elements(hp + "t").Select(t => t.Value));

        IEnumerable<string> FormParagraphs(XDocument doc) => doc.Root!.Descendants()
            .Where(e => e.Name == paragraphName || e.Name == hp + "tbl" || e.Name == hp + "tc")
            .Select(e => e.Name == paragraphName ? $"{e.Attribute("styleIDRef")?.Value}|{TextOf(e)}" : e.Name.LocalName);

        async Task<string[]> TableContents() => (await SavedSection()).Descendants(hp + "tc")
            .Select(cell => string.Join("\n", cell.Descendants(hp + "t").Select(e => e.Value))).ToArray();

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
            var (review, error, _) = await Call(context, name, arguments);
            if (error is not null) throw new Exception(name + ": " + error);
            Assert(review.Edits.Length == 1 && review.Edits[0].Status == LocalAgentEditStatus.Pending, "MCP returns a pending proposal before writing");
            return (review, review.Edits[0]);
        }

        async Task MustRefuse(LocalAgentContext c, string name, object args)
        {
            var (review, error, _) = await Call(c, name, args);
            Assert(error is not null && review.Edits.Length == 0, name + " rejected invalid input before entering review");
        }

        async Task<(LocalAgentReview, string?, JsonElement)> Call(LocalAgentContext c, string name, object args)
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
                ? result.GetProperty("content")[0].GetProperty("text").GetString() : null, result);
        }

        static bool SameSelection(TextSelection? a, TextSelection? b) => a is null ? b is null :
            b is not null && Same(a.Anchor, b.Anchor) && Same(a.Focus, b.Focus);

        static bool Same(TextPosition a, TextPosition b) => LocalAgentDocumentTools.SameTextLeaf(a, b) && a.ScalarOffset == b.ScalarOffset;
    }
}
