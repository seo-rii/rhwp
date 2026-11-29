using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool formattingCapabilityChecked;
    private bool basicFormattingAvailable;
    private bool appearanceFormattingAvailable;
    private bool systemFontChooserAvailable;
    private bool decorationFormattingAvailable;
    private bool highlightFormattingAvailable;
    private bool typingFormattingAvailable;
    private bool multiParagraphCharacterFormatting;
    private bool nestedCellParagraphStyles;
    private FontSizeDraft? fontSizeDraft;

    private sealed record FontSizeDraft(FormattingContext Context, string OriginalText);

    private async void OnFormattingToolbarLoaded(object sender, RoutedEventArgs args)
    {
        if (formattingCapabilityChecked || closing)
            return;

        formattingCapabilityChecked = true;
        try
        {
            NativeFormattingCapabilities capabilities = await worker.GetFormattingCapabilitiesAsync(CancellationToken.None);
            basicFormattingAvailable = capabilities.Edit;
            formattingInspectionAvailable = capabilities.Inspect;
            appearanceFormattingAvailable = capabilities.FontAndColor;
            systemFontChooserAvailable = capabilities.SystemFonts;
            decorationFormattingAvailable = formattingInspectionAvailable && capabilities.Decorations;
            highlightFormattingAvailable = formattingInspectionAvailable && capabilities.Highlight;
            typingFormattingAvailable = capabilities.Typing;
            multiParagraphCharacterFormatting = capabilities.MultiParagraphCharacters;
            nestedCellParagraphStyles = capabilities.NestedCellParagraphStyles;
            characterMetricsAvailable = capabilities.CharacterMetrics;
            textShapeAvailable = capabilities.TextShape;
            if (!closing)
            {
                FormattingToolbar.Visibility = basicFormattingAvailable ? Visibility.Visible : Visibility.Collapsed;
                FormattingFontButton.Visibility = appearanceFormattingAvailable && systemFontChooserAvailable
                    ? Visibility.Visible : Visibility.Collapsed;
                FontLanguageScope.Visibility = capabilities.FontLanguageSlots
                    ? FormattingFontButton.Visibility : Visibility.Collapsed;
                FormattingTextColorButton.Visibility = appearanceFormattingAvailable ? Visibility.Visible : Visibility.Collapsed;
                ParagraphStyleButton.Visibility = basicFormattingAvailable && capabilities.ParagraphStyles
                    ? Visibility.Visible : Visibility.Collapsed;
                FormattingMenu.Visibility = basicFormattingAvailable ? Visibility.Visible : Visibility.Collapsed;
                TextCharacterShapeMenu.Visibility = TextParagraphShapeMenu.Visibility = textShapeAvailable ? Visibility.Visible : Visibility.Collapsed;
                LegacyCharacterMetricsShortcut.IsEnabled = characterMetricsAvailable && !textShapeAvailable;
                CharacterMetricsMenuItem.Text = textShapeAvailable ? "언어별 장평·자간…" : "글자 모양…";
                CharacterMetricsMenuItem.Visibility = characterMetricsAvailable ? Visibility.Visible : Visibility.Collapsed;
                Visibility decorations = decorationFormattingAvailable ? Visibility.Visible : Visibility.Collapsed;
                ApplyItalicButton.Visibility = decorations;
                ApplyUnderlineButton.Visibility = decorations;
                ApplyStrikethroughButton.Visibility = decorations;
                FormattingHighlightButton.Visibility = highlightFormattingAvailable ? Visibility.Visible : Visibility.Collapsed;
                RefreshFormattingActions();
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private void RefreshFormattingActions()
    {
        // XAML can raise text notifications while InitializeComponent builds the row.
        // A queued cursor move or edit can briefly leave the page and selection
        // on different revisions. Keep the last settled appearance until it completes.
        if (AlignJustifyButton is null || FormattingFontSize is null || directQueueRunning || dragPointer is not null ||
            HasActiveComposition)
            return;

        RefreshTableToolbar();
        RefreshTextShapeActions();
        bool canAlign = TryGetFormattingSelection(requireSelectedText: false, out _, out TextSelection? selection) &&
            DocumentActionsAvailable;
        TextSelection? characterSelection = null;
        bool canFormatText = DocumentActionsAvailable && TryGetFormattingSelection(!typingFormattingAvailable,
            out _, out characterSelection, allowCharacterRange: true);
        ParagraphStyleButton.IsEnabled = canAlign && CanUseParagraphStyle(selection!);
        CharacterMetricsMenuItem.IsEnabled = textShapeAvailable ? TextCharacterShapeMenu.IsEnabled : characterMetricsAvailable && canAlign && canFormatText;
        FontLanguageScope.IsEnabled = canFormatText;
        FormattingFontButton.IsEnabled = canFormatText;
        FormattingTextColorButton.IsEnabled = canFormatText;
        FormattingHighlightButton.IsEnabled = canFormatText && highlightFormattingAvailable;
        ApplyBoldButton.IsEnabled = canFormatText;
        ApplyItalicButton.IsEnabled = canFormatText && decorationFormattingAvailable;
        ApplyUnderlineButton.IsEnabled = canFormatText && decorationFormattingAvailable;
        ApplyStrikethroughButton.IsEnabled = canFormatText && decorationFormattingAvailable;
        FormattingFontSize.IsEnabled = canFormatText || canAlign;
        FormattingFontSize.IsReadOnly = !canFormatText;
        AlignLeftButton.IsEnabled = canAlign;
        AlignCenterButton.IsEnabled = canAlign;
        AlignRightButton.IsEnabled = canAlign;
        AlignJustifyButton.IsEnabled = canAlign;
        MoreAlignmentButton.IsEnabled = canAlign;
        RefreshSelectionFormatting(canAlign || canFormatText ? page : null, canAlign ? selection : characterSelection);
    }

    private async void OnApplyBoldClicked(SplitButton sender, SplitButtonClickEventArgs args) => await ToggleBoldAsync();

    private async void OnBoldAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!CanInvokeFormattingAccelerator(ApplyBoldButton))
            return;
        args.Handled = true;
        await ToggleBoldAsync();
    }

    private bool CanInvokeFormattingAccelerator(Control button) =>
        button.IsEnabled && DocumentActionsAvailable && dragPointer is null &&
        (FocusManager.GetFocusedElement(Root.XamlRoot) is not TextBox focused || focused == DirectInput);

    private async void OnCharacterDecorationAcceleratorInvoked(KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        var (button, decoration) = sender.Key == VirtualKey.I
            ? (ApplyItalicButton, NativeCharacterDecoration.Italic)
            : (ApplyUnderlineButton, NativeCharacterDecoration.Underline);
        if (!CanInvokeFormattingAccelerator(button))
            return;

        args.Handled = true;
        await ToggleCharacterDecorationAsync(decoration);
    }

    private async void OnCharacterDecorationClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: string value } &&
            Enum.TryParse(value, out NativeCharacterDecoration decoration))
            await ToggleCharacterDecorationAsync(decoration);
    }

    private Task ToggleCharacterDecorationAsync(NativeCharacterDecoration decoration) =>
        QueueFormattingAsync(requireSelectedText: !typingFormattingAvailable, async (current, selection, cells) =>
        {
            NativeSelectionFormatting formatting = await worker.GetSelectionFormattingAsync(current.Target,
                current.FontGeneration, selection, CancellationToken.None, cells) ??
                throw new InvalidOperationException("선택한 글자의 서식을 읽을 수 없습니다.");
            NativeFormattingValue<bool>? value = decoration switch
            {
                NativeCharacterDecoration.Italic => formatting.Italic,
                NativeCharacterDecoration.Underline => formatting.Underline,
                NativeCharacterDecoration.Strikethrough => formatting.Strikethrough,
                _ => throw new ArgumentOutOfRangeException(nameof(decoration)),
            };
            bool enabled = value is not { Kind: "uniform", Value: true };
            return await worker.FormatCharacterDecorationAsync(current.Target, decoration, enabled, CancellationToken.None, cells);
        }, allowCharacterRange: true);

    private Task ToggleBoldAsync() => QueueFormattingAsync(requireSelectedText: !typingFormattingAvailable,
            async (current, selection, cells) =>
            {
                NativeSelectionFormatting? formatting = await worker.GetSelectionFormattingAsync(current.Target,
                    current.FontGeneration, selection, CancellationToken.None, cells);
                bool bold = formatting?.Bold is not { Kind: "uniform", Value: true };
                return await worker.FormatCharactersAsync(current.Target, bold, fontSize: null, CancellationToken.None, cells);
            }, allowCharacterRange: true);

    private async void OnSetBoldClicked(object sender, RoutedEventArgs args) =>
        await ChangeBoldAsync(true);

    private async void OnRemoveBoldClicked(object sender, RoutedEventArgs args) =>
        await ChangeBoldAsync(false);

    private async Task ChangeBoldAsync(bool bold) =>
        await QueueFormattingAsync(requireSelectedText: !typingFormattingAvailable,
            (current, _, cells) => worker.FormatCharactersAsync(current.Target, bold, fontSize: null, CancellationToken.None, cells), allowCharacterRange: true);

    private void OnFormattingSizeGotFocus(object sender, RoutedEventArgs args)
    {
        if (!FormattingFontSize.IsReadOnly &&
            TryGetFormattingSelection(!typingFormattingAvailable, out PageInfo? current, out TextSelection? selection, allowCharacterRange: true))
        {
            fontSizeDraft = new FontSizeDraft(new FormattingContext(current.Target, current.FontGeneration, selection, selectedTableCells),
                FormattingFontSize.Text);
        }
    }

    private async void OnFormattingSizeLostFocus(object sender, RoutedEventArgs args) =>
        await CommitFormattingFontSizeAsync(restoreEditorFocus: false);

    private async void OnFormattingSizeKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || fontSizeDraft is null)
            return;

        args.Handled = true;
        await CommitFormattingFontSizeAsync(restoreEditorFocus: true);
    }

    private Task CommitFormattingFontSizeAsync(bool restoreEditorFocus)
    {
        if (fontSizeDraft is not { } draft)
            return Task.CompletedTask;
        if (FormattingFontSize.Text == draft.OriginalText)
        {
            fontSizeDraft = null;
            if (restoreEditorFocus)
                RestorePageEditFocus();
            return Task.CompletedTask;
        }
        if (!TryReadFontSize(out int size))
        {
            if (restoreEditorFocus)
            {
                StatusText.Text = "글자 크기는 0.01–4096pt 범위에서 소수 둘째 자리까지 입력하세요.";
            }
            else
            {
                fontSizeDraft = null;
                FormattingFontSize.Text = draft.OriginalText;
            }
            return Task.CompletedTask;
        }

        // Clear before queuing so the focus change after Enter cannot apply the value twice.
        fontSizeDraft = null;
        return QueueFormattingAsync(requireSelectedText: !typingFormattingAvailable,
            (current, _, cells) => worker.FormatCharactersAsync(current.Target, bold: null, fontSize: size, CancellationToken.None, cells),
            draft.Context, restoreEditorFocus, allowCharacterRange: true);
    }

    private bool TryReadFontSize(out int result)
    {
        result = 0;
        if (!decimal.TryParse(FormattingFontSize.Text.Trim(), NumberStyles.AllowDecimalPoint,
            CultureInfo.CurrentCulture, out decimal points) || points is < 0.01m or > 4096m)
            return false;

        decimal units = points * 100;
        if (decimal.Truncate(units) != units)
            return false;

        result = (int)units;
        return true;
    }

    private async void OnAlignmentClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: string value } &&
            Enum.TryParse(value, out NativeParagraphAlignment alignment))
        {
            await QueueFormattingAsync(requireSelectedText: false,
                (current, _, cells) => worker.SetParagraphAlignmentAsync(current.Target, alignment, CancellationToken.None, cells));
        }
    }

    private async Task QueueFormattingAsync(bool requireSelectedText, Func<PageInfo, TextSelection, CellFormatTarget?, Task<EditResult>> execute,
        FormattingContext? expected = null, bool restoreEditorFocus = true, bool allowCharacterRange = false)
    {
        if (!DocumentActionsAvailable || dragPointer is not null ||
            !TryGetFormattingSelection(requireSelectedText, out PageInfo? initialPage, out TextSelection? requested, allowCharacterRange) ||
            expected?.Matches(initialPage, requested, selectedTableCells) == false)
            return;

        ulong documentId = initialPage.Target.DocumentId;
        TableCellBlock? block = selectedTableCells;
        await EnqueueDirectEdit(async () =>
        {
            if (!TryGetFormattingSelection(requireSelectedText, out PageInfo? currentPage, out TextSelection? current, allowCharacterRange) ||
                !ReferenceEquals(block, selectedTableCells) || currentPage.Target.DocumentId != documentId || !SamePosition(requested.Anchor, current.Anchor) ||
                !SamePosition(requested.Focus, current.Focus) || expected?.Matches(currentPage, current, selectedTableCells) == false)
                return;

            var cells = CurrentCellFormatTarget;
            if (cells is not null)
                await EnsureCellFormattingEditorAsync(currentPage, cells);
            EditResult edit = await execute(currentPage, current, cells);
            if (restoreEditorFocus && DocumentCommandBar.IsOpen)
                DocumentCommandBar.IsOpen = false;
            if (edit.Outcome.DocumentChanged)
            {
                await RefreshEditedPageAsync(currentPage, edit);
                if (block is not null)
                    await RestoreFormattedCellBlockAsync(block, edit.Target);
                else
                    await UpdateDirectGeometryAsync(followCaret: restoreEditorFocus, focus: restoreEditorFocus);
            }
            else
            {
                // A caret-only style changes the next input without advancing the document revision.
                formattingRead?.Cancel();
                lastFormattingContext = null;
                if (restoreEditorFocus)
                    RestorePageEditFocus();
            }
            RefreshFormattingActions();
        });
    }

    private bool TryGetFormattingSelection(bool requireSelectedText, [NotNullWhen(true)] out PageInfo? currentPage,
        [NotNullWhen(true)] out TextSelection? selection, bool allowCharacterRange = false)
    {
        currentPage = page;
        if (!closing && basicFormattingAvailable && !HasActiveComposition && currentPage is not null &&
            CurrentCellFormatTarget is { } cells)
        {
            selection = cells.Selection;
            return true;
        }
        selection = editorInfo?.Selection;
        return !closing && basicFormattingAvailable && directEditing && !HasActiveComposition &&
            currentPage is not null && selection is not null &&
            editorInfo is { Editing: true, CompositionId: null } info &&
            info.Target == currentPage.Target && info.FontGeneration == currentPage.FontGeneration &&
            (SharesTextLeaf(selection.Anchor, selection.Focus) || allowCharacterRange && multiParagraphCharacterFormatting &&
                selection.Anchor.Section == selection.Focus.Section &&
                (selection.Anchor.CellPath.Length == 0 && selection.Focus.CellPath.Length == 0 ||
                 SharesTableCell(selection.Anchor, selection.Focus))) &&
            (!requireSelectedText || !SamePosition(selection.Anchor, selection.Focus));
    }

}
