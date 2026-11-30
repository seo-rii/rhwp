using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    static partial void AddStyleCommands(List<LocalAgentEditorCommand> commands)
    {
        Add("format:emboss", "양각", "emboss");
        Add("format:engrave", "음각", "engrave");
        Add("format:outline", "외곽선", "outlineType");
        Pair("font-size", "글자 크기", "fontSize", 100);
        Pair("char-ratio", "장평", "ratios", 1);
        Pair("char-spacing", "자간", "spacings", 1);
        Pair("line-spacing", "줄 간격", "lineSpacing", 10);
        Add("format:toggle-numbering", "문단 번호 전환", "number");
        Add("format:toggle-bullet", "글머리표 전환", "bullet");
        // Studio's "level increase" promotes an outline, e.g. 개요 2 → 개요 1.
        Pair("level", "개요 수준", "outlineStyle", -1);

        void Add(string id, string label, string field, int delta = 0) => commands.Add(new(id, label,
            Apply: (worker, page, _, range, token) => AdjustStyle(worker, page, range, field, delta, token),
            Available: field is "emboss" or "engrave" ? ctx => ctx.CharacterReliefFormatting : null));
        void Pair(string command, string label, string field, int delta)
        {
            Add($"format:{command}-increase", $"{label} 높이기", field, delta);
            Add($"format:{command}-decrease", $"{label} 낮추기", field, -delta);
        }
    }

    private static async Task<EditResult> AdjustStyle(NativeWorkerDispatcher worker, PageInfo page, TextSelection range,
        string field, int delta, CancellationToken token)
    {
        if (field == "outlineStyle")
        {
            var catalog = await worker.GetParagraphStylesAsync(page.Target, range, token);
            static int Level(string? name)
            {
                if (name?.StartsWith("개요", StringComparison.Ordinal) != true) return 0;
                string suffix = name[2..].TrimStart();
                return suffix.Length == 1 && suffix[0] is >= '1' and <= '7' ? suffix[0] - '0' : 0;
            }
            int current = Level(catalog.Styles.SingleOrDefault(s => s.Id == catalog.CurrentStyleId)?.Name);
            int next = current + delta;
            var matches = catalog.Styles.Where(s => Level(s.Name) == next).ToArray();
            if (current == 0 || next is < 1 or > 7 || matches.Length != 1)
                throw new InvalidOperationException("문서에 해당 단계의 개요 스타일이 있어야 합니다.");
            return await worker.ApplyParagraphStyleAsync(page.Target, matches[0].Id, token);
        }

        bool paragraph = field is "lineSpacing" or "number" or "bullet";
        string key = field is "number" or "bullet" ? "headType" : field;
        var (values, editable) = await worker.ReadTextShapeAsync(page.Target, range, false, token);
        if (!editable) throw new InvalidOperationException("보호된 선택 영역입니다.");
        string group = paragraph ? "paragraph" : "character";
        JsonNode? From(JsonObject shape)
        {
            var property = shape[group]?[key];
            return field is "ratios" or "spacings" && property is JsonArray slots ? slots[0] : property;
        }
        var value = From(values);
        if (value is null && (!SameTextLeaf(range.Anchor, range.Focus) || range.Anchor.ScalarOffset != range.Focus.ScalarOffset || range.Anchor.InlineAffinity != range.Focus.InlineAffinity))
        {
            // The editor bases relative commands on its caret when the selection contains mixed runs.
            var caret = new TextSelection(range.Focus, range.Focus);
            await worker.SetSelectionAsync(page.Target, caret, token);
            try { value = From((await worker.ReadTextShapeAsync(page.Target, caret, false, token)).Values); }
            finally { await worker.SetSelectionAsync(page.Target, range, CancellationToken.None); }
        }
        if (value is null)
            throw new InvalidOperationException("현재 문서 엔진에서 이 서식의 기준값을 읽을 수 없습니다.");

        var patch = new JsonObject();
        switch (field)
        {
            case "emboss":
            case "engrave":
                bool enable = !value.GetValue<bool>();
                patch[field] = enable;
                if (enable) patch[field == "emboss" ? "engrave" : "emboss"] = false;
                break;
            case "outlineType":
                patch[field] = value.GetValue<int>() == 0 ? 1 : 0;
                break;
            case "fontSize":
                patch[field] = Math.Clamp(value.GetValue<int>() + delta, 100, 409600);
                break;
            case "ratios":
            case "spacings":
                bool ratio = field == "ratios";
                int metric = Math.Clamp(value.GetValue<int>() + delta, ratio ? 50 : -50, ratio ? 200 : 50);
                patch["metricSlots"] = new JsonArray(Enumerable.Range(0, 7)
                    .Select(_ => (JsonNode)new JsonObject { [ratio ? "ratio" : "spacing"] = metric }).ToArray());
                break;
            case "lineSpacing":
                patch[field] = Math.Clamp(value.GetValue<int>() + delta, 5, 500);
                patch["lineSpacingType"] = "Percent";
                break;
            case "number":
            case "bullet":
                if (values["paragraph"] is not JsonObject existing || !existing.ContainsKey("numberingId"))
                    throw new InvalidOperationException("현재 문서 엔진에서 목록 정의를 지정할 수 없습니다.");
                string heading = value.GetValue<string>();
                bool remove = field == "number" ? heading != "None" : heading == "Bullet";
                patch["headType"] = remove ? "None" : field == "number" ? "Number" : "Bullet";
                if (!remove) patch["paraLevel"] = 0;
                break;
            default:
                throw new InvalidOperationException("알 수 없는 편집 명령입니다.");
        }
        return await worker.FormatTextShapeAsync(page.Target, range, false, paragraph, patch, token);
    }
}
