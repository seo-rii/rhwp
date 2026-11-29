using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    private bool? objectDeletionAvailable;

    public Task<bool> SupportsObjectDeletionAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        if (objectDeletionAvailable is not bool supported)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            supported = HasCapability(capabilities.RootElement, "deleteTableAndPictureObjects");
            objectDeletionAvailable = supported;
        }

        return supported;
    }, cancellation);

    public Task<EditResult> DeleteTableObjectAsync(DocumentTarget expected, TextPosition position,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(expected,
            SubmitEditCommand(expected, new { command = "deleteTableObject", position }, token)), cancellation);

    public Task<EditResult> DeletePictureObjectAsync(DocumentTarget expected, NativePictureAddress picture,
        CancellationToken cancellation) => Dispatch(token => AdoptEditOutcome(expected,
            SubmitEditCommand(expected, new { command = "deletePictureObject", picture }, token)), cancellation);
}
