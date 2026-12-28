using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

/// <summary>창이 읽은 속성과 바꾼 속성. 엔진에는 바뀐 것만 보낸다.</summary>
internal sealed class PropertyDraft(JsonObject values)
{
    private const double UnitsPerMillimeter = 7200 / 25.4;

    internal JsonObject Changes { get; } = [];

    internal int Number(string key) => values[key] is JsonValue value && value.TryGetValue(out double number) ? (int)number : 0;
    internal bool Flag(string key) => values[key] is JsonValue value && value.TryGetValue(out bool flag) && flag;
    internal string Text(string key) =>
        values[key] is JsonValue value && value.TryGetValue(out string? text) ? text.Trim('\0') : "";

    internal void Set(string key, int value)
    {
        if (Known(key) && Number(key) != value)
            Changes[key] = value;
    }

    internal void Set(string key, bool value)
    {
        if (Known(key) && Flag(key) != value)
            Changes[key] = value;
    }

    internal void Set(string key, string value)
    {
        if (Known(key) && Text(key) != value)
            Changes[key] = value;
    }

    /// <summary>화면에는 0.01mm까지만 보이므로, 보인 값을 그대로 두면 원래 단위 값을 지킨다.</summary>
    internal void SetLength(string key, double millimeters)
    {
        int before = Number(key);
        double shown = Math.Max(0, Math.Round(before / UnitsPerMillimeter, 2));
        if (Known(key) && Math.Abs(shown - millimeters) > 0.001)
            Changes[key] = (int)Math.Round(millimeters * UnitsPerMillimeter);
    }

    /// <summary>엔진이 읽어 주지 않은 속성은 이 문서에서 바꿀 수 없는 것이다.</summary>
    private bool Known(string key) => values.TryGetPropertyValue(key, out JsonNode? value) &&
        value?.GetValueKind() is JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False;
}
