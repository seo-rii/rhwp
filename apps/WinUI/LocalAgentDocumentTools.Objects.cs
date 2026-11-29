using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record LocalAgentObjectEdit(string Title, TextSelection Address, object Action)
    : LocalAgentOperation(Title)
{
    internal override TextSelection PreviewRange(TextSelection target) => Address;

    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, TextSelection range, CancellationToken token) =>
        worker.ApplyDocumentObjectAsync(page.Target, Address, Action, token);
}

internal sealed record LocalAgentFieldEdit(string Name, int? Occurrence, string Text) : LocalAgentOperation("누름틀 채우기")
{
    internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, TextSelection range, CancellationToken token)
    {
        var found = new List<uint>();
        int from = 0;
        while (true)
        {
            var fields = await worker.AgentInspectAsync(page.Target, new { kind = "fields", from }, token);
            foreach (var field in fields.GetProperty("fields").EnumerateArray())
                if (field.GetProperty("name").GetString() == Name) found.Add(field.GetProperty("id").GetUInt32());
            if (!fields.GetProperty("truncated").GetBoolean() || Occurrence is int n && found.Count >= n) break;
            int next = fields.GetProperty("nextFrom").GetInt32();
            if (next <= from) throw new InvalidDataException("누름틀 목록을 읽을 수 없습니다.");
            from = next;
        }
        int index = (Occurrence ?? 1) - 1;
        if (index >= found.Count || Occurrence is null && found.Count != 1)
            throw new InvalidDataException("누름틀 이름과 순번을 확인하세요.");
        return await worker.ApplyDocumentObjectAsync(page.Target, range, new { kind = "fillField", id = found[index], value = Text }, token);
    }
}

internal sealed record LocalAgentHeaderEdit(bool Header, string Text) : LocalAgentOperation(Header ? "머리말 변경" : "꼬리말 변경")
{
    internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, TextSelection range, CancellationToken token)
    {
        await worker.EnsureAgentEditorAsync(page.Target, range, token);
        return await worker.SetHeaderFooterTextAsync(page.Target, 0, Header, 0, [new(0, Text)], token);
    }
}

internal sealed record LocalAgentSelectEdit(TextSelection Match) : LocalAgentOperation("텍스트 선택")
{
    internal override TextSelection PreviewRange(TextSelection target) => Match;
    internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, TextSelection range, CancellationToken token)
    {
        await worker.EnsureAgentEditorAsync(page.Target, range, token);
        return await worker.SetSelectionAsync(page.Target, Match, token);
    }
}

// The editor owns the file picker and new tabs. Neither capability accepts a path from the model.
internal sealed record LocalAgentPictureChoice(TextPosition Anchor, bool AtEnd, double? WidthMm) : LocalAgentOperation("그림 선택 후 삽입")
{
    internal override TextSelection PreviewRange(TextSelection target) => new(Anchor, Anchor);
    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection range, CancellationToken token) => throw new InvalidOperationException("그림은 문서 창에서 선택해야 합니다.");

    internal async Task<EditResult> InsertChosenAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext source,
        TextSelection original, byte[] data, CancellationToken token)
    {
        var initial = AtEnd ? source.Targets?.FirstOrDefault(t => t.Range is not null)?.Range ?? original : original;
        await worker.EnsureAgentEditorAsync(page, initial, token);
        return await worker.InsertAddressedPictureAsync(page.Target, data, AtEnd, Anchor, WidthMm, token);
    }
}
internal sealed record LocalAgentNewTab(string Body) : LocalAgentOperation("새 문서 열기")
{
    internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection range, CancellationToken token) => throw new InvalidOperationException("새 문서는 문서 창에서 엽니다.");
}

