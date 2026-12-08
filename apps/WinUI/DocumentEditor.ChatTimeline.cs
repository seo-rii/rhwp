using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private ChatTurn? chatTurn;

    private sealed class ChatTurn
    {
        private readonly DocumentEditor editor;
        private readonly StackPanel thread;
        private readonly LocalAgentReview review;
        private readonly LocalAgentTranscript transcript = new();
        private readonly Dictionary<LocalAgentTranscript.Span, TextBlock> text = [];
        private readonly HashSet<LocalAgentTranscript.Span> changedText = [];
        private readonly Dictionary<int, StackPanel> tools = [];
        private readonly Dictionary<int, LocalAgentToolCall> active = [];
        private readonly Queue<int> completedReads = [];
        private readonly Queue<Action> events = [];
        private readonly Action<LocalAgentEdit> showEdit;
        private readonly string instruction;
        private readonly Dictionary<int, string> toolNames = [];
        internal HashSet<uint> ReviewedLayoutPages { get; } = [];
        private readonly HashSet<string> layoutNotes = new(StringComparer.Ordinal);
        private bool posted, finished, writing;
        private string? notice;

        internal ChatTurn(DocumentEditor editor, StackPanel thread, LocalAgentReview review, string instruction)
        {
            this.editor = editor;
            this.thread = thread;
            this.review = review;
            this.instruction = instruction;
            showEdit = editor.AddChatChanges(edit => edit.ToolCall is { } call ? ToolRow(call) : thread, review);
            review.TextChanged += part => Post(() =>
            {
                if (finished) return;
                writing = true;
                transcript.Update(part, Changed);
            });
            review.ToolActivity += (call, started) => Post(() => ToolChanged(call, started));
            review.EditChanged += edit => Post(() => showEdit(edit));
        }

        internal void AddLayoutReview(string message)
        {
            if (layoutNotes.Count >= 12 || !layoutNotes.Add(message)) return;
            var note = ChatText(message, 12, selectable: true);
            AutomationProperties.SetName(note, message);
            thread.Children.Add(editor.ChatCard(note));
            editor.FollowChatEnd();
        }

        private void Changed(LocalAgentTranscript.Span span)
        {
            if (!text.ContainsKey(span))
            {
                var block = ChatText("", selectable: true);
                AutomationProperties.SetAutomationId(block, "LocalAgentChatAnswer");
                text.Add(span, block);
                thread.Children.Add(block);
            }
            changedText.Add(span);
        }

        private void RenderText()
        {
            foreach (var span in changedText)
            {
                var block = text[span];
                string value = span.Content.ToString();
                block.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (finished) FormatChatReply(block, value);
                else
                {
                    block.Text = value;
                    AutomationProperties.SetName(block, value);
                }
            }
            changedText.Clear();
        }

        private void Post(Action action)
        {
            lock (events)
            {
                events.Enqueue(action);
                if (posted) return;
                posted = true;
                if (!editor.DispatcherQueue.TryEnqueue(Drain)) { events.Clear(); posted = false; }
            }
        }

        private void Drain()
        {
            Action[] batch;
            lock (events)
            {
                posted = false;
                if (events.Count == 0) return;
                batch = events.ToArray();
                events.Clear();
            }
            if (editor.closing || !editor.ChatMessages.Children.Contains(thread)) return;
            foreach (var action in batch) action();
            RenderText();
            UpdateActivity();
            editor.FollowChatEnd();
            editor.ScheduleAgentConversationSave();
        }

        private static string ToolName(string name) => name switch
        {
            "read_context" => "문서 읽기", "review_edits" => "승인 결과 확인",
            "propose_page_edit" => "문단·표 셀 변경 제안", "propose_replacement" => "선택 범위 변경 제안",
            "get_document_info" => "문서 정보 확인", "get_outline" => "문서 개요 확인",
            "get_selection" => "선택 영역 확인", "read_page_text" => "쪽 본문 읽기", "read_page_image" => "쪽 이미지 보기",
            "read_paragraphs" => "문단 읽기", "list_tables" => "표 목록 읽기",
            "read_table_structure" => "표 구조 확인", "read_cell_paragraph" => "셀 문단 읽기",
            "create_document" => "새 문서 만들기", "insert_paragraphs" => "문단 삽입",
            "insert_text" => "글 삽입", "replace_text" or "replace_all" => "글 바꾸기",
            "set_cell_text" => "셀 내용 변경", "set_cell_size" => "셀 크기 변경",
            "set_table_border" => "표 테두리 변경", "insert_table" => "표 삽입",
            "insert_picture" => "그림 삽입", "insert_equation" => "수식 삽입",
            "insert_shape" => "도형 삽입", "apply_style" => "서식 적용", _ => name,
        };

        private StackPanel ToolRow(LocalAgentToolCall call)
        {
            if (tools.TryGetValue(call.Id, out var row)) return row;
            row = new StackPanel { Spacing = 4 };
            var label = ChatText($"{call.Id}. {ToolName(call.Name)}", 12);
            label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            AutomationProperties.SetAutomationId(label, $"LocalAgentToolCall{call.Id}");
            row.Children.Add(label);
            thread.Children.Add(row);
            tools.Add(call.Id, row);
            return row;
        }

        private void ToolChanged(LocalAgentToolCall call, bool started)
        {
            if (started)
            {
                if (toolNames.Count < 192) toolNames[call.Id] = call.Name;
                transcript.StartTool();
                writing = false;
                active[call.Id] = call;
                ToolRow(call);
            }
            else
            {
                active.Remove(call.Id);
                if (tools.TryGetValue(call.Id, out var row) && row.Children.Count == 1)
                {
                    completedReads.Enqueue(call.Id);
                    if (completedReads.Count > 64 && tools.Remove(completedReads.Dequeue(), out var oldest))
                        thread.Children.Remove(oldest);
                }
            }
        }

        internal void Finish(string? message = null)
        {
            Drain();
            finished = true;
            notice = message;
            changedText.UnionWith(text.Keys);
            RenderText();
            UpdateActivity();
            editor.ScheduleAgentConversationSave();
        }

        internal LocalAgentArchivedTurn Capture() => new(instruction,
            string.Concat(text.Keys.Select(span => span.Content.ToString())), notice,
            review.Edits.Select(e => new LocalAgentArchivedEdit(e.Id, e.Location,
                LocalAgentConversationStore.ArchiveText(e.Before), LocalAgentConversationStore.ArchiveText(e.After),
                e.Status.ToString().ToLowerInvariant(), e.Failure)).ToArray(), toolNames.Values.ToArray());

        internal bool Owns(UIElement item) => ReferenceEquals(thread, item);

        internal void UpdateActivity()
        {
            if (editor.chatTurn != this || editor.closing) return;
            if (notice is not null) { editor.SetChatStatus(notice); return; }
            if (!finished && editor.chatRequest?.IsCancellationRequested == true)
            { editor.SetChatStatus("요청을 중지하는 중…", true); return; }
            var edits = review.Edits;
            int pending = edits.Count(e => e.Status == LocalAgentEditStatus.Pending);
            if (edits.Any(e => e.Status == LocalAgentEditStatus.Applying) ||
                (pending > 0 && editor.CanQueueDirectEdit && editor.ChatAutoApprove.IsChecked == true))
            { editor.SetChatStatus("문서에 수정안을 적용하는 중…", true); return; }
            if (active.Values.LastOrDefault(c => c.Name != "review_edits") is { } tool)
            { editor.SetChatStatus($"{ToolName(tool.Name)} 실행 중…", true); return; }
            if (pending > 0)
            { editor.SetChatStatus($"수정안 {pending}개 승인 대기"); return; }
            if (finished) { editor.SetChatStatus(""); return; }
            editor.SetChatStatus(writing ? "답변 작성 중…" : "모델이 응답을 준비하는 중…", true);
        }
    }
}
