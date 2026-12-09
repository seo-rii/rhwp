using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum ObjectPropertiesAction { Cancel, Apply, PopOut }
    private sealed record ObjectPropertiesForm(FrameworkElement Fields, Func<bool>? Apply);
    private sealed record PropertyPresentation(string Title, Func<bool> Current,
        CancellationTokenSource Cancellation, TaskCompletionSource Finished);

    private PropertyPresentation? propertyPresentation;
    private long propertyRequest;
    private bool refreshingPropertySelection;
    private bool objectPropertiesOpen => propertyPresentation is not null;
    private (TaskCompletionSource<ObjectPropertiesAction> Result, Func<bool>? Apply)? objectPropertiesPane;

    partial void ActivateDockedPropertiesPanel();

    private async Task ShowLiveObjectPropertiesAsync(string title, FrameworkElement fields, int height, bool editable,
        Func<bool> current, Func<Task> apply, Action<LivePropertyInputs>? bind = null, bool window = false)
    {
        var inputs = new LivePropertyInputs(fields, () => QueuePropertyEditAsync(current, apply));
        if (editable)
        {
            if (bind is null) inputs.Watch(fields);
            else bind(inputs);
        }
        try { await ShowObjectPropertiesAsync(title, new(fields, null), height, current, window); }
        finally { await inputs.FinishAsync(); }
    }

    private Task QueuePropertyEditAsync(Func<bool> current, Func<Task> apply) => EnqueueDirectEdit(async () =>
    {
        if (closing) return;
        if (!current())
        {
            if (propertyPresentation is { } opened && !opened.Current()) CancelObjectPropertiesForTabTransfer();
            StatusText.Text = "선택이 변경되었습니다. 편집할 대상의 속성을 다시 여세요.";
            return;
        }
        refreshingPropertySelection = true;
        try { await apply(); }
        catch (Exception error)
        {
            if (!closing)
            {
                // A rejected patch may leave the controls ahead of the document. A new
                // property session reads the actual native values before the next edit.
                CancelObjectPropertiesForTabTransfer();
                StatusText.Text = "속성을 변경할 수 없습니다. " + error.Message;
            }
        }
        finally { refreshingPropertySelection = false; }
    });

    private void CancelObjectPropertiesOnSelectionChange()
    {
        if (!refreshingPropertySelection) CancelObjectPropertiesForTabTransfer();
    }

    internal void CancelObjectPropertiesForTabTransfer()
    {
        propertyPresentation?.Cancellation.Cancel();
        CancelObjectPropertiesPane();
    }

    private async Task ShowObjectPropertiesAsync(string title, ObjectPropertiesForm form, int height, Func<bool> current, bool window)
    {
        long request = ++propertyRequest;
        if (propertyPresentation is { } previous)
        {
            if (title == previous.Title && previous.Current() && !previous.Cancellation.IsCancellationRequested)
            {
                if (objectPropertiesPane is not null) ActivateDockedPropertiesPanel();
                return;
            }
            previous.Cancellation.Cancel();
            CancelObjectPropertiesPane();
            await previous.Finished.Task;
            await pendingDirectEdits;
        }
        if (request != propertyRequest || !DocumentActionsAvailable || !current()) return;
        using var cancel = new CancellationTokenSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        propertyPresentation = new(title, current, cancel, done);
        try
        {
            while (!closing && !cancel.IsCancellationRequested && current())
            {
                var presentation = window ? ObjectPropertiesPresentation.Window : preferences.ObjectProperties;
                if (presentation == ObjectPropertiesPresentation.Window)
                {
                    bool dock = false;
                    await PropertyWindow.ShowAsync(OwnerWindow, title, form.Fields, null, height,
                        dock: window ? null : () => dock = true, cancellation: cancel.Token);
                    if (!dock) break;
                }
                else if (await ShowObjectPropertiesPaneAsync(title, form.Fields, null) != ObjectPropertiesAction.PopOut) break;
                if (closing || cancel.IsCancellationRequested || !current()) break;
                var next = presentation == ObjectPropertiesPresentation.Window
                    ? ObjectPropertiesPresentation.Side : ObjectPropertiesPresentation.Window;
                try { await OwnerWindow.SavePreferencesAsync(p => p with { ObjectProperties = next }); }
                catch (Exception error) { StatusText.Text = "개체 속성 표시 위치를 저장할 수 없습니다. " + error.Message; break; }
            }
        }
        finally
        {
            propertyPresentation = null;
            done.TrySetResult();
        }
    }

    private async Task<ObjectPropertiesAction> ShowObjectPropertiesPaneAsync(string title,
        FrameworkElement fields, Func<bool>? apply)
    {
        var focusBeforeOpening = FocusManager.GetFocusedElement(Root.XamlRoot);
        var result = new TaskCompletionSource<ObjectPropertiesAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        objectPropertiesPane = (result, apply);
        ObjectPropertiesTitle.Text = title;
        AutomationProperties.SetName(ObjectPropertiesPane, title);
        ObjectPropertiesFields.Content = fields;
        ObjectPropertiesFields.ChangeView(null, 0, null, disableAnimation: true);
        ApplyObjectPropertiesButton.Visibility = apply is null ? Visibility.Collapsed : Visibility.Visible;
        CloseObjectPropertiesButton.Content = apply is null ? "닫기" : "취소";
        ShowEditorSidePanel(EditorSidePanel.Properties);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closing && objectPropertiesPane?.Result == result && activeSidePanel == EditorSidePanel.Properties &&
                ReferenceEquals(focusBeforeOpening, FocusManager.GetFocusedElement(Root.XamlRoot)))
                CloseObjectPropertiesButton.Focus(FocusState.Programmatic);
        });
        var action = ObjectPropertiesAction.Cancel;
        try
        {
            action = await result.Task;
            return action;
        }
        finally
        {
            objectPropertiesPane = null;
            CloseEditorSidePanel(EditorSidePanel.Properties);
            // The new window reuses these fields before the panel finishes sliding closed.
            if (action == ObjectPropertiesAction.PopOut || panelSlide.Animation is null || panelSlide.Open)
                ObjectPropertiesFields.Content = null;
        }
    }

    private void OnApplyObjectPropertiesClicked(object sender, RoutedEventArgs args)
    {
        if (DocumentActionsAvailable && objectPropertiesPane is { } pane && pane.Apply?.Invoke() == true)
            pane.Result.TrySetResult(ObjectPropertiesAction.Apply);
    }

    private void OnPopOutObjectPropertiesClicked(object sender, RoutedEventArgs args)
    {
        if (DocumentActionsAvailable)
            objectPropertiesPane?.Result.TrySetResult(ObjectPropertiesAction.PopOut);
    }

    private void OnCloseObjectPropertiesClicked(object sender, RoutedEventArgs args) => CancelObjectPropertiesPane();

    private void OnObjectPropertiesPanePreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            CancelObjectPropertiesPane();
        }
    }

    private void CancelObjectPropertiesPane() => objectPropertiesPane?.Result.TrySetResult(ObjectPropertiesAction.Cancel);
}
