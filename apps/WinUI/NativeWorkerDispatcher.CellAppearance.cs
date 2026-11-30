using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record CellFormatTarget(TextSelection Selection, bool All, uint[]? Cells = null);
internal sealed record NativeCellAppearance(int SelectedCellCount, bool Editable, JsonElement Values,
    NativeSelectionFormatting? Formatting, byte? StyleId, NativeParagraphStyleCatalog StyleCatalog);

internal sealed partial class NativeWorkerDispatcher
{
    public Task<bool> SupportsCellAppearanceAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using var response = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(response.RootElement, "tableCellAppearance");
    }, cancellation);

    public Task<NativeCellAppearance> ReadCellAppearanceAsync(DocumentTarget expected, CellFormatTarget cells,
        CancellationToken cancellation) => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), WithCellIndices(new
        {
            op = "tableCellAppearance", target = expected, selection = cells.Selection, all = cells.All,
        }, cells.Cells), token, interactive: true);
        if (reply.GetProperty("kind").GetString() != "tableCellAppearance" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != expected)
            throw new InvalidDataException("셀 서식을 읽는 동안 문서가 바뀌었습니다.");
        return Read<NativeCellAppearance>(reply.GetProperty("appearance"));
    }, cancellation);

    public Task<EditResult> SetCellAppearanceAsync(DocumentTarget expected, CellFormatTarget cells,
        string borderScope, Dictionary<string, object> properties, CancellationToken cancellation) =>
        ApplyFormattingCommand(expected, WithCellIndices(new
        {
            command = "formatTableCells", selection = cells.Selection, all = cells.All, borderScope, properties,
        }, cells.Cells), cancellation);
}
