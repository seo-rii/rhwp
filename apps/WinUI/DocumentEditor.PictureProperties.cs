using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Globalization.NumberFormatting;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const double PictureUnitsPerMillimeter = 7200.0 / 25.4;
    private const string PictureSelectedStatus = "그림 선택됨";
    private sealed record PictureContext(PageInfo Page, NativePictureObject Picture);
    private PictureContext? selectedPicture;

    private async Task<PictureContext?> FindPictureContextAsync(PageInfo sheet, Point location)
    {
        if (pictureLimits is not { MaxDimension: > 0 })
            return null;
        NativePictureObject? picture = await worker.GetPictureAtAsync(sheet, location.X, location.Y,
            CancellationToken.None);
        if (picture is null)
            return null;
        var context = new PictureContext(sheet, picture);
        return IsCurrentPicture(context) ? context : null;
    }

    private bool IsCurrentPicture(PictureContext context) => !closing && page is { } active &&
        context.Page.Target == active.Target && context.Page.FontGeneration == active.FontGeneration;

    private void SelectPictureObject(PictureContext context, bool preservePointer = false)
    {
        if (!IsCurrentPicture(context) || HasActiveComposition)
            return;

        if (!ReferenceEquals(selectedPicture, context))
            CancelObjectPropertiesOnSelectionChange();
        ClearTableObjectSelection();
        DismissDirectEditor(preservePointer);
        selectedPicture = context;
        DrawPictureObjectSelection();
        StatusText.Text = PictureSelectedStatus;
        RefreshDocumentStatusBar(page);
        RestorePageEditFocus();
    }

    private void DrawPictureObjectSelection()
    {
        if (selectedPicture is not { } current)
            return;
        if (!IsCurrentPicture(current) || continuousPages is not { } layout ||
            !layout.TryGet(current.Page.Page, out PagePlacement sheet))
        {
            ClearPictureObjectSelection();
            return;
        }

        CaretBounds bounds = current.Picture.Bounds;
        double left = (sheet.Left + bounds.X) * zoom;
        double top = (sheet.Top + bounds.Y) * zoom;
        if (pictureResizeDrag is { } drag)
        {
            if (ReferenceEquals(drag.Picture, current) && drag.Zoom == zoom &&
                drag.Origin.X == left && drag.Origin.Y == top)
                return;
            CancelPictureResize();
        }

        PictureObjectOverlay.Children.Clear();
        PictureObjectOverlay.IsHitTestVisible = false;
        PictureObjectOverlay.Width = PageCanvas.Width;
        PictureObjectOverlay.Height = PageCanvas.Height;
        var outline = new Rectangle
        {
            Stroke = (Brush)DirectEditOverlay.Resources["DirectSelectionBrush"], StrokeThickness = 2,
            Width = bounds.Width * zoom, Height = bounds.Height * zoom, IsHitTestVisible = false,
        };
        Canvas.SetLeft(outline, left);
        Canvas.SetTop(outline, top);
        PictureObjectOverlay.Children.Add(outline);
        if (current.Picture.Properties is { Width: > 0, Height: > 0, Locked: false })
            AddPictureResizeGrips(current, outline);
    }

    private void ClearPictureObjectSelection()
    {
        if (selectedPicture is null)
            return;
        CancelObjectPropertiesOnSelectionChange();
        selectedPicture = null;
        CancelPictureResize();
        PictureObjectOverlay.IsHitTestVisible = false;
        PictureObjectOverlay.Children.Clear();
        if (StatusText.Text == PictureSelectedStatus)
            StatusText.Text = "";
        RefreshDocumentStatusBar(page);
    }

    private async Task ShowPicturePropertiesAsync(PictureContext context)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !ReferenceEquals(selectedPicture, context) || !IsCurrentPicture(context) ||
            pictureLimits is not { MaxDimension: > 0 } limits)
            return;

        await EditPicturePropertiesAsync(context, (uint)limits.MaxDimension);
    }

    private sealed record PictureChange(uint Width, uint Height, NativeObjectPlacement? Placement, string? CaptionText,
        IReadOnlyDictionary<int, string>? CaptionParagraphEdits = null, string? Description = null);

    private async Task ApplyPictureSizeAsync(PictureContext context, PageInfo current, PictureChange size)
    {
        CancellationToken token = CancellationToken.None;
        if (!await EnsurePictureEditSessionAsync(context, current, token))
            return;

        EditResult edit = size.Placement is not null || size.CaptionText is not null ||
            size.CaptionParagraphEdits is not null || size.Description is not null
            ? await worker.UpdatePictureObjectAsync(current.Target, context.Picture.Address,
                size.Width == context.Picture.Properties.Width ? null : size.Width,
                size.Height == context.Picture.Properties.Height ? null : size.Height, size.Placement, size.CaptionText,
                token, size.CaptionParagraphEdits, size.Description)
            : await worker.ResizePictureObjectAsync(current.Target, context.Picture.Address,
                size.Width, size.Height, token);
        await RefreshPictureAfterEditAsync(context, current, edit, token);
    }

    private async Task RefreshPictureAfterEditAsync(PictureContext context, PageInfo current, EditResult edit,
        CancellationToken token)
    {
        await RefreshEditedPageAsync(current, edit);
        if (edit.Outcome.DocumentChanged && page is { PageCount: > 0 } updated && updated.Target == edit.Target)
        {
            var sheet = updated with { Page = Math.Min(context.Page.Page, updated.PageCount - 1) };
            if (await worker.GetPictureObjectAsync(sheet, context.Picture.Address, token) is { } resized)
                SelectPictureObject(new PictureContext(sheet, resized));
        }
        StatusText.Text = edit.Outcome.DocumentChanged ? "그림 속성을 변경했습니다." : "그림 속성이 변경되지 않았습니다.";
    }

    private async Task<bool> EnsurePictureEditSessionAsync(PictureContext context, PageInfo current, CancellationToken token)
    {
        if (editorInfo is not { Editing: true } info || info.Target != current.Target)
        {
            NativePageSetup setup = await worker.GetPageSetupAsync(context.Page, token);
            if (setup.StartPosition is not { } start)
            {
                StatusText.Text = "그림 속성을 적용할 수 있는 본문 위치를 찾지 못했습니다.";
                return false;
            }
            editorInfo = await worker.BeginEditAsync(current.Target, new TextSelection(start, start), token);
        }

        return true;
    }

    private async Task EditPicturePropertiesAsync(PictureContext context, uint limit)
    {
        NativePictureObject picture = context.Picture;
        NativePictureProperties properties = picture.Properties;
        double maximum = limit / PictureUnitsPerMillimeter;
        PictureChange? result = null;
        int height = properties.Placement is not null || properties.CaptionParagraphs is not null
            ? 640 : properties.Caption is not null ? 360 : 290;
        bool Current() => ReferenceEquals(selectedPicture, context) && IsCurrentPicture(context);
        var form = CreateForm();
        await ShowLiveObjectPropertiesAsync("그림 속성", form.Fields, height, form.Apply is not null, Current, async () =>
        {
            if (page is not { } active || form.Apply?.Invoke() != true || result is not { } edit) return;
            var previous = context.Picture.Properties;
            if (edit.Width == previous.Width && edit.Height == previous.Height && edit.Placement is null &&
                edit.CaptionText is null && edit.CaptionParagraphEdits is null && edit.Description is null) return;
            await ApplyPictureSizeAsync(context, active, edit);
            if (selectedPicture is { } next && next.Page.Target == page?.Target && next.Picture.Address.Matches(context.Picture.Address))
                context = next;
        });

        ObjectPropertiesForm CreateForm()
        {
            var formatter = new DecimalFormatter { FractionDigits = 2 };
            NumberBox width = Field("너비 (mm)", "PictureWidth", properties.Width);
            NumberBox height = Field("높이 (mm)", "PictureHeight", properties.Height);
            var dimensions = new Grid { ColumnSpacing = 12 };
            dimensions.ColumnDefinitions.Add(new ColumnDefinition());
            dimensions.ColumnDefinitions.Add(new ColumnDefinition());
            dimensions.Children.Add(width);
            dimensions.Children.Add(height);
            Grid.SetColumn(height, 1);

            var keepAspect = new CheckBox
            {
                Content = "가로세로 비율 유지", IsChecked = true, IsEnabled = picture.CanResize,
            };
            AutomationProperties.SetAutomationId(keepAspect, "PictureKeepAspect");
            bool adjusting = false;
            if (properties.Width > 0 && properties.Height > 0)
            {
                double aspect = (double)properties.Width / properties.Height;
                width.ValueChanged += (_, _) => MatchDimension(height, width.Value / aspect);
                height.ValueChanged += (_, _) => MatchDimension(width, height.Value * aspect);
            }

            var description = new TextBox
            {
                Header = "설명", Text = properties.Description ?? "", PlaceholderText = "화면 낭독기가 읽을 그림의 내용",
                MaxLength = 4000, TextWrapping = TextWrapping.Wrap, MaxHeight = 96, IsEnabled = picture.CanDescribe,
            };
            AutomationProperties.SetAutomationId(description, "PictureDescription");
            var validation = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
            var fields = new StackPanel { Spacing = 12, Children = { dimensions, keepAspect, description, validation } };
            ObjectPlacementEditor? placement = properties.Placement is { } initial
                ? new ObjectPlacementEditor(initial, !properties.Locked) : null;
            if (placement is not null)
                fields.Children.Add(placement.Content);
            TextBox? captionBox = null;
            var captionInputs = new List<(int Index, TextBox Input)>();
            if (properties.Caption is { } caption)
            {
                captionBox = new TextBox
                {
                    Header = "캡션 텍스트",
                    PlaceholderText = caption.Exists ? "" : "텍스트를 입력하면 캡션을 추가합니다.",
                    Text = caption.Text,
                    IsReadOnly = properties.Locked,
                    MaxLength = 4096,
                };
                AutomationProperties.SetAutomationId(captionBox, "PictureCaptionText");
                fields.Children.Add(captionBox);
            }
            else if (properties.CaptionParagraphs is { } paragraphs)
            {
                for (int index = 0; index < paragraphs.Length; index++)
                {
                    NativePictureCaptionParagraph paragraph = paragraphs[index];
                    bool editable = paragraph.Editable && !properties.Locked;
                    var input = new TextBox
                    {
                        Header = editable ? $"캡션 문단 {index + 1}" : $"캡션 문단 {index + 1} (읽기 전용)",
                        Text = paragraph.Text,
                        IsReadOnly = !editable,
                        TextWrapping = TextWrapping.Wrap,
                        MaxLength = 4096,
                    };
                    AutomationProperties.SetAutomationId(input, $"PictureCaptionParagraph{index}");
                    fields.Children.Add(input);
                    if (editable)
                        captionInputs.Add((index, input));
                }
            }
            if (properties.Transform is not null)
            {
                var transforms = new Button { Content = PictureTransformTitle };
                AutomationProperties.SetAutomationId(transforms, "PictureTransforms");
                transforms.Click += async (_, _) => await ShowPictureTransformsAsync(context);
                fields.Children.Add(transforms);
            }
            AutomationProperties.SetAutomationId(fields, "PictureProperties");
            if (!picture.CanResize)
            {
                validation.Text = "이 그림의 크기는 읽을 수 있습니다.";
                validation.Visibility = Visibility.Visible;
            }

            bool canApply = picture.CanResize || picture.CanDescribe || (!properties.Locked &&
                (placement is not null || captionBox is not null || captionInputs.Count > 0));
            return new ObjectPropertiesForm(fields, canApply ? Apply : null);

            bool Apply()
            {
                result = null;
                double w = picture.CanResize ? ReadUnits(width, properties.Width) : context.Picture.Properties.Width;
                double h = picture.CanResize ? ReadUnits(height, properties.Height) : context.Picture.Properties.Height;
                NativeObjectPlacement? position = properties.Locked ? null : placement?.Read();
                if (placement is not null && !properties.Locked && position is null)
                {
                    validation.Text = "가로와 세로 위치를 올바르게 입력하세요.";
                    validation.Visibility = Visibility.Visible;
                    return false;
                }
                if (!picture.CanResize || (w >= 1 && w <= limit && h >= 1 && h <= limit))
                {
                    NativeObjectPlacement? changed = position == context.Picture.Properties.Placement ? null : position;
                    string? captionText = !properties.Locked && captionBox is { Text: var text } &&
                        text != context.Picture.Properties.Caption?.Text ? text : null;
                    var captionParagraphEdits = new Dictionary<int, string>();
                    if (context.Picture.Properties.CaptionParagraphs is { } currentParagraphs)
                    {
                        foreach (var (index, input) in captionInputs)
                            if (index < currentParagraphs.Length && currentParagraphs[index].Editable &&
                                input.Text != currentParagraphs[index].Text)
                                captionParagraphEdits.Add(index, input.Text);
                    }
                    if ((captionText is not null && !ValidCaptionText(captionText)) ||
                        captionParagraphEdits.Values.Any(value => !ValidCaptionText(value)))
                    {
                        validation.Text = "캡션에는 한 줄의 텍스트를 입력하세요.";
                        validation.Visibility = Visibility.Visible;
                        return false;
                    }
                    string? newDescription = context.Picture.CanDescribe &&
                        description.Text != (context.Picture.Properties.Description ?? "") ? description.Text : null;
                    if (picture.CanResize || changed is not null || captionText is not null ||
                        captionParagraphEdits.Count > 0 || newDescription is not null)
                        result = new ((uint)w, (uint)h, changed, captionText,
                            captionParagraphEdits.Count == 0 ? null : captionParagraphEdits, newDescription);
                    return true;
                }
                validation.Text = "너비와 높이를 0보다 큰 값으로 입력하세요.";
                validation.Visibility = Visibility.Visible;
                return false;
            }

            NumberBox Field(string label, string id, uint value)
            {
                var box = new NumberBox
                {
                    Header = label, Value = ToMillimeters(value), MinWidth = 0, NumberFormatter = formatter,
                    Minimum = 0, Maximum = Math.Max(maximum, ToMillimeters(value)), SmallChange = 1,
                    IsEnabled = picture.CanResize, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                };
                AutomationProperties.SetAutomationId(box, id);
                return box;
            }

            void MatchDimension(NumberBox other, double value)
            {
                if (adjusting || keepAspect.IsChecked != true || !double.IsFinite(value))
                    return;
                adjusting = true;
                other.Value = Math.Min(maximum, Math.Round(value, 2));
                adjusting = false;
            }
        }
    }

    private static bool ValidCaptionText(string text) =>
        !text.Any(char.IsControl) && System.Text.Encoding.UTF8.GetByteCount(text) <= 4096;

    private static double ToMillimeters(uint value) => Math.Round(value / PictureUnitsPerMillimeter, 2);
    private static double ReadUnits(NumberBox box, uint previous) => box.Value == ToMillimeters(previous)
        ? previous : Math.Round(box.Value * PictureUnitsPerMillimeter, MidpointRounding.AwayFromZero);
}
