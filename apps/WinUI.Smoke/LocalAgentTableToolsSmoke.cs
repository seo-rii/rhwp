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
            async Task<LocalAgentReview> Observe()
            {
                var context = await worker.ReadAgentWritingContextAsync(page, null, token);
                return new LocalAgentReview(context) { ReadDocument = (_, tool, source, args, ct) =>
                    tool.Read!(worker, page, source, args, ct) };
            }
            async Task<LocalAgentEdit> Submit(LocalAgentReview review, string name, object arguments)
            {
                var context = review.Context;
                var args = JsonSerializer.SerializeToElement(arguments).EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.Clone());
                args.Add("expectedSha256", JsonSerializer.SerializeToElement(context.ComputeHash()));
                string Rpc(int id, string method, object parameters) =>
                    JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
                string requests = string.Join("\n", Rpc(1,"initialize",new { }), Rpc(2,"tools/list",new { }),
                    Rpc(3,"tools/call",new { name = "read_context", arguments = new { } }),
                    Rpc(4,"tools/call",new { name, arguments = args }));
                using var output = new StringWriter();
                int count = review.Edits.Length;
                await LocalAgentMcpServer.RunAsync(new StringReader(requests + "\n"), output, review, token);
                var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
                Assert(replies[1].GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Any(t => t.GetProperty("name").GetString() == name), "MCP advertises the table tool");
                if (review.Edits.Length != count + 1)
                    throw new InvalidDataException("Table MCP did not queue the proposal: " + replies.Last());
                var entry = review.Edits.Last();
                Assert(entry.Status == LocalAgentEditStatus.Pending && entry.Proposal.ContextSha256 == context.ComputeHash(),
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
            async Task<XElement[]> Cells()
            {
                var saved = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                try
                {
                    using var zip = new ZipArchive(new MemoryStream(saved.Bytes));
                    using var xml = zip.GetEntry("Contents/section0.xml")!.Open();
                    return XDocument.Load(xml).Descendants().Where(n => n.Name.LocalName == "tc").ToArray();
                }
                finally { await worker.CancelSaveAsync(saved); }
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
            await Undo();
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
            var empty = nestedReview.Context.Targets!.Single(t => t.Range?.Anchor is { CellPath.Length: 2 } p &&
                p.CellPath[0].Cell == 1 && p.CellPath[1].Cell == 1 && nestedReview.Context.TextAt(t) == "");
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
            async Task<string[]> EnabledTableCommands(TextPosition p)
            {
                var available = ctx with { Caret = p };
                var result = await list.Read!(worker, page, available, JsonSerializer.SerializeToElement(new { }), token);
                return JsonSerializer.SerializeToElement(result).GetProperty("commands").EnumerateArray()
                    .Where(v => v.GetProperty("enabled").GetBoolean())
                    .Select(v => v.GetProperty("id").GetString()!).Where(v => v.StartsWith("table:", StringComparison.Ordinal)).Order().ToArray();
            }
            Assert((await EnabledTableCommands(at)).SequenceEqual(expectedCounts.Keys.Order()), "the selected table cell enables all seven Studio table commands");
            Assert((await EnabledTableCommands(ctx.FirstBody!)).Length == 0, "body text does not enable table commands");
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
            }
        }
        finally { await worker.CloseAsync(); }
    }
}
