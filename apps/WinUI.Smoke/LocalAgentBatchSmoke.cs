using Rhwp.WinUI;

internal static class LocalAgentBatchSmoke
{
    internal static async Task RunWorkerAsync(string? fixture)
    {
        var token = CancellationToken.None;
        var source = new NativeWorkerDispatcher();
        try
        {
            var blank = await source.NewAsync(token);
            var start = new TextPosition(0, 0, 0, []);
            var written = await source.WriteAgentTextAsync(blank, new(start, start), "first\nsecond", token);
            var info = await source.GetDocumentInfoAsync(written.Target, token);
            var page = await source.GetPageAsync(blank with { Target = written.Target, PageCount = info.PageCount }, 0, token);
            var before = await source.ExportRecoverySnapshotAsync(page.Target, DocumentFormat.Hwpx, token);
            var pendingSave = await source.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
            var state = await source.GetDocumentInfoAsync(page.Target, token);
            var pixels = await RenderAsync(source, page);
            using (var frozen = await source.CaptureDocumentSnapshotAsync(page, token))
            {
                var fork = new NativeWorkerDispatcher();
                try
                {
                    var copy = await fork.OpenDocumentSnapshotAsync(frozen, token);
                    Expect((await RenderAsync(fork, copy)).Bgra.AsSpan().SequenceEqual(pixels.Bgra), "lossless frozen inputs render identical Skia pixels");
                }
                finally { await fork.CloseAsync(); }
            }
            var context = await source.ReadAgentWritingContextAsync(page, null, token);
            var targets = context.Targets!.Where(t => t.Range is not null && t.Length > 0).Take(2).ToArray();
            Expect(targets.Length == 2, "two writable body paragraphs");
            var review = new LocalAgentReview(context);
            var (_, digest) = review.Read();
            var a = review.Propose(new(digest, "changed first", targets[0].Id));
            var b = review.Propose(new(digest, "changed second", targets[1].Id));
            await using (var prepared = await source.PrepareAgentBatchAsync(page, context, [a, b], token))
            {
                Expect(prepared.AffectedPages.SequenceEqual([0u]), "preview opens the affected document page");
                Expect(State(await source.GetDocumentInfoAsync(page.Target, token)) == State(state), "preview preserves live selection, revision, dirty and Undo");
                Expect((await source.ExportRecoverySnapshotAsync(page.Target, DocumentFormat.Hwpx, token)).Bytes.AsSpan().SequenceEqual(before.Bytes), "preview preserves live serialized document");
                Expect(!(await RenderAsync(prepared.Worker, prepared.After)).Bgra.AsSpan().SequenceEqual(pixels.Bgra), "preview renders the actual edited document");
                var result = await source.CommitDocumentSnapshotAsync(page.Target, prepared.Snapshot, prepared.SourceSelection, token);
                page = await source.GetPageAsync(page with { Target = result.Target }, 0, token);
            }
            // The earlier pending user save remains valid after both types of snapshot.
            Expect((await source.CancelSaveAsync(pendingSave)).Dirty, "read-only snapshots retain the original pending user save token");
            var undone = await source.UndoAsync(page.Target, token);
            page = await source.GetPageAsync(page with { Target = undone.Target }, 0, token);
            Expect((await source.ExportRecoverySnapshotAsync(page.Target, DocumentFormat.Hwpx, token)).Bytes.AsSpan().SequenceEqual(before.Bytes), "one Undo restores both writes together");
            Expect((await RenderAsync(source, page)).Bgra.AsSpan().SequenceEqual(pixels.Bgra), "one Undo restores original Skia pixels");
            context = await source.ReadAgentWritingContextAsync(page, null, token);
            targets = context.Targets!.Where(t => t.Range is not null && t.Length > 0).Take(2).ToArray();
            var failing = new[]
            {
                new LocalAgentEdit(1, context, new(context.ComputeHash(), "fail", targets[0].Id)
                    { Operation = new TestWrite(targets[0].Range!, "must not publish", true) }) { ToolCall = new(1, "set_cell_text") },
                new LocalAgentEdit(2, context, new(context.ComputeHash(), "write", targets[1].Id)
                    { Operation = new TestWrite(targets[1].Range!, "scratch only", false) }) { ToolCall = new(2, "set_cell_text") },
            };
            state = await source.GetDocumentInfoAsync(page.Target, token);
            try { await using var unexpected = await source.PrepareAgentBatchAsync(page, context, failing, token); throw new Exception("expected injected failure"); }
            catch (InvalidOperationException error) when (error.Message == "injected later failure") { }
            Expect(State(await source.GetDocumentInfoAsync(page.Target, token)) == State(state), "later command failure leaves source and Undo unchanged");
            Expect((await RenderAsync(source, page)).Bgra.AsSpan().SequenceEqual(pixels.Bgra), "later command failure leaves source pixels unchanged");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await using var unexpected = await source.PrepareAgentBatchAsync(page, context, [failing[1]], cancelled.Token); throw new Exception("expected cancellation"); }
            catch (OperationCanceledException) { }
            Expect(State(await source.GetDocumentInfoAsync(page.Target, token)) == State(state), "accepted cancellation leaves source unchanged");

            using var surviving = await source.CaptureDocumentSnapshotAsync(page, token);
            await source.CloseAsync();
            var independent = new NativeWorkerDispatcher();
            try
            {
                var reopened = await independent.OpenDocumentSnapshotAsync(surviving, token);
                Expect((await RenderAsync(independent, reopened)).Bgra.AsSpan().SequenceEqual(pixels.Bgra), "snapshot survives source worker/thread shutdown");
            }
            finally { await independent.CloseAsync(); }
        }
        finally { await source.CloseAsync(); }
        if (fixture is not null) await CheckFixtureAsync(fixture);
        Console.WriteLine("Native AI review: real Skia equality/difference, source/save-token immutability, one Undo, failed/cancelled work and cross-thread snapshot lifetime passed.");
    }

    private static async Task CheckFixtureAsync(string path)
    {
        var source = new NativeWorkerDispatcher(); var fork = new NativeWorkerDispatcher();
        try
        {
            var page = await source.OpenAsync(path, CancellationToken.None);
            using var frozen = await source.CaptureDocumentSnapshotAsync(page, CancellationToken.None);
            var copy = await fork.OpenDocumentSnapshotAsync(frozen, CancellationToken.None);
            Expect(page.PageCount == copy.PageCount, "official fixture page count retained");
            foreach (uint number in new[] { 0u, page.PageCount - 1 }.Distinct())
            {
                var original = await source.GetPageAsync(page, number, CancellationToken.None);
                var cloned = await fork.GetPageAsync(copy, number, CancellationToken.None);
                Expect(original.Width == cloned.Width && original.Height == cloned.Height, "official fixture page geometry retained");
                var originalPixels = await RenderAsync(source, original);
                var clonedPixels = await RenderAsync(fork, cloned);
                Expect(originalPixels.Bgra.AsSpan().SequenceEqual(clonedPixels.Bgra), "official fixture before/after fork Skia pixels retained");
            }
        }
        finally { await Task.WhenAll(source.CloseAsync(), fork.CloseAsync()); }
    }

    private static Task<PageFrame> RenderAsync(NativeWorkerDispatcher worker, PageInfo page)
    {
        double scale = Math.Min(1, 640 / Math.Max(page.Width, page.Height));
        return worker.RenderAsync(page, new(new(0, 0, page.Width, page.Height), scale, scale), CancellationToken.None);
    }
    private static string State(NativeDocumentInfo info) => System.Text.Json.JsonSerializer.Serialize(info);

    private sealed record TestWrite(TextSelection At, string Text, bool Fail) : LocalAgentOperation("검증용 변경")
    {
        internal override Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
            LocalAgentContext context, TextSelection range, CancellationToken token) => Fail
            ? throw new InvalidOperationException("injected later failure") : worker.WriteAgentTextAsync(page, At, Text, token);
    }

    internal static async Task RunAsync()
    {
        TextSelection Range(uint paragraph) => new(new(0, paragraph, 0, []), new(0, paragraph, 1, []));
        var context = new LocalAgentContext("page", "a\nb\nc", false, true, 1)
        { Source = new(1, 0), FontGeneration = 0, Targets = [new("a", "첫 문단", 0, 1, Range(0)),
            new("b", "둘째 문단", 2, 1, Range(1)), new("c", "셋째 문단", 4, 1, Range(2))] };
        var adjacent = new TextSelection(new(0, 0, 3, [], 2), new(0, 0, 3, [], 1));
        Expect(LocalAgentDocumentTools.AtRangeScalar(adjacent, 3).InlineAffinity == 1 &&
            LocalAgentDocumentTools.AtRangeScalar(adjacent, 3, trailing: true).InlineAffinity == 2 &&
            LocalAgentDocumentTools.AtRangeScalar(adjacent, 4).InlineAffinity == 0 &&
            !LocalAgentDocumentTools.ContainsCaret(adjacent, new(0, 0, 3, [])), "agent ranges preserve adjacent inline slots");
        var review = new LocalAgentReview(context);
        var (_, digest) = review.Read();
        var a = review.Propose(new(digest, "A", "a"));
        var b = review.Propose(new(digest, "B", "b"));
        var c = review.Propose(new(digest, "C", "c"));
        var plan = LocalAgentBatchPlan.Create(context, [a, b]);
        Expect(plan.Steps[0].Edit == b && plan.Steps[1].Edit == a, "descending addresses protect remaining text targets");
        Expect(!review.BeginBatch([a, a]) && a.Status == LocalAgentEditStatus.Pending, "duplicate group rejected atomically");
        Expect(review.BeginBatch([a, b]), "begin group");
        Expect(!review.Begin(a) && a.Status == LocalAgentEditStatus.Applying && b.Status == LocalAgentEditStatus.Applying,
            "individual approval cannot race the group");
        review.FinishBatch([a, b], LocalAgentEditStatus.Pending);
        Expect(a.Status == LocalAgentEditStatus.Pending && b.Status == LocalAgentEditStatus.Pending, "failed scratch leaves all proposals pending");
        Expect(review.BeginBatch([a, b]), "retry group");
        var next = context with { Source = new(1, 1), Text = "A\nB\nc" };
        review.FinishBatch([a, b], LocalAgentEditStatus.Applied, next);
        Expect(a.Status == LocalAgentEditStatus.Applied && b.Status == LocalAgentEditStatus.Applied && c.Status == LocalAgentEditStatus.Pending,
            "publish all group decisions before rebasing an independent target");
        review.Finish(c, LocalAgentEditStatus.Rejected);
        await review.DecisionsAsync(wait: true, CancellationToken.None);

        var blocked = new LocalAgentEdit(4, context, new(digest, "equation", "a")
            { Operation = new LocalAgentObjectEdit("수식", Range(0), new { kind = "equation" }) })
            { ToolCall = new(4, "insert_equation") };
        Expect(!LocalAgentBatchPlan.CanCombine(blocked), "structural actions require separate target review");
        Console.WriteLine("AI edit groups: descending addressing, atomic decisions, failure retry and independent-target rebase passed.");
    }

    private static void Expect(bool value, string name) { if (!value) throw new Exception(name); }
}
