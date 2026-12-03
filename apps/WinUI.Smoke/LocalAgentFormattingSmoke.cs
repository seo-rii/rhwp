using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhwp.WinUI;

internal static class LocalAgentFormattingSmoke
{
    internal static async Task RunAsync(string? sectionsFile = null)
    {
        var worker = new NativeWorkerDispatcher();
        CancellationToken token = CancellationToken.None;
        const string text = "앞😀 글자 글자";
        var origin = new TextPosition(0, 0, 0, []);
        var all = new TextSelection(origin, origin with { ScalarOffset = (uint)text.EnumerateRunes().Count() });
        var found = new TextSelection(origin with { ScalarOffset = 6 }, origin with { ScalarOffset = 8 });
        try
        {
            PageInfo page = await worker.NewAsync(token);
            await worker.BeginEditAsync(page.Target, new(origin, origin), token);
            var typed = await worker.ReplaceAsync(page.Target, text, token);
            page = page with { Target = typed.Target };
            var transportReview = new LocalAgentReview(Context(page))
            {
                ReadDocument = (_, tool, snapshot, arguments, cancellation) => tool.Read!(worker, page, snapshot, arguments, cancellation)
            };
            string digest = Context(page).ComputeHash();
            object Rpc(int id, string method, object parameters) => new { jsonrpc = "2.0", id, method, @params = parameters };
            var messages = new[] {
                Rpc(1, "initialize", new { }), Rpc(2, "tools/list", new { }),
                Rpc(3, "tools/call", new { name = "read_context", arguments = new { } }),
                Rpc(4, "tools/call", new { name = "list_commands", arguments = new { } }),
                Rpc(5, "tools/call", new { name = "format_text", arguments = new { expectedSha256 = new string('0', 64), bold = true } }),
                Rpc(6, "tools/call", new { name = "format_text", arguments = new { expectedSha256 = digest, bold = true } })
            };
            using var input = new StringReader(string.Join('\n', messages.Select(m => JsonSerializer.Serialize(m))));
            using var output = new StringWriter();
            await LocalAgentMcpServer.RunAsync(input, output, transportReview, token);
            var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!["result"]!).ToArray();
            Require(replies.Length == 6 && replies[1]["tools"]!.AsArray().Any(t => t?["name"]?.ToString() == "set_page_border") &&
                replies[3]["content"]![0]!["text"]!.ToString().Contains("page:column-break", StringComparison.Ordinal) &&
                replies[4]["isError"]!.GetValue<bool>() && transportReview.Edits.Length == 1 &&
                transportReview.Edits[0].Status == LocalAgentEditStatus.Pending, "MCP discovery, read-only commands, digest rejection and pending review");
            var commandIds = JsonNode.Parse(replies[3]["content"]![0]!["text"]!.GetValue<string>())!["commands"]!.AsArray()
                .Select(c => c!["id"]!.GetValue<string>()).ToArray();
            string[] studio = """
                format:bold format:italic format:underline format:strikethrough format:emboss format:engrave format:outline
                format:superscript format:subscript format:font-size-increase format:font-size-decrease format:char-ratio-increase
                format:char-ratio-decrease format:char-spacing-increase format:char-spacing-decrease format:align-left format:align-center
                format:align-right format:align-justify format:align-distribute format:align-split format:line-spacing-increase
                format:line-spacing-decrease format:toggle-numbering format:toggle-bullet format:level-increase format:level-decrease
                page:break page:column-break page:insert-field-pagenum page:insert-field-totalpage page:insert-field-filename
                insert:endnote table:insert-row-above table:insert-row-below table:insert-col-left table:insert-col-right
                table:delete-row table:delete-col table:delete edit:delete
                """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            Require(commandIds.Length == studio.Length && commandIds.ToHashSet(StringComparer.Ordinal).SetEquals(studio),
                "native run_command discovery must cover the Studio command allowlist");
            transportReview.Finish(transportReview.Edits[0], LocalAgentEditStatus.Rejected);
            var (_, fields) = Submit("format_text", new { find = "글자", occurrence = 2, textColor = "#123456", fontSize = 15.5, bold = true, charSpacing = -4 });
            var readBefore = await Read(found);
            Require(readBefore["character"]!["textColor"]!.GetValue<string>() != "#123456", "proposal preview changed the document");
            var stale = page;
            await Accept(fields);
            var formatted = await Read(found);
            var shape = formatted["character"]!;
            Require(shape["textColor"]!.GetValue<string>() == "#123456" && shape["bold"]!.GetValue<bool>() &&
                shape["fontSize"]!.GetValue<int>() == 1550 && shape["spacings"]![6]!.GetValue<int>() == -4, "character patch and language slots");
            var prefix = await Read(new(origin with { ScalarOffset = 3 }, origin with { ScalarOffset = 5 }));
            Require(prefix["character"]!["textColor"]!.GetValue<string>() != "#123456", "the first occurrence was changed");
            bool refused = false;
            try { await fields.Operation!.ApplyAsync(worker, page, Context(stale), all, token); }
            catch (InvalidOperationException) { refused = true; }
            Require(refused, "stale proposal was applied");
            await Undo();
            Require(JsonNode.DeepEquals(readBefore["character"], (await Read(found))["character"]), "one undo restores the whole character patch");

            var (_, paragraph) = Submit("format_paragraph", new { alignment = "center", leftMargin = 4.25, firstLineIndent = -2.5, lineSpacing = 175 });
            await Accept(paragraph);
            var p = (await Read(found))["paragraph"]!;
            Require(p["alignment"]!.GetValue<string>() == "center" && p["marginLeft"]!.GetValue<int>() == 850 &&
                p["indent"]!.GetValue<int>() == -500 && p["lineSpacing"]!.GetValue<int>() == 175, "paragraph measurements");
            await Undo();
            await worker.SetSelectionAsync(page.Target, all, token);
            var catalog = await worker.GetParagraphStylesAsync(page.Target, all, token);
            var style = catalog.Styles.First(s => s.Id != catalog.CurrentStyleId && !string.IsNullOrEmpty(s.Name));
            await Accept(Submit("apply_style", new { style = style.Name }).Proposal);
            Require((await worker.GetParagraphStylesAsync(page.Target, all, token)).CurrentStyleId == style.Id, "existing paragraph style");
            await Undo();

            var initial = await worker.GetPageSetupAsync(page, token);
            await Accept(Submit("page_setup", new { paper = "A3", orientation = "landscape", marginLeft = 12.7 }).Proposal);
            var sheet = (await worker.GetPageSetupAsync(page, token)).Settings;
            Require(sheet.Landscape && sheet.MarginLeft == 3600 && sheet.Width > initial.Settings.Width && sheet.MarginTop == initial.Settings.MarginTop, "sparse current section page setup");
            await Undo();
            Require((await worker.GetPageSetupAsync(page, token)).Settings == initial.Settings, "page setup undo");
            await Accept(Submit("set_columns", new { count = 2, gapMm = 6.35 }).Proposal);
            Require((await worker.GetPageSetupAsync(page, token)).Columns is { Count: 2, SameWidth: true, Gap: 1800 }, "native columns");
            await Undo();
            var before = (await worker.GetPageBorderFillAsync(page, token)).Properties;
            await Accept(Submit("set_page_border", new { style = "dashed", thicknessMm = 0.4, color = "#6600CC" }).Proposal);
            var after = (await worker.GetPageBorderFillAsync(page, token)).Properties;
            Require(new[] { after.BorderLeft, after.BorderRight, after.BorderTop, after.BorderBottom }.All(edge =>
                edge is { Type: 2, Width: 6 } && edge.Color.Equals("#6600cc", StringComparison.OrdinalIgnoreCase)) &&
                after.FillType == before.FillType && after.SpacingLeft == before.SpacingLeft, "four page edges and existing fill");
            await Undo();

            await Accept(Submit("run_command", new { command = "format:superscript", find = "글자", occurrence = 2 }).Proposal);
            Require((await Read(found))["character"]!["superscript"]!.GetValue<bool>(), "allowed native command");
            await Undo();
            foreach (var (tool, args) in new (string, object)[] {
                ("format_text", new { find = "글자", bold = true }), ("format_text", new { fontSize = 500 }),
                ("format_text", new { textColor = "system(red)" }), ("set_columns", new { count = 15 }),
                ("run_command", new { command = "file:save" }), ("run_command", new { command = "page:break", find = "앞" }) })
            {
                bool rejected = false;
                try { Submit(tool, args); } catch (InvalidDataException) { rejected = true; }
                Require(rejected, $"invalid {tool} accepted");
            }
            var (_, list) = Submit("set_list", new { list = "bullet" });
            await Accept(list);
            var bullet = (await Read(found))["paragraph"]!;
            Require(bullet["headType"]!.GetValue<string>() == "Bullet" && bullet["numberingId"]?.GetValue<int>() > 0, "list resource");
            await Undo();
            var baseline = await Read(all);
            async Task Command(string id) => await Accept(Submit("run_command", new { command = "format:" + id }).Proposal);
            foreach (var (action, key, slot, delta) in new[] { ("font-size", "fontSize", false, 100), ("char-ratio", "ratios", true, 1),
                ("char-spacing", "spacings", true, 1), ("line-spacing", "lineSpacing", false, 10) })
            {
                string group = key == "lineSpacing" ? "paragraph" : "character";
                int Value(JsonObject state) => (slot ? state[group]![key]![0] : state[group]![key])!.GetValue<int>();
                await Command(action + "-increase");
                Require(Value(await Read(all)) == Value(baseline) + delta, action + " step");
                await Command(action + "-decrease");
                Require(Value(await Read(all)) == Value(baseline), action + " inverse");
                await Undo();
                await Undo();
            }
            foreach (string kind in new[] { "numbering", "bullet" })
            {
                await Command("toggle-" + kind);
                Require((await Read(all))["paragraph"]!["numberingId"]!.GetValue<int>() > 0, "toggle list definition");
                await Command("toggle-" + kind);
                Require((await Read(all))["paragraph"]!["headType"]!.GetValue<string>() == "None", "toggle list removal");
                await Undo();
                await Undo();
            }
            await Accept(Submit("apply_style", new { style = "개요 2" }).Proposal);
            await Command("level-increase");
            var levels = await worker.GetParagraphStylesAsync(page.Target, all, token);
            Require(levels.Styles.Single(s => s.Id == levels.CurrentStyleId).Name == "개요 1", "outline promotion");
            await Command("level-decrease");
            levels = await worker.GetParagraphStylesAsync(page.Target, all, token);
            Require(levels.Styles.Single(s => s.Id == levels.CurrentStyleId).Name == "개요 2", "outline demotion");
            await Undo();
            await Undo();
            await Undo();
            await Command("outline");
            Require((await Read(all))["character"]!["outlineType"]!.GetValue<int>() == 1, "character outline");
            await Command("outline");
            Require((await Read(all))["character"]!["outlineType"]!.GetValue<int>() == 0, "clear character outline");
            await Undo();
            await Undo();
            await Command("emboss");
            await Command("engrave");
            var relief = (await Read(all))["character"]!;
            Require(relief["engrave"]!.GetValue<bool>() && !relief["emboss"]!.GetValue<bool>(), "engrave excludes emboss");
            await Undo();
            relief = (await Read(all))["character"]!;
            Require(!relief["engrave"]!.GetValue<bool>() && relief["emboss"]!.GetValue<bool>(), "undo restores prior emboss");
            await Undo();
            await CheckHeaderFooterAsync(worker, token);
            if (sectionsFile is not null) await CheckSectionsAsync(worker, sectionsFile, token);
            Console.WriteLine("Native MCP formatting, headers, footers, list definitions, editor commands and atomic undo passed.");

            LocalAgentContext Context(PageInfo current) => LocalAgentContext.FromSelection(text) with
                { Source = current.Target, FontGeneration = current.FontGeneration, SelectedRange = all, AddressedTableEdits = true, CanDeleteTableObject = true, CharacterReliefFormatting = true };
            (LocalAgentContext Context, LocalAgentProposal Proposal) Submit(string name, object arguments)
            {
                var context = Context(page);
                var review = new LocalAgentReview(context);
                var (_, digest) = review.Read();
                var tool = LocalAgentDocumentTools.For(context).Single(t => t.Name == name);
                var args = JsonSerializer.SerializeToNode(arguments)!.AsObject();
                args.Add("expectedSha256", digest);
                var proposal = tool.Propose!(review.Observed(digest), JsonSerializer.SerializeToElement(args));
                Require(review.Propose(proposal).Status == LocalAgentEditStatus.Pending && context.Accepts(proposal), "pending approved-context proposal");
                return (context, proposal);
            }
            async Task Accept(LocalAgentProposal proposal)
            {
                var context = Context(page);
                var review = new LocalAgentReview(context);
                review.Read();
                var entry = review.Propose(proposal);
                Require(review.Begin(entry), "review could not approve");
                var next = await proposal.Operation!.ApplyAsync(worker, page, context, all, token);
                Require(next.Outcome.DocumentChanged, "approved change has no native revision");
                page = page with { Target = next.Target };
                review.Finish(entry, LocalAgentEditStatus.Applied);
            }
            async Task<JsonObject> Read(TextSelection selection)
            {
                await worker.SetSelectionAsync(page.Target, selection, token);
                return (await worker.ReadTextShapeAsync(page.Target, selection, false, token)).Values;
            }
            async Task Undo() => page = page with { Target = (await worker.UndoAsync(page.Target, token)).Target };
        }
        finally { await worker.CloseAsync(); }
    }

    private static async Task CheckHeaderFooterAsync(NativeWorkerDispatcher worker, CancellationToken token)
    {
        const string original = "기존 머리말";
        const string replacement = "새 머리말";
        var page = await worker.NewAsync(token, discardChanges: true);
        var point = new TextPosition(0, 0, 0, []);
        var caret = new TextSelection(point, point);
        await worker.BeginEditAsync(page.Target, caret, token);
        var typed = await worker.ReplaceAsync(page.Target, "본문", token);
        page = page with { Target = typed.Target };
        var header = await worker.GetHeaderFooterAsync(page, true, token);
        var seeded = await worker.SetHeaderFooterTextAsync(page.Target, header.Section, true, header.ApplyTo, [new(0, original)], token);
        page = page with { Target = seeded.Target };
        var context = LocalAgentContext.FromPage(page, await worker.GetAgentPageAsync(page, token));
        Require(context.CanPropose, "editable header test page");
        var review = new LocalAgentReview(context)
        {
            ReadDocument = (_, tool, snapshot, arguments, cancellation) => tool.Read!(worker, page, snapshot, arguments, cancellation)
        };
        string digest = context.ComputeHash();
        object Call(int id, string name, object arguments) => new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments } };
        object Method(int id, string method) => new { jsonrpc = "2.0", id, method };
        var messages = new[]
        {
            Method(0, "initialize"), Method(5, "tools/list"),
            Call(1, "read_context", new { }), Call(2, "read_header_footer", new { area = "header" }),
            Call(3, "set_header_footer_text", new { area = "header", paragraph = 0, expectedText = "틀린 머리말", text = replacement, expectedSha256 = digest }),
            Call(4, "set_header_footer_text", new { area = "header", paragraph = 0, expectedText = original, text = replacement, expectedSha256 = digest }),
            Call(6, "get_page_layout", new { }),
            Call(7, "read_header_footer", new { area = "footer" }),
            Call(8, "get_page_layout", new { page = 2 })
        };
        using var input = new StringReader(string.Join('\n', messages.Select(m => JsonSerializer.Serialize(m))));
        using var output = new StringWriter();
        await LocalAgentMcpServer.RunAsync(input, output, review, token);
        var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!).ToArray();
        JsonNode Reply(int id) => responses.Single(reply => reply["id"]!.GetValue<int>() == id)["result"]!;
        var read = JsonNode.Parse(Reply(2)["content"]![0]!["text"]!.GetValue<string>());
        Require(read?["text"]?.GetValue<string>() == original && read["editable"]?.GetValue<bool>() == true &&
            read["sourceSection"]?.GetValue<uint>() == header.Section + 1 &&
            Reply(3)["isError"]!.GetValue<bool>() && Reply(4)["isError"]!.GetValue<bool>() == false,
            "live header read and stale exact-text rejection over MCP");
        var layout = JsonNode.Parse(Reply(6)["content"]![0]!["text"]!.GetValue<string>());
        var paper = (await worker.GetPageSetupAsync(page, token)).Settings;
        Require(layout?["page"]?.GetValue<uint>() == 1 && layout["section"]?.GetValue<uint>() == 1 &&
            layout["widthMm"]?.GetValue<double>() == Math.Round(paper.Width * 25.4 / 7200, 2) &&
            layout["marginsMm"]?["left"]?.GetValue<double>() == Math.Round(paper.MarginLeft * 25.4 / 7200, 2),
            "live paper dimensions and margins in millimeters over MCP");
        var footer = JsonNode.Parse(Reply(7)["content"]![0]!["text"]!.GetValue<string>());
        Require(footer?["area"]?.GetValue<string>() == "footer" && footer["text"]?.GetValue<string>() == "" &&
            Reply(8)["isError"]!.GetValue<bool>(), "read the blank footer and reject a different page argument");
        var selectionScope = LocalAgentContext.FromSelection("본문") with { Source = page.Target, FontGeneration = page.FontGeneration };
        Require(!LocalAgentMcpServer.ToolNames(selectionScope).Intersect(["read_header_footer", "set_header_footer_text", "get_page_layout"]).Any(),
            "selection-only context must not expose page layout or headers and footers");
        var edit = review.Edits.Single();
        var operation = edit.Proposal.Operation!;
        Require(edit.Status == LocalAgentEditStatus.Pending && operation.DisplayBefore(edit.Before) == original &&
            (await worker.GetHeaderFooterAsync(page, true, token)).Paragraphs[0].Text == original,
            "review shows the original header and leaves it unchanged");
        Require(review.Begin(edit), "approved header edit");
        var result = await operation.ApplyAsync(worker, page, context, context.RangeFor(edit.Proposal)!, token);
        review.Finish(edit, LocalAgentEditStatus.Applied);
        page = page with { Target = result.Target };
        Require(result.Outcome.DocumentChanged && (await worker.GetHeaderFooterAsync(page, true, token)).Paragraphs[0].Text == replacement &&
            (await worker.GetHeaderFooterAsync(page, false, token)).Paragraphs[0].Text.Length == 0,
            "approved header edit leaves footer unchanged");
        bool refused = false;
        try { await operation.ApplyAsync(worker, page, context, caret, token); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused, "stale revision cannot reapply a header proposal");
        page = page with { Target = (await worker.UndoAsync(page.Target, token)).Target };
        Require((await worker.GetHeaderFooterAsync(page, true, token)).Paragraphs[0].Text == original,
            "one undo restores the header");
    }

    private static async Task CheckSectionsAsync(NativeWorkerDispatcher worker, string fixture, CancellationToken token)
    {
        var page = await worker.OpenAsync(fixture, token, discardChanges: true);
        async Task<uint[]> Margins()
        {
            var info = await worker.GetDocumentInfoAsync(page.Target, token);
            page = page with { PageCount = info.PageCount };
            var margins = new SortedDictionary<uint, uint>();
            for (uint index = 0; index < page.PageCount; index++)
            {
                var view = await worker.GetPageAsync(page, index, token);
                var setup = await worker.GetPageSetupAsync(view, token);
                margins.TryAdd(setup.Section, setup.Settings.MarginLeft);
            }
            Require(margins.Count == 2, "expected fixture with two actual document sections");
            return margins.Values.ToArray();
        }
        async Task Change(object arguments, string label)
        {
            var context = LocalAgentContext.FromPage(page, await worker.GetAgentPageAsync(page, token));
            var args = JsonSerializer.SerializeToNode(arguments)!.AsObject();
            args.Add("expectedSha256", context.ComputeHash());
            var tool = LocalAgentDocumentTools.For(context).Single(t => t.Name == "page_setup");
            var proposal = tool.Propose!(context, JsonSerializer.SerializeToElement(args));
            Require(proposal.Replacement.Contains(label, StringComparison.Ordinal), "section scope visible to reviewer");
            var result = await proposal.Operation!.ApplyAsync(worker, page, context, context.RangeFor(proposal)!, token);
            page = page with { Target = result.Target };
        }
        var originals = await Margins();
        await Change(new { marginLeft = 12.7 }, "문서 전체");
        Require((await Margins()).SequenceEqual(new uint[] { 3600, 3600 }), "Studio page_setup changed all sections");
        page = page with { Target = (await worker.UndoAsync(page.Target, token)).Target };
        Require((await Margins()).SequenceEqual(originals), "one undo restored both original sections");
        await Change(new { scope = "section", marginLeft = 12.7 }, "1구역");
        Require((await Margins()).SequenceEqual(new uint[] { 3600, originals[1] }), "scope section touched only the first section");
    }

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidDataException("Native MCP formatting: " + message);
    }
}
