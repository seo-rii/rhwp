using Microsoft.UI.Xaml;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private (bool Paragraph, bool Control, bool Borders) editorViewMarks;

    private void RefreshEditorViewMarks(bool available)
    {
        bool supported = worker.EditorViewMarksAvailable;
        EditorViewMarksMenu.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        EditorViewMarksMenu.IsEnabled = supported && available && page is not null;
        ParagraphMarksMenuItem.IsChecked = editorViewMarks.Paragraph || editorViewMarks.Control;
        ParagraphMarksMenuItem.IsEnabled = !editorViewMarks.Control;
        ControlCodesMenuItem.IsChecked = editorViewMarks.Control;
        TransparentBordersMenuItem.IsChecked = editorViewMarks.Borders;
    }

    private async void OnEditorViewMarksClicked(object sender, RoutedEventArgs args)
    {
        if (!DocumentActionsAvailable || !worker.EditorViewMarksAvailable || page is not { } requested)
        {
            RefreshEditorViewMarks(DocumentActionsAvailable);
            return;
        }

        var next = editorViewMarks;
        if (ReferenceEquals(sender, ParagraphMarksMenuItem))
            next.Paragraph = ParagraphMarksMenuItem.IsChecked;
        else if (ReferenceEquals(sender, ControlCodesMenuItem))
            next.Control = ControlCodesMenuItem.IsChecked;
        else
            next.Borders = TransparentBordersMenuItem.IsChecked;

        await EnqueueDirectEdit(async () =>
        {
            if (page is not { } current || current.Target != requested.Target)
                return;

            renderRequest?.Cancel();
            await worker.SetEditorViewMarksAsync(current.Target, next.Paragraph, next.Control, next.Borders);
            editorViewMarks = next;
            tilePlan = null;
            pageSurfaces.Clear();
            PageLayers.Children.Clear();
            automationRequest?.Cancel();
            automationDocument = null;
            PageCanvas.SetAutomationDocument(null);
            await UpdateDirectGeometryAsync(followCaret: false);
            QueueRender(priorityPage: current.Page);
        });
    }
}
