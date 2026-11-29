using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Rhwp.WinUI;

internal static class LocalAgentObjectSmoke
{
    internal static async Task RunAsync()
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
        }
        finally { await worker.CloseAsync(); }
    }
    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
