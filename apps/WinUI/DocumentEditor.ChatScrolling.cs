using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private readonly ChatScrollState chatScroll = new();
    private bool chatScrollAttached, chatScrollScheduled, chatPanelVisible;
    private double? restoreChatOffset;

    private void UpdateChatPanelVisibility()
    {
        bool visible = LocalAgentChatPane.Visibility == Visibility.Visible;
        if (visible && !chatScrollAttached)
        {
            chatScrollAttached = true;
            ChatTranscript.ViewChanged += OnChatTranscriptViewChanged;
            ChatTranscript.SizeChanged += (_, _) => FollowChatEnd();
            ChatMessages.SizeChanged += (_, _) => FollowChatEnd();
            ChatTranscript.Loaded += (_, _) => FollowChatEnd();
        }
        if (visible && !chatPanelVisible && !chatScroll.FollowsEnd)
            restoreChatOffset = chatScroll.LastOffset;
        chatPanelVisible = visible;
        if (visible) FollowChatEnd();
    }

    private void OnChatTranscriptViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (chatPanelVisible && ChatTranscript.IsLoaded && ChatTranscript.ViewportHeight > 0 && restoreChatOffset is null)
            chatScroll.Observe(ChatTranscript.VerticalOffset, ChatTranscript.ScrollableHeight);
    }

    private void FollowChatEnd()
    {
        if (!chatPanelVisible || chatScrollScheduled || (!chatScroll.FollowsEnd && restoreChatOffset is null)) return;
        chatScrollScheduled = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            chatScrollScheduled = false;
            if (closing || !chatPanelVisible || !ChatTranscript.IsLoaded || ChatTranscript.ViewportHeight <= 0) return;
            double extent = ChatTranscript.ScrollableHeight;
            double offset;
            if (restoreChatOffset is double saved)
            {
                offset = Math.Clamp(saved, 0, extent);
                restoreChatOffset = null;
            }
            else if (chatScroll.FollowsEnd) offset = extent;
            else return;
            if (Math.Abs(ChatTranscript.VerticalOffset - offset) > 0.5)
                ChatTranscript.ChangeView(null, offset, null, true);
        });
    }
}
