using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    public static async Task CheckTableToolsAsync(string? fixture = null)
    {
        var worker = new NativeWorkerDispatcher();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        try
        {
            PageInfo page = await worker.NewAsync(token);
            LocalAgentReview Review(LocalAgentContext context) => new(context) { ReadDocument = (_, tool, source, args, ct) =>
                tool.Read!(worker, page, source, args, ct) };
            async Task<LocalAgentReview> Observe() => Review(await worker.ReadAgentWritingContextAsync(page, null, token));
            static JsonElement ReadData(JsonElement reply) =>
                JsonSerializer.Deserialize<JsonElement>(reply.GetProperty("content")[0].GetProperty("text").GetString()!);
            async Task<JsonElement> Request(LocalAgentReview review, string name, object arguments)
            {
                var context = review.Context;
                var args = JsonSerializer.SerializeToElement(arguments).EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.Clone());
                args.TryAdd("expectedSha256", JsonSerializer.SerializeToElement(context.ComputeHash()));
                string Rpc(int id, string method, object parameters) =>
                    JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
                string requests = string.Join("\n", Rpc(1,"initialize",new { }), Rpc(2,"tools/list",new { }),
                    Rpc(3,"tools/call",new { name = "read_context", arguments = new { } }),
                    Rpc(4,"tools/call",new { name, arguments = args }));
                using var output = new StringWriter();
                await LocalAgentMcpServer.RunAsync(new StringReader(requests + "\n"), output, review, token);
                var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
                Assert(replies[1].GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Any(t => t.GetProperty("name").GetString() == name), "MCP advertises the table tool");
                return replies.Last().GetProperty("result");
            }
            async Task<LocalAgentEdit> Submit(LocalAgentReview review, string name, object arguments)
            {
                int count = review.Edits.Length;
                var reply = await Request(review, name, arguments);
                if (review.Edits.Length != count + 1)
                    throw new InvalidDataException("Table MCP did not queue the proposal: " + reply);
                var entry = review.Edits.Last();
                Assert(entry.Status == LocalAgentEditStatus.Pending && entry.Proposal.ContextSha256 == review.Context.ComputeHash(),
                    "observed table proposal is pending approval");
                return entry;
            }
            async Task Approve(LocalAgentReview review, LocalAgentEdit entry)
            {
                var context = review.Context;
                Assert(review.Begin(entry) && LocalAgentReview.TryResolve(entry, context, out _), "approval starts this exact table edit");
                LocalAgentReview.TryResolve(entry, context, out var proposal);
                var change = await proposal.Operation!.ApplyAsync(worker, proposal.Remote?.Page ?? page,
                    proposal.Remote?.Context ?? context, context.RangeFor(proposal)!, token);
                Assert(change.Outcome.HistoryChanged, "approved table operation produced an undo entry");
                page = page with { Target = change.Target };
                review.Finish(entry, LocalAgentEditStatus.Applied, await worker.ReadAgentWritingContextAsync(page, null, token));
            }
            async Task Apply(string name, object input)
            {
                var review = await Observe();
                await Approve(review, await Submit(review, name, input));
            }
            async Task Undo()
            {
                page = page with { Target = (await worker.UndoAsync(page.Target, token)).Target };
            }
            static bool SamePosition(TextPosition a, TextPosition b) => LocalAgentDocumentTools.SameTextLeaf(a, b) && a.ScalarOffset == b.ScalarOffset;
            static bool AtCaret(NativeDocumentInfo info, TextPosition caret) => info.Selection is { } selection &&
                SamePosition(selection.Anchor, caret) && SamePosition(selection.Focus, caret);
            async Task<byte[]> SaveHwpx()
            {
                var saved = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                try { return saved.Bytes; }
                finally { await worker.CancelSaveAsync(saved); }
            }
            async Task<XElement[]> Cells()
            {
                using var zip = new ZipArchive(new MemoryStream(await SaveHwpx()));
                using var xml = zip.GetEntry("Contents/section0.xml")!.Open();
                return XDocument.Load(xml).Descendants().Where(n => n.Name.LocalName == "tc").ToArray();
            }
            static string[] Texts(XElement[] grid) => grid.Select(cell => string.Concat(
                cell.Descendants().Where(n => n.Name.LocalName == "t").Select(n => n.Value))).ToArray();
            static int Dim(XElement cell, string attribute) => (int)cell.Elements().Single(n => n.Name.LocalName == "cellSz").Attribute(attribute)!;
            string[] original = ["기준", "날짜", "연구", "수요일"];
            var table = new { position = "end", columns = 2, cells = original };
            var firstReview = await Observe();
            var emptyPage = firstReview.Context;
            Assert(!LocalAgentDocumentTools.For(emptyPage).Any(t => t.Name == "set_cell_text"), "a complete blank document has no table targets");
            var otherPagePossible = emptyPage with { DocumentPageCount = 2, CanSearchDocumentLeaf = true };
            Assert(LocalAgentDocumentTools.For(otherPagePossible).Any(t => t.Name == "set_cell_text"),
                "a body-only page still exposes document-wide table search when further pages exist");
            var declined = await Submit(firstReview, "insert_table", table);
            firstReview.Finish(declined, LocalAgentEditStatus.Rejected);
            Assert((await Cells()).Length == 0, "rejecting the proposal leaves the document empty");

            await Apply("insert_table", table);
            Assert(Texts(await Cells()).SequenceEqual(original), "approved insertion saves all four cells");
            var tableReview = await Observe();
            JsonElement? tableContinuation = null;
            if (tableReview.Context.CanAuthorPages)
            {
                var first = ReadData(await Request(tableReview, "read_table_structure", new { table = 1, count = 2 }));
                var next = first.GetProperty("next");
                var second = ReadData(await Request(tableReview, "read_table_structure", next));
                var actual = first.GetProperty("cells").EnumerateArray().Concat(second.GetProperty("cells").EnumerateArray())
                    .Select(cell => cell.GetProperty("firstParagraphText").GetString());
                Assert(next.GetProperty("from").GetInt32() == 2 && next.GetProperty("count").GetInt32() == 2 &&
                    second.GetProperty("next").ValueKind == JsonValueKind.Null && actual.SequenceEqual(original),
                    "bounded MCP table pages preserve all physical cells and end at the last one");
                tableContinuation = next;
            }
            await Undo();
            if (tableContinuation is JsonElement staleNext)
            {
                var stale = await Request(await Observe(), "read_table_structure", staleNext);
                Assert(stale.GetProperty("isError").GetBoolean() &&
                    stale.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("captured document changed"),
                    "a table continuation cannot read another document revision");
            }
            Assert((await Cells()).Length == 0, "one undo removes the entire insertion");
            await Apply("insert_table", table);
            // Choose a non-first outer cell and then an empty inner cell. Filling the new grid
            // must change only its own cell indices, independently of the current editor caret.
            var parentReview = await Observe();
            var parentCell = parentReview.Context.Targets!.Single(t => parentReview.Context.TextAt(t) == "날짜");
            string[] childCells = ["자식 표", "", "안쪽 이웃", "마지막"];
            var childArgs = new { position = "after", after = "날짜", targetId = parentCell.Id, columns = 2, cells = childCells };
            var oldLibrary = parentReview.Context with { CanInsertTableAtCell = false };
            var insert = LocalAgentDocumentTools.For(oldLibrary).Single(t => t.Name == "insert_table");
            try
            {
                insert.Propose!(oldLibrary, JsonSerializer.SerializeToElement(childArgs));
                throw new InvalidDataException("An older library accepted insertion inside a cell.");
            }
            catch (NotSupportedException) { }
            await Approve(parentReview, await Submit(parentReview, "insert_table", childArgs));
            var nestedReview = await Observe();
            if (nestedReview.Context.CanAuthorPages)
            {
                var outer = ReadData(await Request(nestedReview, "list_tables", new { count = 1 }));
                var inner = ReadData(await Request(nestedReview, "list_tables", outer.GetProperty("next")));
                Assert(outer.GetProperty("tables")[0].GetProperty("depth").GetInt32() == 1 &&
                    inner.GetProperty("tables")[0].GetProperty("depth").GetInt32() == 2 &&
                    inner.GetProperty("next").ValueKind == JsonValueKind.Null, "table windows include nested tables in order");
            }
            var empty = nestedReview.Context.Targets!.Single(t => t.Range?.Anchor is { CellPath.Length: 2 } p &&
                p.CellPath[0].Cell == 1 && p.CellPath[1].Cell == 1 && nestedReview.Context.TextAt(t) == "");
            if (!nestedReview.Context.CanDeleteNestedTableObject)
            {
                var unchanged = await worker.GetDocumentInfoAsync(page.Target, token);
                var reply = await Request(nestedReview, "run_command", new { command = "table:delete", targetId = empty.Id });
                var current = await worker.GetDocumentInfoAsync(page.Target, token);
                Assert(reply.GetProperty("isError").GetBoolean() && nestedReview.Edits.Length == 0 && current.Target == unchanged.Target &&
                    AtCaret(current, unchanged.Selection!.Focus), "a legacy DLL rejects nested deletion without moving the existing caret or accepting a proposal");
            }
            string[] inside = ["깊은 셀🐙", "둘째", "", "넷째"];
            var nested = await Submit(nestedReview, "insert_table", new { position = "after", targetId = empty.Id, columns = 2, cells = inside });
            Assert(nested.Proposal.TargetId == empty.Id &&
                nested.Proposal.Operation!.DisplayBefore("") == LocalAgentDocumentTools.DescribeCellParagraph(empty.Range!.Anchor) + " 다음" &&
                nested.Proposal.Replacement == "깊은 셀🐙 | 둘째\n | 넷째", "nested approval identifies the actual empty paragraph and every cell value");
            var infoBefore = await worker.GetDocumentInfoAsync(page.Target, token);
            var beforeNested = await Cells();
            await Approve(nestedReview, nested);
            var infoAfter = await worker.GetDocumentInfoAsync(page.Target, token);
            Assert(infoAfter.Target.Revision == infoBefore.Target.Revision + 1 && infoAfter.Selection?.Focus is { CellPath.Length: 3 } entered &&
                entered.CellPath[0].Cell == 1 && entered.CellPath[1].Cell == 1 && entered.CellPath[2].Cell == 0,
                "one approved command enters the first cell of the new table at the observed path");
            static string OwnText(XElement cell) => string.Concat(cell.Descendants().Where(n => n.Name.LocalName == "t" &&
                n.Ancestors().First(a => a.Name.LocalName == "tc") == cell).Select(n => n.Value));
            string[] AtDepth(XElement[] cells, int depth) => cells.Where(x => x.Ancestors().Count(a => a.Name.LocalName == "tc") == depth).Select(OwnText).ToArray();
            var populated = await Cells();
            Assert(AtDepth(populated, 0).SequenceEqual(original) && AtDepth(populated, 1).SequenceEqual(childCells) &&
                AtDepth(populated, 2).SequenceEqual(inside), "every ancestor, sibling and nested cell serializes at its own depth");
            var cellReview = await Observe();
            if (cellReview.Context.CanSearchDocumentLeaf && cellReview.Context.CanInsertCellParagraphs)
            {
                const string read = "read_cell_paragraph";
                var target = cellReview.Context.Targets!.Single(t => cellReview.Context.TextAt(t) == inside[0]);
                var added = await worker.InsertAgentCellParagraphsAsync(page, target.Range!.Anchor, ["이웃🐙문단"], null, token);
                page = page with { Target = added.Target };
                var current = await Observe();
                var id = current.Context.Targets!.Single(t => current.Context.TextAt(t) == inside[0]).Id;
                var state = JsonSerializer.Serialize(await worker.GetDocumentInfoAsync(page.Target, token));
                var part = ReadData(await Request(current, read, new { targetId = id, paragraph = 1, offset = 2, count = 1 }));
                Assert(part.GetProperty("text").GetString() == "🐙" && part.GetProperty("length").GetInt32() == 5,
                    "reads the second paragraph of the exact nested cell without splitting a supplementary character");
                var next = part.GetProperty("next");
                var tail = ReadData(await Request(current, read, next));
                Assert(tail.GetProperty("text").GetString() == "문" && tail.GetProperty("offset").GetInt32() == 3,
                    "cell continuation resumes at the next Unicode scalar");
                var last = ReadData(await Request(current, read, tail.GetProperty("next")));
                Assert(last.GetProperty("text").GetString() == "단" && last.GetProperty("next").ValueKind == JsonValueKind.Null,
                    "final cell window ends pagination");
                var invalid = await Request(current, read, new { targetId = id, paragraph = 99 });
                var stale = await Request(cellReview, read, new { targetId = target.Id });
                var same = ReadData(await Request(current, read, new { targetId = id }));
                Assert(invalid.GetProperty("isError").GetBoolean() && stale.GetProperty("isError").GetBoolean() &&
                    same.GetProperty("text").GetString() == inside[0] &&
                    JsonSerializer.Serialize(await worker.GetDocumentInfoAsync(page.Target, token)) == state,
                    "invalid and stale reads preserve the native revision, selection and undo state");
                await Undo();
            }
            await Undo();
            Assert(Texts(await Cells()).SequenceEqual(Texts(beforeNested)), "one undo removes only the newly populated inner table");
            await Undo();
            Assert(Texts(await Cells()).SequenceEqual(original), "a second undo removes only the earlier outer-cell insertion");

            var batch = await Observe();
            var firstCell = await Submit(batch, "set_cell_text", new { find = "기준", row = 2, column = 2, text = "목요일🍊" });
            var otherCell = await Submit(batch, "set_cell_text", new { find = "기준", row = 2, column = 1, text = "실험" });
            Assert(firstCell.Proposal.TargetId != otherCell.Proposal.TargetId &&
                firstCell.Proposal.Operation!.DisplayBefore("") == "수요일" && otherCell.Proposal.Operation!.DisplayBefore("") == "연구",
                "same-heading proposals review the actual original text of distinct destination cells");
            await Approve(batch, firstCell);
            await Approve(batch, otherCell);
            Assert(Texts(await Cells()).SequenceEqual(["기준", "날짜", "실험", "목요일🍊"]), "both independent table proposals apply");
            await Undo();
            Assert(Texts(await Cells()).SequenceEqual(["기준", "날짜", "연구", "목요일🍊"]), "one undo reverts only the last proposal");
            await Undo();
            Assert(Texts(await Cells()).SequenceEqual(original), "undo restores the original addressed text");

            var before = await Cells();
            await Apply("set_cell_size", new { find = "기준", columnWidthMm = 25.4, rowHeightMm = 12.7 });
            var after = await Cells();
            Assert(Enumerable.Range(0, 4).All(i => Dim(after[i], "width") == (i % 2 == 0 ? 7200 : Dim(before[i], "width")) &&
                Dim(after[i], "height") == (i / 2 == 0 ? 3600 : Dim(before[i], "height"))), "width and height apply to their grid axes");
            await Undo();
            await Apply("format_cell", new { find = "기준", scope = "column", backgroundColor = "#123456", verticalAlign = "bottom" });
            after = await Cells();
            string? Fill(XElement cell) => (string?)cell.Attribute("borderFillIDRef");
            Assert(Fill(after[0]) == Fill(after[2]) && Fill(after[0]) != Fill(after[1]) &&
                (string?)after[2].Descendants().First(n => n.Name.LocalName == "subList").Attribute("vertAlign") == "BOTTOM",
                "column fill and alignment are saved together");
            await Undo();
            await Apply("set_table_border", new { find = "기준", scope = "row", style = "double", thicknessMm = 0.5, color = "#a04080" });
            after = await Cells();
            Assert(Fill(after[0]) == Fill(after[1]) && Fill(after[1]) != Fill(after[2]), "row borders affect only the addressed row");
            await Undo();
            await Apply("edit_table", new { find = "기준", action = "merge_down" });
            after = await Cells();
            Assert(after.Length == 3 && (int)after[0].Elements().Single(n => n.Name.LocalName == "cellSpan").Attribute("rowSpan")! == 2,
                "approved vertical merge is saved");
            await Undo();
            Assert(Texts(await Cells()).SequenceEqual(original), "one undo restores both merged cells");

            var expectedCounts = new Dictionary<string,int> {
                ["table:insert-row-above"] = 6, ["table:insert-row-below"] = 6,
                ["table:insert-col-left"] = 6, ["table:insert-col-right"] = 6,
                ["table:delete-row"] = 2, ["table:delete-col"] = 2, ["table:delete"] = 0,
            };
            var ctx = (await Observe()).Context;
            var addressed = ctx.Targets!.Single(t => ctx.TextAt(t) == "기준");
            var at = addressed.Range!.Anchor;
            var list = LocalAgentDocumentTools.For(ctx).Single(tool => tool.Name == "list_commands");
            async Task<string[]> EnabledTableCommands(LocalAgentContext source, TextPosition p)
            {
                var available = source with { Caret = p };
                var result = await list.Read!(worker, page, available, JsonSerializer.SerializeToElement(new { }), token);
                return JsonSerializer.SerializeToElement(result).GetProperty("commands").EnumerateArray()
                    .Where(v => v.GetProperty("enabled").GetBoolean())
                    .Select(v => v.GetProperty("id").GetString()!).Where(v => v.StartsWith("table:", StringComparison.Ordinal)).Order().ToArray();
            }
            Assert((await EnabledTableCommands(ctx, at)).SequenceEqual(expectedCounts.Keys.Order()), "the selected table cell enables all seven Studio table commands");
            Assert((await EnabledTableCommands(ctx, ctx.FirstBody!)).Length == 0, "body text does not enable table commands");
            var noObjects = ctx with { CanDeleteTableObject = false, CanDeleteNestedTableObject = false, Caret = at };
            var legacyCommands = await list.Read!(worker, page, noObjects, JsonSerializer.SerializeToElement(new { }), token);
            Assert(!JsonSerializer.SerializeToElement(legacyCommands).GetProperty("commands").EnumerateArray().Any(v => v.GetProperty("id").GetString() == "table:delete"),
                "libraries without object deletion omit the command even when row and column commands are available");
            foreach (var (command, count) in expectedCounts)
            {
                await Apply("run_command", new { command, find = "기준" });
                Assert((await Cells()).Length == count, $"approved {command} changes the actual HWPX grid");
                await Undo();
                Assert(Texts(await Cells()).SequenceEqual(original), $"one undo restores {command}");
            }

            if (fixture is not null)
            {
                page = await worker.OpenAsync(fixture, token, discardChanges: true);
                string[] originalTemplate = Texts(await Cells());
                Assert(originalTemplate.Length > 0 && !(await worker.GetDocumentInfoAsync(page.Target, token)).Editing,
                    "the template opens with actual tables and without an active editing session");
                await Apply("insert_table", new { position = "end", columns = 1, cells = new[] { "신청서 다음 표" } });
                Assert(Texts(await Cells()).SequenceEqual(originalTemplate.Append("신청서 다음 표")),
                    "an approved table appends after the original template, including a terminal inline table");
                await Undo();
                Assert(Texts(await Cells()).SequenceEqual(originalTemplate), "undo preserves every original template cell");
                if (Path.GetFileName(fixture).Equals("3191107_leave_request_form.hwpx", StringComparison.OrdinalIgnoreCase))
                {
                    static XElement[] Grids(XElement[] cells) => cells.Select(c => c.Ancestors().First(n => n.Name.LocalName == "tbl")).Distinct().ToArray();
                    static XElement[] GridCells(XElement table) => table.Elements().Where(n => n.Name.LocalName == "tr")
                        .SelectMany(row => row.Elements().Where(n => n.Name.LocalName == "tc")).ToArray();
                    static string OwnGrid(XElement table)
                    {
                        // Isolate each grid. The enclosing cell can grow when a nested row is added.
                        var snap = new XElement(table);
                        var innerTables = snap.Descendants().Where(x => x.Name.LocalName == "tbl").ToArray();
                        foreach (var inner in innerTables) inner.ReplaceWith(new XElement(inner.Name));
                        // Paragraph ids are archive traversal ordinals. New cells renumber later
                        // paragraphs even in other tables. Preserve their text, styles and grid.
                        snap.Descendants().Where(x => x.Name.LocalName == "p").Attributes("id").Remove();
                        foreach (var layout in snap.Descendants().Where(x => x.Name.LocalName == "linesegarray" ||
                            innerTables.Length > 0 && x.Name.LocalName is "sz" or "cellSz").ToArray())
                            layout.Remove();
                        return snap.ToString(SaveOptions.DisableFormatting);
                    }
                    static LocalAgentPageTarget Field(LocalAgentContext c, uint cell) => c.Targets!.Single(t =>
                        t.Range?.Anchor is { CellPath.Length: 2 } leaf && leaf.CellPath[0] is { Cell: 1, Paragraph: 1 } &&
                        leaf.CellPath[1].Cell == cell && leaf.CellPath[1].Paragraph == 0);
                    var grids = Grids(await Cells());
                    int index = Array.FindIndex(grids, x => GridCells(x).Any(c => OwnText(c).Replace(" ", "") == "성명"));
                    Assert(index > 0 && grids.Length == 4, "the form contains the applicant grid and two other nested tables");
                    var initial = grids.Select(OwnGrid).ToArray();
                    var inspected = (await Observe()).Context;
                    Assert(inspected.CanEditNestedTableGrid && inspected.CanDeleteNestedTableObject && inspected.TextAt(Field(inspected, 5)) == "",
                        "the current library supports grid editing and object deletion at the blank applicant cell");
                    var wholeApplicant = await worker.SelectTableCellsAsync(page, token, anchor: Field(inspected, 5).Range!.Anchor, all: true);
                    Assert(wholeApplicant?.CanDeleteTable == true, "the selected, unlocked applicant table can be deleted from the editor");
                    var older = inspected with { CanEditNestedTableGrid = false, CanDeleteNestedTableObject = false };
                    var blank = Field(inspected, 5);
                    Assert((await EnabledTableCommands(inspected, blank.Range!.Anchor)).SequenceEqual(expectedCounts.Keys.Order()) &&
                        (await EnabledTableCommands(inspected with { CanDeleteNestedTableObject = false }, blank.Range.Anchor)).SequenceEqual(expectedCounts.Keys.Where(k => k != "table:delete").Order()) &&
                        (await EnabledTableCommands(inspected with { CanEditNestedTableGrid = false }, blank.Range.Anchor)).SequenceEqual(["table:delete"]) &&
                        (await EnabledTableCommands(older, blank.Range.Anchor)).Length == 0,
                        "the independent native capabilities enable exactly the supported commands for an inner cell");
                    var deniedRequests = new (string Tool, object Args)[] {
                        ("edit_table", new { targetId = blank.Id, action = "insert_row_below" }),
                        ("run_command", new { command = "table:insert-col-right", targetId = blank.Id }),
                        ("run_command", new { command = "table:delete", targetId = blank.Id }),
                    };
                    foreach (var (toolName, input) in deniedRequests)
                    {
                        bool denied = false;
                        try { LocalAgentDocumentTools.For(older).Single(t => t.Name == toolName).Propose!(older, JsonSerializer.SerializeToElement(input)); }
                        catch (InvalidDataException) { denied = true; }
                        Assert(denied, $"an older library refuses nested {toolName} before approval");
                    }
                    async Task VerifyGrid(string name, Func<LocalAgentContext, object> arguments, int rows, int columns, bool merged = false)
                    {
                        var review = await Observe();
                        var entry = await Submit(review, name, arguments(review.Context));
                        ulong revision = page.Target.Revision;
                        Assert(Grids(await Cells()).Select(OwnGrid).SequenceEqual(initial), "a pending nested edit leaves all four grids intact");
                        await Approve(review, entry);
                        var actual = Grids(await Cells());
                        var changed = actual[index];
                        Assert(page.Target.Revision == revision + 1 && actual.Length == grids.Length &&
                            (int)changed.Attribute("rowCnt")! == rows && (int)changed.Attribute("colCnt")! == columns &&
                            actual.Where((_, i) => i != index).Select(OwnGrid).SequenceEqual(initial.Where((_, i) => i != index)),
                            "one approval changes only the addressed inner grid, preserving its parent and siblings");
                        if (merged)
                        {
                            var joined = GridCells(changed).Single(c => OwnText(c).Replace(" ", "") == "성명");
                            Assert(GridCells(changed).Length == 5 && (int)joined.Elements().Single(n => n.Name.LocalName == "cellSpan").Attribute("colSpan")! == 2,
                                "the approved merge spans the selected applicant name cell and its right neighbor");
                        }
                        await Undo();
                        Assert(Grids(await Cells()).Select(OwnGrid).SequenceEqual(initial), "one undo restores every original inner and outer cell");
                    }
                    await VerifyGrid("edit_table", c => new { targetId = Field(c, 5).Id, action = "insert_row_below" }, 3, 4);
                    await VerifyGrid("run_command", c => new { command = "table:insert-col-left", targetId = Field(c, 5).Id }, 2, 5);
                    // This form contains content outside the search surface. Match the exact
                    // name text within the editable target that read_context returned.
                    await VerifyGrid("edit_table", c => new { targetId = Field(c, 2).Id, find = c.TextAt(Field(c, 2)), action = "merge_right" }, 2, 4, merged: true);

                    // Keep the live caret in the outer title while proposals address two different inner tables.
                    var removeReview = await Observe();
                    var target = Field(removeReview.Context, 5);
                    var title = removeReview.Context.Targets!.First(t => t.Range?.Anchor is { CellPath.Length: 1 } p && p.CellPath[0].Cell == 0).Range!.Anchor;
                    var nameRange = Field(removeReview.Context, 2).Range!;
                    await worker.SetSelectionAsync(page.Target, nameRange, token);
                    var selectedText = await worker.CopySelectionAsync(page.Target, token);
                    var selectedReview = Review(await worker.ReadAgentSelectionFeaturesAsync(LocalAgentContext.FromSelection(selectedText.PlainText) with
                        { Source = page.Target, FontGeneration = page.FontGeneration, SelectedRange = nameRange }, token));
                    var selectedProposal = await Submit(selectedReview, "run_command", new { command = "table:delete" });
                    Assert(selectedProposal.Proposal.TargetId is null && selectedProposal.Before == selectedText.PlainText,
                        "selected text inside a nested cell identifies its table without a targetId");
                    selectedReview.Finish(selectedProposal, LocalAgentEditStatus.Rejected);
                    await worker.SetSelectionAsync(page.Target, new(title, title), token);
                    var sibling = removeReview.Context.Targets!.First(t => t.Range?.Anchor is { CellPath.Length: 2 } p &&
                        p.CellPath[0] != target.Range!.Anchor.CellPath[0]);
                    var leaveSibling = await Submit(removeReview, "run_command", new { command = "table:delete", targetId = sibling.Id });
                    var remove = await Submit(removeReview, "run_command", new { command = "table:delete", targetId = target.Id });
                    var beforeDelete = page.Target;
                    removeReview.Finish(leaveSibling, LocalAgentEditStatus.Rejected);
                    Assert(leaveSibling.Status == LocalAgentEditStatus.Rejected && remove.Status == LocalAgentEditStatus.Pending &&
                        remove.Location.Contains(target.Location, StringComparison.Ordinal) && remove.After == "표 전체 삭제" &&
                        AtCaret(await worker.GetDocumentInfoAsync(beforeDelete, token), title) && Grids(await Cells()).Select(OwnGrid).SequenceEqual(initial),
                        "rejecting a sibling proposal leaves the named applicant deletion pending and the document and live caret untouched");
                    await Approve(removeReview, remove);
                    static string OuterCell(XElement cell) => new XElement(cell.Name, cell.Attributes(), OwnText(cell),
                        cell.Elements().Where(e => e.Name.LocalName is "cellAddr" or "cellSpan" or "cellMargin")).ToString(SaveOptions.DisableFormatting);
                    void VerifyDeletion(XElement[] remaining)
                    {
                        Assert(remaining.Length == grids.Length - 1 && remaining[0].Attribute("rowCnt")!.Value == grids[0].Attribute("rowCnt")!.Value &&
                            remaining[0].Attribute("colCnt")!.Value == grids[0].Attribute("colCnt")!.Value &&
                            GridCells(remaining[0]).Select(OuterCell).SequenceEqual(GridCells(grids[0]).Select(OuterCell)) &&
                            remaining.Skip(1).Select(OwnGrid).SequenceEqual(initial.Where((_, i) => i != 0 && i != index)),
                            "the saved outer cell text, grid and attributes survive with both original sibling tables intact");
                    }
                    Assert(remove.Status == LocalAgentEditStatus.Applied && page.Target.Revision == beforeDelete.Revision + 1,
                        "one approval deletes exactly one table");
                    VerifyDeletion(Grids(await Cells()));
                    var deleted = await SaveHwpx();
                    await Undo();
                    Assert(AtCaret(await worker.GetDocumentInfoAsync(page.Target, token), title) && Grids(await Cells()).Select(OwnGrid).SequenceEqual(initial),
                        "one undo restores the original table and the editor's unrelated caret");
                    string copy = Path.Combine(Path.GetTempPath(), $"rhwp-nested-table-{Guid.NewGuid():N}.hwpx");
                    try
                    {
                        await File.WriteAllBytesAsync(copy, deleted, token);
                        page = await worker.OpenAsync(copy, token, discardChanges: true);
                        VerifyDeletion(Grids(await Cells()));
                        File.Copy(fixture, copy, overwrite: true);
                        using (var archive = ZipFile.Open(copy, ZipArchiveMode.Update))
                        using (var section = archive.GetEntry("Contents/section0.xml")!.Open())
                        {
                            var xml = XDocument.Load(section, LoadOptions.PreserveWhitespace);
                            var applicant = xml.Descendants().Where(e => e.Name.LocalName == "tbl").Single(t => GridCells(t).Any(c => OwnText(c).Replace(" ", "") == "성명"));
                            GridCells(applicant)[0].SetAttributeValue("protect", "1");
                            section.SetLength(0);
                            xml.Save(section, SaveOptions.DisableFormatting);
                        }
                        page = await worker.OpenAsync(copy, token, discardChanges: true);
                        var protectedGrids = Grids(await Cells()).Select(OwnGrid).ToArray();
                        async Task VerifyProtected()
                        {
                            var protectedReview = await Observe();
                            var editableCell = Field(protectedReview.Context, 5);
                            var whole = await worker.SelectTableCellsAsync(page, token, anchor: editableCell.Range!.Anchor, all: true);
                            Assert(whole?.CanDeleteTable == false, "a protected sibling disables deletion of the whole table in the editor");
                            var reply = await Request(protectedReview, "run_command", new { command = "table:delete", targetId = editableCell.Id });
                            Assert(reply.GetProperty("isError").GetBoolean() && protectedReview.Edits.Length == 0 &&
                                !(await EnabledTableCommands(protectedReview.Context, editableCell.Range!.Anchor)).Contains("table:delete"),
                                "a protected sibling cell disables the command and its proposal before the editor is touched");
                        }
                        await VerifyProtected();
                        var viewer = await worker.GetDocumentInfoAsync(page.Target, token);
                        Assert(!viewer.Editing && viewer.Selection is null && !viewer.CanUndo && !viewer.IsDirty,
                            "refused deletion preserves a newly opened document's absent caret and empty history");
                        await worker.BeginEditAsync(page.Target, new(title, title), token);
                        await VerifyProtected();
                        var editor = await worker.GetDocumentInfoAsync(page.Target, token);
                        Assert(AtCaret(editor, title) && !editor.CanUndo && !editor.IsDirty && Grids(await Cells()).Select(OwnGrid).SequenceEqual(protectedGrids),
                            "a protected cell prevents whole-table deletion without moving the live caret or changing the document");
                    }
                    finally { File.Delete(copy); }
                }
            }
        }
        finally { await worker.CloseAsync(); }
    }
}
