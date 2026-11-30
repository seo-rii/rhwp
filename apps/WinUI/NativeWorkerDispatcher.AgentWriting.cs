using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task<LocalAgentContext> ReadAgentWritingContextAsync(PageInfo page, TextPosition? caret,
        CancellationToken cancellation)
    {
        LocalAgentContext context = LocalAgentContext.FromPage(page, await GetAgentPageAsync(page, cancellation), caret);
        var features = await Dispatch(_ =>
        {
            using var report = ReadSuccess(RhwpNative.SessionCapabilities());
            bool Has(string name) => HasCapability(report.RootElement, name);
            return (PageAuthoring: Has("agentPageAuthoring"), Inspect: Has("agentDocumentInspection"), Leaf: Has("agentTextLeaf") && Has("workerTextSearch"),
                BodyParagraphs: Has("insertBodyParagraphs"), CellParagraphs: Has("pasteCellParagraphRange"),
                InsertCellParagraphs: Has("insertCellParagraphs"), NestedStyles: Has("nestedCellParagraphStyles"),
                Styles: Has("agentParagraphStyles"),
                Relief: Has("characterReliefFormatting"), Tables: Has("addressedTableEdits"),
                DeleteTable: Has("deleteTableAndPictureObjects"), DeleteNestedTable: Has("nestedTableObjectDeletion"),
                Pictures: Has("insertPictureAt"), CellPictures: Has("insertPictureAtCell"),
                CellTables: Has("insertTableAtCell"), NestedGrid: Has("nestedTableGridEditing"), Delete: Has("deleteBodyParagraph"),
                ReplaceAll: Has("replaceAllMatches") && Has("workerTextSearch"));
        }, cancellation);
        context = context with { CanAuthorPages = features.PageAuthoring, AddressedTableEdits = features.Tables, CanInsertPictureAt = features.Pictures, CanDeleteBodyParagraph = features.Delete, CanReplaceAll = features.ReplaceAll,
            CanInsertPictureAtCell = features.CellPictures, CanInsertTableAtCell = features.CellTables, CanEditNestedTableGrid = features.NestedGrid,
            CanDeleteTableObject = features.DeleteTable, CanDeleteNestedTableObject = features.DeleteTable && features.DeleteNestedTable,
            CanWriteCellParagraphs = features.CellParagraphs, CanInsertBodyParagraphs = features.BodyParagraphs,
            CanInsertCellParagraphs = features.InsertCellParagraphs, CanReadParagraphStyles = features.Styles, NestedCellParagraphStyles = features.NestedStyles,
            CanSearchDocumentLeaf = features.Leaf, CharacterReliefFormatting = features.Relief };
        if (features.Inspect)
        {
            var info = await AgentInspectAsync(page.Target, new { kind = "info" }, cancellation);
            TextPosition? ReadEnd(string name) => info.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
                ? Read<TextPosition>(value) : null;
            return context with { FirstBody = ReadEnd("firstBody"), LastBody = ReadEnd("lastBody") };
        }
        // This complete one-page snapshot proves both document boundaries, even with an older DLL.
        if (!context.Truncated && page.PageCount == 1 && context.Targets is
            [{ Range: { Anchor: { Section: 0, Paragraph: 0, ScalarOffset: 0, CellPath.Length: 0 } start,
                        Focus: { Section: 0, Paragraph: 0, CellPath.Length: 0 } end } }])
            return context with { FirstBody = start, LastBody = end };
        return context;
    }

    internal Task<LocalAgentContext> ReadAgentSelectionFeaturesAsync(LocalAgentContext context, CancellationToken cancellation) => Dispatch(_ =>
    {
        using var report = ReadSuccess(RhwpNative.SessionCapabilities());
        bool deleteTable = HasCapability(report.RootElement, "deleteTableAndPictureObjects");
        return context with { CanAuthorPages = HasCapability(report.RootElement, "agentPageAuthoring"),
            CanWriteCellParagraphs = HasCapability(report.RootElement, "pasteCellParagraphRange"),
            CanInsertCellParagraphs = HasCapability(report.RootElement, "insertCellParagraphs"),
            CanDeleteTableObject = deleteTable, CanDeleteNestedTableObject = deleteTable && HasCapability(report.RootElement, "nestedTableObjectDeletion"),
            CanReadParagraphStyles = HasCapability(report.RootElement, "agentParagraphStyles"),
            NestedCellParagraphStyles = HasCapability(report.RootElement, "nestedCellParagraphStyles"),
            CharacterReliefFormatting = HasCapability(report.RootElement, "characterReliefFormatting") };
    }, cancellation);
    internal Task<bool> SupportsAgentExplicitPasteAsync(CancellationToken token) => AgentCapabilityAsync("pasteTextRange", token);

    internal async Task EnsureAgentEditorAsync(PageInfo page, TextSelection range, CancellationToken token)
    {
        var info = await GetDocumentInfoAsync(page.Target, token);
        if (info.FontGeneration != page.FontGeneration || info.CompositionId is not null)
            throw new InvalidOperationException("쪽 배치 또는 입력 상태가 바뀌었습니다. 다시 읽어 주세요.");
        if (!info.Editing) await BeginEditAsync(page.Target, range, token);
    }

    internal async Task<EditResult> InsertAgentBodyParagraphsAsync(PageInfo page, LocalAgentContext context,
        string position, TextPosition anchor, string[] paragraphs, string? style, CancellationToken token)
    {
        // Opening a form can leave the editor without an active caret. A table-owning body
        // boundary is structural. Begin at an independently verified editable leaf so undo
        // never has to recreate a fictitious scalar selection inside the table control.
        var seed = context.Targets?.FirstOrDefault(t => t.Range is not null)?.Range?.Anchor
            ?? throw new InvalidOperationException("이 문서에서 편집을 시작할 수 있는 본문이나 셀 위치를 확인할 수 없습니다.");
        await EnsureAgentEditorAsync(page, new(seed, seed), token);
        return await Dispatch(t => AdoptEditOutcome(page.Target, SubmitEditCommand(page.Target,
            new { command = "insertBodyParagraphs", position, anchor, paragraphs, style }, t)), token);
    }

    internal async Task<EditResult> InsertAgentCellParagraphsAsync(PageInfo page, TextPosition anchor,
        string[] paragraphs, string? style, CancellationToken token)
    {
        await EnsureAgentEditorAsync(page, new(anchor, anchor), token);
        return await Dispatch(t => AdoptEditOutcome(page.Target, SubmitEditCommand(page.Target,
            new { command = "insertCellParagraphs", anchor, paragraphs, style }, t)), token);
    }

    internal async Task<EditResult> DeleteAgentParagraphAsync(PageInfo page, TextSelection range, CancellationToken token)
    {
        await EnsureAgentEditorAsync(page, range, token);
        return await Dispatch(t => AdoptEditOutcome(page.Target, SubmitEditCommand(page.Target,
            new { command = "deleteBodyParagraph", selection = range }, t)), token);
    }

    private Task<bool> AgentCapabilityAsync(string name, CancellationToken cancellation) => Dispatch(_ =>
    {
        using var capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(capabilities.RootElement, name);
    }, cancellation);

    internal async Task<EditResult> WriteAgentTextAsync(PageInfo page, TextSelection range, string text,
        CancellationToken token)
    {
        var info = await GetDocumentInfoAsync(page.Target, token);
        if (info.FontGeneration != page.FontGeneration || info.CompositionId is not null)
            throw new InvalidOperationException("쪽 배치 또는 입력 상태가 바뀌었습니다. 다시 읽어 주세요.");
        bool multiline = text.Contains('\n');
        bool explicitPaste = multiline && await AgentCapabilityAsync("pasteTextRange", token);
        if (multiline && !explicitPaste && info.Editing && (info.Selection is not { } selected ||
            !Same(selected.Anchor, range.Anchor) || !Same(selected.Focus, range.Focus)))
            throw new NotSupportedException("현재 커서 밖의 여러 문단을 편집하려면 네이티브 라이브러리를 업데이트하세요.");
        if (!info.Editing) await BeginEditAsync(page.Target, range, token);
        if (multiline && !explicitPaste) return await PasteTextAsync(page.Target, text, token);
        return await ApplyEdit(page.Target, new { op = multiline ? "pasteTextRange" : "replaceRange",
            target = page.Target, selection = range, text }, token);

        static bool Same(TextPosition a, TextPosition b) => LocalAgentDocumentTools.SameTextLeaf(a, b) && a.ScalarOffset == b.ScalarOffset && a.InlineAffinity == b.InlineAffinity;
    }
}