internal static partial class LocalAgentDocumentTools
{
    static partial void AddObjectTools(List<LocalAgentMcpTool> tools)
    {
        object Text(int max, bool empty = false) => new { type = "string", minLength = empty ? 0 : 1, maxLength = max };
        var occurrence = ReadIndex(1);
        var targetId = Text(100);
        var find = Text(500);
        var after = find;
        var name = Text(100);
        var bodyText = Text(2000, true);
        var mm = new { type = "number", minimum = 1, maximum = 300 };
        Add("insert_hyperlink", "링크 추가", "Link the matching text to an http, https or mailto address.", new { find, occurrence, targetId, url = Text(2000) }, ["find", "url"]);
        Add("add_bookmark", "책갈피 추가", "Add a named bookmark at the beginning of the matching body text.", new { find, occurrence, targetId, name }, ["find", "name"]);
        Add("insert_field", "누름틀 추가", "Insert a named form field after the matching body text.", new { after, occurrence, targetId, name, guide = Text(200, true) }, ["after", "name"]);
        Add("fill_field", "누름틀 채우기", "Fill a named field from list_fields. Use occurrence when a name repeats.", new { name, occurrence, value = bodyText }, ["name", "value"]);
        Add("insert_footnote", "각주 추가", "Attach a footnote with text after a body text match.", new { find, occurrence, targetId, text = Text(2000) }, ["find", "text"]);
        Add("insert_equation", "수식 추가", "Insert a Hancom equation after a body text match, with optional point size.", new { after, occurrence, targetId, script = Text(2000), fontSize = new { type = "number", minimum = 5, maximum = 100 } }, ["after", "script"]);
        Add("insert_shape", "도형 추가", "Insert a rectangle, ellipse or line at the matched body text.", new { after, occurrence, targetId, shape = new { type = "string", @enum = new[] { "rectangle", "ellipse", "line" } }, widthMm = mm, heightMm = mm }, ["after", "shape"]);
        Add("insert_textbox", "글상자 추가", "Insert a text box containing one line of text at the matched body text.", new { after, occurrence, targetId, text = bodyText, widthMm = mm, heightMm = mm }, ["after", "text"]);
        Add("new_page_number", "쪽 번호 시작", "Restart page numbering at the body paragraph matching find.", new { find, occurrence, targetId, start = ReadIndex(1, 9999) }, ["find", "start"]);
        Add("set_chart_data", "차트 데이터 변경", "Replace the values of one chart series. Read list_charts first. Chart and series are one-based.",
            new { chart = occurrence, series = occurrence, values = new { type = "array", items = Text(32), minItems = 1, maxItems = 500 },
                labels = new { type = "array", items = Text(100,true), minItems = 1, maxItems = 500 } }, ["chart", "series", "values"]);
        Add("set_header_footer", "머리말·꼬리말 변경", "Set the first header or footer paragraph for both page sides of the first section.",
            new { kind = new { type = "string", @enum = new[] { "header", "footer" } }, text = bodyText }, ["kind", "text"]);
        Add("select_text", "텍스트 선택", "Select the exact text in the document after review.", new { find, occurrence, targetId }, ["find"]);
        tools.Add(new("insert_picture", "Ask the user to pick a local image on approval. Insert inline after exact text or at the document end. With read_context.supportsPictureCellAnchors, after also supports table or nested-table text. For an observed empty cell paragraph use position after with its targetId alone. Width in mm preserves aspect ratio and fits the containing text area.",
            WriteSchema(new { position = new { type = "string", @enum = new[] { "end", "after" } }, after, occurrence, targetId,
                purpose = Text(200, true), widthMm = new { type = "number", minimum = 5, maximum = 400 } }, "position"),
            c => c.Scope == "page" && c.CanInsertPictureAt, ProposePicture));
        Add("create_document", "새 문서 열기", "Open a new document in its own tab, optionally with up to 50 initial paragraphs. The current document stays open. Further edits belong to the new tab.",
            new { paragraphs = new { type = "array", items = bodyText, maxItems = 50 } }, []);

        void Add(string id, string label, string description, object properties, string[] required)
        {
            var schema = WriteSchema(properties, required);
            var fields = JsonSerializer.SerializeToElement(properties);
            tools.Add(new(id, description, schema, context => context.CanPropose, (context, args) =>
            {
                foreach (var p in args.EnumerateObject())
                    if (p.Name != "expectedSha256" && !fields.TryGetProperty(p.Name, out _)) throw new InvalidDataException($"Unknown argument: {p.Name}");
                foreach (var key in required)
                    if (!args.TryGetProperty(key, out _)) throw new InvalidDataException($"Missing argument: {key}");
                string Str(string key, int max = 2000, bool empty = false)
                {
                    var v = args.GetProperty(key);
                    if (v.ValueKind != JsonValueKind.String || v.GetString() is not { } t || t.Length > max ||
                        !empty && string.IsNullOrWhiteSpace(t) || t.Any(char.IsControl)) throw new InvalidDataException($"Invalid {key}.");
                    return t;
                }
                int N(string key, int max = int.MaxValue)
                {
                    var v = args.GetProperty(key);
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int i) || i < 1 || i > max) throw new InvalidDataException($"Invalid {key}.");
                    return i;
                }
                double Measurement(string key, double fallback, double min, double max)
                {
                    if (!args.TryGetProperty(key, out var v)) return fallback;
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double n) || !double.IsFinite(n) || n < min || n > max)
                        throw new InvalidDataException($"Invalid {key}.");
                    return n;
                }
                string[] Strings(string key, bool numeric)
                {
                    var v = args.GetProperty(key);
                    if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() is < 1 or > 500) throw new InvalidDataException($"Invalid {key}.");
                    return v.EnumerateArray().Select(x =>
                    {
                        if (x.ValueKind != JsonValueKind.String || x.GetString() is not { } s || s.Length > (numeric ? 32 : 100) || s.Any(char.IsControl))
                            throw new InvalidDataException($"Invalid {key}.");
                        if (numeric && (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n)))
                            throw new InvalidDataException("Chart values must be finite numbers.");
                        return s;
                    }).ToArray();
                }
                var occ = args.TryGetProperty("occurrence", out _) ? (int?)N("occurrence") : null;
                string? needle = args.TryGetProperty("after", out _) ? Str("after", 500) : args.TryGetProperty("find", out _) ? Str("find", 500) : null;
                if (needle is null && context.Scope == "page" && context.Targets?.FirstOrDefault(t => t.Range is not null) is not { }) throw new InvalidDataException("Missing document target.");
                LocalAgentTextTarget where;
                if (needle is null && context.Scope == "page" && !args.TryGetProperty("targetId", out _) && context.Caret is null)
                {
                    var first = context.Targets!.First(t => t.Range is not null);
                    where = new(first.Id, context.TextAt(first), first.Range!, first.Range!);
                }
                else where = ResolveTextTarget(context, args, needle, occ);
                var range = where.Match;
                string preview = label;
                LocalAgentOperation operation;
                object action;
                switch (id)
                {
                    case "create_document":
                        string body = "";
                        if (args.TryGetProperty("paragraphs", out var paragraphs))
                        {
                            if (paragraphs.ValueKind != JsonValueKind.Array || paragraphs.GetArrayLength() > 50) throw new InvalidDataException("Provide up to 50 paragraphs.");
                            body = string.Join("\n", paragraphs.EnumerateArray().Select(x =>
                                x.ValueKind == JsonValueKind.String && x.GetString() is { Length: <= 2000 } p && !p.Any(char.IsControl)
                                    ? p : throw new InvalidDataException("Provide one line per paragraph.")));
                            if (body.Length > LocalAgentCli.MaxSelectionLength) throw new InvalidDataException("The new document text is too long.");
                        }
                        preview = body.Length == 0 ? label : body;
                        operation = new LocalAgentNewTab(body); break;
                    case "select_text": operation = new LocalAgentSelectEdit(range); preview = needle!; break;
                    case "fill_field":
                        string field = Str("name", 100), value = Str("value", empty: true);
                        operation = new LocalAgentFieldEdit(field, occ, value); preview = $"{field} → {value}"; break;
                    case "set_header_footer":
                        var header = Str("kind") switch { "header" => true, "footer" => false, _ => throw new InvalidDataException("Invalid header/footer kind.") };
                        preview = Str("text", empty: true); operation = new LocalAgentHeaderEdit(header, preview); break;
                    default:
                        switch (id)
                        {
                            case "insert_hyperlink":
                                preview = Str("url"); if (!Uri.TryCreate(preview, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http" or "mailto")) throw new InvalidDataException("Use http, https or mailto.");
                                action = new { kind = "hyperlink", url = preview }; break;
                            case "add_bookmark": preview = Str("name",100); action = new { kind = "bookmark", name = preview }; break;
                            case "insert_field": preview = Str("name",100); action = new { kind = "field", name = preview, guide = args.TryGetProperty("guide", out _) ? Str("guide",200,true) : "" }; break;
                            case "insert_footnote": preview = Str("text"); action = new { kind = "footnote", text = preview }; break;
                            case "insert_equation": preview = Str("script"); action = new { kind = "equation", script = preview, fontSize = (uint)Math.Round(100*Measurement("fontSize",10,5,100)) }; break;
                            case "insert_shape":
                            case "insert_textbox":
                                string shape = id == "insert_textbox" ? "textBox" : Str("shape");
                                if (id == "insert_shape" && shape is not ("rectangle" or "ellipse" or "line")) throw new InvalidDataException("Unknown shape.");
                                preview = id == "insert_textbox" ? Str("text",empty:true) : shape;
                                action = new { kind = "shape", shape, text = id == "insert_textbox" ? preview : "",
                                    width = (uint)Math.Round(Measurement("widthMm", id=="insert_textbox"?60:30,1,300)*7200/25.4),
                                    height = (uint)Math.Round(Measurement("heightMm",shape=="line"?0:id=="insert_textbox"?20:15,shape=="line"?0:1,300)*7200/25.4) }; break;
                            case "new_page_number": int number = N("start",9999); action = new { kind = "pageNumber", number }; preview = $"{number}쪽"; break;
                            case "set_chart_data":
                                var values = Strings("values",true); var labels = args.TryGetProperty("labels",out _) ? Strings("labels",false) : null;
                                if (labels is not null && values.Length != labels.Length) throw new InvalidDataException("Provide a label for every value.");
                                int chart = N("chart"), series = N("series");
                                action = new { kind = "chartData", chart, series, values, labels }; preview = $"차트 {chart}, 계열 {series} · {string.Join(", ", values)}"; break;
                            default: throw new InvalidOperationException();
                        }
                        if (range.Anchor.CellPath.Length != 0 && id is not ("insert_hyperlink" or "set_chart_data")) throw new InvalidDataException("이 개체에는 본문 위치가 필요합니다.");
                        operation = new LocalAgentObjectEdit(label, range, action); break;
                }
                return new LocalAgentProposal(context.ComputeHash(), preview, where.Id) { Operation = operation };
            }));
        }
    }
    private static LocalAgentProposal ProposePicture(LocalAgentContext c, JsonElement args)
    {
        if (args.EnumerateObject().Any(p => p.Name is not ("position" or "after" or "occurrence" or "targetId" or "widthMm" or "purpose" or "expectedSha256")))
            throw new InvalidDataException("Unknown picture option. The user selects a local file on approval.");
        string? purpose = args.TryGetProperty("purpose", out var suppliedPurpose)
            ? suppliedPurpose.GetString() ?? throw new InvalidDataException("purpose must be text.") : null;
        if (purpose?.Length > 200 || purpose?.Any(char.IsControl) == true)
            throw new InvalidDataException("Use up to 200 characters for purpose.");
        double? width = args.TryGetProperty("widthMm", out var suppliedWidth) ? suppliedWidth.GetDouble() : null;
        if (width is double mm && (!double.IsFinite(mm) || mm < 5 || mm > 400))
            throw new InvalidDataException("widthMm must be 5..400.");

        string? id;
        TextPosition point;
        string description;
        string? placement = args.GetProperty("position").GetString();
        if (placement == "end")
        {
            if (args.TryGetProperty("after", out _) || args.TryGetProperty("occurrence", out _) || args.TryGetProperty("targetId", out _))
                throw new InvalidDataException("after, occurrence, and targetId apply only to position after.");
            point = c.LastBody ?? throw new InvalidDataException("The document end could not be verified.");
            id = LocalAgentContext.EndTarget;
            description = "문서 끝";
        }
        else if (placement == "after")
        {
            bool hasText = args.TryGetProperty("after", out var anchor);
            string? text = hasText ? anchor.GetString() : null;
            bool hasOccurrence = args.TryGetProperty("occurrence", out var occurrence);
            if (hasText && text is not { Length: > 0 and <= 500 } ||
                !hasText && (hasOccurrence || !args.TryGetProperty("targetId", out var observed) || observed.GetString() is not { Length: > 0 }))
                throw new InvalidDataException("Supply exact after text, or only the observed targetId of an empty table-cell paragraph.");
            var found = ResolveTextTarget(c, args, text, hasOccurrence ? occurrence.GetInt32() : null);
            point = found.Match.Focus;
            if (point.CellPath.Length != 0 && !c.CanInsertPictureAtCell)
                throw new InvalidDataException("This native editor cannot insert an addressed picture into a cell.");
            if (!hasText && (point.CellPath.Length == 0 || found.Text.Length != 0 || point.ScalarOffset != 0 ||
                found.Range.Anchor.ScalarOffset != 0 || !SameTextLeaf(found.Range.Anchor, point)))
                throw new InvalidDataException("A targetId by itself must identify an observed empty table-cell paragraph.");
            id = found.Id;
            description = hasText ? (point.CellPath.Length == 0 ? $"「{text}」 바로 뒤" : $"표 셀의 「{text}」 바로 뒤")
                : $"빈 표 셀 문단 · {id}";
        }
        else
        {
            throw new InvalidDataException("Choose document end or an observed position after text or in an empty table cell.");
        }
        string sizing = width is double value
            ? $"너비 {value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} mm" : "원본 크기";
        string preview = $"{description} · {sizing}" + (string.IsNullOrWhiteSpace(purpose) ? "" : $" · {purpose}");
        return new(c.ComputeHash(), preview, id) { Operation = new LocalAgentPictureChoice(point, placement == "end", width) };
    }

}

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task EnsureAgentEditorAsync(DocumentTarget expected, TextSelection range, CancellationToken token)
    {
        var info = await GetDocumentInfoAsync(expected, token);
        if (info.CompositionId is not null) throw new InvalidOperationException("입력 조합을 마친 뒤 적용하세요.");
        if (!info.Editing) await BeginEditAsync(expected, new(range.Anchor, range.Anchor), token);
    }
    internal async Task<EditResult> ApplyDocumentObjectAsync(DocumentTarget expected, TextSelection range, object action, CancellationToken token)
    {
        await EnsureAgentEditorAsync(expected, range, token);
        return await Dispatch(t => AdoptEditOutcome(expected, SubmitEditCommand(expected,
            new { command = "documentObjectAction", selection = range, action }, t)), token);
    }
}
