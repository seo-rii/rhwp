using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async void OnPageRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (dragPointer is not null || !CanQueueDirectEdit) return;
        args.Handled = true;
        await ShowPageContextAsync(args.GetPosition(PageScroll));
    }

    private bool HandlePageContextKey(KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Application && !(args.Key == VirtualKey.F10 && IsKeyPressed(VirtualKey.Shift)))
            return false;
        args.Handled = true;
        _ = ShowPageContextAsync(null);
        return true;
    }

    private async Task ShowPageContextAsync(Point? pointer)
    {
        lastPageClick = null;
        if (dragPointer is not null || page is not PageInfo requested || PinchOwnsViewport ||
            HasActiveComposition || !CanQueueDirectEdit)
            return;
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || dragPointer is not null || page is not { } active ||
            active.Target.DocumentId != requested.Target.DocumentId) return;

        // Recompute the page point after a focused font-size commit can reflow the document.
        var viewportPoint = pointer ?? new Point(PageScroll.ViewportWidth / 2, PageScroll.ViewportHeight / 2);
        Point position = PageScroll.TransformToVisual(PageCanvas).TransformPoint(viewportPoint);
        PageInfo current = active;
        Point location = default;
        if (pointer is not null && !AcceptPageInput(position, out current, out location, allowUnmeasured: true)) return;

        bool textContext = false;
        TableContext? tableContext = null;
        PictureContext? pictureContext = null;
        EquationContext? equationContext = null;
        ShapeContext? shapeContext = null;
        bool canEditShapeText = false;
        await EnqueueDirectEdit(async () =>
        {
            var token = CancellationToken.None;
            if (groupedObjects.Count > 1 && (pointer is null || IsGroupedObjectAt(current, location)))
                return;
            if (pointer is null)
            {
                // The keyboard context key targets the active selection even when the
                // mouse is elsewhere. Keep the flyout close to its visible geometry.
                if (selectedTableCells is { } blockAtKey)
                    PlaceAt(blockAtKey.Sheet.Page, blockAtKey.Selection.Bounds.FirstOrDefault());
                else if (selectedTable is { } tableAtKey)
                {
                    tableContext = tableAtKey.Context;
                    PlaceAt(tableContext.Page.Page, tableContext.Table.Bounds);
                }
                else if (selectedPicture is { } pictureAtKey)
                {
                    pictureContext = pictureAtKey;
                    PlaceAt(pictureAtKey.Page.Page, pictureAtKey.Picture.Bounds);
                }
                else if (selectedEquation is { } equationAtKey)
                {
                    equationContext = equationAtKey;
                    PlaceAt(equationAtKey.Page.Page, equationAtKey.Equation.Bounds);
                }
                else if (selectedShape is { } shapeAtKey)
                {
                    shapeContext = shapeAtKey;
                    PlaceAt(shapeAtKey.Page.Page, shapeAtKey.Shape.Bounds);
                    if (worker.ShapeTextAvailable)
                        canEditShapeText = await worker.GetShapeDetailsAsync(current.Target, shapeAtKey.Shape.Address,
                            token) is { Editable: true, CanEditText: true };
                }
                else if (directEditing && editorInfo?.Selection is { } selectedText)
                {
                    textContext = true;
                    var caret = await worker.CaretAsync(current.Target, selectedText.Focus, token,
                        StoryPageHint(current, selectedText.Focus));
                    if (caret is not null) PlaceAt(caret.Page, new(caret.X, caret.Y, 0, caret.Height));
                }
                return;
            }

            if (selectedTableCells is { } block && IsCurrentTablePage(block.Sheet))
            {
                if (!block.Fragments.TryGetValue(current.Page, out var cells))
                    cells = (await worker.SelectTableCellsAsync(current, token, anchor: block.Selection.Anchor,
                        focus: block.Selection.Focus, all: block.Phase == CellSelectionPhase.WholeTable))?.Bounds ?? [];
                if (cells.Any(bounds => ContainsContextPoint(bounds, location))) return;
            }
            if (selectedTable is { } whole && IsCurrentTablePage(whole.Context.Page))
            {
                if (!whole.Fragments.TryGetValue(current.Page, out var bounds))
                    bounds = (await worker.GetTableObjectAsync(current, whole.Context.Position, token)).Bounds;
                if (bounds is not null && ContainsContextPoint(bounds, location))
                {
                    tableContext = whole.Context;
                    return;
                }
            }
            if (selectedPicture is { } selectedImage && IsCurrentPicture(selectedImage) &&
                selectedImage.Page.Page == current.Page && ContainsContextPoint(selectedImage.Picture.Bounds, location))
            {
                pictureContext = selectedImage;
                return;
            }
            // Resolve the active range before a drawing/table hit can select a new target.
            // Keyboard selections and deferred paint need not have current overlay rectangles yet.
            textContext = await IsWithinDocumentSelectionAsync(current, location);
            NativeDrawingObjectHit? hit = await worker.GetDrawingObjectAtAsync(current, location.X, location.Y,
                pictureLimits is { MaxDimension: > 0 }, token);
            if (textContext && (hit?.Shape is not { } ownerShape || editorInfo?.Selection is not { } existingRange ||
                !ownerShape.Address.OwnsText(existingRange.Focus)))
            {
                tableContext = await FindTableContextAsync(current, location);
                return;
            }
            if (hit?.Shape is { } shape)
            {
                shapeContext = selectedShape is { } existing && IsCurrentShape(existing) &&
                    existing.Page.Page == current.Page && existing.Shape.Address.Matches(shape.Address)
                    ? existing : new(current, shape);
                if (IsShapeInterior(shape, location) && directEditing && editorInfo?.Selection is { } selected &&
                    shape.Address.OwnsText(selected.Focus))
                {
                    textContext = textContext || await worker.HitTestAsync(current, location.X, location.Y, token) is { } textHit &&
                        shape.Address.OwnsText(textHit.Position) &&
                        await MovePointerSelectionAsync(current, location, extend: false);
                }
                if (!textContext && !ReferenceEquals(selectedShape, shapeContext))
                    SelectShapeObject(shapeContext, preservePointer: false);
                if (worker.ShapeTextAvailable)
                    canEditShapeText = await worker.GetShapeDetailsAsync(current.Target, shape.Address,
                        CancellationToken.None) is { Editable: true, CanEditText: true };
                return;
            }
            if (hit?.Equation is { } equation)
            {
                equationContext = new(current, equation);
                SelectEquation(equationContext, preservePointer: false);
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
            textContext = await MovePointerSelectionAsync(current, location, extend: false);
        });

        NativeStoryKind? noteMarker = textContext ? await FindContextNoteAsync(current) : null;
        ContextReferences? references = textContext ? await FindContextReferencesAsync() : null;
        ObjectChoice? arranged = textContext ? null
            : shapeContext is not null ? Choice(shapeContext)
            : pictureContext is not null ? Choice(pictureContext)
            : equationContext is not null ? Choice(equationContext)
            : tableContext is not null ? Choice(tableContext) : null;
        NativeObjectState? arrangedState = arranged is null || !editingTools.Objects ? null
            : await TryReadAsync(async () => await worker.GetObjectStateAsync(current.Target, arranged.Address, CancellationToken.None));
        if (!DocumentActionsAvailable || page?.Target != current.Target)
            return;

        var menu = new MenuFlyout();
        bool objectContext = pictureContext is not null ||
            tableContext is { } selectedTableContext && IsSelectedTable(selectedTableContext);
        if (textContext || objectContext)
        {
            menu.Items.Add(ContextAction("잘라내기", "ContextCut", OnCutClicked, CutMenuItem.IsEnabled, "Ctrl+X"));
            menu.Items.Add(ContextAction("복사", "ContextCopy", OnCopyClicked, CopyMenuItem.IsEnabled, "Ctrl+C"));
        }
        if (textContext)
        {
            menu.Items.Add(ContextAction("붙여넣기", "ContextPaste", OnPasteClicked, PasteMenuItem.IsEnabled, "Ctrl+V"));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(ContextAction("전체 선택", "ContextSelectAll", OnContextSelectAll, true, "Ctrl+A"));
            if (InsertTableMenuItem.IsEnabled)
                menu.Items.Add(ContextAction("표 삽입…", "ContextInsertTable", OnInsertTableClicked, true));
            if (InsertPictureMenuItem.IsEnabled)
                menu.Items.Add(ContextAction("그림 삽입…", "ContextInsertPicture", OnInsertPictureClicked, true));
            AddStoryContextActions(menu, noteMarker);
            AddReferenceContextActions(menu, references);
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

        if (equationContext is { } hitEquation)
        {
            menu.Items.Add(ContextAction("수식 편집…", "ContextEditEquation",
                async (_, _) => await EditSelectedEquationAsync(hitEquation), CanEditEquation(hitEquation)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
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

        AddObjectContextActions(menu, arranged, arrangedState);
        menu.Items.Add(ContextAction("찾기", "ContextFind", OnFindClicked, true, "Ctrl+F"));
        menu.Items.Add(ContextAction("바꾸기", "ContextReplace", OnFindReplaceClicked, true, "Ctrl+H"));
        // Standard menus take keyboard focus, so Escape and arrow navigation
        // reach the flyout even when the right-click collapsed the text selection.
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), PageCanvas))
                RestorePageEditFocus();
        };
        menu.ShowAt(PageCanvas, new FlyoutShowOptions { Position = position, ShowMode = FlyoutShowMode.Standard });

        void PlaceAt(uint sheet, CaretBounds? bounds)
        {
            if (bounds is null || continuousPages is not { } layout || !layout.TryGet(sheet, out var placement)) return;
            var anchor = new Point((placement.Left + bounds.X) * zoom, (placement.Top + bounds.Y + bounds.Height) * zoom);
            var visible = PageCanvas.TransformToVisual(PageScroll).TransformPoint(anchor);
            if (visible.X >= 0 && visible.X <= PageScroll.ViewportWidth && !OutsidePageViewport(visible)) position = anchor;
        }
    }

    private static bool ContainsContextPoint(CaretBounds bounds, Point p) =>
        p.X >= bounds.X && p.X <= bounds.X + bounds.Width && p.Y >= bounds.Y && p.Y <= bounds.Y + bounds.Height;

    private async Task<bool> IsWithinDocumentSelectionAsync(PageInfo current, Point location)
    {
        if (!directEditing || editorInfo is not { Editing: true, Selection: { } range } active ||
            active.Target != current.Target || SamePosition(range.Anchor, range.Focus))
            return false;

        var rectangles = directGeometry is { } drawn && drawn.Target == current.Target &&
            drawn.FontGeneration == current.FontGeneration && SamePosition(drawn.Range.Anchor, range.Anchor) &&
            SamePosition(drawn.Range.Focus, range.Focus) ? drawn.Selection :
            await worker.GetSelectionRectanglesAsync(current, range, CancellationToken.None,
                StoryPageHint(current, range.Focus));
        if (rectangles.Any(r => r.Page == current.Page && ContainsContextPoint(r.Bounds, location))) return true;
        if (rectangles.Any(r => r.Page == current.Page && r.Bounds.Width > 0 &&
            location.Y >= r.Bounds.Y && location.Y <= r.Bounds.Y + r.Bounds.Height)) return false;

        // A number, trailing space, or line break can belong to the selection
        // without producing ink. Use its logical position only on the actual line.
        var hit = await HitActiveTextAsync(current, location, extend: false, CancellationToken.None);
        if (hit?.Caret is not { Height: > 0 } caret || caret.Page != current.Page ||
            location.Y < caret.Y || location.Y > caret.Y + caret.Height ||
            Math.Abs(location.X - caret.X) > caret.Height || hit.Position.Section != range.Anchor.Section)
            return false;
        bool sameContainer = range.Anchor.CellPath.Length == 0 ? hit.Position.CellPath.Length == 0 :
            SharesTableCell(range.Anchor, hit.Position);
        if (!sameContainer) return false;
        var start = range.Anchor;
        var end = range.Focus;
        if (CompareInTextContainer(start, end) > 0) (start, end) = (end, start);
        return CompareInTextContainer(start, hit.Position) <= 0 && CompareInTextContainer(hit.Position, end) < 0;
    }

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
