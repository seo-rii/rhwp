using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum PageEditArea { Header, Footer, Watermark }

    private sealed record PageAreaEdit(
        PageInfo Page, PageEditArea Area, CaretBounds Bounds, TextPosition? StartPosition,
        NativeHeaderFooterParagraph[] Paragraphs, Func<string[], CancellationToken, Task<EditResult>> Write)
    {
        public bool Composing { get; set; }
    }

    private PageAreaEdit? pageAreaEdit;

    private static string PageEditAreaLabel(PageEditArea area) => area switch
    {
        PageEditArea.Header => "머리말",
        PageEditArea.Footer => "꼬리말",
        _ => "워터마크",
    };

    private async void OnWatermarkEditClicked(object sender, RoutedEventArgs args) =>
        await BeginPageAreaEditAsync(PageEditArea.Watermark);

    private async Task BeginPageAreaEditAsync(PageEditArea area, PageClick? click = null)
    {
        await SettleDirectInputAsync();
        if (!(area == PageEditArea.Watermark ? watermarkEditAvailable : headerFooterEditAvailable) ||
            !DocumentActionsAvailable || page is not { } requested ||
            (click is not null && (!ReferenceEquals(lastPageClick, click) ||
                click.Target != requested.Target || click.Page != requested.Page)))
            return;

        string label = PageEditAreaLabel(area);
        if (click is null)
        {
            editorBusy = true;
            RefreshButtons();
        }
        try
        {
            CancellationToken token = CancellationToken.None;
            PagePlacement? placement = await EnsurePagePlacementAsync(requested, requested.Page, token);
            if (placement is not { } sheet || !IsCurrentHeaderFooterPage(requested))
                return;

            PageAreaEdit mode;
            string scope;
            if (area == PageEditArea.Watermark)
            {
                NativeWatermark data = await worker.GetWatermarkAsync(requested, token);
                scope = $"{data.Section + 1}구역";
                mode = new(requested, area, data.Bounds, data.StartPosition, [new(true, data.Text)],
                    (texts, cancellation) => worker.SetWatermarkAsync(requested.Target, data.Section, texts[0], cancellation));
            }
            else
            {
                bool isHeader = area == PageEditArea.Header;
                NativeHeaderFooter data = await worker.GetHeaderFooterAsync(requested, isHeader, token);
                if (click?.PageLocation is { } point && (data.Bounds is not { } hit ||
                    point.X < hit.X || point.Y < hit.Y || point.X >= hit.X + hit.Width || point.Y >= hit.Y + hit.Height))
                    return;

                scope = HeaderFooterScope(data);
                // Older engines can edit the same paragraphs but do not supply a geometry rectangle.
                CaretBounds bounds = data.Bounds ?? new(sheet.Width / 10,
                    isHeader ? sheet.Height / 20 : sheet.Height * 0.95, sheet.Width * 0.8, 0);
                mode = new(requested, area, bounds, data.StartPosition, data.Paragraphs,
                    (texts, cancellation) => worker.SetHeaderFooterTextAsync(requested.Target, data.Section, isHeader,
                        data.ApplyTo, texts.Select((text, i) => new NativeHeaderFooterTextEdit((uint)i, text))
                            .Where(change => data.Paragraphs[change.Paragraph].Editable &&
                                change.Text != data.Paragraphs[change.Paragraph].Text).ToArray(), cancellation));
            }

            if (!IsCurrentHeaderFooterPage(requested) ||
                (click is not null && (!DocumentActionsAvailable || !ReferenceEquals(lastPageClick, click))))
                return;
            OpenPageAreaEdit(mode, $"{label} 편집 · {scope}", sheet);
        }
        catch (Exception error)
        {
            if (click is null && !closing)
                StatusText.Text = $"{label} 편집을 열 수 없습니다. {error.Message}";
        }
        finally
        {
            if (click is null)
                editorBusy = false;
            if (click is null || pageAreaEdit is not null)
                RefreshButtons();
        }
    }

    private void OpenPageAreaEdit(PageAreaEdit mode, string title, PagePlacement sheet)
    {
        CancelKeyboardNavigation();
        CancelPageDrag();
        ClearDirectGeometry();
        ClearPictureObjectSelection();
        ClearTableCellBlock();
        PageAreaEditTitle.Text = title;
        AutomationProperties.SetName(PageAreaEditPanel, title);
        bool watermark = mode.Area == PageEditArea.Watermark;
        bool canEdit = mode.StartPosition is not null || editorInfo is { Editing: true } info && info.Target == mode.Page.Target;
        TextBox? firstInput = null;
        for (int i = 0; i < mode.Paragraphs.Length; ++i)
        {
            var paragraph = mode.Paragraphs[i];
            string label = watermark || mode.Paragraphs.Length == 1 ? PageEditAreaLabel(mode.Area) : $"문단 {i + 1}";
            var field = new TextBox
            {
                Text = paragraph.Text,
                IsReadOnly = !canEdit || !paragraph.Editable,
                AcceptsReturn = !watermark,
                TextWrapping = watermark ? TextWrapping.NoWrap : TextWrapping.Wrap,
                PlaceholderText = watermark ? "비우면 워터마크를 지웁니다." : "",
            };
            AutomationProperties.SetName(field, label);
            AutomationProperties.SetAutomationId(field, watermark ? "PageWatermarkText" : $"HeaderFooterParagraph{i}");
            field.TextChanged += (_, _) => UpdatePageAreaEditActions();
            field.TextCompositionStarted += (_, _) =>
            {
                mode.Composing = true;
                UpdatePageAreaEditActions();
            };
            field.TextCompositionEnded += (_, _) =>
            {
                mode.Composing = false;
                UpdatePageAreaEditActions();
            };
            PageAreaEditFields.Children.Add(field);
            if (!field.IsReadOnly)
                firstInput ??= field;
        }
        pageAreaEdit = mode;
        PageAreaEditOverlay.Visibility = Visibility.Visible;
        UpdatePageAreaEditActions();
        LayoutPageAreaEdit();
        PageCanvas.UpdateLayout();
        double panelTop = Canvas.GetTop(PageAreaEditPanel) / zoom - sheet.Top;
        ShowDocumentPoint(sheet, sheet.Width / 2, panelTop, PageAreaEditPanel.ActualHeight / zoom);
        (firstInput as Control ?? PageAreaEditCancel).Focus(FocusState.Programmatic);
    }

    private void OnPageAreaEditSizeChanged(object sender, SizeChangedEventArgs args) => LayoutPageAreaEdit();

    private void LayoutPageAreaEdit()
    {
        if (pageAreaEdit is not { } edit || continuousPages is not { } layout ||
            !layout.TryGet(edit.Page.Page, out var sheet))
            return;

        PageAreaEditOverlay.Width = PageCanvas.Width;
        PageAreaEditOverlay.Height = PageCanvas.Height;
        CaretBounds bounds = edit.Bounds;
        double paperWidth = sheet.Width * zoom;
        double paperHeight = sheet.Height * zoom;
        double panelWidth = Math.Clamp(bounds.Width * zoom, Math.Min(300, paperWidth), paperWidth);
        if (PageAreaEditPanel.Width != panelWidth)
            PageAreaEditPanel.Width = panelWidth;
        double panelHeight = PageAreaEditPanel.ActualHeight;
        double top = edit.Area switch
        {
            PageEditArea.Footer => (bounds.Y + bounds.Height) * zoom - panelHeight,
            PageEditArea.Watermark => (bounds.Y + bounds.Height / 2) * zoom - panelHeight / 2,
            _ => bounds.Y * zoom,
        };
        double left = Math.Clamp((bounds.X + bounds.Width / 2) * zoom - panelWidth / 2, 0, paperWidth - panelWidth);
        top = Math.Clamp(top, 0, Math.Max(0, paperHeight - panelHeight));
        Canvas.SetLeft(PageAreaEditPanel, sheet.Left * zoom + left);
        Canvas.SetTop(PageAreaEditPanel, sheet.Top * zoom + top);
        PageAreaEditDim.Children.Clear();
        var brush = (Brush)PageAreaEditDim.Resources["PageAreaEditDimBrush"];
        Dim(0, 0, paperWidth, top);
        Dim(0, top + panelHeight, paperWidth, paperHeight - top - panelHeight);
        Dim(0, top, left, Math.Min(panelHeight, paperHeight - top));
        Dim(left + panelWidth, top, paperWidth - left - panelWidth, Math.Min(panelHeight, paperHeight - top));

        void Dim(double x, double y, double width, double height)
        {
            if (width > 0 && height > 0)
                DrawMark(sheet.Left + x / zoom, sheet.Top + y / zoom, width, height, brush, 0.22, PageAreaEditDim);
        }
    }

    private string[] PageAreaEditTexts() => PageAreaEditFields.Children.OfType<TextBox>()
        .Select(field => field.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')).ToArray();

    private static bool ValidPageAreaEditTexts(PageEditArea area, string[] texts) =>
        area != PageEditArea.Watermark || (texts[0].EnumerateRunes().Count() <= 64 && !texts[0].Contains('\n'));

    private void UpdatePageAreaEditActions()
    {
        PageAreaEditApply.IsEnabled = false;
        if (pageAreaEdit is not { Composing: false } mode)
            return;
        var texts = PageAreaEditTexts();
        bool valid = ValidPageAreaEditTexts(mode.Area, texts);
        PageAreaEditHint.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        PageAreaEditApply.IsEnabled = valid && mode.Paragraphs.Where((paragraph, i) =>
            !((TextBox)PageAreaEditFields.Children[i]).IsReadOnly && paragraph.Text != texts[i]).Any();
    }

    private async void OnPageAreaEditApplyClicked(object sender, RoutedEventArgs args) => await ApplyPageAreaEditAsync();

    private void OnPageAreaEditCancelClicked(object sender, RoutedEventArgs args) => CancelPageAreaEdit();

    private void HandlePageAreaEditKey(KeyRoutedEventArgs args)
    {
        if (pageAreaEdit is not { Composing: false } || editorBusy || args.Handled)
            return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            CancelPageAreaEdit();
        }
    }

    private bool MatchesPageAreaEdit(PageAreaEdit mode) => ReferenceEquals(pageAreaEdit, mode) && !closing &&
        page is { } active && active.Target == mode.Page.Target && active.FontGeneration == mode.Page.FontGeneration;

    private async Task ApplyPageAreaEditAsync()
    {
        if (pageAreaEdit is not { Composing: false } mode || editorBusy || !PageAreaEditApply.IsEnabled ||
            !MatchesPageAreaEdit(mode))
            return;
        string[] texts = PageAreaEditTexts();
        if (!ValidPageAreaEditTexts(mode.Area, texts))
            return;

        editorBusy = true;
        PageAreaEditPanel.IsHitTestVisible = false;
        PageAreaEditApply.IsEnabled = false;
        foreach (var field in PageAreaEditFields.Children.OfType<TextBox>())
            field.IsEnabled = false;
        try
        {
            CancellationToken token = CancellationToken.None;
            if (editorInfo is not { Editing: true } info || info.Target != mode.Page.Target)
            {
                if (mode.StartPosition is not { } start)
                    throw new InvalidOperationException("현재 쪽에서 편집을 시작할 본문 위치를 찾지 못했습니다.");
                editorInfo = await worker.BeginEditAsync(mode.Page.Target, new TextSelection(start, start), token);
            }
            if (!MatchesPageAreaEdit(mode))
                return;
            var edit = await mode.Write(texts, token);
            if (!MatchesPageAreaEdit(mode) || page is not { } active)
                return;
            ClosePageAreaEdit();
            await RefreshEditedPageAsync(active, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = $"{PageEditAreaLabel(mode.Area)} 편집을 적용할 수 없습니다. {error.Message}";
        }
        finally
        {
            editorBusy = false;
            PageAreaEditPanel.IsHitTestVisible = true;
            foreach (var field in PageAreaEditFields.Children.OfType<TextBox>())
                field.IsEnabled = true;
            UpdatePageAreaEditActions();
            RefreshButtons();
            if (pageAreaEdit is null)
                RestorePageEditFocus();
        }
    }

    private void CancelPageAreaEdit()
    {
        if (pageAreaEdit is not { Composing: false } || editorBusy)
            return;
        ClosePageAreaEdit();
        RestorePageEditFocus();
        RefreshButtons();
        _ = RestorePageAreaCaretAsync();
    }

    private async Task RestorePageAreaCaretAsync()
    {
        try { await UpdateDirectGeometryAsync(followCaret: false); }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
    }

    private void ClosePageAreaEdit()
    {
        pageAreaEdit = null;
        PageAreaEditOverlay.Visibility = Visibility.Collapsed;
        PageAreaEditFields.Children.Clear();
        PageAreaEditDim.Children.Clear();
    }
}
