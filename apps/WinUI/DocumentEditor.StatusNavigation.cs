using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private static void SetStatusNumber(Button button, string text)
    {
        if (!Equals(button.Content, text))
            button.Content = text;
        var visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (button.Visibility != visibility)
            button.Visibility = visibility;
    }

    private async void OnStatusNumberClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string kind } button)
            return;
        await SettleDirectInputAsync();
        bool isZoom = kind == "Zoom";
        bool CanEnterNumber() => isZoom ? ViewAccess.CanZoom : ViewAccess.CanJumpByNumber;
        if (!CanEnterNumber() || PinchOwnsViewport || page is not { } current ||
            continuousPages is not { } layout || !layout.Matches(current))
            return;

        PageInfo measured = layout.Measured(current, current.Page) ?? current;
        bool section = kind == "Section";
        if (section && (measured.Section is null || measured.SectionCount is null))
            return;
        string unit = isZoom ? "배율(%)" : section ? "구역 번호" : "쪽 번호";
        string limits = isZoom ? $"{MinZoom * 100:0}–{MaxZoom * 100:0}"
            : $"1–{(section ? measured.SectionCount : measured.PageCount)}";
        string value = isZoom ? (ViewZoom * 100).ToString("0.##", CultureInfo.CurrentCulture)
            : ((section ? measured.Section!.Value : measured.Page) + 1).ToString(CultureInfo.CurrentCulture);
        var input = new TextBox
        {
            Header = $"{unit} ({limits})", Text = value, MinWidth = 152, MaxLength = 16,
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } },
        };
        var submit = new Button { Content = isZoom ? "적용" : "이동", HorizontalAlignment = HorizontalAlignment.Right };
        var feedback = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(input, $"Status{kind}Input");
        AutomationProperties.SetAutomationId(submit, $"Status{kind}Submit");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new StackPanel { Spacing = 8, MaxWidth = 260, Children = { input, feedback, submit } },
        };
        var lifetime = new CancellationTokenSource();
        CancellationToken token = lifetime.Token;
        bool composing = false, busy = false, restoreFocus = false;
        input.TextCompositionStarted += (_, _) => composing = true;
        input.TextCompositionEnded += (_, _) => composing = false;
        input.PreviewKeyDown += async (_, e) =>
        {
            if (composing || e.Key is not (VirtualKey.Enter or VirtualKey.Escape))
                return;
            e.Handled = true;
            if (e.Key == VirtualKey.Enter)
                await SubmitAsync();
            else
            {
                restoreFocus = true;
                flyout.Hide();
            }
        };
        submit.Click += async (_, _) => await SubmitAsync();
        flyout.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        flyout.Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            if (restoreFocus && IsCurrent())
                DispatcherQueue.TryEnqueue(() => { if (IsCurrent()) RestorePageEditFocus(); });
        };
        flyout.ShowAt(button);

        // The prefix can grow or settle while the user types a zoom percentage.
        bool IsCurrent() => !closing && suspendedView is null && editorWindowActive &&
            page is { } active && active.Target == current.Target && ReferenceEquals(layout, continuousPages) &&
            layout.Matches(isZoom ? active : current);

        async Task SubmitAsync()
        {
            if (composing || busy || token.IsCancellationRequested)
                return;
            if (!IsCurrent() || !CanEnterNumber() || PinchOwnsViewport)
            {
                flyout.Hide();
                return;
            }
            busy = true;
            try
            {
                if (isZoom)
                {
                    if (!double.TryParse(input.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture,
                            out double percent) || !double.IsFinite(percent) || percent < MinZoom * 100 || percent > MaxZoom * 100)
                    {
                        Invalid();
                        return;
                    }
                    ZoomTo(percent / 100);
                }
                else
                {
                    uint total = section ? measured.SectionCount!.Value : current.PageCount;
                    if (!uint.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out uint number) ||
                        number == 0 || number > total)
                    {
                        Invalid();
                        return;
                    }
                    var readings = new List<PageInfo>();
                    uint? destination = section
                        ? await StatusNavigation.FindSectionStartAsync(current.PageCount, number - 1, ReadSectionAsync) : number - 1;
                    if (token.IsCancellationRequested || !IsCurrent() || PinchOwnsViewport)
                        return;
                    if (destination is null)
                    {
                        feedback.Text = "이 구역의 첫 쪽을 찾을 수 없습니다.";
                        feedback.Visibility = Visibility.Visible;
                        return;
                    }
                    if (readings.Count > 0)
                        ApplyPageMeasurements(layout, readings);
                    await GoToPageAsync(current, destination.Value, preserveSelection: true);

                    async Task<uint?> ReadSectionAsync(uint index)
                    {
                        token.ThrowIfCancellationRequested();
                        if (layout.Measured(current, index) is { Section: uint known })
                            return known;
                        PageInfo found = await worker.GetPageAsync(current, index, token);
                        readings.Add(found);
                        return found.Section;
                    }
                }
                restoreFocus = true;
                flyout.Hide();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested)
                {
                    feedback.Text = error.Message;
                    feedback.Visibility = Visibility.Visible;
                }
            }
            finally { busy = false; }

            void Invalid()
            {
                feedback.Text = $"{limits} 사이의 {(isZoom ? "숫자" : "정수")}를 입력하세요.";
                feedback.Visibility = Visibility.Visible;
                input.Focus(FocusState.Programmatic);
                input.SelectAll();
            }
        }
    }
}
