using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed partial class NativeWorkerDispatcher
{
    internal async Task<HistoryParagraph[]> CaptureHistoryAsync(DocumentTarget expected, CancellationToken token)
    {
        var paragraphs = new List<HistoryParagraph>();
        uint sections = 1;
        for (uint section = 0; section < sections; section++)
        {
            uint start = 0;
            uint? count = null;
            do
            {
                var batch = await Dispatch(cancellation =>
                {
                    JsonElement reply = Submit(EnsureWorker(), new { op = "documentHistory", target = expected, section, start },
                        cancellation, interactive: false);
                    if (reply.GetProperty("kind").GetString() != "documentHistory" ||
                        Read<DocumentTarget>(reply.GetProperty("target")) != expected)
                        throw new InvalidDataException("이력을 읽는 동안 문서가 바뀌었습니다.");
                    return (Sections: reply.GetProperty("sectionCount").GetUInt32(),
                        Count: reply.GetProperty("paragraphCount").GetUInt32(),
                        Items: Read<HistoryParagraph[]>(reply.GetProperty("paragraphs")));
                }, token).ConfigureAwait(false);
                if (section >= batch.Sections || (count.HasValue && count.Value != batch.Count) ||
                    ((section != 0 || start != 0) && sections != batch.Sections) ||
                    (ulong)start + (uint)batch.Items.Length > batch.Count ||
                    (batch.Items.Length == 0 && start < batch.Count))
                    throw new InvalidDataException("문서 이력의 문단 범위가 올바르지 않습니다.");
                foreach (var p in batch.Items)
                {
                    if (p.Section != section || p.Paragraph != start++ || p.Controls is null)
                        throw new InvalidDataException("문서 이력의 문단 주소가 올바르지 않습니다.");
                    paragraphs.Add(p);
                }
                sections = batch.Sections;
                count = batch.Count;
            } while (start < count.Value);
        }
        return paragraphs.ToArray();
    }
}
