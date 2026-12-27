namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    internal async Task<bool> OpenSnapshotInEditorAsync(DocumentSnapshot snapshot, string title, DocumentFileLocation? originalLocation = null)
    {
        RecoveredDocument? restored = null;
        return await ChangeDocumentAsync(async (token, _) =>
        {
            restored = await worker.OpenRecoveryAsync(snapshot.Bytes, token);
            return restored.Page;
        }, title, resetZoom: true, onCommitted: result =>
        {
            if (restored is not null && restored.Page == result) editorInfo = restored.Info;
            AdoptSaveLocation(result, originalLocation);
            return Task.CompletedTask;
        }, workLabel: "문서 사본 여는 중…");
    }
}
