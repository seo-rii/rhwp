using System.Diagnostics;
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
                int expectedEnd = index * PageTile.Size + (viewport == full ? PageTile.Size : 412);
                Check(pixels == new RasterWindow(index * PageTile.Size, index * PageTile.Size, expectedEnd, expectedEnd),
                    "full and partial tiles keep exact integer pixel edges");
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
        var worker = new NativeWorkerDispatcher();
        try
        {
            PageInfo page = await worker.NewAsync(token);
            int frames = 0;
            foreach (double scale in new[] { 1.1, 1.25 * 1.33, 2.1 })
            foreach (PageTile tile in PageTile.Intersecting(new(0, 0, page.Width, page.Height), scale))
            {
                PageViewport viewport = tile.Viewport(page.Width, page.Height, scale, 1);
                PageFrame frame = await worker.RenderAsync(page, viewport, token);
                var actual = new RasterWindow(frame.OriginX, frame.OriginY, frame.OriginX + frame.PixelWidth,
                    frame.OriginY + frame.PixelHeight);
                Check(actual == viewport.Pixels && frame.Bgra.Length == frame.PixelWidth * frame.PixelHeight * 4,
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
            Console.WriteLine($"Rendered {frames} fractional-DPI tiles. Worker edit-to-caret-tile milliseconds: " +
                string.Join(", ", durations.Select(time => time.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))));
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}
