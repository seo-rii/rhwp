using System.Text;

namespace Rhwp.WinUI;

// Provider messages can span a tool call and a final message may correct streamed text.
// Only the still-current span can grow in place; approvals retain their place in the turn.
internal sealed class LocalAgentTranscript
{
    internal sealed class Span(string message, int block)
    {
        internal string Message { get; } = message;
        internal int Block { get; } = block;
        internal StringBuilder Content { get; } = new();
    }

    private readonly Dictionary<(string, int), List<Span>> messages = [];
    private Span? tail;

    internal void StartTool() => tail = null;

    internal void Update(LocalAgentTextPart part, Action<Span> changed)
    {
        if (!messages.TryGetValue((part.Message, part.Block), out var spans))
            messages.Add((part.Message, part.Block), spans = []);
        int offset = 0;
        if (!part.Append)
        {
            foreach (var span in spans)
            {
                int keep = 0;
                while (keep < span.Content.Length && offset < part.Text.Length &&
                    span.Content[keep] == part.Text[offset])
                {
                    keep++;
                    offset++;
                }
                if (keep == span.Content.Length) continue;
                // Final provider text replaces the rest of this item, even if text from
                // another item or a tool appeared between two parts of the original.
                if (keep > 0 && char.IsHighSurrogate(span.Content[keep - 1])) { keep--; offset--; }
                span.Content.Length = keep;
                changed(span);
                for (int index = spans.IndexOf(span) + 1; index < spans.Count; index++)
                {
                    if (spans[index].Content.Length == 0) continue;
                    spans[index].Content.Clear();
                    changed(spans[index]);
                }
                break;
            }
        }
        if (offset == part.Text.Length) return;
        if (tail is null || tail.Message != part.Message || tail.Block != part.Block)
        {
            tail = new(part.Message, part.Block);
            spans.Add(tail);
        }
        tail.Content.Append(part.Text, offset, part.Text.Length - offset);
        changed(tail);
    }
}
