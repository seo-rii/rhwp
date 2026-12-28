using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    private static object ReadIndex(int min, int max = int.MaxValue) => new { type = "integer", minimum = min, maximum = max };

    static partial void AddReadTools(List<LocalAgentMcpTool> tools)
    {
        var index = ReadIndex(0);
        var from = new { from = index };
        Add("get_document_info", "Get the page count, body boundaries and paragraph count of each section of the open document.", new { }, []);
        Add("get_outline", "Read numbered outline headings with their text and page. Continue at nextFrom.", from, []);
        Add("list_fields", "Read form field IDs, names, types, guides and current values. Continue at nextFrom.", from, []);
        Add("list_charts", "Read charts, series, category labels and values. Chart and series numbers start at 1.", from, []);
        Add("read_page_text", "Read a rendered page including table cells. The page number starts at 1. Continue with nextOffset.", new { page = ReadIndex(1), offset = index }, ["page"]);
        var origin = new { type = "number", minimum = 0, exclusiveMaximum = 1 };
        var extent = new { type = "number", exclusiveMinimum = 0, maximum = 1 };
        var region = new { type = "object", properties = new { x = origin, y = origin, width = extent, height = extent },
            required = new[] { "x", "y", "width", "height" }, additionalProperties = false };
        tools.Add(new("read_page_image", "View a page of the open document as a PNG. Page numbers start at 1. For small text, figures or table details, supply a region in fractions of the page from its top-left corner. The entire region must be inside the page.",
            new { type = "object", properties = new { page = ReadIndex(1), region }, required = new[] { "page" }, additionalProperties = false },
            c => c.Scope == "page" && c.Source is not null && c.FontGeneration is not null, Read: LocalAgentPageImage.ReadAsync));
        tools.Add(new("get_page_layout", "Read paper size, orientation, margins, columns, border and background for the captured page. Paper measurements are in millimeters.",
            new { type = "object", properties = new { }, additionalProperties = false },
            c => c.Scope == "page" && c.Source is not null && c.FontGeneration is not null && c.PageNumber is > 0,
            Read: async (worker, page, context, args, token) =>
            {
                if (args.EnumerateObject().Any())
                    throw new InvalidDataException("get_page_layout takes no arguments.");
                if (page.Target != context.Source || page.FontGeneration != context.FontGeneration ||
                    page.Page + 1 != context.PageNumber)
                    throw new InvalidOperationException("The captured page has changed. Read the document again.");

                NativePageSetup setup = await worker.GetPageSetupAsync(page, token);
                NativePageSettings paper = setup.Settings;
                NativePageBorderFill? border = await worker.SupportsPageBorderFillAsync(token)
                    ? await worker.GetPageBorderFillAsync(page, token) : null;
                if (border is not null && border.Section != setup.Section)
                    throw new InvalidDataException("Page layout responses refer to different sections.");
                static double Millimeters(double value) => Math.Round(value * 25.4 / 7200, 2);
                return new
                {
                    page = page.Page + 1, section = setup.Section + 1,
                    widthMm = Millimeters(paper.Width), heightMm = Millimeters(paper.Height),
                    paper.Landscape, paper.Binding,
                    marginsMm = new
                    {
                        left = Millimeters(paper.MarginLeft), right = Millimeters(paper.MarginRight),
                        top = Millimeters(paper.MarginTop), bottom = Millimeters(paper.MarginBottom),
                        header = Millimeters(paper.MarginHeader), footer = Millimeters(paper.MarginFooter),
                        gutter = Millimeters(paper.MarginGutter),
                    },
                    columns = setup.Columns is { } columns
                        ? new { columns.Count, columns.Kind, columns.SameWidth, gapMm = Millimeters(columns.Gap) } : null,
                    borderAndBackground = border?.Properties,
                };
            }));
        Add("read_paragraphs", "Read body paragraphs in document order. Indexes and offsets are zero-based Unicode scalars. Continue with nextFrom and nextOffset.",
            new { section = index, from = index, count = ReadIndex(1, 50), offset = index }, ["section", "from", "count"]);
        Add("get_selection", "Read the text and range selected when the user sent the message.", new { }, []);
        Add("search_text", "Search the open document for text, including table cells. Returns addressed ranges with zero-based Unicode scalar offsets.",
            new { query = new { type = "string", minLength = 1, maxLength = 256 }, caseSensitive = new { type = "boolean" }, maxResults = ReadIndex(1, 50) }, ["query"]);

        tools.Add(new("get_paragraph_styles", "Read the current paragraph style ID and existing named styles for an observed paragraph. For nested table cells check read_context.supportsNestedCellParagraphStyles.",
            new { type = "object", properties = new { targetId = new { type = "string", description = "Editable paragraph id from read_context; omit for the active caret or selected paragraph." } },
                additionalProperties = false }, c => c.CanPropose && c.CanReadParagraphStyles,
            Read: async (worker, page, context, args, token) =>
            {
                var range = ResolveTextTarget(context, args).Range;
                if (!SameTextLeaf(range.Anchor, range.Focus))
                    throw new InvalidDataException("Choose a single paragraph to read its style.");
                if (range.Anchor.CellPath.Length > 1 && !context.NestedCellParagraphStyles)
                    throw new NotSupportedException("Update the native library to read paragraph styles in a nested table cell.");
                return await worker.AgentInspectAsync(page.Target, new { kind = "paragraphStyles", position = range.Anchor }, token);
            }));

        void Add(string name, string description, object properties, string[] required)
        {
            string[] allowed = JsonSerializer.SerializeToElement(properties).EnumerateObject().Select(p => p.Name).ToArray();
            tools.Add(new(name, description, new { type = "object", properties, required, additionalProperties = false },
                context => context.Source is not null, Read: async (worker, page, context, args, token) =>
                {
                    if (args.EnumerateObject().Any(p => !allowed.Contains(p.Name)) || required.Any(k => !args.TryGetProperty(k, out _)))
                        throw new InvalidDataException("문서 읽기 도구의 인수가 올바르지 않습니다.");
                    int Number(string key, int fallback, int min = 0, int max = int.MaxValue)
                    {
                        if (!args.TryGetProperty(key, out var v)) return fallback;
                        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int value) || value < min || value > max)
                            throw new InvalidDataException($"{key} 값이 범위를 벗어났습니다.");
                        return value;
                    }
                    if (name == "get_selection")
                    {
                        return new { selected = context.Scope == "selection", text = context.Scope == "selection" ? context.Text : "",
                            range = context.SelectedRange, truncated = context.Scope == "selection" && context.Truncated };
                    }
                    if (name == "search_text")
                    {
                        var query = args.GetProperty("query");
                        if (query.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(query.GetString())) throw new InvalidDataException("검색어가 필요합니다.");
                        bool sensitive = args.TryGetProperty("caseSensitive", out var flag) && flag.ValueKind switch
                        {
                            JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new InvalidDataException("caseSensitive는 boolean입니다.")
                        };
                        var result = await worker.SearchAsync(page.Target, query.GetString()!, sensitive, token, Number("maxResults", 50, 1, 50));
                        return new { hits = result.Matches, truncated = result.Truncated, omittedContent = result.OmittedContent };
                    }
                    object request = name switch
                    {
                        "get_document_info" => new { kind = "info" },
                        "get_outline" => new { kind = "outline", from = Number("from", 0) },
                        "list_fields" => new { kind = "fields", from = Number("from", 0) },
                        "list_charts" => new { kind = "charts", from = Number("from", 0) },
                        "read_page_text" => new { kind = "page", page = Number("page", 1, 1), offset = Number("offset", 0) },
                        "read_paragraphs" => new { kind = "paragraphs", section = Number("section", 0), from = Number("from", 0),
                            count = Number("count", 1, 1, 50), offset = Number("offset", 0) },
                        _ => throw new InvalidOperationException(),
                    };
                    return await worker.AgentInspectAsync(page.Target, request, token);
                }));
        }
    }
}

internal sealed partial class NativeWorkerDispatcher
{
    internal Task<JsonElement> AgentInspectAsync(DocumentTarget expected, object query, CancellationToken cancellation) =>
        Dispatch(token =>
        {
            var response = Submit(EnsureWorker(), new { op = "agentInspect", target = expected, query }, token);
            RequireSearchTarget(response, "agentInspection", expected);
            return response.GetProperty("data").Clone();
        }, cancellation);
}
