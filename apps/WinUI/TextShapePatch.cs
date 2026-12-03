using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

// The read API names the seven language arrays separately; its write API accepts
// sparse slots. Keep the working baseline in the read schema between live edits.
internal static class TextShapePatch
{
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
