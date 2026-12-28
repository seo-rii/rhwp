using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

/// <summary>표 도구·개체 정렬·스타일·메모·구역 설정을 엔진이 지원하는지.</summary>
internal sealed record NativeEditingTools(bool Tables, bool Objects, bool Styles, bool Memos, bool Sections)
{
    public static NativeEditingTools None { get; } = new(false, false, false, false, false);

    public static NativeEditingTools Read(JsonElement capabilities) => new(
        NativeWorkerDispatcher.HasCapability(capabilities, "tableTools"),
        NativeWorkerDispatcher.HasCapability(capabilities, "objectArrange"),
        NativeWorkerDispatcher.HasCapability(capabilities, "styleEditing"),
        NativeWorkerDispatcher.HasCapability(capabilities, "memoEditing"),
        NativeWorkerDispatcher.HasCapability(capabilities, "sectionEditing"));
}

internal sealed record NativeCellFormula(string Formula, string Format, string Text);
internal sealed record NativeFormulaPreview(string? Text, string? Error);

[JsonConverter(typeof(CamelCaseEnumConverter<NativeCaptionSide>))]
internal enum NativeCaptionSide { Left, Right, Top, Bottom }

[JsonConverter(typeof(CamelCaseEnumConverter<NativeCaptionAlign>))]
internal enum NativeCaptionAlign { Top, Center, Bottom }

/// <summary>캡션의 자리와 크기. 길이는 HWPUNIT이다.</summary>
internal sealed record NativeCaptionLayout([property: JsonRequired] NativeCaptionSide Side,
    [property: JsonRequired] NativeCaptionAlign Align, [property: JsonRequired] uint Width,
    [property: JsonRequired] short Spacing);

internal sealed record NativeCaption(NativeCaptionLayout Layout, string Text, TextPosition Start);

/// <summary>개체에 쓸 수 있는 명령. Chart는 차트면 차트 목록의 번호다.</summary>
internal sealed record NativeObjectState([property: JsonRequired] bool Editable, [property: JsonRequired] bool CanGroup,
    [property: JsonRequired] bool CanUngroup, [property: JsonRequired] bool CanOrder,
    [property: JsonRequired] bool CanCaption, [property: JsonRequired] bool CanDelete, NativeCaption? Caption, uint? Chart);

internal sealed record NativeChartSeries(string? Name, string[] Values);
/// <summary>차트에 든 표. 계열마다 항목이 다르면 Labels가 비어 있을 수 있다.</summary>
internal sealed record NativeChartData(string[]? Labels, NativeChartSeries[] Series, bool LabelsShared = true,
    bool LabelsMultiLevel = false, bool HasUpDownBars = false, string Axis = "category");

internal sealed record NativeStyle([property: JsonRequired] byte Id, string Name, string EnglishName,
    [property: JsonRequired] bool CharacterStyle, [property: JsonRequired] byte NextStyleId);

/// <summary>번호 한 수준. Format의 ^1은 1수준 번호가 들어갈 자리다.</summary>
internal sealed record NativeNumberingLevel(string Format, byte NumberFormat, uint Start, byte Align,
    bool UseInstWidth, bool AutoIndent, short WidthAdjust, short TextOffset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonObject? CharShape = null);
internal sealed record NativeNumbering([property: JsonRequired] ushort Id, NativeNumberingLevel[] Levels);
internal sealed record NativeBullet([property: JsonRequired] ushort Id, string Text, bool Image);
internal sealed record NativeListDefinitions(NativeNumbering[] Numberings, NativeBullet[] Bullets);

/// <summary>문서의 메모. Parent가 있으면 그 메모에 단 댓글이다.</summary>
internal sealed record NativeMemo([property: JsonRequired] uint Id, uint? Parent, string Author, string Text,
    string? Date, bool Editable, TextPosition? Anchor, TextPosition? AnchorEnd, string AnchorText);
internal sealed record NativeMemoShape([property: JsonRequired] uint Width, [property: JsonRequired] byte LineType,
    [property: JsonRequired] byte LineWidth, string LineColor, string FillColor, string ActiveColor);

internal sealed partial class NativeWorkerDispatcher
{
    private sealed record FormulaAnswer(NativeCellFormula? Formula);
    private sealed record StylesAnswer(NativeStyle[] Styles);
    private sealed record MemosAnswer(NativeMemo[] Memos);

