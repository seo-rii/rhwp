using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private bool headerFooterEditAvailable;
    private bool headerFooterFieldsAvailable;

    private readonly record struct HeaderFooterFieldChoice(uint Paragraph, uint Offset, byte Field);

    private async Task LoadHeaderFooterCapabilityAsync()
    {
        try
        {
            (headerFooterEditAvailable, headerFooterFieldsAvailable) =
                await worker.GetHeaderFooterCapabilitiesAsync(CancellationToken.None);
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
        if (HeaderEditMenuItem is null || FooterEditMenuItem is null || HeaderFooterFieldsMenu is null)
            return;

        HeaderEditMenuItem.Visibility = FooterEditMenuItem.Visibility =
            headerFooterEditAvailable ? Visibility.Visible : Visibility.Collapsed;
        bool available = DocumentActionsAvailable && page is not null;
        HeaderEditMenuItem.IsEnabled = FooterEditMenuItem.IsEnabled = headerFooterEditAvailable && available;
        HeaderFooterFieldsMenu.Visibility = headerFooterFieldsAvailable ? Visibility.Visible : Visibility.Collapsed;
        HeaderFooterFieldsMenu.IsEnabled = headerFooterFieldsAvailable && available;
    }

    private bool IsCurrentHeaderFooterPage(PageInfo requested) => !closing && !HasActiveComposition &&
        page is { } current && current.Target == requested.Target && current.Page == requested.Page &&
        current.FontGeneration == requested.FontGeneration;

    private async void OnHeaderFooterClicked(object sender, RoutedEventArgs args)
    {
        bool isHeader = ReferenceEquals(sender, HeaderEditMenuItem) || ReferenceEquals(sender, HeaderFieldMenuItem);
        bool insertField = ReferenceEquals(sender, HeaderFieldMenuItem) || ReferenceEquals(sender, FooterFieldMenuItem);
        await SettleDirectInputAsync();
        if (!(insertField ? headerFooterFieldsAvailable : headerFooterEditAvailable) || !DocumentActionsAvailable ||
            page is not { } requested || Root.XamlRoot is not { } root)
            return;

        string label = isHeader ? "머리말" : "꼬리말";
        editorBusy = true;
        RefreshButtons();
        try
        {
            CancellationToken token = CancellationToken.None;
            NativeHeaderFooter data = await worker.GetHeaderFooterAsync(requested, isHeader, token);
            if (!IsCurrentHeaderFooterPage(requested))
                return;

            EditResult edit;
            if (insertField)
            {
                var choice = await ChooseHeaderFooterFieldAsync(root, label, data);
                if (choice is not { } selected || !IsCurrentHeaderFooterPage(requested))
                    return;
                if (data.StartPosition is not { } start)
                    throw new InvalidOperationException("현재 쪽에서 편집을 시작할 본문 위치를 찾지 못했습니다.");
                edit = await worker.InsertHeaderFooterFieldAsync(requested.Target, new TextSelection(start, start),
                    data, isHeader, selected.Paragraph, selected.Offset, selected.Field, token);
            }
            else
            {
                var changes = await ChooseHeaderFooterTextAsync(root, label, data);
                if (changes.Length == 0 || !IsCurrentHeaderFooterPage(requested))
                    return;

                if (editorInfo is not { Editing: true } info || info.Target != requested.Target)
                {
                    if (data.StartPosition is not { } start)
                        throw new InvalidOperationException("현재 쪽에서 편집을 시작할 본문 위치를 찾지 못했습니다.");
                    editorInfo = await worker.BeginEditAsync(requested.Target, new TextSelection(start, start), token);
                    if (!IsCurrentHeaderFooterPage(requested))
                        return;
                }
                edit = await worker.SetHeaderFooterTextAsync(requested.Target, data.Section, isHeader, data.ApplyTo,
                    changes, token);
            }

            if (closing || page is not { } active || active.Target != requested.Target ||
                active.FontGeneration != requested.FontGeneration)
                return;
            await RefreshEditedPageAsync(active, edit);
            await UpdateDirectGeometryAsync(followCaret: false, focus: directEditing);
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = insertField ? $"{label}에 필드를 삽입할 수 없습니다. {error.Message}"
                    : $"{label}을 편집할 수 없습니다. {error.Message}";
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
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = HeaderFooterScope(data) });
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
            Content = panel,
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

    private static string HeaderFooterScope(NativeHeaderFooter data)
    {
        string range = data.ApplyTo switch { 1 => "짝수 쪽", 2 => "홀수 쪽", _ => "양쪽" };
        return $"{data.Section + 1}구역 · {range}";
    }

    private static async Task<HeaderFooterFieldChoice?> ChooseHeaderFooterFieldAsync(XamlRoot root, string label,
        NativeHeaderFooter data)
    {
        // The worker only supplies exact positions for plain paragraphs.
        int[] editable = Enumerable.Range(0, data.Paragraphs.Length)
            .Where(index => data.Paragraphs[index].Editable).ToArray();
        if (editable.Length == 0)
            throw new InvalidOperationException("편집할 수 있는 텍스트 문단이 없습니다.");

        (string Label, byte Field)[] options = [("현재 쪽 번호", 1), ("전체 쪽 수", 2), ("파일 이름", 3)];
        var field = new ComboBox { Header = "필드", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = options.Select(option => option.Label).ToArray(), SelectedIndex = 0 };
        var paragraph = new ComboBox { Header = "문단", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = editable.Select(index => $"문단 {index + 1}").ToArray(), SelectedIndex = 0 };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2 };
        var position = new ComboBox { Header = "위치", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "문단 시작", "문단 끝" } };
        AutomationProperties.SetAutomationId(field, "HeaderFooterFieldKind");
        AutomationProperties.SetAutomationId(paragraph, "HeaderFooterFieldParagraph");
        AutomationProperties.SetAutomationId(position, "HeaderFooterFieldPosition");

        var panel = new StackPanel { Spacing = 10, Children =
            { new TextBlock { Text = HeaderFooterScope(data) }, field, paragraph, preview, position } };
        var dialog = new ContentDialog
        {
            Title = $"{label} 필드 삽입",
            XamlRoot = root,
            Content = panel,
            PrimaryButtonText = "삽입",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };

        void UpdateParagraph()
        {
            if (paragraph.SelectedIndex < 0)
                return;
            var selected = data.Paragraphs[editable[paragraph.SelectedIndex]];
            preview.Text = selected.Text;
            preview.Visibility = selected.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            position.IsEnabled = selected.Text.Length > 0;
            position.SelectedIndex = position.IsEnabled ? 1 : 0;
        }
        paragraph.SelectionChanged += (_, _) => UpdateParagraph();
        UpdateParagraph();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || field.SelectedIndex < 0 ||
            paragraph.SelectedIndex < 0)
            return null;

        int index = editable[paragraph.SelectedIndex];
        uint offset = position.SelectedIndex == 1 ? (uint)data.Paragraphs[index].Text.EnumerateRunes().Count() : 0;
        return new((uint)index, offset, options[field.SelectedIndex].Field);
    }
}
