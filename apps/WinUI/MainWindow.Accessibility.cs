using System.Diagnostics;

namespace Rhwp.WinUI;

public sealed partial class MainWindow
{
    private (DocumentTarget Target, ulong FontGeneration)? automationDocument;
    private readonly Dictionary<uint, DocumentAutomationSnapshot> automationSnapshots = [];
    private readonly HashSet<uint> failedAutomationPages = [];
    private CancellationTokenSource? automationRequest;
    private uint? requestedAutomationPage;

    // The current page comes first. Its neighbours let a reader continue past
    // the page boundary without waiting for the tree to be replaced.
    private static IEnumerable<uint> AutomationPageOrder(PageInfo current)
    {
        yield return current.Page;
        if (current.Page + 1 < current.PageCount)
            yield return current.Page + 1;
        if (current.Page > 0)
            yield return current.Page - 1;
    }

    private void ChangeFormControl(DocumentFormAddress form, object change)
    {
        if (page is not { } requested || !CanQueueDirectEdit)
            return;
        EnqueueDirectEdit(async () =>
        {
            // The address belongs to the revision that assistive technology read.
            if (page is not { } current || current.Target != requested.Target)
                return;
            if (editorInfo is not { Editing: true, Selection: not null })
                editorInfo = await worker.BeginEditAsync(current.Target, new TextSelection(form.Position, form.Position),
                    CancellationToken.None);
            EditResult edit = await worker.SetFormControlAsync(current.Target, form, change, CancellationToken.None);
            await RefreshEditedPageAsync(current, edit);
            await UpdateDirectGeometryAsync(followCaret: false);
        });
    }

    private void UpdateAutomationDocument(PageInfo? current)
    {
        PageCanvas.UpdateAutomationViewport(PageScroll, zoom);
        PageCanvas.FormChangeRequested ??= ChangeFormControl;
        if (current is not null && firstPaintDocument == current.Target.DocumentId)
            return;

        // Invalidate old bounds immediately, but submit only the latest
        // changed snapshot after the edit queue yields the native worker.
        (DocumentTarget Target, ulong FontGeneration)? identity = current is null || directQueueRunning
            ? null : (current.Target, current.FontGeneration);
        if (identity != automationDocument || identity is null)
        {
            automationRequest?.Cancel();
            automationRequest = null;
            requestedAutomationPage = null;
            automationDocument = identity;
            automationSnapshots.Clear();
            failedAutomationPages.Clear();
        }
        if (identity is null || current is null)
        {
            PageCanvas.SetAutomationPages([]);
            return;
        }

        uint[] wanted = AutomationPageOrder(current).ToArray();
        foreach (uint index in automationSnapshots.Keys.Except(wanted).ToArray())
            automationSnapshots.Remove(index);
        ShowAutomationPages();

        uint? next = wanted.Where(index => !automationSnapshots.ContainsKey(index) &&
            !failedAutomationPages.Contains(index)).Select(index => (uint?)index).FirstOrDefault();
        if (automationRequest is not null)
        {
            if (next is null || next == requestedAutomationPage)
                return;
            automationRequest.Cancel();
            automationRequest = null;
        }
        requestedAutomationPage = next;
        if (next is { } missing)
        {
            var request = new CancellationTokenSource();
            automationRequest = request;
            _ = LoadAutomationPageAsync(current with { Page = missing }, request);
        }
    }

    private void ShowAutomationPages()
    {
        var pages = new List<DocumentAutomationPage>();
        foreach (var (index, snapshot) in automationSnapshots.OrderBy(entry => entry.Key))
        {
            PagePlacement placement = default;
            continuousPages?.TryGet(index, out placement);
            pages.Add(new DocumentAutomationPage(snapshot, placement.Left, placement.Top));
        }
        PageCanvas.SetAutomationPages(pages);
    }

    private async Task LoadAutomationPageAsync(PageInfo requested, CancellationTokenSource request)
    {
        using (request)
        {
            bool active() => !closing && !request.IsCancellationRequested && ReferenceEquals(automationRequest, request);
            bool finished = false;
            try
            {
                DocumentAutomationSnapshot? snapshot = await worker.GetAutomationPageAsync(requested, request.Token);
                if (!active())
                    return;
                finished = true;
                if (snapshot is null)
                    failedAutomationPages.Add(requested.Page);
                else
                    automationSnapshots[requested.Page] = snapshot;
            }
            catch (OperationCanceledException) when (closing || request.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                if (active())
                {
                    finished = true;
                    failedAutomationPages.Add(requested.Page);
                    Debug.WriteLine(error);
                }
            }
            finally
            {
                if (ReferenceEquals(automationRequest, request))
                {
                    automationRequest = null;
                    requestedAutomationPage = null;
                }
            }
            if (finished)
                UpdateAutomationDocument(page);
        }
    }
}
