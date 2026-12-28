using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record LocalAgentTextTarget(string? Id, string Text, TextSelection Range, TextSelection Match);

internal static partial class LocalAgentDocumentTools
{
    internal static object WriteSchema(object properties, params string[] required)
    {
        var fields = JsonSerializer.SerializeToElement(properties).EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        fields.Add("expectedSha256", JsonSerializer.SerializeToElement(new { type = "string", pattern = "^[a-f0-9]{64}$" }));
        return new { type = "object", properties = fields, required = required.Append("expectedSha256").Distinct().ToArray(),
            additionalProperties = false };
    }

    internal static bool SameTextLeaf(TextPosition a, TextPosition b) => a.Section == b.Section &&
        a.Paragraph == b.Paragraph && a.CellPath.SequenceEqual(b.CellPath);

    internal static TextPosition AtScalar(TextPosition position, uint scalar) =>
        position.ScalarOffset == scalar ? position : position with { ScalarOffset = scalar, InlineAffinity = 0 };

    internal static TextPosition AtRangeScalar(TextSelection range, uint scalar, bool trailing = false)
    {
        var (first, last) = (range.Anchor.ScalarOffset, range.Anchor.InlineAffinity)
            .CompareTo((range.Focus.ScalarOffset, range.Focus.InlineAffinity)) <= 0
            ? (range.Anchor, range.Focus) : (range.Focus, range.Anchor);
        if (trailing && last.ScalarOffset == scalar) return last;
        return first.ScalarOffset == scalar ? first : AtScalar(last, scalar);
    }

    internal static bool ContainsCaret(TextSelection range, TextPosition p)
    {
        if (!SameTextLeaf(range.Anchor, range.Focus) || !SameTextLeaf(range.Anchor, p)) return false;
        var (start, end) = Compare(range.Anchor, range.Focus) <= 0 ? (range.Anchor, range.Focus) : (range.Focus, range.Anchor);
        return Compare(p, start) >= 0 && Compare(p, end) <= 0;
        static int Compare(TextPosition a, TextPosition b) => a.ScalarOffset != b.ScalarOffset
            ? a.ScalarOffset.CompareTo(b.ScalarOffset) : a.InlineAffinity.CompareTo(b.InlineAffinity);
    }

    internal static LocalAgentTextTarget ResolveTextTarget(LocalAgentContext context, JsonElement args,
        string? find = null, int? occurrence = null)
    {
        string? id = args.TryGetProperty("targetId", out var supplied) ? supplied.GetString() : null;
        if (occurrence <= 0 || find is { Length: 0 })
            throw new InvalidDataException("Use nonempty find text and a one-based occurrence.");
        var candidates = new List<LocalAgentTextTarget>();
        if (context.Scope == "selection" && context.SelectedRange is { } selection && id is null)
            candidates.Add(new(null, context.Text, selection, selection));
        else if (context.Scope == "page")
            foreach (var item in context.Targets ?? [])
                if ((id is null || item.Id == id) && item.Range is { } range)
                    candidates.Add(new(item.Id, context.TextAt(item), range, range));
        if (find is null)
        {
            if (candidates.Count == 1) return candidates[0];
            if (context.Caret is { } cursor && candidates.FirstOrDefault(t => ContainsCaret(t.Range, cursor)) is { } active)
                return active;
            throw new InvalidDataException("Supply an editable targetId from read_context or select a paragraph.");
        }

        if (find.Length == 0 || occurrence is <= 0)
            throw new InvalidDataException("Supply nonempty search text and a one-based occurrence.");

        // Native positions are Unicode scalars. String.IndexOf returns UTF-16 units.
        LocalAgentTextTarget? match = null;
        int count = 0;
        foreach (var candidate in candidates)
        {
            var range = candidate.Range;
            if (!SameTextLeaf(range.Anchor, range.Focus)) continue;
            uint origin = Math.Min(range.Anchor.ScalarOffset, range.Focus.ScalarOffset);
            int index = 0;
            while ((index = candidate.Text.IndexOf(find, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                if (count == occurrence || occurrence is null)
                {
                    if (match is not null)
                        throw new InvalidDataException("The text appears more than once. Supply occurrence or targetId.");
                    uint from = origin;
                    foreach (var rune in candidate.Text.AsSpan(0, index).EnumerateRunes()) from = checked(from + 1);
                    uint to = checked(from + (uint)find.EnumerateRunes().Count());
                    match = candidate with { Match = new(AtRangeScalar(range, from), AtRangeScalar(range, to, trailing: true)) };
                    if (occurrence is not null) return match;
                }
                index += find.Length;
            }
        }
        return match ?? throw new InvalidDataException("The requested text or occurrence is outside the observed editable paragraphs.");
    }
}
