using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Rhwp.WinUI;

internal sealed record EquationInput(string Script, int FontSize, uint? Color);

internal sealed class EquationDialog
{
    private const int UnitsPerPoint = 100;

    private readonly ContentDialog dialog;
    private readonly NativeEquationLimits limits;
    private readonly NativeWorkerDispatcher worker;
    private readonly TextBox script;
    private readonly NumberBox size;
    private readonly ComboBox category;
    private readonly TextBox search;
    private readonly VariableSizedWrapGrid templates;
    private readonly ListView suggestions;
    private readonly Image preview;
    private readonly TextBlock previewStatus;
    private readonly TextBlock validation;
    private readonly DispatcherQueueTimer previewTimer;
    private CancellationTokenSource? rendering;
    private EquationInput? result;
    private uint? color;
    private bool active;
    private bool insertingTemplate;
    private bool composing;

    public EquationDialog(XamlRoot root, DispatcherQueue dispatcher, NativeWorkerDispatcher worker,
        NativeEquationLimits limits)
    {
        this.worker = worker;
        this.limits = limits;
        script = new TextBox
        {
            Header = "한글 수식 스크립트", PlaceholderText = "예  {a + b} over {c}",
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 96,
            MaxLength = limits.ScriptBytes, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            FontFamily = new FontFamily("Consolas"),
        };
        AutomationProperties.SetAutomationId(script, "EquationScript");
        size = new NumberBox
        {
            Header = "글자 크기 (pt)", Minimum = (double)limits.MinimumSize / UnitsPerPoint,
            Maximum = (double)limits.MaximumSize / UnitsPerPoint,
            Value = (double)Math.Clamp(10 * UnitsPerPoint, limits.MinimumSize, limits.MaximumSize) / UnitsPerPoint,
            SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            HorizontalAlignment = HorizontalAlignment.Left, Width = 128,
        };
        AutomationProperties.SetAutomationId(size, "EquationFontSize");
        category = new ComboBox
        {
            Header = "기호 분류", Width = 130,
            ItemsSource = EquationTemplates.Groups.Select(group => group.Name).ToArray(),
            SelectedIndex = 0,
        };
        AutomationProperties.SetAutomationId(category, "EquationTemplateCategory");
        search = new TextBox
        {
            Header = "기호 검색", PlaceholderText = "기호, 명령어, U+ 코드",
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetAutomationId(search, "EquationSymbolSearch");
        var tools = new Grid { ColumnSpacing = 8 };
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(search, 1);
        tools.Children.Add(category);
        tools.Children.Add(search);

        templates = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal, ItemWidth = 57, ItemHeight = 36,
        };
        var palette = new ScrollViewer
        {
            Content = templates, MaxHeight = 73,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetAutomationId(palette, "EquationTemplatePalette");

        suggestions = new ListView
        {
            Visibility = Visibility.Collapsed, MaxHeight = 92,
            IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.Single,
        };
        AutomationProperties.SetAutomationId(suggestions, "EquationSuggestions");
        AutomationProperties.SetName(suggestions, "수식 명령어 추천");

        preview = new Image
        {
            Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(preview, "EquationPreviewImage");
        AutomationProperties.SetName(preview, "수식 미리보기");
        previewStatus = new TextBlock
        {
            Text = "수식을 입력하면 미리보기가 표시됩니다.", TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(previewStatus, "EquationPreviewStatus");
        var previewContent = new Grid { Children = { preview, previewStatus } };
        var previewPanel = new Border
        {
            Child = previewContent, Height = 104, Padding = new Thickness(12, 8, 12, 8),
            Background = new SolidColorBrush(Colors.White), CornerRadius = new CornerRadius(4),
        };
        previewStatus.Foreground = new SolidColorBrush(Colors.DimGray);
        var editorRow = new Grid { ColumnSpacing = 12, Children = { script, previewPanel } };
        editorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        editorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(previewPanel, 1);
        validation = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);

        var formatting = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { size } };
        if (limits.SupportsColor)
        {
            color = 0;
            formatting.Children.Add(CreateColorControl());
        }
        var fields = new StackPanel
        {
            Spacing = 8, Children = { tools, palette, editorRow, suggestions },
        };
        var scroll = new ScrollViewer
        {
            Content = fields, MaxHeight = Math.Max(120, root.Size.Height - 208),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var content = new StackPanel { Spacing = 8, Children = { scroll, formatting, validation } };
        dialog = new ContentDialog
        {
            XamlRoot = root, Title = "수식 삽입", PrimaryButtonText = "삽입", CloseButtonText = "취소",
            IsPrimaryButtonEnabled = false, Content = content,
        };
        AutomationProperties.SetAutomationId(dialog, "EquationDialog");
        previewTimer = dispatcher.CreateTimer();
        previewTimer.Interval = TimeSpan.FromMilliseconds(300);
        previewTimer.IsRepeating = false;
        previewTimer.Tick += OnPreviewTick;

        dialog.Opened += (_, _) =>
        {
            active = true;
            script.Focus(FocusState.Programmatic);
        };
        dialog.Closing += (_, _) =>
        {
            active = false;
            previewTimer.Stop();
            rendering?.Cancel();
        };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            result = ReadInput(out _);
            args.Cancel = result is null;
        };
        var confirm = new KeyboardAccelerator { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control };
        confirm.Invoked += (_, args) =>
        {
            args.Handled = true;
            ConfirmFromKeyboard();
        };
        dialog.KeyboardAccelerators.Add(confirm);

        script.TextChanged += OnScriptChanged;
        script.SelectionChanged += (_, _) => ScheduleSuggestionsRefresh();
        script.GotFocus += (_, _) => ScheduleSuggestionsRefresh();
        script.PreviewKeyDown += OnScriptKeyDown;
        script.TextCompositionStarted += (_, _) =>
        {
            composing = true;
            dialog.IsPrimaryButtonEnabled = false;
            HideSuggestions();
        };
        script.TextCompositionEnded += (_, _) =>
        {
            composing = false;
            RefreshInput();
        };
        size.ValueChanged += (_, _) => SchedulePreview();
        category.SelectionChanged += (_, _) => RefreshPalette();
        search.TextChanged += (_, _) => RefreshPalette();
        suggestions.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is EquationTemplate item)
                Complete(item);
        };
        RefreshPalette();
    }

    public async Task<EquationInput?> ShowAsync()
    {
        try
        {
            await dialog.ShowAsync();
            return result;
        }
        finally
        {
            active = false;
            previewTimer.Stop();
            rendering?.Cancel();
            previewTimer.Tick -= OnPreviewTick;
        }
    }

    private StackPanel CreateColorControl()
    {
        var picker = new ColorPicker
        {
            Color = Colors.Black, IsAlphaEnabled = false, IsHexInputVisible = true,
            IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false,
        };
        AutomationProperties.SetAutomationId(picker, "EquationColorPicker");
        var swatch = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(picker.Color),
        };
        var hex = new TextBlock { Text = "#000000" };
        var button = new DropDownButton
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, hex } },
            Flyout = new Flyout { Content = picker },
        };
        AutomationProperties.SetAutomationId(button, "EquationColorButton");
        AutomationProperties.SetName(button, "수식 색 #000000");
        picker.ColorChanged += (_, args) =>
        {
            var selected = args.NewColor;
            // HWP stores colors as COLORREF (0x00BBGGRR).
            color = (uint)(selected.R | selected.G << 8 | selected.B << 16);
            swatch.Background = new SolidColorBrush(selected);
            hex.Text = $"#{selected.R:X2}{selected.G:X2}{selected.B:X2}";
            AutomationProperties.SetName(button, $"수식 색 {hex.Text}");
            SchedulePreview();
        };
        return new StackPanel
        {
            Spacing = 4, VerticalAlignment = VerticalAlignment.Bottom,
            Children = { new TextBlock { Text = "수식 색" }, button },
        };
    }

    private void RefreshPalette()
    {
        string query = search.Text.Trim();
        IEnumerable<EquationTemplate> entries = query.Length == 0
            ? EquationTemplates.Groups[Math.Max(0, category.SelectedIndex)].Items
            : EquationTemplates.Groups
                .SelectMany(group => group.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    ? group.Items : group.Items.Where(item => item.Matches(query)))
                .Take(24);
        templates.Children.Clear();
        foreach (EquationTemplate item in entries)
        {
            var button = new Button
            {
                Content = item.Label, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(4, 2, 4, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            };
            AutomationProperties.SetName(button, item.ToString());
            ToolTipService.SetToolTip(button, item.Script);
            button.Click += (_, _) =>
            {
                if (Insert(item, script.SelectionStart, script.SelectionLength, separate: true))
                    search.Text = "";
            };
            templates.Children.Add(button);
        }

        if (templates.Children.Count == 0)
        {
            ToolTipService.SetToolTip(search, "일치하는 기호가 없습니다.");
        }
        else
        {
            ToolTipService.SetToolTip(search, null);
        }
    }

    private void OnScriptChanged(object sender, TextChangedEventArgs args) => RefreshInput();

    private void RefreshInput()
    {
        SchedulePreview();
        ScheduleSuggestionsRefresh();
    }

    private void ScheduleSuggestionsRefresh()
    {
        // The text and caret can change in separate XAML notifications. In both
        // cases, read the script only after the current input event finishes.
        if (!insertingTemplate && !composing)
            dialog.DispatcherQueue.TryEnqueue(RefreshSuggestions);
    }

    private void RefreshSuggestions()
    {
        if (!active || composing || script.FocusState == FocusState.Unfocused ||
            script.SelectionLength != 0 || CommandPrefix() is not { } prefix)
        {
            HideSuggestions();
            return;
        }

        EquationTemplate[] options = EquationTemplates.Groups.SelectMany(group => group.Items)
            .Where(item => item.Command.StartsWith(prefix.Text, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Script, prefix.Text, StringComparison.Ordinal))
            .Take(8).ToArray();
        suggestions.ItemsSource = options;
        suggestions.Visibility = options.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (options.Length > 0)
            suggestions.SelectedIndex = 0;
    }

    private (int Start, string Text)? CommandPrefix()
    {
        string text = script.Text;
        int end = Math.Min(script.SelectionStart, text.Length);
        int start = end;
        while (start > 0 && char.IsAsciiLetter(text[start - 1]))
            start--;

        return end - start >= 2 && (start == 0 || text[start - 1] != '\\')
            ? (start, text[start..end]) : null;
    }

    private void HideSuggestions()
    {
        suggestions.Visibility = Visibility.Collapsed;
        suggestions.ItemsSource = null;
    }

    private void OnScriptKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (composing)
            return;

        bool control = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        // The multiline TextBox can consume Enter before the dialog accelerator.
        if (control && !shift && args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            ConfirmFromKeyboard();
            return;
        }
        if (control || shift || suggestions.Visibility != Visibility.Visible)
            return;

        switch (args.Key)
        {
            case VirtualKey.Down:
            case VirtualKey.Up:
                suggestions.SelectedIndex = Math.Clamp(suggestions.SelectedIndex +
                    (args.Key == VirtualKey.Down ? 1 : -1), 0, suggestions.Items.Count - 1);
                suggestions.ScrollIntoView(suggestions.SelectedItem);
                break;
            case VirtualKey.Tab:
            case VirtualKey.Enter:
                if (suggestions.SelectedItem is EquationTemplate item && Complete(item))
                    break;
                return;
            case VirtualKey.Escape:
                HideSuggestions();
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private void ConfirmFromKeyboard()
    {
        if (active && !composing && ReadInput(out _) is { } equation)
        {
            result = equation;
            dialog.Hide();
        }
    }

    private bool Complete(EquationTemplate item) => CommandPrefix() is { } prefix &&
        script.SelectionLength == 0 && Insert(item, prefix.Start, prefix.Text.Length, separate: false);

    private bool Insert(EquationTemplate item, int start, int length, bool separate)
    {
        string text = script.Text;
        int end = start + length;
        string before = separate && start > 0 && !char.IsWhiteSpace(text[start - 1]) ? " " : "";
        string after = separate && end < text.Length && !char.IsWhiteSpace(text[end]) ? " " : "";
        string insertion = before + item.Script + after;
        if (Encoding.UTF8.GetByteCount(text.AsSpan(0, start)) + Encoding.UTF8.GetByteCount(insertion) +
            Encoding.UTF8.GetByteCount(text.AsSpan(end)) > limits.ScriptBytes)
        {
            validation.Text = $"수식 스크립트는 UTF-8 {limits.ScriptBytes:N0}바이트 이하여야 합니다.";
            validation.Visibility = Visibility.Visible;
            return false;
        }

        insertingTemplate = true;
        try
        {
            script.Select(start, length);
            script.SelectedText = insertion;
            int slot = item.Script.IndexOf("{}", StringComparison.Ordinal);
            script.Select(start + (slot < 0 ? insertion.Length : before.Length + slot + 1), 0);
            script.Focus(FocusState.Programmatic);
        }
        finally
        {
            insertingTemplate = false;
        }
        HideSuggestions();
        SchedulePreview();
        return true;
    }

    private EquationInput? ReadInput(out string? error)
    {
        string value = script.Text;
        double fontSize = Math.Round(size.Value * UnitsPerPoint);
        error = null;
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (Encoding.UTF8.GetByteCount(value) > limits.ScriptBytes)
            error = $"수식 스크립트는 UTF-8 {limits.ScriptBytes:N0}바이트 이하여야 합니다.";
        else if (value.Any(character => (char.IsControl(character) && character is not ('\r' or '\n' or '\t')) ||
                     character is '\uFFFE' or '\uFFFF'))
            error = "수식 스크립트에 사용할 수 없는 문자가 있습니다.";
        else if (!double.IsFinite(fontSize) || fontSize < limits.MinimumSize || fontSize > limits.MaximumSize)
            error = $"{size.Minimum:g}–{size.Maximum:g}pt 범위의 글자 크기를 입력하세요.";

        return error is null ? new EquationInput(value, (int)fontSize, color) : null;
    }

    private void SchedulePreview()
    {
        previewTimer.Stop();
        rendering?.Cancel();
        EquationInput? equation = ReadInput(out string? error);
        validation.Text = error ?? "";
        validation.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        dialog.IsPrimaryButtonEnabled = active && !composing && equation is not null;
        if (equation is null)
        {
            ShowPreviewStatus(string.IsNullOrWhiteSpace(script.Text)
                ? "수식을 입력하면 미리보기가 표시됩니다."
                : "입력 내용을 수정하면 미리보기가 표시됩니다.");
        }
        else if (active)
        {
            ShowPreviewStatus("수식 미리보기를 만드는 중…");
            if (rendering is null)
                previewTimer.Start();
        }
    }

    private async void OnPreviewTick(DispatcherQueueTimer sender, object args)
    {
        if (!active || ReadInput(out _) is not { } equation)
            return;

        using var request = new CancellationTokenSource();
        rendering = request;
        try
        {
            PageFrame? frame = await worker.RenderEquationPreviewAsync(equation.Script, equation.FontSize, equation.Color,
                dialog.XamlRoot.RasterizationScale, request.Token);
            if (active && !request.IsCancellationRequested)
            {
                if (frame is null)
                {
                    ShowPreviewStatus("미리보기에 표시할 수식이 없습니다.");
                    return;
                }
                var bitmap = new WriteableBitmap(frame.PixelWidth, frame.PixelHeight);
                using (Stream pixels = bitmap.PixelBuffer.AsStream())
                    pixels.Write(frame.Bgra, 0, frame.Bgra.Length);
                bitmap.Invalidate();
                preview.MaxWidth = frame.PixelWidth / frame.DeviceScale;
                preview.MaxHeight = frame.PixelHeight / frame.DeviceScale;
                preview.Source = bitmap;
                preview.Visibility = Visibility.Visible;
                previewStatus.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || !active)
        {
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (active && !request.IsCancellationRequested)
                ShowPreviewStatus("수식 미리보기를 표시할 수 없습니다.");
        }
        finally
        {
            rendering = null;
            if (active && request.IsCancellationRequested && ReadInput(out _) is not null)
                previewTimer.Start();
        }
    }

    private void ShowPreviewStatus(string message)
    {
        preview.Source = null;
        preview.Visibility = Visibility.Collapsed;
        previewStatus.Text = message;
        previewStatus.Visibility = Visibility.Visible;
    }
}
