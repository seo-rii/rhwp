using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record DocumentSnapshot(DocumentFormat Format, byte[] Bytes);

internal sealed record RecoveredDocument(PageInfo Page, NativeDocumentInfo Info);

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task<DocumentSnapshot> CaptureSnapshotAsync(DocumentTarget expected, CancellationToken cancellation)
    {
        Exception? failure = null;
        foreach (DocumentFormat format in new[] { DocumentFormat.Hwpx, DocumentFormat.Hwp })
        {
            try
            {
                DocumentRecoverySnapshot snapshot = await ExportRecoverySnapshotAsync(expected, format, cancellation);
                if (snapshot.Report.Count == 0) return new(format, snapshot.Bytes);
            }
            catch (NativeRequestException error) when (error.Code is "unsupported" or "documentError")
            { failure = error; }
        }
        throw new InvalidOperationException("이 문서는 내용을 보존한 스냅샷으로 저장할 수 없습니다.", failure);
    }

    public Task<RecoveredDocument> OpenRecoveryAsync(byte[] bytes, CancellationToken cancellation) =>
        Dispatch(token =>
        {
            CheckDirty(discardChanges: false);
            if (bytes.Length is 0 or > MaxDocumentBytes)
                throw new InvalidDataException("복구 문서의 크기가 허용 범위를 벗어났습니다.");

            ulong handle = EnsureWorker();
            CheckClosing();
            token.ThrowIfCancellationRequested();
            using var submitted = Send(new { op = "workerOpenRecovery", worker = handle, replace = target }, bytes);
            JsonElement opened = Poll(handle, submitted.RootElement.GetProperty("requestId").GetUInt64(), token);
            JsonElement completed = GetCompleted(opened);
            var info = Read<NativeDocumentInfo>(completed.GetProperty("info"));
            if (!info.IsDirty)
                throw new InvalidDataException("복구 문서의 미저장 상태를 읽을 수 없습니다.");
            return new RecoveredDocument(InitialPage(handle, completed, CancellationToken.None), info);
        }, cancellation, cancelAfterSuccess: false);
}
