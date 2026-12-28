using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

// The read API names the seven language arrays separately; its write API accepts
// sparse slots. Keep the working baseline in the read schema between live edits.
internal static class TextShapePatch
{
    /// <summary>나중 변경을 앞 변경에 더한다. 배열의 null은 그 칸을 바꾸지 않는다는 뜻이고 탭 목록만 통째로 바꾼다.</summary>
    public static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject fields && target[key] is JsonObject existing)
                Merge(existing, fields);
            else if (value is JsonArray slots && key != "tabStops" && target[key] is JsonArray kept)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    if (i >= kept.Count) kept.Add(slots[i]?.DeepClone());
                    else if (slots[i] is JsonObject slot && kept[i] is JsonObject before) Merge(before, slot);
                    else if (slots[i] is { } item) kept[i] = item.DeepClone();
                }
            }
            else target[key] = value?.DeepClone();
        }
    }

    private static readonly (string Key, string Array)[] Metrics =
        [("ratio", "ratios"), ("spacing", "spacings"), ("relativeSize", "relativeSizes"), ("offset", "charOffsets")];

    public static void Advance(JsonObject baseline, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (key == "fontSlotNames" && value is JsonArray names)
            {
                for (int i = 0; i < names.Count; i++) SetSlot("fontFamilies", i, names[i], names.Count);
            }
            else if (key == "metricSlots" && value is JsonArray slots)
            {
                for (int i = 0; i < slots.Count; i++)
                    foreach (var (member, array) in Metrics) SetSlot(array, i, slots[i]?[member], slots.Count);
            }
            else if (value is JsonArray sparse && key != "tabStops")
            {
                for (int i = 0; i < sparse.Count; i++) SetSlot(key, i, sparse[i], sparse.Count);
            }
            else if (value is JsonObject fields)
            {
                var existing = baseline[key] as JsonObject ?? new JsonObject();
                foreach (var (member, item) in fields) existing[member] = item?.DeepClone();
                if (existing.Parent is null) baseline[key] = existing;
            }
            else baseline[key] = value?.DeepClone();
        }

        void SetSlot(string key, int index, JsonNode? value, int count)
        {
            if (value is null) return;
            var existing = baseline[key] as JsonArray ?? new JsonArray();
            while (existing.Count < count) existing.Add((JsonNode?)null);
            existing[index] = value.DeepClone();
            if (existing.Parent is null) baseline[key] = existing;
        }
    }
}
