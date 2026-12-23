using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private sealed record TableContext(PageInfo Page, TextPosition Position, NativeTableObject Table);

    private sealed class SelectedTable(TableContext context, bool canDelete)
    {
        public TableContext Context { get; } = context;
        public bool CanDelete { get; } = canDelete;
        public Dictionary<uint, CaretBounds?> Fragments { get; } = new()
        {
            [context.Page.Page] = context.Table.Bounds,
        };
        public bool Loading { get; set; }
    }

    private SelectedTable? selectedTable;

    private bool IsCurrentTablePage(PageInfo requested) => !closing && page is PageInfo current &&
        requested.Target == current.Target && requested.FontGeneration == current.FontGeneration;

    private bool IsSelectedTable(TableContext context) => selectedTable is { Context: var selected } &&
        selected.Page.Target == context.Page.Target && selected.Page.FontGeneration == context.Page.FontGeneration &&
        selected.Table.Address == context.Table.Address;

    private async Task<TableContext?> FindTableContextAsync(PageInfo current, Point location,
        bool borderOnly = false)
    {
        CancellationToken token = CancellationToken.None;
        if (!await worker.SupportsTableObjectsAsync(token))
            return null;

        double tolerance = 4 / ViewZoom;
        var point = new NativeTableCellPoint(location.X, location.Y);
        NativeTableCellSelection? border = await worker.HitTestTableBorderAsync(current, point, tolerance, token);
        TextPosition? position = border?.Focus;
        if (position is null && !borderOnly)
        {
            TextHit? hit = await worker.HitTestAsync(current, location.X, location.Y, token);
            position = hit is { Caret: { Page: var hitPage, Story: null }, Position.CellPath.Length: 1 } && hitPage == current.Page ? hit.Position :
                (await worker.SelectTableCellsAsync(current, token, point: point))?.Focus;
        }
        if (position is not { CellPath.Length: 1 })
            return null;

        NativeTableObject table = await worker.GetTableObjectAsync(current, position, token);
        if (!IsCurrentTablePage(current) || table.Bounds is not { Width: > 0, Height: > 0 } bounds)
            return null;
        double padding = border is null ? 0 : tolerance;
        if (location.X < bounds.X - padding || location.X > bounds.X + bounds.Width + padding ||
            location.Y < bounds.Y - padding || location.Y > bounds.Y + bounds.Height + padding)
            return null;

        return new TableContext(current, position, table);
    }

    private async Task SelectTableObjectAsync(TableContext context, bool preservePointer = false)
    {
        if (!IsCurrentTablePage(context.Page) || HasActiveComposition)
            return;
        if (IsSelectedTable(context))
        {
            RestorePageEditFocus();
            return;
        }

        CancellationToken token = CancellationToken.None;
        TextSelection caret = new(context.Position, context.Position);
        if (editorInfo is { Editing: true } info && info.Target == context.Page.Target)
        {
            if (info.Selection is not { } selection || !SamePosition(selection.Anchor, context.Position) ||
                !SamePosition(selection.Focus, context.Position))
            {
                EditResult edit = await worker.SetSelectionAsync(context.Page.Target, caret, token);
                editorInfo = info with { Selection = edit.Outcome.Selection };
            }
        }
        else
        {
            editorInfo = await worker.BeginEditAsync(context.Page.Target, caret, token);
        }

        bool canDelete = await worker.CanDeleteTableAsync(context.Page, context.Position, context.Table, token);
        if (!IsCurrentTablePage(context.Page))
            return;
        DismissDirectEditor(preservePointer);
        ClearPictureObjectSelection();
        selectedTable = new SelectedTable(context, canDelete);
        DrawTableObjectSelection();
        StatusText.Text = TableSelectionStatus(context.Table);
        RefreshDocumentStatusBar(page);
        RestorePageEditFocus();
    }

    private async Task ShowTableObjectDialogAsync(TableContext context, bool resize)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !IsCurrentTablePage(context.Page))
            return;
        await EnqueueDirectEdit(() => SelectTableObjectAsync(context));
        if (!DocumentActionsAvailable || !IsSelectedTable(context))
            return;

        bool Current() => IsCurrentTablePage(context.Page) && IsSelectedTable(context);
        var dialog = new TableObjectDialog(context.Table, resize);
        await ShowLiveObjectPropertiesAsync(resize ? "표 크기" : "표 속성", dialog, resize ? 212 : 580,
            dialog.CanApply, Current, async () =>
        {
            if (page is not { } active || !dialog.TryApply(context.Table.Properties)) return;
            var token = CancellationToken.None;
            var previous = context.Table.Properties;
            EditResult edit;
            if (dialog.SizeChange is { } size)
            {
                if (size.Width == previous.TableWidth && size.Height == previous.TableHeight) return;
                edit = await worker.ResizeTableObjectAsync(active.Target, context.Table.Address, size.Width, size.Height, token);
            }
            else if (dialog.PropertyChanges is { } properties)
            {
                var unchanged = new TableObjectPropertyChanges(previous.CellSpacing, previous.PaddingLeft, previous.PaddingRight,
                    previous.PaddingTop, previous.PaddingBottom, previous.OuterLeft, previous.OuterRight, previous.OuterTop,
                    previous.OuterBottom, previous.PageBreak, previous.RepeatHeader);
                if (properties == unchanged) return;
                edit = await worker.SetTableObjectPropertiesAsync(active.Target, context.Table.Address, properties, token);
            }
            else return;
            if (!edit.Outcome.DocumentChanged) return;
            await RefreshEditedPageAsync(active, edit);
            await RestoreTableObjectAfterEditAsync(edit);
            if (selectedTable?.Context is { } next && next.Page.Target == edit.Target && next.Table.Address == context.Table.Address)
                context = next;
        });
    }

    private async Task RestoreTableObjectAfterEditAsync(EditResult edit)
    {
        if (page is not PageInfo current || current.Target != edit.Target)
            return;

        CancellationToken token = CancellationToken.None;
        TextPosition position = edit.Outcome.Selection.Focus;
        PageCaret? caret = await worker.CaretAsync(current.Target, position, token);
        PageInfo selectedPage = current with { Page = caret?.Page ?? current.Page };
        NativeTableObject table = await worker.GetTableObjectAsync(selectedPage, position, token);
        bool canDelete = await worker.CanDeleteTableAsync(selectedPage, position, table, token);
        if (!IsCurrentTablePage(current))
            return;
        selectedTable = new SelectedTable(new TableContext(selectedPage, position, table), canDelete);
        DrawTableObjectSelection();
    }

    private void DrawTableObjectSelection()
    {
        if (selectedTable is not { } selection || continuousPages is not { } layout)
            return;
        if (!IsCurrentTablePage(selection.Context.Page))
        {
            ClearTableObjectSelection();
            return;
        }
        TableObjectOverlay.Children.Clear();

        var requested = new List<uint>();
        foreach (PagePlacement placement in VisiblePages(layout))
        {
            if (!selection.Fragments.TryGetValue(placement.Index, out CaretBounds? bounds))
            {
                if (requested.Count < PagesPerRender)
                    requested.Add(placement.Index);
                continue;
            }
            if (bounds is not { Width: > 0, Height: > 0 })
                continue;
            var outline = new Rectangle
            {
                Stroke = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"],
                StrokeThickness = 2,
                Width = bounds.Width * zoom,
                Height = bounds.Height * zoom,
            };
            Canvas.SetLeft(outline, (placement.Left + bounds.X) * zoom);
            Canvas.SetTop(outline, (placement.Top + bounds.Y) * zoom);
            TableObjectOverlay.Children.Add(outline);
        }
        if (requested.Count > 0 && !selection.Loading)
            _ = LoadTableObjectFragmentsAsync(selection, requested);
    }

    private async Task LoadTableObjectFragmentsAsync(SelectedTable selection, IReadOnlyList<uint> pages)
    {
        selection.Loading = true;
        TableContext context = selection.Context;
        try
        {
            foreach (uint index in pages)
            {
                NativeTableObject geometry = await worker.GetTableObjectAsync(context.Page with { Page = index },
                    context.Position, CancellationToken.None);
                if (!ReferenceEquals(selectedTable, selection) || !IsCurrentTablePage(context.Page))
                    return;
                selection.Fragments[index] = geometry.Bounds;
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return;
        }
        finally
        {
            selection.Loading = false;
        }
        DrawTableObjectSelection();
    }

    private void ClearTableObjectSelection()
    {
        if (selectedTable is not { Context.Table: var table })
            return;
        CancelObjectPropertiesOnSelectionChange();
        selectedTable = null;
        TableObjectOverlay.Children.Clear();
        if (StatusText.Text == TableSelectionStatus(table))
            StatusText.Text = "";
        RefreshDocumentStatusBar(page);
    }

    private static string TableSelectionStatus(NativeTableObject table) =>
        $"표 전체 선택됨 ({table.RowCount}행 × {table.ColumnCount}열)";
}
