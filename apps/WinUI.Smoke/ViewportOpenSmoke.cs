namespace Rhwp.WinUI;

internal static class ViewportOpenSmoke
{
    internal static async Task RunAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var worker = new NativeWorkerDispatcher();
        try
        {
            var initial = (await worker.OpenWithLocationAsync(path, token, preferViewport: true)).Page;
            Require(initial.Page == 0 && initial.PageCount > 0 && !initial.PageCountComplete &&
                initial.LayoutGeneration is not null && initial.PageLabel == "1 / ?쪽", "provisional open");
            var layout = new ContinuousPageLayout();
            layout.UpdateDocument(initial, 1200);
            var view = PageViewport.Visible(initial, 0, 0, 256, 256, 1, 1)!;
            try
            {
                Require((await worker.RenderAsync(initial, view, token)).BgraLength > 0, "initial tile");
            }
            catch (StaleViewportException)
            {
                // A short document may already have settled its total-page fields.
            }

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await worker.RefreshViewportAsync(initial, cancelled.Token);
                throw new InvalidOperationException("cancelled layout request was accepted");
            }
            catch (OperationCanceledException) { }

            var current = initial;
            while (!current.PageCountComplete)
            {
                await Task.Delay(30, token);
                current = await worker.RefreshViewportAsync(current, token) ?? current;
                Require(current.Target == initial.Target && current.PageCount > current.Page, "valid page prefix");
            }
            Require(current.LayoutGeneration > initial.LayoutGeneration &&
                current.PageLabel == $"1 / {current.PageCount}쪽", "final page generation");
            layout.UpdateDocument(current, 1200);
            Require(!layout.Matches(initial) && layout.Measured(initial, 0) is null &&
                layout.Measured(current, 0) == current, "old geometry invalidated");
            try
            {
                await worker.RenderAsync(initial, view, token);
                throw new InvalidOperationException("pre-finalization frame was reused");
            }
            catch (StaleViewportException) { }

            var pixels = await worker.RenderAsync(current, view, token);
            var last = await worker.GetPageAsync(current, current.PageCount - 1, token);
            Require(last.Section is not null && last.LayoutGeneration == current.LayoutGeneration, "batch metadata");
            if (current.PageCount > 256)
            {
                foreach (uint page in new uint[] { 255, 256, 255 })
                    Require((await worker.GetPageAsync(current, page, token)).Page == page, "batch boundary");
            }

            var full = await worker.OpenAsync(path, token);
            Require(full.PageCountComplete && full.PageCount == current.PageCount &&
                full.Target != initial.Target, "synchronous open");
            var expected = await worker.RenderAsync(full, view, token);
            Require(pixels.Bgra.AsSpan(0, pixels.BgraLength).SequenceEqual(expected.Bgra.AsSpan(0, expected.BgraLength)),
                "first-page pixels after finalization");
            var final = await worker.GetPageAsync(full, full.PageCount - 1, token);
            Require(final.Width == last.Width && final.Height == last.Height && final.Section == last.Section,
                "final page dimensions");
            try
            {
                await worker.RefreshViewportAsync(initial, token);
                throw new InvalidDataException("replaced document resumed layout");
            }
            catch (InvalidOperationException) { }
            Console.WriteLine($"Viewport OK: {initial.PageCount} -> {current.PageCount}, generations {initial.LayoutGeneration} -> {current.LayoutGeneration}.");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static void Require(bool valid, string step)
    {
        if (!valid) throw new InvalidOperationException($"Viewport smoke failed: {step}");
    }
}
