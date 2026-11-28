using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private enum ObjectPropertiesAction { Cancel, Apply, PopOut }

    private bool objectPropertiesOpen;
    private (TaskCompletionSource<ObjectPropertiesAction> Result, Func<bool>? Apply)? objectPropertiesPane;

    private async Task<bool> ShowObjectPropertiesAsync(string title, FrameworkElement fields, Func<bool>? apply,
        int height, Func<bool> isCurrentSelection)
    {
        if (objectPropertiesOpen)
            return false;

        objectPropertiesOpen = true;
        try
        {
            while (DocumentActionsAvailable && isCurrentSelection())
            {
                ObjectPropertiesPresentation presentation = preferences.ObjectProperties;
                if (presentation == ObjectPropertiesPresentation.Window)
                {
                    bool dock = false;
                    editorBusy = true;
                    RefreshButtons();
                    try
                    {
                        if (await PropertyWindow.ShowAsync(OwnerWindow, title, fields, apply, height, dock: () => dock = true))
                            return true;
                    }
                    finally
                    {
                        editorBusy = false;
                        if (!closing)
                            RefreshButtons();
                    }
                    if (!dock)
                        return false;
                }
                else
                {
                    ObjectPropertiesAction action = await ShowObjectPropertiesPaneAsync(title, fields, apply);
                    if (action != ObjectPropertiesAction.PopOut)
                        return action == ObjectPropertiesAction.Apply;
                }

                if (!DocumentActionsAvailable || !isCurrentSelection())
                    return false;

                ObjectPropertiesPresentation next = presentation == ObjectPropertiesPresentation.Window
                    ? ObjectPropertiesPresentation.Side : ObjectPropertiesPresentation.Window;
                EditorPreferences updated = preferences with { ObjectProperties = next };
                ApplyEditorPreferences(updated);
                editorBusy = true;
                try
                {
                    await updated.SaveAsync();
                }
                catch (Exception error)
                {
                    if (!closing)
                        StatusText.Text = "개체 속성 표시 위치를 저장할 수 없습니다. " + error.Message;
                }
                finally
                {
                    editorBusy = false;
                    if (!closing)
                        RefreshButtons();
                }
            }
            return false;
        }
        finally
        {
            objectPropertiesOpen = false;
        }
    }

    private async Task<ObjectPropertiesAction> ShowObjectPropertiesPaneAsync(string title,
        FrameworkElement fields, Func<bool>? apply)
    {
        var result = new TaskCompletionSource<ObjectPropertiesAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        objectPropertiesPane = (result, apply);
        ObjectPropertiesTitle.Text = title;
        AutomationProperties.SetName(ObjectPropertiesPane, title);
        ObjectPropertiesFields.Content = fields;
        ApplyObjectPropertiesButton.Visibility = apply is null ? Visibility.Collapsed : Visibility.Visible;
        CloseObjectPropertiesButton.Content = apply is null ? "닫기" : "취소";
        SetObjectPropertiesPaneWidth(EditorWorkspace.ActualWidth);
        EditorWorkspace.SizeChanged += OnObjectPropertiesWorkspaceSizeChanged;
        ObjectPropertiesPane.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (objectPropertiesPane?.Result == result && !closing)
                CloseObjectPropertiesButton.Focus(FocusState.Programmatic);
        });
        try
        {
            return await result.Task;
        }
        finally
        {
            EditorWorkspace.SizeChanged -= OnObjectPropertiesWorkspaceSizeChanged;
            objectPropertiesPane = null;
            ObjectPropertiesFields.Content = null;
            ObjectPropertiesPane.Visibility = Visibility.Collapsed;
        }
    }

    private void OnObjectPropertiesWorkspaceSizeChanged(object? sender, SizeChangedEventArgs args) =>
        SetObjectPropertiesPaneWidth(args.NewSize.Width);

    private void SetObjectPropertiesPaneWidth(double workspaceWidth) =>
        ObjectPropertiesPane.Width = Math.Min(Math.Clamp(workspaceWidth * 0.36, 344, 440), workspaceWidth * 0.54);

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
