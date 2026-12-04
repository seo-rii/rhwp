using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    private bool? objectDeletionAvailable;
    private bool nestedTableDeletionAvailable;
    internal bool ObjectDeletionAvailable => objectDeletionAvailable == true;

    private void ReadDeletionCapabilities(JsonElement report)
    {
        objectDeletionAvailable = HasCapability(report, "deleteTableAndPictureObjects");
        nestedTableDeletionAvailable = HasCapability(report, "nestedTableObjectDeletion");
    }

    public Task<bool> SupportsObjectDeletionAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        if (objectDeletionAvailable is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            ReadDeletionCapabilities(capabilities.RootElement);
        }
        return ObjectDeletionAvailable;
    }, cancellation);

    internal async Task<bool> CanDeleteTableAsync(PageInfo sheet, TextPosition position, NativeTableObject? table,
        CancellationToken token)
    {
        if (table?.Editable == false || !(objectDeletionAvailable ?? await SupportsObjectDeletionAsync(token)))
            return false;
        if (table?.CanDelete is bool allowed)
            return allowed;
        if (!nestedTableDeletionAvailable)
            return position.CellPath.Length == 1 && (table ?? await GetTableObjectAsync(sheet, position, token)).Editable;
        try
        {
            var data = await AgentInspectAsync(sheet.Target, new { kind = "tableObjectDeletion", position }, token);
            return data.GetProperty("canDelete").GetBoolean();
        }
        catch (NativeRequestException error) when (error.Code is "unsupported" or "invalidArgument")
        {
            return false;
        }
    }

    public Task<EditResult> DeleteTableObjectAsync(DocumentTarget expected, TextPosition position,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(expected,
            SubmitEditCommand(expected, new { command = "deleteTableObject", position }, token)), cancellation);

    public Task<EditResult> DeletePictureObjectAsync(DocumentTarget expected, NativePictureAddress picture,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(expected,
            SubmitEditCommand(expected, new { command = "deletePictureObject", picture }, token)), cancellation);
}
