using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private SearchNavigation? searchNavigation;
    private CancellationTokenSource? pendingSearch;
    private bool searchComposing;
    private bool searchUiReady;
    private bool? replaceAllAvailable;
    private SearchHighlight? searchHighlight;
    private SearchHighlight? ReplaceableSearchMatch =>
        !closing && suspendedView is null && pendingSearch is null && searchHighlight is { } shown &&
        shown.CanReplace(searchNavigation, page) ? shown : null;

    private async void OnFindClicked(object sender, RoutedEventArgs args) => await ShowSearchPanelAsync(replace: false);
    private async void OnFindReplaceClicked(object sender, RoutedEventArgs args) => await ShowSearchPanelAsync(replace: true);
    private async void OnSearchAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!DocumentActionsAvailable || page is null)
            return;
        args.Handled = true;
        await ShowSearchPanelAsync(replace: sender.Key != VirtualKey.F);
    }
    private void OnToggleReplaceClicked(object sender, RoutedEventArgs args) =>
        UpdateSearchMode(ReplaceOptionsButton.IsChecked == true);
    private void OnCloseSearchClicked(object sender, RoutedEventArgs args) => CloseSearchPanel();

    private async Task ShowSearchPanelAsync(bool replace)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || page is null)
            return;

        SearchPanel.Visibility = Visibility.Visible;
        UpdateSearchMode(replace);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (SearchPanel.Visibility == Visibility.Visible && !closing)
            {
                SearchQuery.Focus(FocusState.Programmatic);
                SearchQuery.SelectAll();
            }
        });
    }

    private void UpdateSearchMode(bool replace)
    {
        ReplaceOptionsButton.IsChecked = replace;
        ReplaceOptionsIcon.Glyph = replace ? "\uE70D" : "\uE76C";
        ReplaceRow.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
        if (replace && replaceAllAvailable is null)
            _ = LoadReplaceAllCapabilityAsync();
        RefreshSearchActions();
    }

    private void CloseSearchPanel()
    {
        if (editorBusy || searchComposing)
            return;

        SearchPanel.Visibility = Visibility.Collapsed;
        InvalidateSearchResults();
        RestorePageEditFocus();
    }

    private void OnSearchQueryChanged(object sender, TextChangedEventArgs args) => SearchCriteriaChanged();
    private void OnSearchCaseChanged(object sender, RoutedEventArgs args) => SearchCriteriaChanged();

    private void SearchCriteriaChanged()
    {
        if (!searchUiReady)
            return;

        InvalidateSearchResults();
        RefreshSearchActions();
    }

    private void OnSearchCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args) =>
        searchComposing = true;

    private void OnSearchCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args) =>
        searchComposing = false;

    private async void OnSearchPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (searchComposing || editorBusy)
            return;

        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            CloseSearchPanel();
        }
        else if (args.Key == VirtualKey.Enter && SearchQuery.FocusState != FocusState.Unfocused)
        {
            args.Handled = true;
            await FindNextAsync(1);
        }
    }

    private async void OnPreviousMatchClicked(object sender, RoutedEventArgs args) => await FindNextAsync(-1);
    private async void OnNextMatchClicked(object sender, RoutedEventArgs args) => await FindNextAsync(1);

    private Task FindNextAsync(int step)
    {
        string query = SearchQuery.Text;
        bool caseSensitive = SearchCaseSensitive.IsChecked == true;
        if (query.Length == 0)
            return Task.CompletedTask;

        return RunSearchActionAsync(async current =>
        {
            if (searchNavigation is { } old && !old.Matches(current.Target, query, caseSensitive))
                InvalidateSearchResults();

            using var request = new CancellationTokenSource();
            pendingSearch = request;
            bool IsCurrent() => ReferenceEquals(pendingSearch, request) && !request.IsCancellationRequested &&
                !closing && suspendedView is null && page is { } active &&
                active.Target == current.Target && active.FontGeneration == current.FontGeneration && SearchQuery.Text == query &&
                (SearchCaseSensitive.IsChecked == true) == caseSensitive;
            try
            {
                if (searchNavigation is null)
                {
                    if (!await worker.CanSearchAsync(request.Token))
                        throw new InvalidOperationException("사용 중인 Native 라이브러리는 문서 검색을 지원하지 않습니다.");
                    if (!IsCurrent()) return;
                    searchNavigation = new SearchNavigation(current.Target, query, caseSensitive, worker.CanPageSearch);
                }

                using var progress = BeginStatusProgress("문서에서 찾는 중…");
                await searchNavigation.MoveAsync(step, async offset =>
                {
                    var found = await worker.SearchAsync(current.Target, query, caseSensitive, request.Token, offset: offset);
                    if (!IsCurrent()) request.Cancel();
                    return found;
                }, request.Token);
                if (IsCurrent())
                    await ShowCurrentSearchMatchAsync(current, request.Token, IsCurrent);
            }
            catch (Exception) when (!IsCurrent())
            {
                // Do not overwrite a newer query or document with a stale failure.
            }
            catch
            {
                InvalidateSearchResults();
                throw;
            }
            finally
            {
                if (ReferenceEquals(pendingSearch, request))
                    pendingSearch = null;
            }
        });
    }

    private async void OnReplaceMatchClicked(object sender, RoutedEventArgs args)
    {
        if (ReplaceableSearchMatch is not { } shown)
            return;

        string replacement = ReplacementText.Text;
        await RunSearchActionAsync(async current =>
        {
            bool IsCurrent() => ReferenceEquals(shown, ReplaceableSearchMatch) &&
                shown.Owner.Matches(current.Target, SearchQuery.Text, SearchCaseSensitive.IsChecked == true);
            if (!IsCurrent())
                throw new InvalidOperationException("문서가 변경되었습니다. 다시 검색하세요.");

            CancellationToken token = CancellationToken.None;
            NativeDocumentInfo info = editorInfo is { } known && known.Target == current.Target
                ? known : await worker.GetDocumentInfoAsync(current.Target, token);
            if (!IsCurrent()) return;
            if (!info.Editing)
                info = await worker.BeginEditAsync(current.Target, shown.Results.Matches[shown.Index].Selection, token);
            if (!IsCurrent()) return;
            editorInfo = info;

            EditResult edit = await worker.ReplaceSearchMatchAsync(shown.Results, shown.Index, replacement, token);
            InvalidateSearchResults();
            if (edit.Outcome.DocumentChanged)
            {
                await RefreshEditedPageAsync(current, edit);
                if (directEditing)
                    await UpdateDirectGeometryAsync(followCaret: false);
                SearchStatus.Text = "바꿨습니다. 다음 항목을 찾으려면 다시 검색하세요.";
            }
            else
            {
                if (editorInfo is NativeDocumentInfo active)
                    editorInfo = active with { Selection = edit.Outcome.Selection };
                SearchStatus.Text = "변경된 내용이 없습니다.";
            }
        });
    }

    private async Task LoadReplaceAllCapabilityAsync()
    {
        replaceAllAvailable = false;
        try
        {
            replaceAllAvailable = await worker.CanReplaceAllAsync(CancellationToken.None);
            if (!closing && replaceAllAvailable == true)
            {
                ReplaceAllButton.Visibility = Visibility.Visible;
                RefreshSearchActions();
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            replaceAllAvailable = null;
        }
    }

    private async void OnReplaceAllClicked(object sender, RoutedEventArgs args)
    {
        string query = SearchQuery.Text;
        if (replaceAllAvailable != true || query.Length == 0)
            return;

        string replacement = ReplacementText.Text;
        bool caseSensitive = SearchCaseSensitive.IsChecked == true;
        await RunSearchActionAsync(async current =>
        {
            using var progress = BeginStatusProgress("문서 전체에서 바꾸는 중…");
            CancellationToken token = CancellationToken.None;
            // Replace all is a single bounded edit. Never pass only the visible
            // page of matches, including when the document is already editable.
            DocumentSearchResult found = await worker.SearchAsync(current.Target, query, caseSensitive, token);
            if (found.Truncated)
                throw new InvalidOperationException("검색 결과 한도에 도달했습니다. 검색 범위를 좁혀 다시 시도하세요.");
            NativeDocumentInfo info = editorInfo is { } known && known.Target == current.Target
                ? known : await worker.GetDocumentInfoAsync(current.Target, token);
            if (!info.Editing)
            {
                // A viewer needs an editable position to enter the native editor.
                SearchMatch? first = found.Matches.FirstOrDefault(match => match.Editable);
                if (first is null)
                {
                    InvalidateSearchResults();
                    SearchStatus.Text = ReplaceAllStatus(0, found.Matches.Length, found.OmittedContent);
                    return;
                }
                info = await worker.BeginEditAsync(current.Target, first.Selection, token);
            }
            editorInfo = info;

            ReplaceAllResult result = await worker.ReplaceAllMatchesAsync(current.Target, query, caseSensitive,
                replacement, token);
            InvalidateSearchResults();
            if (result.Edit.Outcome.DocumentChanged)
            {
                await RefreshEditedPageAsync(current, result.Edit);
                if (directEditing)
                    await UpdateDirectGeometryAsync(followCaret: false);
            }
            SearchStatus.Text = ReplaceAllStatus(result.ReplacedCount, result.SkippedReadOnly, result.OmittedContent);
        });
    }

    private static string ReplaceAllStatus(int replaced, int skipped, bool omitted) =>
        (replaced == 0 ? "바뀐 내용이 없습니다." : $"{replaced}개 항목을 바꿨습니다.")
        + (skipped == 0 ? "" : $" · 읽기 전용 {skipped}개")
        + (omitted ? " · 검색할 수 없는 문서 내용이 있습니다." : "");

    private async Task RunSearchActionAsync(Func<PageInfo, Task> action)
    {
        if (!DocumentActionsAvailable || searchComposing || page is not PageInfo current)
            return;

        editorBusy = true;
        RefreshButtons();
        try
        {
            await action(current);
        }
        catch (Exception error)
        {
            SearchStatus.Text = "검색 작업을 처리할 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }

    private async Task ShowCurrentSearchMatchAsync(PageInfo current, CancellationToken token, Func<bool> isCurrent)
    {
        searchHighlight = null;
        DrawSearchHighlight(null);
        if (searchNavigation is not { Results: { } results } navigation)
            return;

        if (results.Matches.Length == 0)
        {
            SearchStatus.Text = "일치하는 내용을 찾지 못했습니다." + SearchLimitMessage(results, navigation.Limited);
            return;
        }

        SearchMatch match = results.Matches[navigation.Index];
        SearchRectangle[] rectangles = await worker.GetSearchRectanglesAsync(current, results, navigation.Index, token);
        if (!isCurrent())
            return;

        SearchRectangle? first = rectangles.OrderBy(rectangle => rectangle.Page)
            .ThenBy(rectangle => rectangle.Bounds.Y).ThenBy(rectangle => rectangle.Bounds.X).FirstOrDefault();
        string total = navigation.Count?.ToString() ?? $"{navigation.Found}+";
        string Status(string location) => $"{navigation.Number} / {total} · {location}"
            + (match.Editable ? "" : PdfSource is null ? " · 읽기 전용"
                : " · 읽기 전용 영역입니다. 본문으로 인식되지 않은 PDF 글자와 보호된 영역은 바꿀 수 없습니다.")
            + SearchLimitMessage(results, navigation.Limited);

        PagePlacement? placement = first is null ? null : await EnsurePagePlacementAsync(current, first.Page, token);
        if (!isCurrent())
            return;
        if (first is null || placement is not { } destination)
        {
            SearchStatus.Text = Status("이 항목의 화면 위치를 확인할 수 없습니다.");
            return;
        }

        searchHighlight = new(navigation, results, navigation.Index, current.FontGeneration, rectangles);
        DrawSearchHighlight(current);
        if (SearchHighlightCanvas.Children.Count == 0)
        {
            searchHighlight = null;
            SearchStatus.Text = Status("이 항목의 화면 위치를 확인할 수 없습니다.");
            return;
        }
        SearchStatus.Text = Status($"{first.Page + 1}쪽");
        ShowDocumentPoint(destination, first.Bounds.X, first.Bounds.Y, first.Bounds.Height);
        QueueRender();
    }

    private string SearchLimitMessage(DocumentSearchResult results, bool limited) =>
        (limited ? " · 검색 범위 또는 결과 한도에 도달했습니다." : "")
        + (!results.OmittedContent ? "" : PdfSource == PdfOpenLayout.Fidelity
            ? " · 원래 배치에서 찾을 수 없는 본문은 ‘PDF 편집용으로 열기…’를 사용해 보세요."
            : " · 검색할 수 없는 문서 내용이 있습니다.");

    private void InvalidateSearchResults()
    {
        pendingSearch?.Cancel();
        searchNavigation = null;
        searchHighlight = null;
        SearchStatus.Text = "";
        DrawSearchHighlight(null);
    }

    private void RefreshSearchActions()
    {
        if (!searchUiReady)
            return;

        bool available = DocumentActionsAvailable;
        if ((page is not null && searchNavigation is { } search &&
             !search.Matches(page.Target, SearchQuery.Text, SearchCaseSensitive.IsChecked == true)) ||
            (page is null && available))
            InvalidateSearchResults();
        if (page is null && available && SearchPanel.Visibility == Visibility.Visible)
            SearchPanel.Visibility = Visibility.Collapsed;

        bool enabled = available && page is not null;
        FindToolbarButton.IsEnabled = enabled;
        ReplaceOptionsButton.IsEnabled = enabled;
        SearchQuery.IsReadOnly = !enabled;
        ReplacementText.IsReadOnly = !enabled;
        SearchCaseSensitive.IsEnabled = enabled;
        PreviousMatchButton.IsEnabled = enabled && SearchQuery.Text.Length > 0;
        NextMatchButton.IsEnabled = PreviousMatchButton.IsEnabled;
        ReplaceMatchButton.IsEnabled = enabled && ReplaceableSearchMatch is not null;
        ReplaceAllButton.IsEnabled = PreviousMatchButton.IsEnabled && replaceAllAvailable == true;
        CloseSearchButton.IsEnabled = !editorBusy;
    }

    private void DrawSearchHighlight(PageInfo? current)
    {
        if (!searchUiReady)
            return;

        SearchHighlightCanvas.Children.Clear();
        if (searchHighlight is not { } highlight || !highlight.IsCurrent(searchNavigation, current) ||
            continuousPages is not { } layout)
            return;

        var brush = (Brush)SearchHighlightCanvas.Resources["SearchHighlightBrush"];
        foreach (SearchRectangle rectangle in highlight.Rectangles)
        {
            if (!layout.TryGet(rectangle.Page, out PagePlacement placement))
                continue;

            CaretBounds bounds = rectangle.Bounds;
            double left = Math.Clamp(bounds.X, 0, placement.Width);
            double top = Math.Clamp(bounds.Y, 0, placement.Height);
            double right = Math.Clamp(bounds.X + bounds.Width, 0, placement.Width);
            double bottom = Math.Clamp(bounds.Y + bounds.Height, 0, placement.Height);
            if (right <= left || bottom <= top)
                continue;

            var outline = new Rectangle
            {
                Width = (right - left) * zoom, Height = (bottom - top) * zoom,
                Stroke = brush, StrokeThickness = 2,
            };
            Canvas.SetLeft(outline, (placement.Left + left) * zoom);
            Canvas.SetTop(outline, (placement.Top + top) * zoom);
            SearchHighlightCanvas.Children.Add(outline);
        }
    }
}
