using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record NativePageSettings(uint Width, uint Height, uint MarginLeft, uint MarginRight,
    uint MarginTop, uint MarginBottom, uint MarginHeader, uint MarginFooter, uint MarginGutter,
    bool Landscape, uint Binding);

internal sealed record NativePageColumns(int Count, int Kind, bool SameWidth, int Gap);
internal sealed record NativePageSetup(uint Section, NativePageSettings Settings, TextPosition? StartPosition,
    NativePageColumns? Columns = null);

internal sealed record PageBorderEdge(int Type, int Width, string Color);
internal sealed record PageBorderProperties(string Basis, int SpacingLeft, int SpacingRight, int SpacingTop,
    int SpacingBottom, PageBorderEdge BorderLeft, PageBorderEdge BorderRight, PageBorderEdge BorderTop,
    PageBorderEdge BorderBottom, string FillArea, string FillType, string FillColor, string PatternColor,
    int PatternType, bool HideBorder, bool HideFill, bool FirstPageBorder, bool FirstPageFill);
internal sealed record NativePageBorderFill(uint Section, TextPosition? StartPosition, PageBorderProperties Properties);

internal sealed partial class NativeWorkerDispatcher
{
    public Task<bool> SupportsPageBorderFillAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(report.RootElement, "pageBorderFill");
    }, cancellation);

    public Task<NativePageBorderFill> GetPageBorderFillAsync(PageInfo current, CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), new { op = "pageBorderFill", target = current.Target, page = current.Page }, token);
        if (reply.GetProperty("kind").GetString() != "pageBorderFill" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != current.Target)
            throw new InvalidDataException("쪽 테두리를 읽는 중 문서가 변경되었습니다.");
        return Read<NativePageBorderFill>(reply.GetProperty("borderFill"));
    }, cancellation);

    public Task<EditResult> SetPageBorderFillAsync(DocumentTarget expected, uint section,
        IReadOnlyDictionary<string, object> properties, CancellationToken cancellation) =>
        ApplyFormattingCommand(expected, new { command = "setPageBorderFill", section, properties }, cancellation);

    public Task<bool> SupportsPageSetupAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(report.RootElement, "pageSetup");
    }, cancellation);

    public Task<bool> SupportsPageLayoutCommandsAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(report.RootElement, "pageLayoutCommands");
    }, cancellation);

    public Task<NativePageSetup> GetPageSetupAsync(PageInfo current, CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), new { op = "pageSetup", target = current.Target, page = current.Page }, token);
        if (reply.GetProperty("kind").GetString() != "pageSetup" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != current.Target)
            throw new InvalidDataException("Native 쪽 설정의 문서가 바뀌었습니다.");

        NativePageSetup setup = Read<NativePageSetup>(reply.GetProperty("pageSetup"));
        if (setup.Settings is not { Width: > 0, Height: > 0, Binding: <= 2 } ||
            (setup.StartPosition is not null && (setup.StartPosition.Section != setup.Section ||
                setup.StartPosition.CellPath is not { Length: 0 })))
            throw new InvalidDataException("Native 쪽 설정을 읽을 수 없습니다.");

        return setup;
    }, cancellation);

    public Task<EditResult> SetPageSetupAsync(DocumentTarget expected, uint section, NativePageSettings settings,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(expected, SubmitEditCommand(expected,
            new { command = "setPageSetup", section, settings }, token)), cancellation);

    internal Task<EditResult> SetDocumentPageLayoutAsync(DocumentTarget expected, object change,
        CancellationToken cancellation) => Dispatch(token =>
    {
        using var report = ReadSuccess(RhwpNative.SessionCapabilities());
        if (!HasCapability(report.RootElement, "documentPageLayout"))
            throw new InvalidOperationException("현재 문서 엔진은 전체 구역의 쪽 설정을 지원하지 않습니다.");
        return AdoptEditOutcome(expected, SubmitEditCommand(expected, new { command = "setDocumentPageLayout", change }, token));
    }, cancellation);

    public Task<EditResult> InsertLayoutBreakAsync(DocumentTarget expected, bool column, CancellationToken cancellation) =>
        ApplyFormattingCommand(expected, new { command = "insertLayoutBreak", column }, cancellation);

    public Task<EditResult> SetPageColumnsAsync(DocumentTarget expected, uint section, NativePageColumns columns,
        CancellationToken cancellation) =>
        ApplyFormattingCommand(expected, new { command = "setPageColumns", section, columns }, cancellation);
}
