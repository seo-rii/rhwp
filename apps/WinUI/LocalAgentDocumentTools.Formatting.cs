using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    // Studio's public units and spelling are retained at the MCP boundary.
    private sealed record FormatField(string Key, string Label, string Type, double Min = 0, double Max = 0,
        string[]? Choices = null, string Unit = "")
    {
        internal object Schema => Choices is not null ? new { type = "string", @enum = Choices } : Type switch
        {
            "color" => new { type = "string", pattern = "^#[0-9a-fA-F]{6}$" },
            "string" => new { type = "string", minLength = 1, maxLength = (int)Max },
            "boolean" => new { type = "boolean" },
            _ => new { type = Type, minimum = Min, maximum = Max, description = Label + " " + Unit }
        };

        internal JsonNode Value(JsonElement value)
        {
            if (Type == "boolean" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return JsonValue.Create(value.GetBoolean())!;
            if ((Type == "integer" || Type == "number") && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out double n) && double.IsFinite(n) && n >= Min && n <= Max)
            {
                if (Type == "number") return JsonValue.Create(n)!;
                if (value.TryGetInt32(out int i)) return JsonValue.Create(i)!;
            }
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } s && !s.Any(char.IsControl))
            {
                if (Choices?.Contains(s, StringComparer.Ordinal) == true) return JsonValue.Create(s)!;
                if (Type == "color" && s.Length == 7 && s[0] == '#' && s.Skip(1).All(char.IsAsciiHexDigit))
                    return JsonValue.Create(s.ToLowerInvariant())!;
                if (Type == "string" && Choices is null && s.Length <= Max && !string.IsNullOrWhiteSpace(s))
                    return JsonValue.Create(s)!;
            }
            throw new InvalidDataException($"Invalid value for {Key}.");
        }
    }

    private static FormatField[] LetterFields =>
    [
        new("bold", "굵게", "boolean"), new("italic", "기울임", "boolean"), new("underline", "밑줄", "boolean"),
        new("strikethrough", "취소선", "boolean"), new("fontSize", "글자 크기", "number", 1, 300, Unit: "pt"),
        new("textColor", "글자색", "color"), new("highlightColor", "음영색", "color"),
        new("fontName", "글꼴", "string", Max: 100), new("charRatio", "장평", "integer", 50, 200, Unit: "%"),
        new("charSpacing", "자간", "integer", -50, 50, Unit: "%")
    ];
    private static FormatField[] ParagraphFields =>
    [
        new("alignment", "정렬", "string", Choices: ["left", "center", "right", "justify", "distribute"]),
        new("lineSpacing", "줄 간격", "integer", 50, 500, Unit: "%"), new("leftMargin", "왼쪽 여백", "number", 0, 400, Unit: "pt"),
        new("rightMargin", "오른쪽 여백", "number", 0, 400, Unit: "pt"), new("firstLineIndent", "첫 줄 들여쓰기", "number", -400, 400, Unit: "pt"),
        new("spaceBefore", "문단 위 간격", "number", 0, 400, Unit: "pt"), new("spaceAfter", "문단 아래 간격", "number", 0, 400, Unit: "pt")
    ];
    private static FormatField[] PaperFields =>
    [
        new("paper", "용지", "string", Choices: ["A4", "A3", "B4", "B5", "Letter", "Legal"]),
        new("orientation", "용지 방향", "string", Choices: ["portrait", "landscape"]),
        new("marginTop", "위 여백", "number", 0, 100, Unit: "mm"), new("marginBottom", "아래 여백", "number", 0, 100, Unit: "mm"),
        new("marginLeft", "왼쪽 여백", "number", 0, 100, Unit: "mm"), new("marginRight", "오른쪽 여백", "number", 0, 100, Unit: "mm")
    ];

    static partial void AddFormattingTools(List<LocalAgentMcpTool> tools)
    {
        tools.Add(FormatTool("format_text", "글자 모양", "Change character formatting on exactly the matched text.", LetterFields));
        tools.Add(FormatTool("format_paragraph", "문단 모양", "Change the paragraph containing the matched text.", ParagraphFields));
        tools.Add(FormatTool("set_list", "문단 목록", "Give the target paragraph a bullet or number, or clear its list.",
            [new("list", "목록", "string", Choices: ["bullet", "number", "none"])], required: ["list"]));
        tools.Add(FormatTool("apply_style", "문단 스타일", "Apply an existing paragraph style by its document name. Nested cells require read_context.supportsNestedCellParagraphStyles.",
            [new("style", "스타일", "string", Max: 100)], required: ["style"]));
        tools.Add(FormatTool("page_setup", "쪽 설정", "Change paper, orientation or margins for all document sections (default), or just the current section.",
            PaperFields, page: true));
        tools.Add(FormatTool("set_page_border", "쪽 테두리", "Change all four page border edges for all document sections (default), or the current section. Preserve each section's background and spacing.",
            [new("style", "선 종류", "string", Choices: ["solid", "dashed", "dotted", "double", "none"]),
             new("thicknessMm", "선 굵기", "number", 0.1, 5, Unit: "mm"), new("color", "선 색", "color")],
            page: true, required: ["style"]));
        tools.Add(FormatTool("set_columns", "단 설정", "Set equal-width text columns for all document sections (default), or the current section.",
            [new("count", "단 수", "integer", 1, 4), new("gapMm", "단 간격", "number", 0, 50, Unit: "mm")],
            page: true, required: ["count"]));
    }

    private static LocalAgentMcpTool FormatTool(string name, string label, string description, FormatField[] fields,
        bool page = false, string[]? required = null)
    {
        var properties = fields.ToDictionary(f => f.Key, f => f.Schema, StringComparer.Ordinal);
        properties["targetId"] = new { type = "string", description = "Editable target from the captured page, optional for the current selection." };
        if (page)
            properties["scope"] = new { type = "string", @enum = new[] { "document", "section" }, description = "Defaults to the whole document." };
        else
        {
            properties["find"] = new { type = "string", minLength = 1, maxLength = 500, description = "Exact text inside the captured editable target." };
            properties["occurrence"] = new { type = "integer", minimum = 1, description = "One-based match when the text repeats." };
        }
        return new(name, description, WriteSchema(properties, required ?? []), c => c.CanPropose, (context, args) =>
        {
            var options = new JsonObject();
            var summary = new List<string>();
            foreach (var item in args.EnumerateObject())
            {
                if (item.Name == "expectedSha256" || properties.ContainsKey(item.Name) &&
                    item.Name is "targetId" or "find" or "occurrence" or "scope") continue;
                var field = fields.FirstOrDefault(f => f.Key == item.Name) ?? throw new InvalidDataException($"Unknown {name} property {item.Name}.");
                if (options.ContainsKey(field.Key)) throw new InvalidDataException($"Duplicate {field.Key}.");
                JsonNode value = field.Value(item.Value);
                options.Add(field.Key, value);
                string display = field.Type == "boolean" ? (value.GetValue<bool>() ? "켬" : "끔") : value.ToString();
                summary.Add($"{field.Label} {display}{field.Unit}");
            }
            if (options.Count == 0 || (required ?? []).Any(k => !options.ContainsKey(k)))
                throw new InvalidDataException("Supply the required formatting properties.");
            string? scope = page && args.TryGetProperty("scope", out var specified) ? specified.GetString() : "document";
            if (scope is not ("section" or "document")) throw new InvalidDataException("scope must be section or document.");
            bool wholeDocument = page && scope == "document";
            var target = FormatTarget(context, args, page, wholeDocument);
            if (name == "apply_style" && target.Match.Anchor.CellPath.Length > 1 && !context.NestedCellParagraphStyles)
                throw new NotSupportedException("Update the native library to apply a paragraph style in a nested table cell.");
            var operation = new FormatOperation(label, name, target.Range, target.Match, options, wholeDocument);
            string location = wholeDocument ? "문서 전체" : page ? $"{target.Match.Anchor.Section + 1}구역" : label;
            return new(context.ComputeHash(), $"{location} · {string.Join(", ", summary)}", target.Id) { Operation = operation };
        });
    }

    private static LocalAgentTextTarget FormatTarget(LocalAgentContext context, JsonElement args, bool page, bool wholeDocument = false)
    {
        if (page && context.Scope == "page" && !args.TryGetProperty("targetId", out _))
        {
            var first = context.Targets?.FirstOrDefault(t => t.Range is not null)
                ?? throw new InvalidDataException("The captured page has no editable target.");
            if (!wholeDocument && context.Targets!.Any(t => t.Range is { } r && r.Anchor.Section != first.Range!.Anchor.Section))
                throw new InvalidDataException("This page contains multiple sections; supply a targetId.");
            args = JsonSerializer.SerializeToElement(new { targetId = first.Id });
        }
        string? find = args.TryGetProperty("find", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        if (args.TryGetProperty("find", out _) && (string.IsNullOrEmpty(find) || find.Length > 500))
            throw new InvalidDataException("find must be an exact, nonempty string up to 500 characters.");
        int? occurrence = null;
        if (args.TryGetProperty("occurrence", out var nth))
        {
            if (find is null || nth.ValueKind != JsonValueKind.Number || !nth.TryGetInt32(out int index) || index < 1)
                throw new InvalidDataException("Use a positive occurrence with exact find text.");
            occurrence = index;
        }
        return ResolveTextTarget(context, args, find, occurrence);
    }

    private static void VerifyFormatTarget(TextSelection original, TextSelection current)
    {
        bool Equal(TextPosition a, TextPosition b) => SameTextLeaf(a, b) && a.ScalarOffset == b.ScalarOffset && a.InlineAffinity == b.InlineAffinity;
        if (!Equal(original.Anchor, current.Anchor) || !Equal(original.Focus, current.Focus))
            throw new InvalidOperationException("제안한 본문 범위가 변경되었습니다.");
    }

    private static async Task ActivateFormatRange(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
        TextSelection match, bool select, CancellationToken token)
    {
        if (page.Target != context.Source || page.FontGeneration != context.FontGeneration ||
            context.PageNumber is uint number && page.Page + 1 != number)
            throw new InvalidOperationException("문서 또는 현재 쪽이 변경되었습니다.");
        NativeDocumentInfo info = await worker.GetDocumentInfoAsync(page.Target, token);
        if (info.FontGeneration != page.FontGeneration || info.CompositionId is not null)
            throw new InvalidOperationException("입력 또는 문서 배치가 변경되었습니다.");
        if (!info.Editing) await worker.BeginEditAsync(page.Target, match, token);
        else if (select) await worker.SetSelectionAsync(page.Target, match, token);
    }

    private sealed record FormatOperation(string Caption, string Tool, TextSelection Original, TextSelection Match, JsonObject Options, bool WholeDocument) : LocalAgentOperation(Caption)
    {
        internal override TextSelection PreviewRange(TextSelection target) => Match;

        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token)
        {
            bool section = Tool is "page_setup" or "set_page_border" or "set_columns";
            VerifyFormatTarget(Original, range);
            if (WholeDocument)
            {
                object change = Tool switch
                {
                    "page_setup" => new { kind = "paper", settings = PaperChanges(Options), minimumBody = Mm(30) },
                    "set_columns" => new { kind = "columns", columns = Columns(Options) },
                    _ => new { kind = "borderFill", properties = PageBorder(Options) }
                };
                await ActivateFormatRange(worker, page, context, Match, false, token);
                return await worker.SetDocumentPageLayoutAsync(page.Target, change, token);
            }
            if (section)
            {
                var setup = await worker.GetPageSetupAsync(page, token);
                if (setup.Section != Match.Anchor.Section || setup.Section != Match.Focus.Section)
                    throw new InvalidOperationException("현재 쪽의 구역과 제안한 구역이 다릅니다.");
                await ActivateFormatRange(worker, page, context, Match, false, token);
                return Tool switch
                {
                    "page_setup" => await worker.SetPageSetupAsync(page.Target, setup.Section, PaperSettings(setup.Settings, Options), token),
                    "set_columns" => await worker.SetPageColumnsAsync(page.Target, setup.Section, Columns(Options), token),
                    _ => await worker.SetPageBorderFillAsync(page.Target, setup.Section, PageBorder(Options), token)
                };
            }
            await ActivateFormatRange(worker, page, context, Match, true, token);
            if (Tool == "apply_style")
            {
                string wanted = Options["style"]!.GetValue<string>();
                var catalog = await worker.GetParagraphStylesAsync(page.Target, Match, token);
                var matches = catalog.Styles.Where(s => s.Name.Equals(wanted, StringComparison.Ordinal)).ToArray();
                if (matches.Length != 1) throw new InvalidOperationException($"문서에서 스타일 ‘{wanted}’을 고를 수 없습니다.");
                return await worker.ApplyParagraphStyleAsync(page.Target, matches[0].Id, token);
            }
            if (Tool == "set_list")
            {
                var (shape, editable) = await worker.ReadTextShapeAsync(page.Target, Match, false, token);
                if (!editable || shape["paragraph"] is not JsonObject paragraph || !paragraph.ContainsKey("numberingId"))
                    throw new InvalidOperationException("현재 문서 엔진에서 이 문단의 목록을 지정할 수 없습니다.");
            }
            var patch = Tool == "format_text" ? CharacterPatch(Options) : ParagraphPatch(Options);
            return await worker.FormatTextShapeAsync(page.Target, Match, false, Tool != "format_text", patch, token);
        }
    }

    private static JsonObject CharacterPatch(JsonObject values)
    {
        var patch = new JsonObject();
        foreach (var (key, v) in values)
        {
            if (key == "fontName") patch["fontSlotNames"] = JsonSerializer.SerializeToNode(Enumerable.Repeat(v!.GetValue<string>(), 7));
            else if (key == "fontSize") patch[key] = checked((int)Math.Round(v!.GetValue<double>() * 100, MidpointRounding.AwayFromZero));
            else if (key is not ("charRatio" or "charSpacing")) patch[key == "highlightColor" ? "shadeColor" : key] = v!.DeepClone();
        }
        if (values.ContainsKey("charRatio") || values.ContainsKey("charSpacing"))
        {
            var slot = new JsonObject();
            if (values["charRatio"] is { } ratio) slot["ratio"] = ratio.DeepClone();
            if (values["charSpacing"] is { } spacing) slot["spacing"] = spacing.DeepClone();
            patch["metricSlots"] = new JsonArray(Enumerable.Range(0, 7).Select(_ => slot.DeepClone()).ToArray());
        }
        return patch;
    }

    private static JsonObject ParagraphPatch(JsonObject values)
    {
        var patch = new JsonObject();
        foreach (var (key, v) in values)
        {
            if (key == "alignment") patch[key] = v!.DeepClone();
            else if (key == "lineSpacing") { patch[key] = v!.DeepClone(); patch["lineSpacingType"] = "Percent"; }
            else if (key == "list")
            {
                patch["headType"] = v!.GetValue<string>() switch { "number" => "Number", "bullet" => "Bullet", _ => "None" };
                if (v.GetValue<string>() != "none") patch["paraLevel"] = 0;
            }
            else
            {
                string name = key switch { "leftMargin" => "marginLeft", "rightMargin" => "marginRight", "firstLineIndent" => "indent",
                    "spaceBefore" => "spacingBefore", "spaceAfter" => "spacingAfter", _ => throw new InvalidDataException(key) };
                patch[name] = checked((int)Math.Round(v!.GetValue<double>() * 200, MidpointRounding.AwayFromZero));
            }
        }
        return patch;
    }

    private static uint Mm(double value) => checked((uint)Math.Round(value * 7200 / 25.4, MidpointRounding.AwayFromZero));

    private static NativePageColumns Columns(JsonObject values) => new(values["count"]!.GetValue<int>(), 0, true,
        checked((int)Mm(values["gapMm"]?.GetValue<double>() ?? 8)));

    private sealed record PaperPatch(uint? Width, uint? Height, bool? Landscape, uint? MarginLeft, uint? MarginRight,
        uint? MarginTop, uint? MarginBottom);

    private static PaperPatch PaperChanges(JsonObject values)
    {
        (uint? w, uint? h) = values["paper"]?.GetValue<string>() switch
        {
            "A4" => (Mm(210), Mm(297)), "A3" => (Mm(297), Mm(420)), "B4" => (Mm(257), Mm(364)),
            "B5" => (Mm(182), Mm(257)), "Letter" => (Mm(215.9), Mm(279.4)), "Legal" => (Mm(215.9), Mm(355.6)),
            _ => ((uint?)null, (uint?)null)
        };
        uint? Margin(string key) => values[key] is { } v ? Mm(v.GetValue<double>()) : null;
        return new(w, h, values["orientation"] is { } o ? o.GetValue<string>() == "landscape" : null,
            Margin("marginLeft"), Margin("marginRight"), Margin("marginTop"), Margin("marginBottom"));
    }

    private static NativePageSettings PaperSettings(NativePageSettings old, JsonObject values)
    {
        var patch = PaperChanges(values);
        var next = old with { Width = patch.Width ?? old.Width, Height = patch.Height ?? old.Height,
            Landscape = patch.Landscape ?? old.Landscape, MarginLeft = patch.MarginLeft ?? old.MarginLeft,
            MarginRight = patch.MarginRight ?? old.MarginRight, MarginTop = patch.MarginTop ?? old.MarginTop,
            MarginBottom = patch.MarginBottom ?? old.MarginBottom };
        long w = next.Landscape ? next.Height : next.Width, h = next.Landscape ? next.Width : next.Height;
        if (w - next.MarginLeft - next.MarginRight - next.MarginGutter < Mm(30) ||
            h - next.MarginTop - next.MarginBottom - next.MarginHeader - next.MarginFooter < Mm(30))
            throw new InvalidDataException("본문에 가로·세로 30 mm 이상 남도록 여백을 줄이세요.");
        return next;
    }

    private static IReadOnlyDictionary<string, object> PageBorder(JsonObject values)
    {
        int type = values["style"]!.GetValue<string>() switch { "solid" => 1, "dashed" => 2, "dotted" => 3, "double" => 8, _ => 0 };
        double thickness = values["thicknessMm"]?.GetValue<double>() ?? 0.12;
        double[] widths = [0.1, 0.12, 0.15, 0.2, 0.25, 0.3, 0.4, 0.5, 0.6, 0.7, 1, 1.5, 2, 3, 4, 5];
        int width = Enumerable.Range(0, widths.Length).MinBy(index => Math.Abs(widths[index] - thickness));
        var edge = new PageBorderEdge(type, width, values["color"]?.GetValue<string>() ?? "#000000");
        return new Dictionary<string, object> { ["borderLeft"] = edge, ["borderRight"] = edge, ["borderTop"] = edge, ["borderBottom"] = edge };
    }
}
