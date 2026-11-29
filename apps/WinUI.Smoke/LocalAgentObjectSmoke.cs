using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Rhwp.WinUI;

internal static class LocalAgentObjectSmoke
{
    internal static async Task RunAsync(string? chartFile)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var worker = new NativeWorkerDispatcher();
        const string text = "한😀 대상 끝";
        var at = new TextPosition(0, 0, 0, []);
        var full = new TextSelection(at, at with { ScalarOffset = 7 });
        try
        {
            foreach (var (toolName, args, xmlName, expected) in new (string, object, string, string?)[]
            {
                ("insert_hyperlink", new { find = "대상", url = "https://example.org/한글" }, "fieldBegin", "example.org"),
                ("add_bookmark", new { find = "대상", name = "승인한책갈피" }, "bookmark", "승인한책갈피"),
                ("insert_field", new { after = "대상", name = "성명", guide = "이름" }, "fieldBegin", "성명"),
                ("insert_footnote", new { find = "대상", text = "각주 내용" }, "footNote", "각주 내용"),
                ("insert_equation", new { after = "대상", script = "a over b", fontSize = 14 }, "equation", "a over b"),
                ("insert_shape", new { after = "대상", shape = "ellipse", widthMm = 20, heightMm = 10 }, "ellipse", null),
                ("insert_textbox", new { after = "대상", text = "상자 안 텍스트" }, "drawText", "상자 안 텍스트"),
                ("new_page_number", new { find = "대상", start = 4 }, "newNum", null),
                ("set_header_footer", new { kind = "footer", text = "아래쪽" }, "footer", "아래쪽"),
                ("run_command", new { command = "insert:endnote", find = "대상", place = "after" }, "endNote", null),
                ("run_command", new { command = "page:insert-field-pagenum", headerFooter = "header" }, "autoNum", "PAGE"),
                ("run_command", new { command = "page:insert-field-totalpage", headerFooter = "footer", paragraph = 0, offset = 0 }, "autoNum", "TOTAL_PAGE"),
                ("run_command", new { command = "page:insert-field-filename", headerFooter = "header" }, "fieldBegin", "$F"),
                ("run_command", new { command = "edit:delete", find = "대상" }, "t", "한😀  끝"),
            })
            {
                var page = await worker.NewAsync(token, discardChanges: true);
                await worker.BeginEditAsync(page.Target, new(at, at), token);
                var seed = await worker.ReplaceAsync(page.Target, text, token);
                page = page with { Target = seed.Target };
                var context = LocalAgentContext.FromSelection(text) with { Source = page.Target, FontGeneration = page.FontGeneration, SelectedRange = full };
                var tools = LocalAgentDocumentTools.For(context).ToDictionary(t => t.Name);
                var tool = tools[toolName];
                var proposal = tool.Propose!(context, JsonSerializer.SerializeToElement(args));
                var review = new LocalAgentReview(context);
                review.Read();
                var entry = review.Propose(proposal);
                Require(context.Accepts(proposal) && await worker.GetDocumentInfoAsync(page.Target, token) is { } before &&
                    before.Target == seed.Target && review.Begin(entry), "approved captured range");
                var edit = await proposal.Operation!.ApplyAsync(worker, page, context, full, token);
                page = page with { Target = edit.Target };
                string xml = await SectionXml();
                var section = XDocument.Parse(xml);
                Require(section.Descendants().Any(e => e.Name.LocalName == xmlName) &&
                    (expected is null || xml.Contains(expected, StringComparison.Ordinal)), $"{toolName} saved {xmlName}");
                if (toolName == "insert_field")
                {
                    var fields = await worker.AgentInspectAsync(edit.Target, new { kind = "fields" }, token);
                    Require(fields.GetProperty("fields").EnumerateArray().Any(f => f.GetProperty("name").GetString() == "성명"), "list inserted field");
                    var fill = new LocalAgentFieldEdit("성명", null, "홍길동");
                    var filled = await fill.ApplyAsync(worker, page, context, new(at, at), token);
                    page = page with { Target = filled.Target };
                    fields = await worker.AgentInspectAsync(filled.Target, new { kind = "fields" }, token);
                    Require(fields.GetProperty("fields").EnumerateArray().Any(f => f.GetProperty("value").GetString() == "홍길동"), "fill actual field");
                    var restored = await worker.UndoAsync(page.Target, token);
                    page = page with { Target = restored.Target };
                }
                var undo = await worker.UndoAsync(page.Target, token);
                page = page with { Target = undo.Target };
                var document = await worker.AgentInspectAsync(undo.Target, new { kind = "info" }, token);
                var paragraphs = await worker.AgentInspectAsync(undo.Target, new { kind = "paragraphs", section = 0, from = 0, count = 5 }, token);
                Require(document.GetProperty("lastBody").GetProperty("scalarOffset").GetUInt32() == 7 &&
                    paragraphs.GetProperty("paragraphs")[0].GetProperty("text").GetString() == text &&
                    (xmlName == "t" || !XDocument.Parse(await SectionXml()).Descendants().Any(e => e.Name.LocalName == xmlName)), $"{toolName} single undo");
                Console.WriteLine($"{toolName}: native approval, saved element and undo passed");

                async Task<string> SectionXml()
                {
                    var prepared = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                    try
                    {
                        using var archive = new ZipArchive(new MemoryStream(prepared.Bytes), ZipArchiveMode.Read);
                        using var r = new StreamReader(archive.GetEntry("Contents/section0.xml")!.Open());
                        return await r.ReadToEndAsync(token);
                    }
                    finally { await worker.CancelSaveAsync(prepared); }
                }
            }
            if (chartFile is not null) await CheckChartAsync(worker, chartFile, token);
        }
        finally { await worker.CloseAsync(); }
    }
    internal static async Task CheckStudioCatalogAsync(NativeWorkerDispatcher worker, PageInfo page, CancellationToken token)
    {
        var context = await worker.ReadAgentWritingContextAsync(page, null, token);
        using var input = new StringReader("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            """);
        using var output = new StringWriter();
        await LocalAgentMcpServer.RunAsync(input, output, new LocalAgentReview(context), token);
        using var reply = JsonDocument.Parse(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[1]);
        var tools = reply.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t);
        const string names = """
            get_document_info get_outline read_page_text read_paragraphs search_text get_selection
            list_fields list_charts
            replace_text fill_field insert_paragraphs format_text format_paragraph insert_table
            delete_paragraph set_list apply_style edit_table set_cell_text set_header_footer
            insert_footnote replace_all format_cell page_setup set_table_border set_cell_size
            insert_hyperlink add_bookmark insert_equation set_columns insert_picture insert_textbox
            insert_shape new_page_number set_page_border insert_field set_chart_data create_document
            list_commands select_text run_command
            """;
        string[] expected = names.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        Require(expected.Length == 41 && expected.All(tools.ContainsKey) &&
            tools.ContainsKey("insert_text") && tools.ContainsKey("split_paragraph"), "Studio and native writing tools are discoverable through MCP");
        Require(tools.ContainsKey("get_paragraph_styles") == context.CanReadParagraphStyles,
            "the paragraph style read tool requires native read-only addressed inspection");
        foreach (var (name, tool) in tools)
        {
            var schema = tool.GetProperty("inputSchema");
            Require(schema.GetProperty("type").GetString() == "object", $"invalid schema for {name}");
            CheckEnums(schema, name);
        }
        CheckChoices("edit_table", "action", ["insert_row_above", "insert_row_below", "insert_column_left",
            "insert_column_right", "delete_row", "delete_column", "merge_right", "merge_down"]);
        string[] scopes = ["cell", "row", "column", "table"];
        CheckChoices("format_cell", "scope", scopes);
        CheckChoices("set_table_border", "scope", scopes);
        Console.WriteLine($"MCP discovery on the editable form: all {tools.Count} schemas valid, including {expected.Length} Studio tools.");

        void CheckChoices(string name, string field, string[] values)
        {
            var choices = tools[name].GetProperty("inputSchema").GetProperty("properties").GetProperty(field)
                .GetProperty("enum").EnumerateArray().Select(value => value.GetString()).ToArray();
            Require(choices.Length == values.Length && choices.ToHashSet(StringComparer.Ordinal).SetEquals(values),
                $"{name}.{field} must advertise exactly the supported choices");
        }

        static void CheckEnums(JsonElement node, string path)
        {
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var property in node.EnumerateObject())
                {
                    string field = $"{path}.{property.Name}";
                    if (property.NameEquals("enum"))
                        Require(property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0,
                            $"{field} must be a nonempty JSON array");
                    CheckEnums(property.Value, field);
                }
            else if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) CheckEnums(item, $"{path}[]");
        }
    }

    private static async Task CheckChartAsync(NativeWorkerDispatcher worker, string fixture, CancellationToken token)
    {
        var page = await worker.OpenAsync(fixture, token, discardChanges: true);
        var context = await worker.ReadAgentWritingContextAsync(page, null, token);
        var tools = LocalAgentDocumentTools.For(context).ToDictionary(t => t.Name);
        var chart = (await worker.AgentInspectAsync(page.Target, new { kind = "charts" }, token)).GetProperty("charts")[0];
        string Values(JsonElement item) => item.GetProperty("series")[1].GetProperty("values").GetRawText();
        string original = Values(chart);
        string[] values = ["5", "8", "13", "21"];
        Require(tools.ContainsKey("set_chart_data"), "a chart-only document advertises chart editing");
        var proposal = tools["set_chart_data"].Propose!(context, JsonSerializer.SerializeToElement(new { chart = 1, series = 2, values }));
        var review = new LocalAgentReview(context);
        review.Read();
        var entry = review.Propose(proposal);
        Require(review.Begin(entry) && context.Accepts(proposal), "chart proposal is bound to the source document");
        var result = await proposal.Operation!.ApplyAsync(worker, page, context, context.RangeFor(proposal)!, token);
        var changed = (await worker.AgentInspectAsync(result.Target, new { kind = "charts" }, token)).GetProperty("charts")[0];
        Require(Values(changed) == JsonSerializer.Serialize(values) &&
            chart.GetProperty("series")[0].GetRawText() == changed.GetProperty("series")[0].GetRawText(), "only the selected chart series changed");
        var saved = await worker.PrepareSaveAsync(result.Target, DocumentFormat.Hwpx, token);
        await worker.CancelSaveAsync(saved);
        var undo = await worker.UndoAsync(result.Target, token);
        Require(Values((await worker.AgentInspectAsync(undo.Target, new { kind = "charts" }, token)).GetProperty("charts")[0]) == original, "undo restores chart data");
        string temp = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.hwpx");
        try
        {
            await File.WriteAllBytesAsync(temp, saved.Bytes, token);
            var reopened = await worker.OpenAsync(temp, token, discardChanges: true);
            var restored = (await worker.AgentInspectAsync(reopened.Target, new { kind = "charts" }, token)).GetProperty("charts")[0];
            Require(Values(restored) == JsonSerializer.Serialize(values), "saved and reopened chart retains the new series");
        }
        finally { File.Delete(temp); }
        Console.WriteLine("chart-only HWPX, one series, save/reopen and undo passed");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
