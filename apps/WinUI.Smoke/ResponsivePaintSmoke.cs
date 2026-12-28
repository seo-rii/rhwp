using System.Diagnostics;
using System.Text.Json;
using Rhwp.WinUI;

internal static class ResponsivePaintSmoke
{
    internal static void CheckPixelWindows()
    {
        // Shortest decimals and native JSON decoding can differ by one ULP.
        // This includes scale 1.1, where the old tile 2 started one pixel early.
        foreach (double scale in new[] { 0.8, 1.1, 1.15, 1.2, 1.25, 1.33, 1.4, 1.5, 1.6, 1.75, 1.875, 2.1, 1.32 * 1.25, 2046.0 / 1189 })
        for (int index = 0; index < 20; index++)
        {
            double edge = (index * PageTile.Size + 411.2) / scale;
            var tile = new PageTile(index, index);
            PageViewport full = tile.Viewport(edge + 1000, edge + 1000, scale, 1);
            PageViewport partial = tile.Viewport(edge, edge, scale, 1);
            foreach (PageViewport viewport in new[] { full, partial })
            {
                RasterWindow pixels = viewport.Pixels;
                int expectedStart = Math.Max(0, index * PageTile.Size - PageTile.SamplingBorder);
                int expectedEnd = index * PageTile.Size + (viewport == full ? PageTile.Size + PageTile.SamplingBorder : 412);
                Check(pixels == new RasterWindow(expectedStart, expectedStart, expectedEnd, expectedEnd),
                    "full and partial tiles preserve the integer sampling border");
                Check(viewport.UnpaddedPixels == new RasterWindow(index * PageTile.Size, index * PageTile.Size,
                    index * PageTile.Size + (viewport == full ? PageTile.Size : 412),
                    index * PageTile.Size + (viewport == full ? PageTile.Size : 412)),
                    "legacy native libraries keep the original one-tile window");
                RenderRegion region = pixels.ToNativeRegion(scale);
                foreach (double x in new[] { Math.BitIncrement(region.X), Math.BitDecrement(region.X) })
                foreach (double width in new[] { Math.BitIncrement(region.Width), Math.BitDecrement(region.Width) })
                foreach (double zoom in new[] { Math.BitIncrement(scale), Math.BitDecrement(scale) })
                {
                    Check(Math.Floor(x * zoom) == pixels.Left && Math.Ceiling((x + width) * zoom) == pixels.Right,
                        "decimal conversion cannot add or drop a pixel");
                }
            }
        }
        Check(PageTile.AtCaret(new(0, 512, 496, 24, null, false), 1, 512, 512) == new PageTile(0, 0),
            "right and bottom paper edge caret maps to its last painted tile");
        var single = new PageViewport(new RenderRegion(-1.8, 3.2, 0.01, 0.05), 1, 1);
        Check(single.Pixels == new RasterWindow(-2, 3, -1, 4) && single.Pixels.ToNativeRegion(1).Width == 0.5,
            "one-pixel and negative-origin print regions keep nonempty wire geometry");
    }

