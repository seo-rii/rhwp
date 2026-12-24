using System.Diagnostics;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private NativeTypingFeatures typing = NativeTypingFeatures.None;
    private readonly List<MenuFlyoutItem> textControlItems = [];
    private bool overwriteTyping;

    /// <summary>글자를 넣는 자리가 본문 글이 아닌 표 칸이면 Tab은 칸을 옮긴다.</summary>
    private bool TabMovesTableCell => editorInfo?.Selection?.Focus is { } focus && InTableCell(focus) &&
        !InShapeParagraph(focus);

    private async Task LoadTypingFeaturesAsync()
    {
        try
        {
            typing = await worker.ReadTypingFeaturesAsync(CancellationToken.None);
            if (closing || !typing.TextControls)
                return;

            int place = InsertMenu.Items.IndexOf(SymbolMenuItem) + 1;
            foreach ((string label, string? gesture, NativeTextControl control) in new (string, string?, NativeTextControl)[]
            {
                ("탭", "Tab", NativeTextControl.Tab),
                ("줄 바꿈", "Shift+Enter", NativeTextControl.LineBreak),
                ("묶음 빈칸", null, NativeTextControl.NonBreakingSpace),
                ("고정폭 빈칸", null, NativeTextControl.FixedWidthSpace),
            })
            {
                var item = new MenuFlyoutItem { Text = label };
                if (gesture is not null)
                    item.KeyboardAcceleratorTextOverride = gesture;
                AutomationProperties.SetAutomationId(item, "Insert" + control);
                item.Click += async (_, _) =>
                {
                    await SettleDirectInputAsync();
                    if (DocumentActionsAvailable && directEditing)
                        await QueueTextControlAsync(control);
                };
                textControlItems.Add(item);
                InsertMenu.Items.Insert(place++, item);
            }
            RefreshTextControlActions();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private void RefreshTextControlActions()
    {
        foreach (MenuFlyoutItem item in textControlItems)
            item.IsEnabled = SymbolMenuItem.IsEnabled;
    }

    private Task QueueTextControlAsync(NativeTextControl control) =>
        QueueTypingEditAsync(target => worker.InsertTextControlAsync(target, control, CancellationToken.None));

    private Task QueueTypingEditAsync(Func<DocumentTarget, Task<EditResult>> edit)
    {
        EmptyInputControl();
        ulong? viewport = CaptureCaretViewport();
        return EnqueueTextInput(async () =>
        {
            if (page is not PageInfo current || editorInfo?.Editing != true)
                return;
            EditResult result = await edit(current.Target);
            preferredX = null;
            await RefreshEditedPageAsync(current, result);
            DeferDirectGeometry(viewport);
        });
    }

    private bool TryHandleTypingKey(KeyRoutedEventArgs args, bool control, bool shift)
    {
        switch (args.Key)
        {
            case VirtualKey.Insert when !control && !shift && typing.Overwrite:
                overwriteTyping = !overwriteTyping;
                RefreshDocumentStatusBar(page);
                return true;
            case VirtualKey.Enter when !control && shift && typing.TextControls:
                _ = QueueTextControlAsync(NativeTextControl.LineBreak);
                return true;
            case VirtualKey.Tab when !control && !TabMovesTableCell:
                if (shift && typing.TabKey)
                    _ = QueueTypingEditAsync(target => worker.SetHangingIndentAsync(target, CancellationToken.None));
                else if (!shift && typing.TextControls)
                    _ = QueueTextControlAsync(NativeTextControl.Tab);
                // 문서를 편집하는 동안 Tab이 초점을 다른 단추로 옮기지 않는다.
                return true;
            case VirtualKey.Tab when !control && !shift && typing.TabKey:
                _ = QueueTypingEditAsync(target => worker.AdvanceTableCellAsync(target, CancellationToken.None));
                return true;
            default:
                return false;
        }
    }

    private NativeEditKey? ControlEditKey(VirtualKey key) => key switch
    {
        VirtualKey.A => NativeEditKey.SelectAll,
        VirtualKey.Left when typing.Words => NativeEditKey.MoveWordLeft,
        VirtualKey.Right when typing.Words => NativeEditKey.MoveWordRight,
        VirtualKey.Back when typing.Words => NativeEditKey.DeleteWordBackward,
        VirtualKey.Delete when typing.Words => NativeEditKey.DeleteWordForward,
        VirtualKey.Home when typing.DocumentEdges => NativeEditKey.MoveDocumentStart,
        VirtualKey.End when typing.DocumentEdges => NativeEditKey.MoveDocumentEnd,
        _ => null,
    };

    /// <summary>글을 편집하는 동안 Ctrl+←/→는 확대·축소가 아니라 낱말 이동이다.</summary>
    private bool IsWordMovementKey(VirtualKey key) => directEditing && typing.Words && !EditingUtilityText &&
        key is VirtualKey.Left or VirtualKey.Right && IsKeyPressed(VirtualKey.Control) &&
        !IsKeyPressed(VirtualKey.Menu);
}
