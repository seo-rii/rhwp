using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    static partial void AddInsertionCommands(List<LocalAgentEditorCommand> commands)
    {
        commands.Add(new("edit:delete", "선택 영역 삭제",
            CanRun: (_, range) => !SameTextLeaf(range.Anchor, range.Focus) || range.Anchor.ScalarOffset != range.Focus.ScalarOffset || range.Anchor.InlineAffinity != range.Focus.InlineAffinity,
            Apply: (worker, page, _, range, token) => worker.WriteAgentTextAsync(page, range, "", token),
            Requires: "삭제할 텍스트 범위를 지정하세요."));
        commands.Add(new("insert:endnote", "미주 삽입", CanRun: (_, range) => CommandBodyCaret(range),
            Apply: (worker, page, _, range, token) => worker.ApplyDocumentObjectAsync(page.Target, range, new { kind = "endnote" }, token),
            Requires: "미주를 삽입할 본문 커서를 지정하세요."));

        (string Id, string Label, byte Field)[] fields =
        [
            ("page:insert-field-pagenum", "현재 쪽 번호", 1),
            ("page:insert-field-totalpage", "전체 쪽 수", 2),
            ("page:insert-field-filename", "파일 이름", 3),
        ];
        foreach (var (id, label, field) in fields)
            commands.Add(new(id, label, PrepareArguments: args =>
            {
                if (!args.TryGetProperty("headerFooter", out var target) || target.ValueKind != JsonValueKind.String ||
                    target.GetString() is not ("header" or "footer"))
                    throw new InvalidDataException("headerFooter에 header 또는 footer를 지정하세요.");
                return new HeaderFooterFieldOperation(label, field, target.GetString() == "header",
                    ReadOffset(args, "paragraph"), ReadOffset(args, "offset"));
            }));

        static uint ReadOffset(JsonElement args, string key)
        {
            if (!args.TryGetProperty(key, out var value)) return 0;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out uint index)) return index;
            throw new InvalidDataException($"{key}에는 0 이상의 정수를 지정하세요.");
        }
    }

    private sealed record HeaderFooterFieldOperation(string Name, byte Field, bool Header, uint Paragraph, uint Offset)
        : LocalAgentOperation($"{(Header ? "머리말" : "꼬리말")} {Paragraph + 1UL}문단 {Offset} 위치에 {Name} 삽입")
    {
        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
            LocalAgentContext context, TextSelection range, CancellationToken token)
        {
            var target = await worker.GetHeaderFooterAsync(page, Header, token);
            return await worker.ApplyDocumentObjectAsync(page.Target, range, new
            {
                kind = "headerFooterField", target.Section, isHeader = Header, target.ApplyTo,
                paragraph = Paragraph, offset = Offset, field = Field,
            }, token);
        }
    }
}
