using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool headerFooterEditAvailable;

    private async Task LoadHeaderFooterCapabilityAsync()
    {
        try
        {
            headerFooterEditAvailable = await worker.SupportsHeaderFooterEditAsync(CancellationToken.None);
            if (!closing)
                RefreshHeaderFooterActions();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
    }

    private void RefreshHeaderFooterActions()
    {
        if (HeaderEditMenuItem is null || FooterEditMenuItem is null)
            return;

        HeaderEditMenuItem.Visibility = FooterEditMenuItem.Visibility =
            headerFooterEditAvailable ? Visibility.Visible : Visibility.Collapsed;
        HeaderEditMenuItem.IsEnabled = FooterEditMenuItem.IsEnabled =
            headerFooterEditAvailable && DocumentActionsAvailable && page is not null;
    }

    private async void OnHeaderFooterClicked(object sender, RoutedEventArgs args)
    {
        await SettleDirectInputAsync();
        if (!headerFooterEditAvailable || !DocumentActionsAvailable || page is not { } requested ||
            Root.XamlRoot is not { } root)
            return;

        bool isHeader = ReferenceEquals(sender, HeaderEditMenuItem);
        string label = isHeader ? "머리말" : "꼬리말";
        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = CancellationToken.None;
            NativeHeaderFooter data = await worker.GetHeaderFooterAsync(requested, isHeader, token);
            if (closing || page?.Target != requested.Target)
                return;
            NativeHeaderFooterTextEdit[] changes = await ChooseHeaderFooterTextAsync(root, label, data);
            if (changes.Length == 0 || closing || page is not { } active || active.Target != requested.Target ||
                active.FontGeneration != requested.FontGeneration)
                return;

            if (editorInfo is not { Editing: true } info || info.Target != requested.Target)
            {
                if (data.StartPosition is not { } start)
                    throw new InvalidOperationException("현재 쪽에서 편집을 시작할 본문 위치를 찾지 못했습니다.");
                editorInfo = await worker.BeginEditAsync(requested.Target, new TextSelection(start, start), token);
            }

            EditResult edit = await worker.SetHeaderFooterTextAsync(active.Target, data.Section, isHeader,
                data.ApplyTo, changes, token);
            await RefreshEditedPageAsync(active, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        }
        catch (Exception error)
        {
            StatusText.Text = $"{label}을 편집할 수 없습니다. {error.Message}";
        }
        finally
        {
            editorBusy = false;
            RefreshButtons();
        }
    }

    private static async Task<NativeHeaderFooterTextEdit[]> ChooseHeaderFooterTextAsync(XamlRoot root,
        string label, NativeHeaderFooter data)
    {
        string range = data.ApplyTo switch { 1 => "짝수 쪽", 2 => "홀수 쪽", _ => "양쪽" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = $"{data.Section + 1}구역 · {range}" });
        var fields = new List<(int Index, TextBox Input)>();
        for (int index = 0; index < data.Paragraphs.Length; index++)
        {
            NativeHeaderFooterParagraph paragraph = data.Paragraphs[index];
            string name = data.Paragraphs.Length == 1 ? label : $"문단 {index + 1}";
            var input = new TextBox
            {
                Header = paragraph.Editable ? name : $"{name} (읽기 전용)",
                Text = paragraph.Text,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                IsReadOnly = !paragraph.Editable,
                MinHeight = 48,
            };
            AutomationProperties.SetAutomationId(input, $"HeaderFooterParagraph{index}");
            panel.Children.Add(input);
            if (paragraph.Editable)
                fields.Add((index, input));
        }

        var dialog = new ContentDialog
        {
            Title = $"{label} 편집",
            XamlRoot = root,
            Content = new ScrollViewer { Content = panel, MaxHeight = 360 },
            PrimaryButtonText = "적용",
            CloseButtonText = "취소",
            IsPrimaryButtonEnabled = fields.Count > 0,
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return [];

        return fields.Select(field => new NativeHeaderFooterTextEdit((uint)field.Index,
                field.Input.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')))
            .Where(change => change.Text != data.Paragraphs[change.Paragraph].Text)
            .ToArray();
    }
}
