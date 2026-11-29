using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.UI;

namespace Rhwp.WinUI;

internal static class PropertyColourPicker
{
    // A pointer gesture is one document edit. Keyboard and hexadecimal edits settle
    // while the picker is open, and closing flushes the last outstanding value.
    internal static void Connect(Flyout flyout, ColorPicker picker, Action<Color> commit)
    {
        var pointers = new HashSet<uint>();
        Color accepted = picker.Color;
        var timer = picker.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(140);
        timer.IsRepeating = false;
        void Submit()
        {
            timer.Stop();
            if (picker.Color == accepted) return;
            accepted = picker.Color;
            commit(accepted);
        }
        void Released(object _, PointerRoutedEventArgs e)
        {
            if (pointers.Remove(e.Pointer.PointerId) && pointers.Count == 0) timer.Start();
        }
        picker.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            pointers.Add(e.Pointer.PointerId);
            timer.Stop();
        }), true);
        picker.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Released), true);
        picker.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Released), true);
        picker.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(Released), true);
        picker.ColorChanged += (_, _) => { if (pointers.Count == 0) timer.Start(); };
        timer.Tick += (_, _) => Submit();
        flyout.Opening += (_, _) => accepted = picker.Color;
        flyout.Closed += (_, _) => { pointers.Clear(); Submit(); };
    }
}
