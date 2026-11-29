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
    private sealed record NumberDraft(double Value, string Text);

    private bool objectPropertiesOpen;
    private (TaskCompletionSource<ObjectPropertiesAction> Result, Func<bool>? Apply)? objectPropertiesPane;

    private async Task<bool> ShowObjectPropertiesAsync(string title, Func<ObjectPropertiesForm> makeForm,
        int height, Func<bool> isCurrentSelection)
    {
        if (objectPropertiesOpen)
            return false;

        objectPropertiesOpen = true;
        try
        {
            object?[]? draft = null;
            while (DocumentActionsAvailable && isCurrentSelection())
            {
                ObjectPropertiesForm form = makeForm();
                if (draft is not null)
                    RestoreObjectPropertiesDraft(form.Fields, draft);
                ObjectPropertiesPresentation presentation = preferences.ObjectProperties;
                if (presentation == ObjectPropertiesPresentation.Window)
                {
                    bool dock = false;
                    editorBusy = true;
                    RefreshButtons();
                    try
                    {
                        if (await PropertyWindow.ShowAsync(OwnerWindow, title, form.Fields, form.Apply, height, dock: () => dock = true))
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
                    ObjectPropertiesAction action = await ShowObjectPropertiesPaneAsync(title, form.Fields, form.Apply);
                    if (action != ObjectPropertiesAction.PopOut)
                        return action == ObjectPropertiesAction.Apply;
                }

                if (!DocumentActionsAvailable || !isCurrentSelection())
                    return false;

                draft = ObjectPropertyInputs(form.Fields).Select<Control, object?>(control => control switch
                {
                    NumberBox box => new NumberDraft(box.Value, box.Text),
                    ComboBox box => box.SelectedIndex,
                    CheckBox box => box.IsChecked,
                    TextBox box => box.Text,
                    Expander expander => expander.IsExpanded,
                    _ => null,
                }).ToArray();
                ObjectPropertiesPresentation next = presentation == ObjectPropertiesPresentation.Window
                    ? ObjectPropertiesPresentation.Side : ObjectPropertiesPresentation.Window;
                editorBusy = true;
                try
                {
                    await OwnerWindow.SavePreferencesAsync(current => current with { ObjectProperties = next });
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

    private static IEnumerable<Control> ObjectPropertyInputs(FrameworkElement element)
    {
        if (element is Control and (NumberBox or ComboBox or CheckBox or TextBox or Expander))
            yield return (Control)element;
        IEnumerable<FrameworkElement> children = element switch
        {
            Panel panel => panel.Children.OfType<FrameworkElement>(),
            Expander { Content: FrameworkElement content } => [content],
            UserControl { Content: FrameworkElement content } => [content],
            ScrollViewer { Content: FrameworkElement content } => [content],
            _ => [],
        };
        foreach (FrameworkElement child in children)
            foreach (Control input in ObjectPropertyInputs(child))
                yield return input;
    }

    private static void RestoreObjectPropertiesDraft(FrameworkElement fields, object?[] draft)
    {
        var entries = ObjectPropertyInputs(fields).Zip(draft).ToArray();
        // Aspect-ratio and inline controls update the other fields when checked.
        foreach (var (control, value) in entries)
            if (control is CheckBox check)
                check.IsChecked = (bool?)value;
        foreach (var (control, value) in entries)
        {
            switch (control)
            {
                case NumberBox box when value is NumberDraft number:
                    box.Value = number.Value;
                    box.Text = number.Text;
                    break;
                case ComboBox box when value is int index:
                    box.SelectedIndex = index;
                    break;
                case TextBox box when value is string text:
                    box.Text = text;
                    break;
                case Expander expander when value is bool expanded:
                    expander.IsExpanded = expanded;
                    break;
            }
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
        ObjectPropertiesFields.ChangeView(null, 0, null, disableAnimation: true);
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
