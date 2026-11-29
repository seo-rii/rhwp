using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async void OnPageRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        lastPageClick = null;
        if (dragPointer is not null || page is not PageInfo requested || PinchOwnsViewport ||
            HasActiveComposition || !CanQueueDirectEdit)
            return;

        args.Handled = true;
        Point viewportPosition = args.GetPosition(PageScroll);
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || dragPointer is not null ||
            page?.Target.DocumentId != requested.Target.DocumentId)
            return;

        // Applying a focused font size can move the content below the pointer.
        Point position = PageScroll.TransformToVisual(PageCanvas).TransformPoint(viewportPosition);
        if (!AcceptPageInput(position, out PageInfo current, out Point location, allowUnmeasured: true))
            return;

        bool textContext = false;
        TableContext? tableContext = null;
        PictureContext? pictureContext = null;
        ShapeContext? shapeContext = null;
        bool canEditShapeText = false;
        await EnqueueDirectEdit(async () =>
        {
            if (selectedTableCells is { } block && IsCurrentTablePage(block.Sheet) &&
                block.Fragments.TryGetValue(current.Page, out var fragments) && fragments.Any(bounds =>
                    location.X >= bounds.X && location.X <= bounds.X + bounds.Width &&
                    location.Y >= bounds.Y && location.Y <= bounds.Y + bounds.Height))
                return;
            NativeDrawingObjectHit? hit = await worker.GetDrawingObjectAtAsync(current, location.X, location.Y,
                pictureLimits is { MaxDimension: > 0 }, CancellationToken.None);
            if (hit?.Shape is { } shape)
            {
                shapeContext = new(current, shape);
                if (IsShapeInterior(shape, location) && directEditing && editorInfo?.Selection is { } selected &&
                    shape.Address.OwnsText(selected.Focus))
                {
                    textContext = IsWithinDocumentSelection(current, location) ||
                        (await worker.HitTestAsync(current, location.X, location.Y, CancellationToken.None) is { } textHit &&
                         shape.Address.OwnsText(textHit.Position) &&
                         await MovePointerSelectionAsync(current, location, extend: false));
                }
                if (!textContext)
                    SelectShapeObject(shapeContext, preservePointer: false);
                if (worker.ShapeTextAvailable)
                    canEditShapeText = await worker.GetShapeDetailsAsync(current.Target, shape.Address,
                        CancellationToken.None) is { Editable: true, CanEditText: true };
                return;
            }
            if (hit?.Picture is { } picture)
            {
                pictureContext = new(current, picture);
                SelectPictureObject(pictureContext);
                return;
            }
            tableContext = await FindTableContextAsync(current, location);
            if (tableContext is not null && IsSelectedTable(tableContext))
                return;
            textContext = IsWithinDocumentSelection(current, location) ||
                await MovePointerSelectionAsync(current, location, extend: false);
        });

        if (!DocumentActionsAvailable || page?.Target != current.Target)
            return;

        var menu = new MenuFlyout();
        if (textContext)
        {
            menu.Items.Add(ContextAction("잘라내기", "ContextCut", OnCutClicked, CutMenuItem.IsEnabled, "Ctrl+X"));
            menu.Items.Add(ContextAction("복사", "ContextCopy", OnCopyClicked, CopyMenuItem.IsEnabled, "Ctrl+C"));
            menu.Items.Add(ContextAction("붙여넣기", "ContextPaste", OnPasteClicked, PasteMenuItem.IsEnabled, "Ctrl+V"));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(ContextAction("전체 선택", "ContextSelectAll", OnContextSelectAll, true, "Ctrl+A"));
            if (InsertTableMenuItem.IsEnabled)
                menu.Items.Add(ContextAction("표 삽입…", "ContextInsertTable", OnInsertTableClicked, true));
            if (InsertPictureMenuItem.IsEnabled)
                menu.Items.Add(ContextAction("그림 삽입…", "ContextInsertPicture", OnInsertPictureClicked, true));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (tableContext is TableContext table && IsCurrentTablePage(table.Page))
        {
            menu.Items.Add(ContextAction("표 전체 선택", "ContextSelectTableObject",
                async (_, _) => await EnqueueDirectEdit(() => SelectTableObjectAsync(table)), true));
            if (table.Table.CanResize)
                menu.Items.Add(ContextAction("표 크기…", "ContextResizeTableObject",
                    async (_, _) => await ShowTableObjectDialogAsync(table, resize: true), true));
            menu.Items.Add(ContextAction("개체 속성…", "ContextTableObjectProperties",
                async (_, _) => await ShowTableObjectDialogAsync(table, resize: false), true));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (cellAppearanceAvailable && TryGetTableToolbarContext(out _))
            menu.Items.Add(ContextAction("셀 서식…", "ContextCellAppearance",
                async (_, _) => await ShowCellAppearanceAsync("cell"), true));

        if (pictureContext is { } picture && IsCurrentPicture(picture))
        {
            if (worker.OriginalPictureAvailable)
                menu.Items.Add(ContextAction("그림 원본 저장…", "ContextSaveOriginalPicture",
                    async (_, _) => await SaveOriginalPictureAsync(picture), true));
            menu.Items.Add(ContextAction("그림 속성…", "ContextPictureProperties",
                async (_, _) => await ShowPicturePropertiesAsync(picture), true));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (shapeContext is { } hitShape && IsCurrentShape(hitShape))
        {
            if (worker.ShapePropertiesAvailable)
                menu.Items.Add(ContextAction("도형 속성…", "ContextShapeProperties",
                    async (_, _) =>
                    {
                        if (!IsCurrentShape(hitShape) || !DocumentActionsAvailable)
                            return;
                        if (!ReferenceEquals(selectedShape, hitShape))
                            SelectShapeObject(hitShape, preservePointer: false);
                        await ShowShapePropertiesAsync(hitShape);
                    }, true));
            if (canEditShapeText)
                menu.Items.Add(ContextAction("도형 안 글 편집", "ContextShapeText",
                    async (_, _) => await EnqueueDirectEdit(() => EnterShapeTextAsync(hitShape)), true, "F2"));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        menu.Items.Add(ContextAction("찾기", "ContextFind", OnFindClicked, true, "Ctrl+F"));
        menu.Items.Add(ContextAction("바꾸기", "ContextReplace", OnFindReplaceClicked, true, "Ctrl+H"));
        menu.ShowAt(PageCanvas, new FlyoutShowOptions { Position = position, ShowMode = FlyoutShowMode.Transient });
    }

    private bool IsWithinDocumentSelection(PageInfo current, Point location) =>
        directGeometry is { } geometry && geometry.Target == current.Target &&
        geometry.FontGeneration == current.FontGeneration && geometry.Selection.Any(rectangle =>
            rectangle.Page == current.Page && location.X >= rectangle.Bounds.X && location.Y >= rectangle.Bounds.Y &&
            location.X <= rectangle.Bounds.X + rectangle.Bounds.Width && location.Y <= rectangle.Bounds.Y + rectangle.Bounds.Height);

    private async void OnContextSelectAll(object sender, RoutedEventArgs args)
    {
        ulong? viewport = CaptureCaretViewport();
        await EnqueueDirectEdit(() => ApplyDirectKeyAsync(NativeEditKey.SelectAll, extendSelection: false, viewport: viewport));
    }

    private static MenuFlyoutItem ContextAction(string text, string id, RoutedEventHandler click, bool enabled,
        string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (shortcut is not null)
            item.KeyboardAcceleratorTextOverride = shortcut;
        AutomationProperties.SetAutomationId(item, id);
        item.Click += click;
        return item;
    }
}
