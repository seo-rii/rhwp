using Rhwp.WinUI;

internal static class SearchSmoke
{
    public static async Task RunAsync(string publicForm)
    {
        await CheckNavigationAsync();
        var worker = new NativeWorkerDispatcher();
        CancellationToken token = CancellationToken.None;
        try
        {
            if (!await worker.CanSearchAsync(token))
            {
                Console.WriteLine("Native search smoke skipped: loaded library does not provide workerTextSearch.");
                return;
            }

            PageInfo form = await worker.OpenAsync(publicForm, token);
            const string query = "생년월일";
            const string newText = "신청일자";
            DocumentSearchResult matches = await worker.SearchAsync(form.Target, query, true, token);
            Assert(matches.Target == form.Target && matches.Matches.Length == 2 && !matches.Truncated &&
                matches.Matches.All(match => match.Editable && match.Selection.Anchor.CellPath.Length == 2),
                "distinct matches in nested table cells");

            SearchMatch first = matches.Matches[0];
            SearchMatch second = matches.Matches[1];
            Assert(!first.Selection.Anchor.CellPath.SequenceEqual(second.Selection.Anchor.CellPath),
                "applicant and child addresses differ");
            Assert((await worker.GetSearchRectanglesAsync(form, matches, 0, token)).Length != 0,
                "native search highlights have page geometry");
            DocumentSearchResult limited = await worker.SearchAsync(form.Target, query, true, token, maxMatches: 1);
            Assert(limited.Matches.Length == 1 && limited.Truncated, "native match limit is exposed");

            NativeDocumentInfo prior = await worker.GetDocumentInfoAsync(form.Target, token);
            Assert(!prior.Editing && !prior.IsDirty, "viewing search matches does not enter the editor");
            await worker.BeginEditAsync(form.Target, second.Selection, token);
            EditResult changed = await worker.ReplaceSearchMatchAsync(matches, 0, newText, token);
            Assert(changed.Outcome.DocumentChanged && changed.Outcome.HistoryChanged && changed.Target != form.Target,
                "explicit search replacement is undoable");
            await RejectStale(worker.ReplaceSearchMatchAsync(matches, 1, newText, token));
            await RejectStale(worker.GetSearchRectanglesAsync(form, matches, 1, token));

            DocumentSearchResult remaining = await worker.SearchAsync(changed.Target, query, true, token);
            Assert(remaining.Matches.Length == 1 &&
                remaining.Matches[0].Selection.Anchor.CellPath.SequenceEqual(second.Selection.Anchor.CellPath),
                "explicit replacement leaves the other hit untouched");
            DocumentSearchResult replaced = await worker.SearchAsync(changed.Target, newText, true, token);
            Assert(replaced.Matches.Length == 1 &&
                replaced.Matches[0].Selection.Anchor.CellPath.SequenceEqual(first.Selection.Anchor.CellPath),
                "new text appears only at the addressed hit");
            EditResult undone = await worker.UndoAsync(changed.Target, token);
            Assert(undone.Outcome.Selection.Anchor.CellPath.SequenceEqual(second.Selection.Anchor.CellPath),
                "undo restores the prior live selection");
            Assert((await worker.SearchAsync(undone.Target, query, true, token)).Matches.Length == 2,
                "undo restores both hits");
            if (worker.CanPageSearch)
                await CheckPagedSearchAsync(worker, token);
            Console.WriteLine("Native search: nested-cell hits and highlights, stale revision rejection, limit, replace and undo.");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static async Task CheckNavigationAsync()
    {
        var target = new DocumentTarget(1, 2);
        var calls = new List<int>();
        int count = 128 * 100 + 7;
        Task<DocumentSearchResult> Load(int offset)
        {
            calls.Add(offset);
            var matches = Enumerable.Range(offset, Math.Clamp(count - offset, 0, 128)).Select(i =>
            {
                var anchor = new TextPosition(0, 0, (uint)i, []);
                return new SearchMatch(new TextSelection(anchor, anchor with { ScalarOffset = (uint)i + 1 }), i != 128);
            }).ToArray();
            return Task.FromResult(new DocumentSearchResult(target, matches, offset + matches.Length < count, false));
        }

        var navigation = new SearchNavigation(target, "a", false, true);
        Task Move(int step) => navigation.MoveAsync(step, Load, CancellationToken.None);
        await Move(-1);
        Assert(navigation.Number == count && navigation.Count == count && navigation.Index == 6 && calls.Count < 20,
            "previous on a fresh search locates the last page without fetching every page");
        calls.Clear();
        await Move(1);
        for (int i = 1; i < 128; i++)
            await Move(1);
        Assert(navigation.Number == 128 && calls.Count == 0, "first page is reused through hit 128");
        await Move(1);
        Assert(navigation.Number == 129 && navigation.Index == 0 && calls.SequenceEqual([128]) &&
            !navigation.Results!.Matches[0].Editable, "page offset includes read-only hits");
        await Move(-1);
        Assert(navigation.Number == 128 && navigation.Index == 127 && calls.Count == 1, "previous crosses a page");
        Assert(!navigation.Matches(target, "b", false) && !navigation.Matches(target, "a", true) &&
            !navigation.Matches(target with { Revision = 3 }, "a", false) &&
            !navigation.Matches(target with { DocumentId = 2 }, "a", false), "criteria and target invalidate the cursor");

        var active = new PageInfo(target, 1, 0, 1, 600, 800);
        SearchHighlight Highlight() => new(navigation, navigation.Results!, navigation.Index, active.FontGeneration,
            [new SearchRectangle(0, new CaretBounds(10, 20, 30, 15))]);
        var shown = Highlight();
        Assert(shown.CanReplace(navigation, active), "visible editable hit");
        await Move(1);
        Assert(!Highlight().CanReplace(navigation, active), "visible read-only hit");
        await Move(1);
        Assert(!shown.CanReplace(navigation, active), "failed highlight after crossing a page cannot reuse hit 128");
        shown = Highlight();
        Assert(shown.CanReplace(navigation, active) &&
            !(shown with { Rectangles = [] }).CanReplace(navigation, active) &&
            !shown.CanReplace(navigation, null) &&
            !shown.CanReplace(navigation, active with { FontGeneration = 2 }) &&
            !shown.CanReplace(navigation, active with { Target = target with { Revision = 3 } }) &&
            !shown.CanReplace(new SearchNavigation(target, "b", false, true), active),
            "missing geometry, suspended tab, stale layout, revision and query all block replacement");
        await Move(1);
        Assert(!shown.CanReplace(navigation, active), "failure on the same results page cannot reuse the previous hit");

        calls.Clear();
        count = 256;
        navigation = new SearchNavigation(target, "a", false, true);
        for (int i = 0; i < count + 1; i++)
            await Move(1);
        Assert(navigation.Number == 1 && navigation.Count == count && calls.SequenceEqual([0, 128]),
            "an exact page boundary wraps without a speculative extra request");
        calls.Clear();
        navigation = new SearchNavigation(target, "a", false, false);
        await Move(-1);
        Assert(navigation.Number == 128 && navigation.Limited && calls.SequenceEqual([0]),
            "legacy worker never receives a paged request");

        calls.Clear();
        count = 128;
        navigation = new SearchNavigation(target, "a", false, true);
        async Task<DocumentSearchResult> Limited(int offset) => (await Load(offset)) with { Truncated = true };
        await navigation.MoveAsync(-1, Limited, CancellationToken.None);
        Assert(navigation.Number == 128 && navigation.Limited && calls.SequenceEqual([0, 128]),
            "empty but truncated page ends traversal");
        await navigation.MoveAsync(1, Limited, CancellationToken.None);
        Assert(navigation.Number == 1 && calls.Count == 2, "known traversal end is not queried again");

        calls.Clear();
        count = 0;
        navigation = new SearchNavigation(target, "a", false, true);
        await navigation.MoveAsync(-1, Limited, CancellationToken.None);
        await navigation.MoveAsync(1, Limited, CancellationToken.None);
        Assert(navigation.Count == 0 && navigation.Limited && calls.SequenceEqual([0]),
            "no selectable matches remains empty in both directions");

        count = 129;
        navigation = new SearchNavigation(target, "a", false, true);
        for (int i = 0; i < 128; i++)
            await Move(1);
        using var cancelled = new CancellationTokenSource();
        var delayed = new TaskCompletionSource<DocumentSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task moving = navigation.MoveAsync(1, _ => delayed.Task, cancelled.Token);
        var prior = navigation;
        cancelled.Cancel();
        navigation = new SearchNavigation(target, "b", false, true);
        await Move(1);
        var newer = Highlight();
        delayed.SetResult(await Load(128));
        try
        {
            await moving;
            throw new InvalidOperationException("A cancelled page was adopted.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        Assert(prior.Number == 128 && prior.Count is null, "stale reply leaves selection unchanged");
        Assert(newer.CanReplace(navigation, active) && !newer.CanReplace(prior, active),
            "late reply belongs to the cancelled search and cannot discard the newer selection");
    }

    private static async Task CheckPagedSearchAsync(NativeWorkerDispatcher worker, CancellationToken token)
    {
        PageInfo blank = await worker.NewAsync(token, discardChanges: true);
        var start = new TextPosition(0, 0, 0, []);
        await worker.BeginEditAsync(blank.Target, new TextSelection(start, start), token);
        EditResult seeded = await worker.ReplaceAsync(blank.Target, new string('x', 129), token);
        var navigation = new SearchNavigation(seeded.Target, "x", true, worker.CanPageSearch);
        Task<DocumentSearchResult> Load(int offset) => worker.SearchAsync(seeded.Target, "x", true, token, offset: offset);
        for (int i = 0; i < 129; i++)
            await navigation.MoveAsync(1, Load, token);
        DocumentSearchResult last = navigation.Results!;
        Assert(navigation.Count == 129 && navigation.Number == 129 && navigation.Index == 0 &&
            last.Matches[0].Selection.Anchor.ScalarOffset == 128, "129th hit starts on the next search page");
        Assert((await worker.GetSearchRectanglesAsync(blank with { Target = seeded.Target }, last, 0, token)).Length > 0,
            "129th hit has geometry");
        if (await worker.CanReplaceAllAsync(token))
        {
            try
            {
                await worker.ReplaceAllMatchesAsync(seeded.Target, "x", true, "y", token);
                throw new InvalidOperationException("Replace all accepted a partial set of hits.");
            }
            catch (NativeRequestException error) when (error.Code == "limitExceeded") { }
            Assert((await Load(128)).Matches.Length == 1, "rejecting partial replace all leaves the revision unchanged");
        }
        EditResult changed = await worker.ReplaceSearchMatchAsync(last, navigation.Index, "y", token);
        await RejectStale(Load(128));
        DocumentSearchResult changedHit = await worker.SearchAsync(changed.Target, "y", true, token);
        Assert(changedHit.Matches.Single().Selection.Anchor.ScalarOffset == 128, "only the selected tail hit is replaced");
        Console.WriteLine("Native search: paged navigation and replacement across hit 128.");
    }

    private static async Task RejectStale(Task operation)
    {
        try
        {
            await operation;
        }
        catch (InvalidOperationException error) when (error.Message.Contains("staleRevision", StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException("Native search accepted an outdated revision.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("Native search smoke: " + message);
    }
}
