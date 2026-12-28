using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    private const int MaxHeaderFooterText = 4096;

    private static void AddHeaderFooterTools(List<LocalAgentMcpTool> tools)
    {
        var area = new { type = "string", @enum = new[] { "header", "footer" } };
        var paragraph = new { type = "integer", minimum = 0, description = "Zero-based paragraph index within the current page's header or footer." };
        var text = new { type = "string", maxLength = MaxHeaderFooterText };
        tools.Add(new("read_header_footer", "Read a header or footer paragraph on the captured page. Use nextParagraph to continue. An editable blank paragraph can be filled in.",
            new { type = "object", properties = new { area, paragraph }, required = new[] { "area" }, additionalProperties = false },
            HeaderFooterPage, Read: ReadHeaderFooterAsync));
        tools.Add(new("set_header_footer_text", "Propose replacing one editable header or footer paragraph on the captured page. Copy expectedText exactly from read_header_footer. The source definition may be inherited from another section and shared by multiple pages.",
            WriteSchema(new { area, paragraph, expectedText = text, text }, "area", "paragraph", "expectedText", "text"),
            c => c.CanPropose && HeaderFooterPage(c),
            (context, args) =>
            {
                string before = String(args, "expectedText");
                string after = BodyText(String(args, "text"), multiline: false);
                if (before.Length > MaxHeaderFooterText || after.Length > MaxHeaderFooterText || after.Contains('\ufffc') || before == after)
                    throw new InvalidDataException("Specify a different plain-text replacement of at most 4096 characters.");
                var anchor = FormatTarget(context, args, page: true, wholeDocument: true);
                return new(context.ComputeHash(), after, anchor.Id)
                {
                    Operation = new HeaderFooterTextOperation(IsHeader(args), HeaderFooterParagraph(args),
                        before, after, anchor.Id, Definition: null),
                };
            }));
    }

    private static bool HeaderFooterPage(LocalAgentContext context) =>
        context.Scope == "page" && context.Source is not null && context.FontGeneration is not null && context.PageNumber is > 0;

    private static void CheckHeaderFooterPage(PageInfo page, LocalAgentContext context)
    {
        if (!HeaderFooterPage(context) || page.Target != context.Source ||
            page.FontGeneration != context.FontGeneration || page.Page + 1 != context.PageNumber)
            throw new InvalidOperationException("The captured page has changed. Read the document again.");
    }

    private static bool IsHeader(JsonElement args) => String(args, "area") switch
    {
        "header" => true,
        "footer" => false,
        _ => throw new InvalidDataException("area must be header or footer."),
    };

    private static uint HeaderFooterParagraph(JsonElement args)
    {
        if (!args.TryGetProperty("paragraph", out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out uint index)) return index;
        throw new InvalidDataException("paragraph must be a nonnegative integer.");
    }

    private static NativeHeaderFooterParagraph GetHeaderFooterParagraph(NativeHeaderFooter definition, uint paragraph)
    {
        if (paragraph >= definition.Paragraphs.Length)
            throw new InvalidDataException("The header or footer paragraph does not exist.");
        return definition.Paragraphs[paragraph];
    }

    private static string HeaderFooterPages(byte applyTo) => applyTo switch
    {
        1 => "even",
        2 => "odd",
        _ => "both",
    };

    private static async Task<object> ReadHeaderFooterAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, JsonElement args, CancellationToken token)
    {
        CheckHeaderFooterPage(page, context);
        bool header = IsHeader(args);
        uint paragraph = HeaderFooterParagraph(args);
        var definition = await worker.GetHeaderFooterAsync(page, header, token);
        var item = GetHeaderFooterParagraph(definition, paragraph);
        int length = Math.Min(item.Text.Length, MaxHeaderFooterText);
        if (length < item.Text.Length && char.IsHighSurrogate(item.Text[length - 1]))
            length--;
        bool truncated = length < item.Text.Length;
        return new
        {
            page = page.Page + 1,
            area = header ? "header" : "footer",
            sourceSection = definition.Section + 1,
            appliesTo = HeaderFooterPages(definition.ApplyTo),
            paragraph,
            paragraphCount = definition.Paragraphs.Length,
            nextParagraph = paragraph + 1 < definition.Paragraphs.Length ? (uint?)(paragraph + 1) : null,
            text = item.Text[..length],
            editable = item.Editable && !truncated,
            truncated,
        };
    }

    private sealed record HeaderFooterTextOperation(bool Header, uint Paragraph, string Before, string After, string? TargetId,
        (uint Section, byte ApplyTo)? Definition) : LocalAgentOperation(Header ? "머리말 문단 편집" : "꼬리말 문단 편집")
    {
        internal override string DisplayBefore(string original) => Before;
        internal override string DisplayAfter(string replacement) => base.DisplayAfter(After);
        internal override string? DisplayLocation => Definition is { } definition
            ? $"{definition.Section + 1}구역 · {Label} {Paragraph + 1} · {definition.ApplyTo switch { 1 => "짝수 쪽", 2 => "홀수 쪽", _ => "양쪽" }}"
            : null;
        internal override IReadOnlyList<TextSelection> PreviewRanges(TextSelection target) => [];
        internal override string EmptyPreviewHint => "미리보기의 원문과 수정문에서 머리말 또는 꼬리말을 확인하세요.";
        internal override Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare =>
            Definition is null ? PrepareAsync : null;

        private async Task<NativeHeaderFooter> ReadEditableAsync(NativeWorkerDispatcher worker, PageInfo page,
            LocalAgentContext context, CancellationToken token)
        {
            CheckHeaderFooterPage(page, context);
            var definition = await worker.GetHeaderFooterAsync(page, Header, token);
            var item = GetHeaderFooterParagraph(definition, Paragraph);
            if (!item.Editable || item.Text != Before)
                throw new InvalidDataException("The header or footer paragraph is protected or differs from expectedText.");
            if (Definition is { } observed && (definition.Section != observed.Section || definition.ApplyTo != observed.ApplyTo))
                throw new InvalidOperationException("The source header or footer definition has changed.");
            return definition;
        }

        private async Task<object> PrepareAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            JsonElement args, CancellationToken token)
        {
            var observed = await ReadEditableAsync(worker, page, context, token);
            return new LocalAgentProposal(context.ComputeHash(), After, TargetId)
            {
                Operation = this with { Definition = (observed.Section, observed.ApplyTo) },
            };
        }

        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token)
        {
            if (Definition is null)
                throw new InvalidOperationException("The header or footer has not been checked for review.");
            var current = await ReadEditableAsync(worker, page, context, token);
            await worker.EnsureAgentEditorAsync(page, range, token);
            return await worker.SetHeaderFooterTextAsync(page.Target, current.Section, Header, current.ApplyTo,
                [new(Paragraph, After)], token);
        }
    }
}
