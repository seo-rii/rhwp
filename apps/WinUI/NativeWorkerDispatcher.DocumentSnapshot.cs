using System.Runtime.InteropServices;

namespace Rhwp.WinUI;

internal sealed record DocumentRecoverySnapshot(DocumentTarget Target, DocumentFormat Format,
    byte[] Bytes, SaveLossReport Report);

// This is the one explicitly transferable native handle. Sessions, workers and
// raster buffers still stay on the OS thread that created them.
internal sealed class NativeDocumentSnapshotHandle : SafeHandle
{
    internal NativeDocumentSnapshotHandle(ulong id, DocumentTarget target, ulong fonts, long logicalBytes)
        : base(IntPtr.Zero, ownsHandle: true)
    { SetHandle(unchecked((IntPtr)(long)id)); Target = target; FontGeneration = fonts; LogicalBytes = logicalBytes; }
    internal DocumentTarget Target { get; }
    internal ulong FontGeneration { get; }
    internal long LogicalBytes { get; }
    public override bool IsInvalid => handle == IntPtr.Zero;
    internal T Use<T>(Func<ulong, T> operation)
    {
        bool held = false;
        try { DangerousAddRef(ref held); return operation(unchecked((ulong)handle.ToInt64())); }
        finally { if (held) DangerousRelease(); }
    }
    protected override bool ReleaseHandle() => NativeWorkerDispatcher.ReleaseDocumentSnapshot(unchecked((ulong)handle.ToInt64()));
}

internal sealed partial class NativeWorkerDispatcher
{
    internal static bool ReleaseDocumentSnapshot(ulong id)
    {
        try { using var released = Send(new { op = "releaseDocumentSnapshot", snapshot = id }); return true; }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); return false; }
    }

    internal Task<NativeDocumentSnapshotHandle> CaptureDocumentSnapshotAsync(PageInfo page,
        CancellationToken cancellation) => Dispatch(_ =>
    {
        cancellation.ThrowIfCancellationRequested();
        var reply = Submit(EnsureWorker(), new { op = "exportDocumentSnapshot", target = page.Target }, cancellation);
        ulong id = reply.GetProperty("snapshot").GetUInt64();
        try
        {
            if (reply.GetProperty("kind").GetString() != "documentSnapshot" ||
                Read<DocumentTarget>(reply.GetProperty("target")) != page.Target ||
                reply.GetProperty("fontGeneration").GetUInt64() != page.FontGeneration || id == 0 ||
                !reply.GetProperty("logicalBytes").TryGetInt64(out long bytes) || bytes is <= 0 or > MaxDocumentBytes)
                throw new InvalidDataException("독립 문서 스냅숏의 식별자 또는 입력 크기가 올바르지 않습니다.");
            cancellation.ThrowIfCancellationRequested();
            return new NativeDocumentSnapshotHandle(id, page.Target, page.FontGeneration, bytes);
        }
        catch { ReleaseDocumentSnapshot(id); throw; }
    }, CancellationToken.None);

    internal Task<PageInfo> OpenDocumentSnapshotAsync(NativeDocumentSnapshotHandle snapshot,
        CancellationToken cancellation) => Dispatch(token => snapshot.Use(id =>
    {
        CheckDirty(discardChanges: false);
        ulong handle = EnsureWorker();
        using var submitted = Send(new { op = "workerOpenSnapshot", worker = handle, snapshot = id, replace = target });
        var opened = GetCompleted(Poll(handle, submitted.RootElement.GetProperty("requestId").GetUInt64(), token));
        return InitialPage(handle, opened, token);
    }), cancellation);

    internal Task<EditResult> CommitDocumentSnapshotAsync(DocumentTarget expected,
        NativeDocumentSnapshotHandle snapshot, TextSelection sourceSelection, CancellationToken cancellation) => Dispatch(_ => snapshot.Use(id =>
    {
        // Cancellation before submission leaves the source unchanged. Once the
        // atomic commit is accepted, drain its true outcome even if the UI closes.
        cancellation.ThrowIfCancellationRequested();
        ulong handle = EnsureWorker();
        using var submitted = Send(new { op = "workerCommitSnapshot", worker = handle,
            target = expected, snapshot = id, selection = sourceSelection });
        var completed = GetCompleted(Poll(handle, submitted.RootElement.GetProperty("requestId").GetUInt64(), CancellationToken.None));
        return AdoptEditOutcome(expected, completed);
    }), CancellationToken.None);

    internal Task<DocumentRecoverySnapshot> ExportRecoverySnapshotAsync(DocumentTarget expected,
        DocumentFormat format, CancellationToken cancellation) =>
        Dispatch(token => ExportRecoverySnapshot(expected, format, token), cancellation);

    private DocumentRecoverySnapshot ExportRecoverySnapshot(DocumentTarget expected, DocumentFormat format, CancellationToken token)
    {
        string name = format == DocumentFormat.Hwp ? "hwp" : "hwpx";
        var result = Submit(EnsureWorker(), new { op = "exportRecoverySnapshot", target = expected, format = name }, token);
        ulong buffer = result.GetProperty("buffer").GetUInt64();
        try
        {
            if (result.GetProperty("kind").GetString() != "recoverySnapshot" ||
                Read<DocumentTarget>(result.GetProperty("target")) != expected ||
                result.GetProperty("format").GetString() != name ||
                !result.GetProperty("byteLength").TryGetInt32(out int length) || length is <= 0 or > MaxDocumentBytes)
                throw new InvalidDataException("문서 복구 스냅숏의 범위가 올바르지 않습니다.");
            var report = Read<SaveLossReport>(result.GetProperty("report"));
            if (report.SchemaVersion != 1 || report.OutputFormat != name || report.Count < 0 ||
                report.Losses is null || report.Count != report.Losses.Length)
                throw new InvalidDataException("복구 스냅숏의 손실 보고서가 올바르지 않습니다.");
            return new DocumentRecoverySnapshot(expected, format, CopyExactBuffer(buffer, length), report);
        }
        finally { ReleaseBuffer(buffer); }
    }
}
