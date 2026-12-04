using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Globalization.NumberFormatting;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string PictureTransformTitle = "그림 회전·대칭·자르기";

    private async Task ShowPictureTransformsAsync(PictureContext context)
    {
        NativePictureProperties properties = context.Picture.Properties;
        if (!IsCurrentPicture(context) || properties.Transform is not { } initial)
            return;

        var angle = Number("회전 각도 (°)", "PictureRotation", initial.RotationAngle,
            Math.Min(-360, (int)initial.RotationAngle), Math.Max(360, (int)initial.RotationAngle));
        angle.IsEnabled = context.Picture.CanResize;
        var flipX = Flip("좌우 대칭", "PictureFlipHorizontal", initial.HorzFlip);
        var flipY = Flip("상하 대칭", "PictureFlipVertical", initial.VertFlip);
        var left = Crop("왼쪽 자르기 (mm)", "PictureCropLeft", initial.CropLeft, properties.CropExtentWidth);
        var right = Crop("오른쪽 자르기 (mm)", "PictureCropRight", initial.CropRight, properties.CropExtentWidth);
        var top = Crop("위쪽 자르기 (mm)", "PictureCropTop", initial.CropTop, properties.CropExtentHeight);
        var bottom = Crop("아래쪽 자르기 (mm)", "PictureCropBottom", initial.CropBottom, properties.CropExtentHeight);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var fields = new StackPanel { Spacing = 8, Children = { angle, flipX, flipY, left, right, top, bottom, message } };
        bool Current() => ReferenceEquals(selectedPicture, context) && IsCurrentPicture(context);
        await ShowLiveObjectPropertiesAsync(PictureTransformTitle, fields, 570, !properties.Locked, Current, async () =>
        {
            if (page is not { } current || context.Picture.Properties.Transform is not { } previous) return;
            double rotation = angle.Value;
            if (!double.IsFinite(rotation) || rotation != Math.Truncate(rotation) ||
                rotation != previous.RotationAngle && (rotation < -360 || rotation > 360))
            {
                Error("회전 각도는 -360도에서 360도 사이의 정수로 입력하세요.");
                return;
            }
            int? l = Units(left, previous.CropLeft), r = Units(right, previous.CropRight);
            int? t = Units(top, previous.CropTop), b = Units(bottom, previous.CropBottom);
            if (l is null || r is null || t is null || b is null ||
                (l != previous.CropLeft || r != previous.CropRight || t != previous.CropTop || b != previous.CropBottom) &&
                ((long)l.Value + r.Value >= properties.CropExtentWidth || (long)t.Value + b.Value >= properties.CropExtentHeight))
            {
                Error("그림의 가로와 세로가 남도록 자를 거리를 입력하세요.");
                return;
            }
            message.Visibility = Visibility.Collapsed;
            var transform = new NativePictureTransform((short)rotation, flipX.IsChecked == true, flipY.IsChecked == true,
                l.Value, t.Value, r.Value, b.Value);
            if (transform == previous) return;
            var token = CancellationToken.None;
            if (!await EnsurePictureEditSessionAsync(context, current, token)) return;
            EditResult edit = await worker.TransformPictureAsync(current.Target, context.Picture.Address, transform, token);
            await RefreshPictureAfterEditAsync(context, current, edit, token);
            if (selectedPicture is { } next && next.Page.Target == page?.Target && next.Picture.Address.Matches(context.Picture.Address))
                context = next;
        });

        void Error(string text)
        {
            message.Text = text;
            message.Visibility = Visibility.Visible;
        }
        CheckBox Flip(string label, string id, bool value)
        {
            var box = new CheckBox { Content = label, IsChecked = value, IsEnabled = !properties.Locked };
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }
        NumberBox Crop(string label, string id, int value, int limit)
        {
            var field = Number(label, id, Millimeters(value), 0, Math.Max(Millimeters(value), Millimeters(limit)));
            field.NumberFormatter = new DecimalFormatter { FractionDigits = 3 };
            field.SmallChange = 0.1;
            field.IsEnabled = !properties.Locked && properties.CropExtentWidth > 0 && properties.CropExtentHeight > 0;
            return field;
        }
        static NumberBox Number(string label, string id, double value, double minimum, double maximum)
        {
            var box = new NumberBox { Header = label, Minimum = minimum, Maximum = maximum, Value = value,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }
        static double Millimeters(int units) => Math.Round(units / PictureUnitsPerMillimeter, 3);
        static int? Units(NumberBox field, int previous)
        {
            if (field.Value == Millimeters(previous)) return previous;
            double value = Math.Round(field.Value * PictureUnitsPerMillimeter, MidpointRounding.AwayFromZero);
            return double.IsFinite(value) && value is >= 0 and <= int.MaxValue ? (int)value : null;
        }
    }
}
