using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private CancellationTokenSource? historyWindow;

    private async void OnHistoryClicked(object sender, RoutedEventArgs args) => await ShowHistoryAsync();

    private async void OnHistoryAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ShowHistoryAsync();
    }

    private async Task ShowHistoryAsync()
    {
        if (historyWindow is not null || owner is not { } window) return;
        await SettleDirectInputAsync();
        if (owner != window || historyWindow is not null || !DocumentActionsAvailable || page is not { } opened) return;
        using var lifetime = new CancellationTokenSource();
        historyWindow = lifetime;
        CancellationToken token = lifetime.Token;
        var store = new DocumentHistoryStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "History"));
        var grid = new Grid { RowSpacing = 8 };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto,
                     GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            grid.RowDefinitions.Add(new RowDefinition { Height = height });
        var name = new TextBox { Header = "이력 이름", MaxLength = 160, PlaceholderText = "예: 제출 전 검토본" };
        AutomationProperties.SetAutomationId(name, "HistoryLabel");
        var save = MakeButton("현재 버전 기록", "HistorySave");
        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(name);
        save.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(save, 1);
        top.Children.Add(save);
        Add(top, 0);
        var textItem = (DataTemplate)Root.Resources["HistoryTextItemTemplate"];
        var entries = new ListView { SelectionMode = ListViewSelectionMode.Single, ItemTemplate = textItem };
        AutomationProperties.SetName(entries, "저장한 문서 이력");
        AutomationProperties.SetAutomationId(entries, "HistoryEntries");
        Add(entries, 1);
        var compare = MakeButton("현재 문서와 비교", "HistoryCompare");
        var restore = MakeButton("새 탭에서 복원", "HistoryRestore");
        var delete = MakeButton("선택 삭제", "HistoryDelete");
        var clear = MakeButton("전체 비우기…", "HistoryClear");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { compare, restore, delete, clear } };
        Add(actions, 2);
        Add(new TextBlock { Text = "변경 내용", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, 3);
        var changes = new ListView { SelectionMode = ListViewSelectionMode.Single, ItemTemplate = textItem };
        AutomationProperties.SetName(changes, "변경 목록");
        AutomationProperties.SetAutomationId(changes, "HistoryDifferences");
        Add(changes, 4);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Add(status, 5);
        bool busy = false, canClear = false;
        IReadOnlyList<HistoryEntry> saved = [];
        IReadOnlyList<HistoryDifference> differences = [];
        int navigation = 0;
        HistoryEntry? SelectedEntry() => (uint)entries.SelectedIndex < (uint)saved.Count ? saved[entries.SelectedIndex] : null;
        DocumentTarget? comparedTarget = null;

        async Task RefreshAsync(Guid? select = null)
        {
            var catalog = await Task.Run(() => store.ReadCatalogAsync(token), token);
            token.ThrowIfCancellationRequested();
            saved = catalog.Entries;
            canClear = catalog.CanClear;
            entries.ItemsSource = saved.Select(e => e.Description).ToArray();
            entries.SelectedIndex = catalog.Entries.FindIndex(e => e.Id == select);
            clear.IsEnabled = canClear;
            status.Text = saved.Count == 0 ? "기록한 버전이 없습니다." : $"저장한 버전 {saved.Count}개";
        }

        async Task RunAsync(Func<Task> action)
        {
            if (busy || token.IsCancellationRequested) return;
            busy = true;
            entries.IsEnabled = save.IsEnabled = name.IsEnabled = changes.IsEnabled = false;
            compare.IsEnabled = restore.IsEnabled = delete.IsEnabled = clear.IsEnabled = false;
            try { await action(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { status.Text = error.Message; }
            finally
            {
                busy = false;
                entries.IsEnabled = save.IsEnabled = name.IsEnabled = changes.IsEnabled = true;
                compare.IsEnabled = delete.IsEnabled = SelectedEntry() is not null;
                restore.IsEnabled = SelectedEntry()?.CanRestore == true;
                clear.IsEnabled = canClear;
            }
        }

        async Task<(DocumentTarget Target, HistoryParagraph[] Rows)> CaptureAsync()
        {
            await SettleDirectInputAsync();
            if (!DocumentActionsAvailable || page is not { } current || current.Target.DocumentId != opened.Target.DocumentId)
                throw new InvalidOperationException("문서가 바뀌었습니다. 현재 문서에서 이력 관리를 다시 여세요.");
            var rows = await worker.CaptureHistoryAsync(current.Target, token);
            if (page?.Target != current.Target)
                throw new InvalidOperationException("편집 내용이 바뀌었습니다. 이력을 다시 읽어 주세요.");
            return (current.Target, rows);
        }

        async Task NavigateAsync(HistoryDifference change)
        {
            if (change.Anchor is not { } anchor || comparedTarget is not { } expected) return;
            if (page is not { } current || current.Target != expected)
                throw new InvalidOperationException("문서가 바뀌었습니다. 현재 문서와 다시 비교해 주세요.");
            int version = ++navigation;
            var body = new TextPosition(anchor.Section, anchor.Paragraph, 0, []);
            PageCaret? caret = null;
            if (change.CurrentObject is { Kind: "table" } firstCell)
                caret = await ReadCaretAsync(body with { CellPath = [new(firstCell.Slot, 0, 0)] });
            caret ??= await ReadCaretAsync(body);
            if (version != navigation || page?.Target != expected) return;
            uint targetIndex = caret?.Page ?? current.Page;
            var placement = await EnsurePagePlacementAsync(current, targetIndex, token);
            if (placement is not { } sheet) return;
            var targetPage = current with { Page = targetIndex };
            CaretBounds? bounds = null;
            try
            {
                if (change.CurrentObject is { Kind: "image" } image)
                    bounds = (await worker.GetPictureObjectAsync(targetPage, new(anchor.Section, anchor.Paragraph, image.Slot), token))?.Bounds;
                else if (change.CurrentObject is { Kind: "table" } table)
                    bounds = (await worker.GetTableObjectAsync(targetPage,
                        new(anchor.Section, anchor.Paragraph, 0, [new(table.Slot, 0, 0)]), token)).Bounds;
            }
            catch (NativeRequestException) when (page?.Target == expected) { }
            if (version != navigation || page?.Target != expected || token.IsCancellationRequested) return;
            if (bounds is { } actual)
                ShowDocumentPoint(sheet, actual.X, actual.Y, Math.Min(actual.Height, 32), fromOwnedWindow: true);
            else if (caret is not null)
                ShowDocumentPoint(sheet, caret.X, caret.Y, caret.Height, fromOwnedWindow: true);
            QueueRender();

            async Task<PageCaret?> ReadCaretAsync(TextPosition position)
            {
                try { return await worker.CaretAsync(expected, position, token); }
                catch (NativeRequestException ex) when (ex.IsUnsupportedTextPosition || ex.IsUnmappedTextPosition) { return null; }
            }
        }

        async Task NavigateSelectedAsync()
        {
            int index = changes.SelectedIndex;
            if ((uint)index >= (uint)differences.Count || token.IsCancellationRequested) return;
            try { await NavigateAsync(differences[index]); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { if (!token.IsCancellationRequested) status.Text = error.Message; }
        }

        void ResetDifferences()
        {
            navigation++;
            differences = [];
            comparedTarget = null;
            changes.ItemsSource = null;
        }

        entries.SelectionChanged += (_, _) =>
        {
            compare.IsEnabled = delete.IsEnabled = SelectedEntry() is not null;
            restore.IsEnabled = SelectedEntry()?.CanRestore == true;
            ResetDifferences();
        };
        compare.IsEnabled = restore.IsEnabled = delete.IsEnabled = false;
        save.Click += async (_, _) => await RunAsync(async () =>
        {
            status.Text = "현재 버전을 기록하는 중…";
            var snapshot = await CaptureAsync();
            string label = name.Text, source = fileName ?? UntitledDocumentName;
            DocumentSnapshot document = await worker.CaptureSnapshotAsync(snapshot.Target, token);
            if (page?.Target != snapshot.Target)
                throw new InvalidOperationException("문서가 바뀌었습니다. 현재 버전을 다시 기록하세요.");
            var entry = await Task.Run(() => store.SaveAsync(label, source, snapshot.Rows, token, document), token);
            name.Text = "";
            await RefreshAsync(entry.Id);
        });
        restore.Click += async (_, _) => await RunAsync(async () =>
        {
            if (SelectedEntry() is not { CanRestore: true } selected) return;
            status.Text = "기록한 문서를 새 탭에서 여는 중…";
            DocumentSnapshot document = await Task.Run(() => store.LoadSnapshotAsync(selected.Id, token), token);
            string title = Path.GetFileNameWithoutExtension(selected.Source) + " (" + selected.Label + ")" +
                (document.Format == DocumentFormat.Hwp ? ".hwp" : ".hwpx");
            if (!await window.OpenSnapshotInNewTabAsync(document, title))
                throw new InvalidOperationException("이력 사본을 새 탭에서 열 수 없습니다.");
            lifetime.Cancel();
        });
        compare.Click += async (_, _) => await RunAsync(async () =>
        {
            if (SelectedEntry() is not { } selected) return;
            status.Text = "현재 문서와 비교하는 중…";
            var previous = await Task.Run(() => store.LoadAsync(selected.Id, token), token);
            var current = await CaptureAsync();
            var diff = await Task.Run(() => DocumentHistoryComparison.Compare(previous, current.Rows), token);
            token.ThrowIfCancellationRequested();
            navigation++;
            differences = diff;
            comparedTarget = current.Target;
            changes.ItemsSource = diff.Select(d => d.Description).ToArray();
            status.Text = diff.Count == 0 ? "변경 내용이 없습니다." : $"변경 {diff.Count}건 · 항목을 누르면 문서에서 위치를 표시합니다.";
            if (diff.Count > 0) changes.SelectedIndex = 0;
        });
        changes.SelectionChanged += async (_, _) => await NavigateSelectedAsync();
        changes.KeyDown += async (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            await NavigateSelectedAsync();
        };
        delete.Click += async (_, _) => await RunAsync(async () =>
        {
            if (SelectedEntry() is not { } selected) return;
            await Task.Run(() => store.DeleteAsync(selected.Id, token), token);
            await RefreshAsync();
        });
        clear.Click += async (_, _) => await RunAsync(async () =>
        {
            var confirm = new ContentDialog
            {
                XamlRoot = grid.XamlRoot, Title = "문서 이력을 모두 지울까요?", Content = "기록해 둔 모든 문서의 버전을 지웁니다.",
                PrimaryButtonText = "모두 지우기", CloseButtonText = "취소", DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            await Task.Run(() => store.DeleteAsync(null, token), token);
            await RefreshAsync();
        });

        try
        {
            await RunAsync(() => RefreshAsync());
            if (!closing && !token.IsCancellationRequested)
                await PropertyWindow.ShowAsync(window, "문서 이력 관리", grid, null, height: 650, cancellation: token);
        }
        finally
        {
            lifetime.Cancel();
            if (ReferenceEquals(historyWindow, lifetime)) historyWindow = null;
        }

        void Add(FrameworkElement element, int row) { Grid.SetRow(element, row); grid.Children.Add(element); }
        static Button MakeButton(string text, string id)
        {
            var button = new Button { Content = text };
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }
    }
}