    internal static async Task RunAsync()
    {
        CheckPixelWindows();
        CancellationToken token = CancellationToken.None;
        using var capabilities = JsonDocument.Parse(Rhwp.RhwpNative.SessionCapabilities());
        bool tileSampling = capabilities.RootElement.TryGetProperty("workerTileSampling", out var enabled) && enabled.GetBoolean();
        var worker = new NativeWorkerDispatcher();
        try
        {
            PageInfo page = await worker.NewAsync(token);
            var placement = new PagePlacement(0, 0, 0, page.Width, page.Height);
            PageViewport measuredViewport = new PageTile(0, 0).Viewport(page.Width, page.Height, 0.375, 0.25);
            var (sameSize, firstTile) = await worker.MeasureAndRenderTileAsync(page, placement, measuredViewport, token);
            PageFrame separate = await worker.RenderAsync(page, measuredViewport, token);
            Check(sameSize == page && firstTile is not null && firstTile.Bgra.AsSpan().SequenceEqual(separate.Bgra),
                "the first tile of a newly measured page matches separate Native measure and render");

            byte[] scratch = new byte[PageTile.MaxPixelBytes];
            Array.Fill(scratch, (byte)0x5a);
            worker.SetViewportCacheExpanded(true);
            var (_, borrowed) = await worker.MeasureAndRenderTileAsync(page, placement, measuredViewport, token, scratch);
            Check(borrowed is not null && ReferenceEquals(borrowed.Bgra, scratch) &&
                scratch.AsSpan(0, borrowed.BgraLength).SequenceEqual(separate.Bgra) && scratch[^1] == 0x5a,
                "viewport paint reuses the caller's array and only writes the current tile's logical bytes");
            using (var scratchCancellation = new CancellationTokenSource())
            {
                scratchCancellation.Cancel();
                try
                {
                    await worker.RenderAsync(page, measuredViewport, scratchCancellation.Token, scratch);
                    throw new InvalidOperationException("a cancelled tile request unexpectedly completed");
                }
                catch (OperationCanceledException)
                {
                }
            }
            worker.SetViewportCacheExpanded(false);
            PageFrame reused = await worker.RenderAsync(page, measuredViewport, token, scratch);
            Check(ReferenceEquals(reused.Bgra, scratch) && scratch.AsSpan(0, reused.BgraLength).SequenceEqual(separate.Bgra),
                "a scratch buffer remains usable after cancellation and returning to the default cache size");

            var (differentSize, noTile) = await worker.MeasureAndRenderTileAsync(page,
                placement with { Width = page.Width + 100 }, measuredViewport, token);
            Check(differentSize == page && noTile is null, "a different paper size returns measurements before drawing");
            int frames = 0;
            foreach (double scale in new[] { 1.1, 1.25 * 1.33, 2.1 })
            foreach (PageTile tile in PageTile.Intersecting(new(0, 0, page.Width, page.Height), scale))
            {
                PageViewport viewport = tile.Viewport(page.Width, page.Height, scale, 1);
                PageFrame frame = await worker.RenderAsync(page, viewport, token);
                var actual = new RasterWindow(frame.OriginX, frame.OriginY, frame.OriginX + frame.PixelWidth,
                    frame.OriginY + frame.PixelHeight);
                Check(actual == (tileSampling ? viewport.Pixels : viewport.UnpaddedPixels) && frame.Bgra.Length == frame.PixelWidth * frame.PixelHeight * 4,
                    "native Skia returns every requested full or clipped fractional-DPI tile");
                frames++;
            }

            var start = new TextPosition(0, 0, 0, []);
            await worker.BeginEditAsync(page.Target, new(start, start), token);
            PageCaret caret = await worker.CaretAsync(page.Target, start, token)
                ?? throw new InvalidOperationException("new document caret missing");
            PageViewport line = PageTile.AtCaret(caret, 1.1, page.Width, page.Height).Viewport(page.Width, page.Height, 1.1, 1);
            PageFrame blank = await worker.RenderAsync(page, line, token);
            var timer = Stopwatch.StartNew();
            var durations = new List<double>();
            foreach (string text in new[] { "W", "한" })
            {
                timer.Restart();
                EditResult inserted = await worker.ReplaceAsync(page.Target, text, token);
                page = (await worker.ReadEditedPageAsync(page, inserted.Target, token)).Page!;
                PageFrame typed = await worker.RenderAsync(page, line, token);
                durations.Add(timer.Elapsed.TotalMilliseconds);
                Check(!blank.Bgra.AsSpan().SequenceEqual(typed.Bgra), "the caret tile shows the inserted glyph");

                timer.Restart();
                NativeCommandResult removed = await worker.ExecuteEditCommandAsync(page.Target, NativeEditKey.DeleteBackward, token);
                page = (await worker.ReadEditedPageAsync(page, removed.Edit.Target, token)).Page!;
                PageFrame erased = await worker.RenderAsync(page, line, token);
                durations.Add(timer.Elapsed.TotalMilliseconds);
                Check(blank.Bgra.AsSpan().SequenceEqual(erased.Bgra), "backspace restores the original caret tile");
            }
            EditResult begun = await worker.BeginCompositionAsync(page.Target, token);
            EditResult composing = await worker.UpdateCompositionAsync(begun.Target, begun.Outcome.CompositionId!.Value, "한", token);
            page = (await worker.ReadEditedPageAsync(page, composing.Target, token)).Page!;
            Check(!(await worker.RenderAsync(page, line, token)).Bgra.AsSpan().SequenceEqual(blank.Bgra),
                "the provisional Hangul syllable is painted by the native renderer");
            EditResult cancelled = await worker.CancelCompositionAsync(page.Target, begun.Outcome.CompositionId.Value, token);
            page = (await worker.ReadEditedPageAsync(page, cancelled.Target, token)).Page!;
            Check((await worker.RenderAsync(page, line, token)).Bgra.AsSpan().SequenceEqual(blank.Bgra),
                "cancelled Hangul composition leaves no stale glyph");
            await CheckPictureTilesAsync(worker, token);
            Console.WriteLine($"Rendered {frames} fractional-DPI tiles. Worker edit-to-caret-tile milliseconds: " +
                string.Join(", ", durations.Select(time => time.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))));
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static async Task CheckPictureTilesAsync(NativeWorkerDispatcher worker, CancellationToken token)
    {
        PageInfo page = await CreatePicturePageAsync(worker, token);
        int coloredBoundaryPixels = 0;
        foreach (double scale in new[] { 1.1, 1.25 * 1.1, 1.6 })
        {
            var whole = new PageViewport(new RenderRegion(0, 0, page.Width, page.Height), scale, scale);
            PageFrame reference = await worker.RenderAsync(page, whole, token);
            foreach (PageTile tile in PageTile.Intersecting(whole.Region, scale))
            {
                PageViewport viewport = tile.Viewport(page.Width, page.Height, scale, 1);
                PageFrame raster = await worker.RenderAsync(page, viewport, token);
                Check(viewport.Region.Width * scale <= PageTile.Size + 0.000001,
                    "the visible tile range stays on its original grid");
                for (int y = 0; y < raster.PixelHeight; y++)
                {
                    int source = ((raster.OriginY + y) * reference.PixelWidth + raster.OriginX) * 4;
                    ReadOnlySpan<byte> expected = reference.Bgra.AsSpan(source, raster.PixelWidth * 4);
                    Check(expected.SequenceEqual(raster.Bgra.AsSpan(y * raster.PixelWidth * 4, raster.PixelWidth * 4)),
                        "image tile and sampling border match the full-page pixels");
                    int seam = (PageTile.Size - raster.OriginX) * 4;
                    if (tile.Column == 1 && seam >= 0 && seam + 2 < expected.Length &&
                        expected[seam + 2] > 200 && expected[seam + 1] < 100 && expected[seam] < 80)
                        coloredBoundaryPixels++;
                }
            }
        }
        Check(coloredBoundaryPixels > 40, "the inserted color image crosses the tile sampling seam");
    }

    internal static async Task WritePictureFixtureAsync(string path)
    {
        var worker = new NativeWorkerDispatcher();
        try
        {
            PageInfo page = await CreatePicturePageAsync(worker, CancellationToken.None);
            var prepared = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, CancellationToken.None);
            try
            {
                await File.WriteAllBytesAsync(path, prepared.Bytes);
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {
                    pageWidth = page.Width, pageHeight = page.Height,
                    imageWidthCssPixels = 120.0 * 96 / 25.4, red = 225, green = 70, blue = 35,
                }));
            }
            finally { await worker.CancelSaveAsync(prepared); }
        }
        finally { await worker.CloseAsync(); }
    }

    private static async Task<PageInfo> CreatePicturePageAsync(NativeWorkerDispatcher worker, CancellationToken token)
    {
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAFElEQVR4nGN86KbMAANMDEgANwcAQjYBUleN11wAAAAASUVORK5CYII=");
        PageInfo page = await worker.NewAsync(token, discardChanges: true);
        var first = new TextPosition(0, 0, 0, []);
        await worker.BeginEditAsync(page.Target, new(first, first), token);
        EditResult inserted = await worker.InsertAddressedPictureAsync(page.Target, png, true, first, 120, token);
        return (await worker.ReadEditedPageAsync(page, inserted.Target, token)).Page!;
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}
