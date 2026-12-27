namespace Rhwp.WinUI;

internal sealed record DocumentAutomationSnapshot(
    IReadOnlyList<DocumentAutomationParagraph> Paragraphs,
    bool Truncated,
    uint? Page = null,
    int? NextNodeOffset = null,
    IReadOnlyList<DocumentAutomationRegion>? Regions = null);

/// One laid-out page in the automation tree and its unscaled document origin.
internal sealed record DocumentAutomationPage(DocumentAutomationSnapshot Snapshot, double Left, double Top);

internal sealed record DocumentAutomationParagraph(
    string Key,
    string Text,
    bool TextComplete,
    IReadOnlyList<DocumentAutomationCell> CellPath,
    IReadOnlyList<CaretBounds> PageBounds,
    int? HeadingLevel = null,
    string? Marker = null)
{
    // Page-scoped runs can identify their owning paragraph even when scalar editing is unsupported.
    internal TextPosition? Address { get; init; }
    internal TextSelection? Range { get; init; }
    internal uint? StartPage { get; init; }
    internal uint? EndPage { get; init; }
}

/// Headers, notes, text boxes, captions, pictures and equations. NodeIndex is
/// the number of paragraphs read before the region.
internal sealed record DocumentAutomationRegion(
    string Key,
    string Kind,
    int NodeIndex,
    string? Label,
    IReadOnlyList<DocumentAutomationCell> CellPath,
    IReadOnlyList<CaretBounds> PageBounds,
    IReadOnlyList<DocumentAutomationRegionItem> Items,
    DocumentAutomationForm? Form = null)
{
    internal string Name => Kind switch
    {
        "masterPage" => "바탕쪽",
        "header" => "머리말",
        "footer" => "꼬리말",
        "footnotes" => "각주",
        "endnotes" => "미주",
        "noteReference" => "주석 번호",
        "textBox" => "글상자",
        "caption" => "캡션",
        "table" => "표 설명",
        "picture" => "그림",
        "equation" => "수식",
        "drawing" => "그리기 개체",
        "form" => "양식 개체",
        _ => "개체",
    };
}

internal enum DocumentFormType { PushButton, CheckBox, ComboBox, RadioButton, Edit }

/// The state of a form control. A password arrives masked. A control without an
/// address is read-only.
internal sealed record DocumentAutomationForm(DocumentFormType Type, int? Value, string? Text, bool Enabled,
    bool ReadOnly, bool Password, IReadOnlyList<string> Items, DocumentFormAddress? Address)
{
    internal bool Editable => Address is not null && Enabled && !ReadOnly;
    internal bool Checkable => Type is DocumentFormType.CheckBox or DocumentFormType.RadioButton;
}

internal sealed record DocumentFormAddress(TextPosition Position, uint Control);

internal sealed record DocumentAutomationRegionItem(bool Picture, string Text, IReadOnlyList<CaretBounds> PageBounds);

internal sealed record DocumentAutomationCell(
    string TableKey,
    string CellKey,
    int? Row = null,
    int? Column = null,
    int? RowSpan = null,
    int? ColumnSpan = null,
    int? RowCount = null,
    int? ColumnCount = null);

internal enum DocumentAutomationRole
{
    Document,
    Page,
    Table,
    Cell,
    Paragraph,
    Region,
    Image,
    Form,
}

