using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal static class D3dTileSmoke
{
    internal static async Task RunAsync()
    {
        CheckProofs();
        CheckDiscardReceipts();
        bool available = D3dTileNative.Available();
        if (!OperatingSystem.IsWindows())
        {
            Check(!available, "D3D enabled on a non-Windows worker");
            try
            {
                D3dTileNative.Release(1, abandon: false);
                throw new InvalidOperationException("Disabled presenter accepted a request.");
            }
            catch (NativeRequestException error) when (error.Code == "featureDisabled") { }
        }

        var initial = Stats();
        var worker = new NativeWorkerDispatcher();
        try
        {
            var page = await worker.NewAsync(default);
            using var first = await worker.CaptureTileAsync(page, 1, 1, 1.25, default);
            Check(first.Target == page.Target && first.FontGeneration == page.FontGeneration &&
                first.Page == page.Page && first.ViewGeneration == 1 && first.DeviceGeneration == 1 &&
                first.DeviceScale == 1.25 && Current(first), "invalid initial snapshot");
            Check(D3dTileNative.IsCurrent(first) == available, "unexpected D3D frame-check result");

            using var second = await worker.CaptureTileAsync(page, 2, 1, 1.5, default);
            Check(!Current(first) && !D3dTileNative.IsCurrent(first) && Current(second), "stale view");
            await Task.Run(() => first.Use(_ =>
            {
                first.Dispose();
                Check(Stats().Handles == initial.Handles + 2, "disposed a borrowed snapshot");
                return true;
            }));
            first.Dispose();
            Check(Stats().Handles == initial.Handles + 1 && !D3dTileNative.IsCurrent(first), "snapshot release");
            try
            {
                using var stale = await worker.CaptureTileAsync(page, 1, 1, 1.5, default);
                throw new InvalidOperationException("The view generation decreased.");
            }
            catch (NativeRequestException error) when (error.Code == "invalidArgument") { }

            var start = new TextPosition(0, 0, 0, []);
            await worker.BeginEditAsync(page.Target, new(start, start), default);
            var edit = await worker.ReplaceAsync(page.Target, "새 내용", default);
            Check(!Current(second), "pre-edit snapshot still current");
            var edited = page with { Target = edit.Target };
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            try
            {
                using var cancelled = await worker.CaptureTileAsync(edited, 3, 1, 1.5, cancellation.Token);
                throw new InvalidOperationException("A cancelled snapshot was published.");
            }
            catch (OperationCanceledException) { }
            var beforeRace = Stats();
            for (ulong view = 3; view < 11; view++)
            {
                using var stop = new CancellationTokenSource();
                Task<D3dTileSnapshot> capture = worker.CaptureTileAsync(edited, view, 1, 1.5, stop.Token);
                stop.Cancel();
                try { (await capture).Dispose(); }
                catch (OperationCanceledException) { }
                Check(Stats() == beforeRace, "cancellation leaked a snapshot");
            }

            using var last = await worker.CaptureTileAsync(edited, 11, 2, 1.5, default);
            Check(Current(last), "new device generation was rejected");
            await worker.CloseAsync();
            Check(!Current(last), "closed worker left a current snapshot");
        }
        finally { await worker.CloseAsync(); }
        Check(Stats() == initial, "snapshot or presentation source leak");
        Console.WriteLine($"D3D frame proofs and snapshot lifetime passed (D3D available={available}).");
    }

    private static bool Current(D3dTileSnapshot snapshot) => snapshot.Use(id =>
        D3dTileNative.Presentation(new { op = "snapshotCheck", snapshot = id, snapshot.Stamp })
            .GetProperty("current").GetBoolean());

    private static (int Sources, int Handles, long Bytes) Stats()
    {
        var stats = D3dTileNative.Presentation(new { op = "stats" }).GetProperty("stats");
        return (stats.GetProperty("sources").GetInt32(), stats.GetProperty("snapshotHandles").GetInt32(),
            stats.GetProperty("snapshotEstimatedBytes").GetInt64());
    }

    private static void CheckDiscardReceipts()
    {
        var stale = JsonNode.Parse("""
            {"ok":false,"code":"staleFrame","error":"stale presentation render stamp",
             "retryable":true,"unpublishedTargetSafeToDiscard":true}
            """)!.AsObject();
        void Verify(JsonObject response, bool safe, bool rendering = true)
        {
            try { D3dTileNative.RequireSuccess(response.Deserialize<JsonElement>(), rendering); }
            catch (D3dTileStaleException) when (safe) { return; }
            catch (NativeRequestException) when (!safe) { return; }
            throw new InvalidOperationException("Unproven D3D discard.");
        }
        Verify(stale, safe: true);
        Verify(stale, safe: false, rendering: false);
        foreach (string key in new[] { "retryable", "unpublishedTargetSafeToDiscard" })
        {
            var unsafeReply = stale.DeepClone().AsObject();
            unsafeReply.Remove(key);
            Verify(unsafeReply, safe: false);
            unsafeReply[key] = false;
            Verify(unsafeReply, safe: false);
            unsafeReply[key] = "true";
            Verify(unsafeReply, safe: false);
        }
        stale["code"] = "panic";
        Verify(stale, safe: false);
    }

    private static void CheckProofs()
    {
        var stamp = new D3dTileStamp(1, 2, 3, 4, 5, 1.5);
        using var request = JsonDocument.Parse(D3dTileNative.RenderRequest(stamp, 42, 514, 510, 2.25, -512, -1024));
        var root = request.RootElement;
        var placements = root.GetProperty("placements");
        var tile = placements[0];
        Check(stamp.Matches(root.GetProperty("stamp")) && root.GetProperty("target").GetProperty("deviceGeneration").GetUInt64() == 5 &&
            placements.GetArrayLength() == 1 && tile.GetProperty("snapshot").GetUInt64() == 42 &&
            tile.GetProperty("originX").GetDouble() == -512 && tile.GetProperty("originY").GetDouble() == -1024 &&
            tile.GetProperty("scale").GetDouble() == 2.25 && tile.GetProperty("backgroundColor").GetUInt32() == uint.MaxValue &&
            root.GetProperty("clearColor").GetUInt32() == uint.MaxValue, "unexpected tile placement or alpha");

        var frame = JsonNode.Parse("""
            {"backend":"d3d12Ganesh","pageCount":1,"submission":1,
             "stamp":{"documentId":1,"revision":2,"fontGeneration":3,"viewGeneration":4,
                      "deviceGeneration":5,"deviceScale":1.5},
             "target":{"deviceGeneration":5,"width":514,"height":510},
             "pixelFormat":"bgra8UnormPremultiplied","colorSpace":"srgb","alpha":"premultiplied","origin":"topLeft",
             "producerGpuComplete":true,"resourceCommon":true,"producerFenceValue":2,
             "consumerGpuComplete":false,"wholeFrameReadbacks":0}
            """)!.AsObject();

        void Verify(JsonObject value) => D3dTileNative.CheckFrame(value.Deserialize<JsonElement>(), stamp, 514, 510);
        Verify(frame);
        var removed = frame.DeepClone().AsObject();
        removed["producerFenceValue"] = ulong.MaxValue;
        try
        {
            Verify(removed);
            throw new InvalidOperationException("Accepted a removed-device fence.");
        }
        catch (InvalidDataException) { }
        foreach (string section in new[] { "", "target", "stamp" })
        {
            JsonObject Fields(JsonObject value) => section == "" ? value : value[section]!.AsObject();
            foreach (var (key, _) in Fields(frame))
            {
                var missing = frame.DeepClone().AsObject();
                Fields(missing).Remove(key);
                try { Verify(missing); }
                catch (KeyNotFoundException) { continue; }
                throw new InvalidOperationException($"Accepted missing {section}.{key}");
            }
            foreach (var (key, value) in Fields(frame))
            {
                var invalid = frame.DeepClone().AsObject();
                var kind = value!.GetValueKind();
                if (kind == JsonValueKind.Object) continue;
                Fields(invalid)[key] = kind switch
                {
                    JsonValueKind.String => "invalid",
                    JsonValueKind.False => true,
                    JsonValueKind.True => false,
                    _ => value.GetValue<double>() == 0 ? 1 : 0,
                };
                try { Verify(invalid); }
                catch (InvalidDataException) { continue; }
                throw new InvalidOperationException($"Accepted mismatched {section}.{key}");
            }
        }
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("D3D tile: " + reason);
    }
}
