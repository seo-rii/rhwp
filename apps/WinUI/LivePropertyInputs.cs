using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Rhwp.WinUI;

// Commit complete control values. Dependent changes from one gesture (paper orientation,
// aspect-locked size, or a border preset) are captured together on the next UI turn.
internal sealed class LivePropertyInputs(FrameworkElement owner, Func<Task> commit)
{
    private bool pending;
    private bool closed;
    private Task lastCommit = Task.CompletedTask;

    public void Watch(FrameworkElement element)
    {
        switch (element)
        {
            case NumberBox number:
                number.ValueChanged += (_, _) => Changed();
                break;
            case ComboBox choice:
                choice.SelectionChanged += (_, _) => Changed();
                if (choice.IsEditable)
                {
                    choice.TextSubmitted += (_, _) => Changed();
                    choice.LostFocus += (_, _) => Changed();
                }
                break;
            case CheckBox check:
                check.Checked += (_, _) => Changed();
                check.Unchecked += (_, _) => Changed();
                break;
            case TextBox text:
                text.LostFocus += (_, _) => Changed();
                text.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter && !text.AcceptsReturn) Changed(); };
                break;
            case Pivot pivot:
                foreach (var tab in pivot.Items.OfType<PivotItem>()) Watch(tab);
                break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<FrameworkElement>()) Watch(child);
                break;
            case ScrollViewer { Content: FrameworkElement body }:
                Watch(body);
                break;
            case UserControl { Content: FrameworkElement body }:
                Watch(body);
                break;
            case ContentControl { Content: FrameworkElement body }:
                Watch(body);
                break;
            case Border { Child: FrameworkElement child }:
                Watch(child);
                break;
        }
    }

    public void Changed()
    {
        if (pending || closed) return;
        pending = true;
        owner.DispatcherQueue.TryEnqueue(Flush);
    }

    private void Flush()
    {
        if (!pending || closed) return;
        pending = false;
        lastCommit = commit();
    }

    public async Task FinishAsync()
    {
        Flush();
        closed = true;
        await lastCommit;
    }
}
