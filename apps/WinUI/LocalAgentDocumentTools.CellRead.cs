using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    private static void AddCellParagraphRead(List<LocalAgentMcpTool> tools)
    {
        var properties = new
        {
            targetId = new { type = "string", description = "An editable paragraph ID from read_context in the cell to read." },
            expectedSha256 = new { type = "string", description = "The sha256 returned by read_context." },
            paragraph = ReadIndex(0), offset = ReadIndex(0), count = ReadIndex(1, 2048),
        };
        tools.Add(new("read_cell_paragraph",
            "Read one paragraph in the same physical cell as targetId, including nested cells. The zero-based paragraph defaults to the observed paragraph. " +
            "Offset and count use Unicode scalars. Pass next as the arguments to continue. The native reader accepts paragraphs up to 32,768 UTF-16 units.",
            new { type = "object", properties, required = new[] { "targetId", "expectedSha256" }, additionalProperties = false },
            c => c.Scope == "page" && c.CanSearchDocumentLeaf && c.Targets?.Any(t => t.Range?.Anchor.CellPath.Length > 0) == true,
            Read: ReadCellParagraphAsync));
    }

    private static async Task<object> ReadCellParagraphAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, JsonElement args, CancellationToken token)
    {
        string? expectedSha256 = args.GetProperty("expectedSha256").GetString();
        if (context.Scope != "page" || !context.CanSearchDocumentLeaf || context.Source != page.Target ||
            context.FontGeneration != page.FontGeneration || context.PageNumber != page.Page + 1 || expectedSha256 != context.ComputeHash())
            throw new InvalidOperationException("The observed page has changed. Read the context again.");
        string? targetId = args.GetProperty("targetId").GetString();
        var range = context.Targets?.FirstOrDefault(t => t.Id == targetId)?.Range;
        if (range is null || range.Anchor.CellPath.Length == 0 || !SameTextLeaf(range.Anchor, range.Focus))
            throw new InvalidDataException("Choose a cell paragraph targetId from read_context.");

        var path = range.Anchor.CellPath.ToArray();
        uint paragraph = args.TryGetProperty("paragraph", out var p) ? p.GetUInt32() : path[^1].Paragraph;
        int offset = args.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
        int count = args.TryGetProperty("count", out var n) ? n.GetInt32() : 2048;
        if (offset < 0 || count is < 1 or > 2048)
            throw new InvalidDataException("Use a nonnegative offset and a count of 1 to 2048.");
        path[^1] = path[^1] with { Paragraph = paragraph };
        var position = range.Anchor with { CellPath = path, ScalarOffset = 0, InlineAffinity = 0 };
        var leaf = await worker.AgentInspectAsync(page.Target, new { kind = "textLeaf", position }, token);
        int length = leaf.GetProperty("length").GetInt32();
        if (offset > length) throw new InvalidDataException("Offset is past the end of this paragraph.");
        int end = offset + Math.Min(count, length - offset);
        string original = leaf.GetProperty("text").GetString()!;
        string text = original[PageEditText.Utf16Offset(original, (uint)offset)..PageEditText.Utf16Offset(original, (uint)end)];
        var next = end < length ? new { targetId, paragraph, offset = end, count, expectedSha256 } : null;
        return new { targetId, paragraph, offset, length, text, next };
    }
}