    public Task<NativeEditingTools> ReadEditingToolsAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return NativeEditingTools.Read(report.RootElement);
    }, cancellation);

    public Task<EditResult> EditTableToolsAsync(DocumentTarget expected, TextSelection selection, bool all,
        object action, CancellationToken cancellation, uint[]? cells = null) => EditCommandAsync(expected,
            WithCellIndices(new { command = "editTableTools", selection, all, action }, cells), cancellation);

    public async Task<NativeCellFormula?> GetCellFormulaAsync(DocumentTarget expected, TextPosition position,
        CancellationToken cancellation) => (await QueryDocumentAsync<FormulaAnswer>(expected,
            new { kind = "cellFormula", position }, cancellation)).Formula;

    public Task<NativeFormulaPreview> PreviewFormulaAsync(DocumentTarget expected, TextPosition position,
        string formula, string format, CancellationToken cancellation) => QueryDocumentAsync<NativeFormulaPreview>(
            expected, new { kind = "formulaPreview", position, formula, format }, cancellation);

    /// <summary>묶으면 새로 생긴 묶음의 주소를 함께 준다.</summary>
    public Task<(EditResult Edit, NativePictureAddress? Moved)> ArrangeObjectsAsync(DocumentTarget expected,
        object action, CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = SubmitEditCommand(expected, new { command = "arrangeObjects", action }, token);
        NativePictureAddress? moved = reply.TryGetProperty("movedPicture", out JsonElement address) &&
            address.ValueKind == JsonValueKind.Object ? Read<NativePictureAddress>(address) : null;
        return (AdoptEditOutcome(expected, reply), moved);
    }, cancellation);

    public Task<NativeObjectState> GetObjectStateAsync(DocumentTarget expected, NativePictureAddress address,
        CancellationToken cancellation) => QueryDocumentAsync<NativeObjectState>(expected,
            new { kind = "objectState", @object = address }, cancellation);

    public Task<NativeChartData> GetChartDataAsync(DocumentTarget expected, uint chart,
        CancellationToken cancellation) => QueryDocumentAsync<NativeChartData>(expected,
            new { kind = "chartData", chart }, cancellation);

    public Task<EditResult> EditStyleAsync(DocumentTarget expected, object action, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "editStyle", action }, cancellation);

    public async Task<NativeStyle[]> GetStylesAsync(DocumentTarget expected, CancellationToken cancellation) =>
        (await QueryDocumentAsync<StylesAnswer>(expected, new { kind = "styles" }, cancellation)).Styles;

    /// <summary>글자·문단 모양 창이 읽는 값과 같은 꼴이다.</summary>
    public async Task<JsonObject> GetStyleShapeAsync(DocumentTarget expected, byte id, CancellationToken cancellation)
    {
        JsonObject shape = await QueryDocumentAsync<JsonObject>(expected, new { kind = "styleShape", id }, cancellation);
        return shape is { } values && values["character"] is JsonObject && values["paragraph"] is JsonObject
            ? values : throw new InvalidDataException("스타일 모양을 읽을 수 없습니다.");
    }

    /// <summary>그 자리의 글자·문단·셀 모양을 엔진에 기억해 둔다. 문서는 바뀌지 않는다.</summary>
    public Task<EditResult> CopyFormatAsync(DocumentTarget expected, TextPosition position, CancellationToken cancellation) =>
        EditStyleAsync(expected, new { kind = "copyFormat", position }, cancellation);

    public Task<EditResult> PasteFormatAsync(DocumentTarget expected, TextSelection selection, bool cellBlock,
        CancellationToken cancellation, uint[]? cells = null) =>
        EditStyleAsync(expected, new { kind = "pasteFormat", selection, cellBlock, cells = cells ?? [] }, cancellation);

    public Task<NativeListDefinitions> GetListDefinitionsAsync(DocumentTarget expected,
        CancellationToken cancellation) => QueryDocumentAsync<NativeListDefinitions>(expected,
            new { kind = "listDefinitions" }, cancellation);

    public Task<EditResult> EditMemoAsync(DocumentTarget expected, object action, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "editMemo", action }, cancellation);

    public async Task<NativeMemo[]> GetMemosAsync(DocumentTarget expected, CancellationToken cancellation) =>
        (await QueryDocumentAsync<MemosAnswer>(expected, new { kind = "memos" }, cancellation)).Memos;

    public Task<NativeMemoShape> GetMemoShapeAsync(DocumentTarget expected, uint section,
        CancellationToken cancellation) => QueryDocumentAsync<NativeMemoShape>(expected,
            new { kind = "memoShape", section }, cancellation);

    public Task<EditResult> EditSectionAsync(DocumentTarget expected, object action, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "editSection", action }, cancellation);

    public Task<JsonObject> GetSectionSettingsAsync(DocumentTarget expected, uint section,
        CancellationToken cancellation) => QueryDocumentAsync<JsonObject>(expected,
            new { kind = "sectionSettings", section }, cancellation);

    public Task<JsonObject> GetNoteShapeAsync(DocumentTarget expected, uint section, bool endnote,
        CancellationToken cancellation) => QueryDocumentAsync<JsonObject>(expected,
            new { kind = "noteShape", section, endnote }, cancellation);
}