internal sealed class DocumentAutomationNode(
    DocumentAutomationRole role,
    string key,
    string text = "",
    bool textComplete = true,
    IReadOnlyList<CaretBounds>? pageBounds = null,
    int? headingLevel = null,
    DocumentAutomationForm? form = null)
{
    internal DocumentAutomationRole Role { get; } = role;
    internal string Key { get; } = key;
    internal string Text { get; } = text;
    internal bool TextComplete { get; } = textComplete;
    internal int? HeadingLevel { get; } = headingLevel;
    internal DocumentAutomationForm? Form { get; } = form;
    internal DocumentAutomationCell? Layout { get; private set; }
    internal List<DocumentAutomationNode> Children { get; } = [];
    private IReadOnlyList<CaretBounds> PageBounds { get; } = pageBounds ?? [];

    internal static DocumentAutomationNode Build(DocumentAutomationSnapshot snapshot)
    {
        // A paragraph continued on the next page has a node on each page, so
        // page identity keeps the automation IDs distinct.
        var document = snapshot.Page is { } page
            ? new DocumentAutomationNode(DocumentAutomationRole.Page, $"page:{page}", $"{page + 1}쪽")
            : new DocumentAutomationNode(DocumentAutomationRole.Document, "document");
        var groups = new Dictionary<(DocumentAutomationNode Parent, DocumentAutomationRole Role, string Key),
            DocumentAutomationNode>();

        string scope = snapshot.Page is null ? "" : $"{document.Key}/";
        IReadOnlyList<DocumentAutomationRegion> regions = snapshot.Regions ?? [];
        int nextRegion = 0;
        for (int index = 0; index < snapshot.Paragraphs.Count; index++)
        {
            for (; nextRegion < regions.Count && regions[nextRegion].NodeIndex <= index; nextRegion++)
                AddRegion(regions[nextRegion]);

            DocumentAutomationParagraph paragraph = snapshot.Paragraphs[index];
            string text = paragraph.Marker is { } marker && paragraph.Text.Length != 0
                ? $"{marker} {paragraph.Text}" : paragraph.Text;
            FindContainer(paragraph.CellPath).Children.Add(new DocumentAutomationNode(DocumentAutomationRole.Paragraph,
                $"{scope}paragraph:{paragraph.Key}", text, paragraph.TextComplete, paragraph.PageBounds,
                paragraph.HeadingLevel));
        }
        for (; nextRegion < regions.Count; nextRegion++)
            AddRegion(regions[nextRegion]);

        return document;

        void AddRegion(DocumentAutomationRegion region)
        {
            string key = $"{scope}region:{region.Key}";
            if (region.Form is { } state)
            {
                FindContainer(region.CellPath).Children.Add(new DocumentAutomationNode(DocumentAutomationRole.Form, key,
                    region.Label ?? region.Name, pageBounds: region.PageBounds, form: state));
                return;
            }
            // A table description and a note number are text; other objects without items are pictures.
            DocumentAutomationRole role = region.Items.Count != 0 ? DocumentAutomationRole.Region
                : region.Kind is "table" or "noteReference" ? DocumentAutomationRole.Paragraph
                : DocumentAutomationRole.Image;
            string name = region.Label is not { } label ? region.Name
                : role == DocumentAutomationRole.Image && region.Kind != "equation" ? label
                : $"{region.Name}: {label}";
            var node = new DocumentAutomationNode(role, key, name, pageBounds: region.PageBounds);
            for (int index = 0; index < region.Items.Count; index++)
            {
                DocumentAutomationRegionItem item = region.Items[index];
                node.Children.Add(new DocumentAutomationNode(
                    item.Picture ? DocumentAutomationRole.Image : DocumentAutomationRole.Paragraph,
                    $"{key}/{index}", item.Text.Length != 0 ? item.Text : "그림", pageBounds: item.PageBounds));
            }
            FindContainer(region.CellPath).Children.Add(node);
        }

        DocumentAutomationNode FindContainer(IReadOnlyList<DocumentAutomationCell> path)
        {
            DocumentAutomationNode parent = document;
            foreach (DocumentAutomationCell item in path)
            {
                DocumentAutomationNode table = FindOrAddGroup(parent, DocumentAutomationRole.Table, item.TableKey);
                if (table.Layout is null && item is { RowCount: not null, ColumnCount: not null })
                    table.Layout = item;

                parent = FindOrAddGroup(table, DocumentAutomationRole.Cell, item.CellKey);
                if (parent.Layout is null && item is { Row: not null, Column: not null })
                    parent.Layout = item;
            }
            return parent;
        }

        DocumentAutomationNode FindOrAddGroup(DocumentAutomationNode parent, DocumentAutomationRole role, string key)
        {
            var identity = (parent, role, key);
            if (groups.TryGetValue(identity, out DocumentAutomationNode? node))
                return node;

            node = new DocumentAutomationNode(role, $"{parent.Key}/{role}:{key}");
            parent.Children.Add(node);
            groups.Add(identity, node);
            return node;
        }
    }

    internal string Name => Role switch
    {
        DocumentAutomationRole.Page or DocumentAutomationRole.Region or DocumentAutomationRole.Image or
            DocumentAutomationRole.Form => Text,
        DocumentAutomationRole.Table when Layout is { RowCount: int rows, ColumnCount: int columns } =>
            $"표, {rows}행 {columns}열",
        DocumentAutomationRole.Table => "표",
        DocumentAutomationRole.Cell when Layout is { Row: int row, Column: int column } =>
            $"{row + 1}행 {column + 1}열 셀",
        DocumentAutomationRole.Cell => "표 셀",
        DocumentAutomationRole.Paragraph when Text.Length != 0 => Text,
        DocumentAutomationRole.Paragraph => TextComplete ? "빈 문단" : "문단",
        _ => "문서 내용",
    };

    internal CaretBounds? Bounds
    {
        get
        {
            CaretBounds? all = null;
            foreach (CaretBounds bounds in PageBounds)
                all = Union(all, bounds);
            foreach (DocumentAutomationNode child in Children)
            {
                if (child.Bounds is { } childBounds)
                    all = Union(all, childBounds);
            }
            return all;
        }
    }

    // Test each layout fragment before taking their union, so an empty space
    // between disjoint lines cannot make the paragraph report as on-screen.
    internal CaretBounds? VisibleBounds(CaretBounds viewport)
    {
        CaretBounds? visible = null;
        foreach (CaretBounds bounds in PageBounds)
        {
            double left = Math.Max(viewport.X, bounds.X);
            double top = Math.Max(viewport.Y, bounds.Y);
            double right = Math.Min(viewport.X + viewport.Width, bounds.X + bounds.Width);
            double bottom = Math.Min(viewport.Y + viewport.Height, bounds.Y + bounds.Height);
            if (left < right && top < bottom)
                visible = Union(visible, new CaretBounds(left, top, right - left, bottom - top));
        }

        foreach (DocumentAutomationNode child in Children)
        {
            if (child.VisibleBounds(viewport) is { } childBounds)
                visible = Union(visible, childBounds);
        }
        return visible;
    }

    private static CaretBounds Union(CaretBounds? bounds, CaretBounds next)
    {
        if (bounds is null)
            return next;

        double x = Math.Min(bounds.X, next.X);
        double y = Math.Min(bounds.Y, next.Y);
        double right = Math.Max(bounds.X + bounds.Width, next.X + next.Width);
        double bottom = Math.Max(bounds.Y + bounds.Height, next.Y + next.Height);
        return new CaretBounds(x, y, right - x, bottom - y);
    }

    internal string HelpText => Role switch
    {
        DocumentAutomationRole.Cell when Layout is { RowSpan: int rows, ColumnSpan: int columns }
            && (rows > 1 || columns > 1) => $"{rows}행 {columns}열에 걸친 병합 셀",
        DocumentAutomationRole.Form when Form is { Items.Count: > 0 } choices => string.Join(", ", choices.Items),
        DocumentAutomationRole.Paragraph when !TextComplete => "문단의 일부만 제공됩니다.",
        _ => "",
    };
}
