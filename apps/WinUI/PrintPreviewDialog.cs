using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static Rhwp.WinUI.WindowsPrintJob;

namespace Rhwp.WinUI;

internal sealed class PrintPreviewDialog : IDisposable
{
    private const int AllPages = 0;
    private const int CurrentPage = 1;
    private const int CustomPages = 2;

    private readonly ContentDialog dialog;
    private readonly nint owner;
    private readonly NativeWorkerDispatcher worker;
    private readonly PageInfo current;
    private readonly CancellationToken closingToken;
    private readonly ComboBox printers = new() { Header = "프린터", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button preferences = new() { Content = "프린터 속성", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ComboBox scope = new() { Header = "인쇄 범위", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox custom = new()
    {
        Header = "쪽 번호", PlaceholderText = "예 1, 3-5", MaxLength = PageRange.MaxRanges * 24, Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock printerStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock pageLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock paperLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button previous = new() { Content = "이전 쪽" };
    private readonly Button next = new() { Content = "다음 쪽" };
    private readonly Grid previewArea = new()
    {
        Height = 280,
        Background = new SolidColorBrush(Colors.Gray) { Opacity = 0.15 },
    };
    private readonly Canvas paper = new()
    {
        Background = new SolidColorBrush(Colors.White),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };
    private readonly Image image = new() { Stretch = Stretch.Fill };
    private readonly TextBlock previewStatus = new()
    {
        TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12),
    };
    private CancellationTokenSource? renderRequest;
    private PageRange[] ranges = [];
    private uint number;
    private uint renderedNumber;
    private PaperSize? renderedPrinterPaper;
    private RenderedPage? renderedPage;
    private bool isOpen;
    private bool loadingPrinter;

    public PrintPreviewDialog(XamlRoot root, nint owner, NativeWorkerDispatcher worker, PageInfo current,
        CancellationToken closingToken)
    {
        this.owner = owner;
        this.worker = worker;
        this.current = current;
        this.closingToken = closingToken;
        number = current.Page + 1;

        dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "인쇄 미리보기",
            PrimaryButtonText = "인쇄",
            CloseButtonText = "닫기",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };

        AutomationProperties.SetAutomationId(dialog, "PrintPreviewDialog");
        AutomationProperties.SetAutomationId(printers, "PrintPreviewPrinter");
        AutomationProperties.SetAutomationId(preferences, "PrintPreviewPrinterPreferences");
        AutomationProperties.SetAutomationId(scope, "PrintPreviewRange");
        AutomationProperties.SetAutomationId(custom, "PrintPreviewCustomRange");
        AutomationProperties.SetAutomationId(pageLabel, "PrintPreviewPageNumber");
        AutomationProperties.SetAutomationId(paperLabel, "PrintPreviewPaper");
        AutomationProperties.SetAutomationId(previous, "PrintPreviewPreviousPage");
        AutomationProperties.SetAutomationId(next, "PrintPreviewNextPage");
        AutomationProperties.SetAutomationId(image, "PrintPreviewImage");
        AutomationProperties.SetAutomationId(previewStatus, "PrintPreviewStatus");
        AutomationProperties.SetName(image, "인쇄할 쪽");

        scope.ItemsSource = new[] { "모든 쪽", $"현재 쪽 ({number}쪽)", "직접 지정" };
        scope.SelectedIndex = AllPages;
        custom.Text = number.ToString(CultureInfo.InvariantCulture);
        paper.Children.Add(image);
        previewArea.Children.Add(paper);
        previewArea.Children.Add(previewStatus);

        var printerRow = new Grid { ColumnSpacing = 8 };
        printerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        printerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(preferences, 1);
        printerRow.Children.Add(printers);
        printerRow.Children.Add(preferences);

        var rangeRow = new Grid { ColumnSpacing = 8 };
        rangeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rangeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        custom.MinWidth = 140;
        Grid.SetColumn(custom, 1);
        rangeRow.Children.Add(scope);
        rangeRow.Children.Add(custom);

        var pageRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pageRow.Children.Add(previous);
        pageRow.Children.Add(pageLabel);
        pageRow.Children.Add(next);
        var controls = new StackPanel { Spacing = 8, MinWidth = 320 };
        controls.Children.Add(printerRow);
        controls.Children.Add(printerStatus);
        controls.Children.Add(rangeRow);
        controls.Children.Add(paperLabel);
        controls.Children.Add(pageRow);
        controls.Children.Add(previewArea);
        var scroll = new ScrollViewer
        {
            Content = controls,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetAutomationId(scroll, "PrintPreviewScroll");
        dialog.Content = scroll;

        printers.IsEnabled = false;
        preferences.IsEnabled = false;
        previous.IsEnabled = false;
        next.IsEnabled = false;
        previewStatus.Text = "프린터를 확인하는 중…";
        printerStatus.Visibility = Visibility.Collapsed;

        dialog.Opened += async (_, _) => await InitializeAsync();
        dialog.Closing += (_, _) => StopPreview();
        scope.SelectionChanged += async (_, _) => await UpdatePreviewAsync();
        custom.TextChanged += async (_, _) => await UpdatePreviewAsync();
        preferences.Click += async (_, _) => await ChangePreferencesAsync();
        previous.Click += async (_, _) => await MoveAsync(PreviousPage());
        next.Click += async (_, _) => await MoveAsync(NextPage());
        previewArea.SizeChanged += (_, _) => ArrangePaper();
    }

    public async Task<ContentDialogResult> ShowAsync() => await dialog.ShowAsync();

    public void Hide() => dialog.Hide();

    public WindowsPrintJob? Job { get; private set; }
    public PageRange[] Ranges => ranges;

    private async Task InitializeAsync()
    {
        isOpen = true;
        loadingPrinter = true;
        try
        {
            string[] names = await Task.Run(ListPrinters, closingToken);
            if (!isOpen)
                return;

            printers.ItemsSource = names;
            if (names.Length > 0)
                printers.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (closingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            if (isOpen)
                SetPrinterStatus("프린터 목록을 가져올 수 없습니다. " + error.Message);
        }

        if (!isOpen)
            return;
        printers.SelectionChanged += async (_, _) =>
        {
            if (!loadingPrinter)
                await ChangePrinterAsync(null);
        };
        if (printers.SelectedItem is string)
        {
            await ChangePrinterAsync(null);
            return;
        }

        if (printerStatus.Text.Length == 0)
            SetPrinterStatus("설치된 프린터가 없습니다.");
        loadingPrinter = false;
        await UpdatePreviewAsync();
    }

    private async Task ChangePreferencesAsync()
    {
        if (!isOpen || loadingPrinter || Job is not { } job)
            return;
        try
        {
            if (job.ChoosePreferences(owner) is byte[] settings && isOpen)
                await ChangePrinterAsync(settings);
        }
        catch (Exception error)
        {
            if (isOpen)
                SetPrinterStatus("프린터 속성을 열 수 없습니다. " + error.Message);
        }
    }

    private async Task ChangePrinterAsync(byte[]? settings)
    {
        if (!isOpen || printers.SelectedItem is not string name)
            return;

        loadingPrinter = true;
        renderRequest?.Cancel();
        printers.IsEnabled = false;
        preferences.IsEnabled = false;
        dialog.IsPrimaryButtonEnabled = false;
        paper.Visibility = Visibility.Collapsed;
        paperLabel.Text = "";
        previewStatus.Text = "프린터를 확인하는 중…";
        try
        {
            WindowsPrintJob candidate = await Task.Run(() => Open(name, settings), closingToken);
            if (!isOpen)
            {
                candidate.Dispose();
                return;
            }

            Job?.Dispose();
            Job = candidate;
            SetPrinterStatus("");
        }
        catch (OperationCanceledException) when (closingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            if (!isOpen)
                return;
            if (Job?.Name != name)
            {
                Job?.Dispose();
                Job = null;
            }
            SetPrinterStatus("선택한 프린터의 설정을 적용할 수 없습니다. " + error.Message);
        }
        finally
        {
            loadingPrinter = false;
            if (isOpen)
            {
                printers.IsEnabled = true;
                preferences.IsEnabled = Job is not null;
            }
        }

        await UpdatePreviewAsync();
    }

    private void SetPrinterStatus(string text)
    {
        printerStatus.Text = text;
        printerStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task UpdatePreviewAsync()
    {
        if (!isOpen)
            return;

        custom.Visibility = scope.SelectedIndex == CustomPages ? Visibility.Visible : Visibility.Collapsed;
        if (loadingPrinter)
            return;

        ranges = scope.SelectedIndex switch
        {
            CurrentPage => [new(current.Page + 1, current.Page + 1)],
            CustomPages => PageRange.Parse(custom.Text, current.PageCount),
            _ => [new(1, current.PageCount)],
        };

        dialog.IsPrimaryButtonEnabled = false;
        if (ranges.Length == 0)
        {
            renderRequest?.Cancel();
            paper.Visibility = Visibility.Collapsed;
            previewStatus.Text = $"1–{current.PageCount} 사이의 쪽 번호나 범위를 입력하세요.";
            pageLabel.Text = "";
            previous.IsEnabled = false;
            next.IsEnabled = false;
            return;
        }

        if (!ranges.Any(range => range.Contains(number)))
            number = ranges[0].From;
        pageLabel.Text = $"{number} / {current.PageCount}쪽";
        previous.IsEnabled = PreviousPage() is not null;
        next.IsEnabled = NextPage() is not null;

        PaperSize? selectedPaper = Job?.Paper;
        if (renderedPage is not null && renderedNumber == number && renderedPrinterPaper == selectedPaper)
        {
            renderRequest?.Cancel();
            ShowPaper(renderedPage.Paper);
            return;
        }

        renderRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(closingToken);
        renderRequest = request;
        uint requestedNumber = number;
        try
        {
            paper.Visibility = Visibility.Collapsed;
            previewStatus.Text = "미리보기를 만드는 중…";
            RenderedPage preview = await RenderPageAsync(worker, current, requestedNumber, selectedPaper, request.Token);
            if (!isOpen || request.IsCancellationRequested)
                return;

            var bitmap = new WriteableBitmap(preview.Frame.PixelWidth, preview.Frame.PixelHeight);
            using (Stream pixels = bitmap.PixelBuffer.AsStream())
                pixels.Write(preview.Frame.Bgra, 0, preview.Frame.Bgra.Length);
            bitmap.Invalidate();
            image.Source = bitmap;
            renderedPage = preview;
            renderedNumber = requestedNumber;
            renderedPrinterPaper = selectedPaper;
            ShowPaper(preview.Paper);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (isOpen && !request.IsCancellationRequested)
                previewStatus.Text = "미리보기를 만들 수 없습니다. " + error.Message;
        }
        finally
        {
            if (ReferenceEquals(renderRequest, request))
                renderRequest = null;
        }
    }

    private void ShowPaper(PaperSize size)
    {
        paperLabel.Text = $"용지 {size.WidthInches * 25.4:0.#} × {size.HeightInches * 25.4:0.#} mm";
        paper.Visibility = Visibility.Visible;
        previewStatus.Text = "";
        ArrangePaper();
        dialog.IsPrimaryButtonEnabled = Job is not null;
    }

    private void ArrangePaper()
    {
        if (renderedPage is not { } preview)
            return;

        PaperSize size = preview.Paper;
        double scale = Math.Min((previewArea.ActualWidth - 12) / size.WidthInches,
            (previewArea.ActualHeight - 12) / size.HeightInches);
        if (scale <= 0)
            return;

        paper.Width = size.WidthInches * scale;
        paper.Height = size.HeightInches * scale;
        image.Width = (double)preview.Width / size.DpiX * scale;
        image.Height = (double)preview.Height / size.DpiY * scale;
        Canvas.SetLeft(image, ((double)preview.X + size.OffsetX) / size.DpiX * scale);
        Canvas.SetTop(image, ((double)preview.Y + size.OffsetY) / size.DpiY * scale);
    }

    private uint? PreviousPage()
    {
        for (int index = ranges.Length - 1; index >= 0; index--)
        {
            if (ranges[index].From < number)
                return Math.Min(number - 1, ranges[index].To);
        }

        return null;
    }

    private uint? NextPage()
    {
        foreach (PageRange range in ranges)
        {
            if (range.To > number)
                return Math.Max(number + 1, range.From);
        }

        return null;
    }

    private Task MoveAsync(uint? destination)
    {
        if (destination is not uint selected)
            return Task.CompletedTask;

        number = selected;
        return UpdatePreviewAsync();
    }

    private void StopPreview()
    {
        isOpen = false;
        renderRequest?.Cancel();
        renderedPage = null;
        image.Source = null;
    }

    public void Dispose()
    {
        StopPreview();
        Job?.Dispose();
    }
}
