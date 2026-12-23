using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    private const int MaxAutomationNodes = 512;
    private const int MaxAutomationTextBytes = 512 * 1024;
    private const int MaxAutomationDepth = 8;
    private const int MaxPageBounds = 10_000;
    private const int MaxAutomationBatches = 8;
    private bool? accessibilitySnapshots;
    private bool accessibilityCellLayout;
    private bool accessibilityPageSnapshots;
    private bool accessibilitySemantics;
    private const int MaxAutomationRegions = 1_000;

    public Task<DocumentAutomationSnapshot?> GetAutomationDocumentAsync(PageInfo page,
        CancellationToken cancellation) => ReadAutomationAsync(page, pageScoped: false, cancellation);

    public Task<DocumentAutomationSnapshot?> GetAutomationPageAsync(PageInfo page,
        CancellationToken cancellation) => ReadAutomationAsync(page, pageScoped: true, cancellation);

    private Task<DocumentAutomationSnapshot?> ReadAutomationAsync(PageInfo page, bool pageScoped,
        CancellationToken cancellation) => Dispatch<DocumentAutomationSnapshot?>(token =>
    {
        if (accessibilitySnapshots is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            accessibilitySnapshots = HasCapability(capabilities.RootElement, "accessibilitySnapshots");
            accessibilityCellLayout = HasCapability(capabilities.RootElement, "accessibilityCellLayout");
            accessibilityPageSnapshots = HasCapability(capabilities.RootElement, "accessibilityPageSnapshots");
            accessibilitySemantics = HasCapability(capabilities.RootElement, "accessibilitySemantics");
        }

        if (accessibilitySnapshots != true || (pageScoped && !accessibilityPageSnapshots))
            return null;

        var request = new Dictionary<string, object>
        {
            ["includeCellLayout"] = accessibilityCellLayout,
            ["maxNodes"] = MaxAutomationNodes,
            ["maxTextBytes"] = MaxAutomationTextBytes,
            ["maxDepth"] = MaxAutomationDepth,
        };
        if (pageScoped)
        {
            request["page"] = page.Page;
            if (accessibilitySemantics)
                request["includeSemantics"] = true;
        }

        var paragraphs = new List<DocumentAutomationParagraph>();
        var regions = new List<DocumentAutomationRegion>();
        bool truncated = false;
        for (int batch = 1; ; batch++)
        {
            token.ThrowIfCancellationRequested();
            JsonElement reply = Submit(EnsureWorker(), new
            {
                op = "accessibility", target = page.Target, request,
            }, token);

            DocumentAutomationSnapshot part = ReadAutomationDocument(reply, page, pageScoped ? page.Page : null);
            paragraphs.AddRange(part.Paragraphs);
            regions.AddRange(part.Regions ?? []);
            truncated |= part.Truncated;
            if (part.NextNodeOffset is not { } next)
                break;
            if (batch == MaxAutomationBatches || next != paragraphs.Count)
            {
                truncated = true;
                break;
            }
            request["nodeOffset"] = next;
        }

        return new DocumentAutomationSnapshot(paragraphs, truncated, pageScoped ? page.Page : null,
            Regions: regions);
    }, cancellation);

    private static bool HasCapability(JsonElement report, string name) =>
        report.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    internal static DocumentAutomationSnapshot ReadAutomationDocument(JsonElement reply, PageInfo page,
        uint? expectedPage)
    {
        if (reply.GetProperty("kind").GetString() != "accessibility" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != page.Target)
            throw new InvalidDataException("Native 접근성 응답의 문서가 바뀌었습니다.");

        AutomationData snapshot = Read<AutomationData>(reply.GetProperty("snapshot"));
        if (snapshot.Revision != page.Target.Revision || snapshot.FontGeneration != page.FontGeneration ||
            snapshot.Page != expectedPage ||
            snapshot.Scope != "bodyAndTableCellText" || snapshot.Nodes is not { Length: <= MaxAutomationNodes })
            throw new InvalidDataException("Native 접근성 응답의 범위가 올바르지 않습니다.");

        var paragraphs = new List<DocumentAutomationParagraph>(snapshot.Nodes.Length);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int textBytes = 0;
        int boundsCount = 0;
        foreach (AutomationNode node in snapshot.Nodes)
        {
            if (node.Start?.CellPath is not { Length: <= MaxAutomationDepth } path ||
                node.Text is null || string.IsNullOrEmpty(node.Key) || !keys.Add(node.Key) ||
                node.Role != (path.Length == 0 ? "bodyParagraph" : "tableCellParagraph"))
                throw new InvalidDataException("Native 접근성 문단의 주소가 올바르지 않습니다.");

            textBytes += Encoding.UTF8.GetByteCount(node.Text);
            if (textBytes > MaxAutomationTextBytes)
                throw new InvalidDataException("Native 접근성 텍스트 한도를 초과했습니다.");

            DocumentAutomationCell[] cells = ReadCells(node.Start, depth =>
                depth == path.Length - 1 && node.CellLayout is { IsValid: true } ? node.CellLayout : null);

            CaretBounds[] bounds = ReadBounds(node.PageBounds);
            paragraphs.Add(new DocumentAutomationParagraph(node.Key, node.Text, node.TextComplete, cells, bounds,
                node.HeadingLevel, node.Marker));
        }

        if (snapshot.Regions is { Length: > MaxAutomationRegions })
            throw new InvalidDataException("Native 접근성 영역 한도를 초과했습니다.");
        var regions = new List<DocumentAutomationRegion>();
        foreach (AutomationRegion region in snapshot.Regions ?? [])
        {
            if (string.IsNullOrEmpty(region.Key) || !keys.Add(region.Key) || region.NodeIndex < 0 ||
                region.Items is null || region.Anchor is { Position.CellPath: null or { Length: > MaxAutomationDepth } })
                throw new InvalidDataException("Native 접근성 영역의 주소가 올바르지 않습니다.");

            DocumentAutomationCell[] cells = region.Anchor is { } anchor
                ? ReadCells(anchor.Position, depth => anchor.CellLayouts?.ElementAtOrDefault(depth) is { IsValid: true } grid
                    ? grid : null, anchor.CellLayouts?.Length)
                : [];
            regions.Add(new DocumentAutomationRegion(region.Key, region.Kind, region.NodeIndex, region.Label, cells,
                ReadBounds(region.PageBounds),
                [.. region.Items.Select(item => new DocumentAutomationRegionItem(item.Kind == "picture",
                    item.Text ?? "", ReadBounds(item.PageBounds)))], ReadForm(region)));
        }

        // Reaching a request limit is not an omission when the page continues.
        bool continues = snapshot.NextNodeOffset is not null && snapshot.Nodes.All(node => node.TextComplete) &&
            snapshot.Limitations is { } limitations && limitations.All(limit => limit is "nodeLimit" or "textLimit");
        return new DocumentAutomationSnapshot(paragraphs, !continues && (snapshot.Truncated || !snapshot.Complete),
            expectedPage, snapshot.NextNodeOffset, regions);

        CaretBounds[] ReadBounds(CaretBounds[]? bounds)
        {
            bounds ??= [];
            if (bounds.Length > MaxPageBounds - boundsCount || bounds.Any(bound =>
                !double.IsFinite(bound.X) || !double.IsFinite(bound.Y) || !double.IsFinite(bound.Width) ||
                !double.IsFinite(bound.Height) || bound.Width <= 0 || bound.Height <= 0))
                throw new InvalidDataException("Native 접근성 위치가 올바르지 않습니다.");
            boundsCount += bounds.Length;
            return bounds;
        }
    }

    private static DocumentAutomationForm? ReadForm(AutomationRegion region)
    {
        if (region.Form is not { } form)
            return null;
        if (!Enum.TryParse(form.Type, ignoreCase: true, out DocumentFormType type))
            throw new InvalidDataException("Native 양식 개체의 종류가 올바르지 않습니다.");
        return new DocumentAutomationForm(type, form.Value, form.Text, form.Enabled, form.ReadOnly, form.Password,
            form.Items ?? [], region.Anchor is { } anchor
                ? new DocumentFormAddress(anchor.Position, anchor.Control) : null);
    }

    /// One undoable edit. The text selection stays where it is.
    public Task<EditResult> SetFormControlAsync(DocumentTarget expected, DocumentFormAddress form, object change,
        CancellationToken cancellation) =>
        Dispatch(token => AdoptEditOutcome(expected,
            SubmitEditCommand(expected, new { command = "setFormControl", form, change }, token)), cancellation);

    /// A path can end in a text box, header or footer, which is no table: only the
    /// leading <paramref name="tables"/> steps are cells.
    private static DocumentAutomationCell[] ReadCells(TextPosition position, Func<int, GridCellData?> layout,
        int? tables = null)
    {
        var cells = new DocumentAutomationCell[Math.Min(position.CellPath.Length, tables ?? int.MaxValue)];
        string container = FormattableString.Invariant($"s{position.Section}/p{position.Paragraph}");
        for (int depth = 0; depth < cells.Length; depth++)
        {
            CellPathEntry entry = position.CellPath[depth];
            string tableKey = FormattableString.Invariant($"{container}/t{entry.Control}");
            string cellKey = FormattableString.Invariant($"{tableKey}/c{entry.Cell}");
            GridCellData? grid = layout(depth);
            cells[depth] = new DocumentAutomationCell(tableKey, cellKey, grid?.Row, grid?.Column,
                grid?.RowSpan, grid?.ColumnSpan, grid?.RowCount, grid?.ColumnCount);
            container = FormattableString.Invariant($"{cellKey}/p{entry.Paragraph}");
        }
        return cells;
    }

    private sealed record AutomationData(ulong Revision, ulong FontGeneration, string Scope, uint? Page,
        AutomationNode[] Nodes, bool Complete, bool Truncated, string[]? Limitations = null,
        int? NextNodeOffset = null, AutomationRegion[]? Regions = null);

    private sealed record AutomationNode(string Key, string Role, TextPosition Start, string Text,
        bool TextComplete, GridCellData? CellLayout, CaretBounds[]? PageBounds,
        int? HeadingLevel = null, string? Marker = null);

    private sealed record AutomationRegion(string Kind, string Key, int NodeIndex, AutomationAnchor? Anchor,
        string? Label, AutomationRegionItem[] Items, CaretBounds[]? PageBounds, AutomationForm? Form = null);

    private sealed record AutomationForm(string Type, int? Value, string? Text, bool Enabled, bool ReadOnly,
        bool Password, string[]? Items = null);

    private sealed record AutomationAnchor(TextPosition Position, uint Control, GridCellData[]? CellLayouts);

    private sealed record AutomationRegionItem(string Kind, string? Text, CaretBounds[]? PageBounds);

    private sealed record GridCellData(int Row, int Column, int RowSpan, int ColumnSpan,
        int RowCount, int ColumnCount)
    {
        public bool IsValid => Row >= 0 && Row < RowCount && RowSpan > 0 && RowSpan <= RowCount - Row &&
                               Column >= 0 && Column < ColumnCount && ColumnSpan > 0 &&
                               ColumnSpan <= ColumnCount - Column;
    }
}
