namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task<D3dTileSnapshot> CaptureTileAsync(PageInfo page, ulong viewGeneration,
        ulong deviceGeneration, double deviceScale, CancellationToken cancellation)
    {
        D3dTileSnapshot? transferred = null;
        try
        {
            var result = await Dispatch(token =>
            {
                ulong handle = EnsureWorker();
                var stamp = new D3dTileStamp(page.Target.DocumentId, page.Target.Revision, page.FontGeneration,
                    viewGeneration, deviceGeneration, deviceScale);
                using var configured = Send(new { op = "presentationConfigure", worker = handle, stamp });
                ulong source = configured.RootElement.GetProperty("source").GetUInt64();
                if (source == 0 || !stamp.Matches(configured.RootElement.GetProperty("stamp")))
                    throw new InvalidDataException("Unexpected presentation source.");

                var reply = Submit(handle, new
                {
                    op = "exportRenderSnapshot", target = page.Target, page.FontGeneration, page.Page, profile = "screen",
                }, token);
                ulong id = reply.GetProperty("snapshot").GetUInt64();
                transferred = new D3dTileSnapshot(id, stamp, page.Page);
                var info = reply.GetProperty("info");
                if (id == 0 || reply.GetProperty("kind").GetString() != "renderSnapshot" ||
                    reply.GetProperty("documentId").GetUInt64() != stamp.DocumentId ||
                    info.GetProperty("snapshot").GetUInt64() != id || info.GetProperty("source").GetUInt64() != source ||
                    info.GetProperty("documentId").GetUInt64() != stamp.DocumentId ||
                    info.GetProperty("revision").GetUInt64() != stamp.Revision ||
                    info.GetProperty("fontGeneration").GetUInt64() != stamp.FontGeneration ||
                    info.GetProperty("page").GetUInt32() != page.Page || info.GetProperty("profile").GetString() != "screen" ||
                    !info.GetProperty("current").GetBoolean())
                    throw new InvalidDataException("Stale or mismatched screen snapshot.");
                return transferred;
            }, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            // Dispatch checks shutdown and cancellation again after the worker
            // operation returns. A handle may have transferred even in that window.
            transferred?.Dispose();
            throw;
        }
    }
}
