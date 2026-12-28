namespace Rhwp.WinUI;

[Flags]
internal enum ShortcutModifiers { None = 0, Control = 1, Shift = 2, Alt = 4 }
internal readonly record struct ShortcutGesture(int Key, ShortcutModifiers Modifiers)
{
    public override string ToString() =>
        (Modifiers.HasFlag(ShortcutModifiers.Control) ? "Ctrl+" : "") +
        (Modifiers.HasFlag(ShortcutModifiers.Alt) ? "Alt+" : "") +
        (Modifiers.HasFlag(ShortcutModifiers.Shift) ? "Shift+" : "") + EditorShortcutRegistry.KeyName(Key);
}
internal sealed record EditorShortcutCommand(string Id, string Category, string Label, params string[] Defaults);

/// <summary>Platform-neutral command bindings. An empty override disables a command.</summary>
internal static class EditorShortcutRegistry
{
    internal static readonly EditorShortcutCommand[] Commands =
    [
        new("file.new", "파일", "새 문서", "Ctrl+N"),
        new("file.open", "파일", "열기", "Ctrl+O"),
        new("file.save", "파일", "저장", "Ctrl+S"),
        new("file.saveAs", "파일", "다른 이름으로 저장", "Ctrl+Shift+S"),
        new("file.close", "파일", "문서 닫기", "Ctrl+W"),
        new("file.print", "파일", "인쇄", "Ctrl+P"),
        new("edit.undo", "편집", "실행 취소", "Ctrl+Z"),
        new("edit.redo", "편집", "다시 실행", "Ctrl+Shift+Z", "Ctrl+Y"),
        new("edit.cut", "편집", "잘라내기", "Ctrl+X"),
        new("edit.copy", "편집", "복사", "Ctrl+C"),
        new("edit.paste", "편집", "붙여넣기", "Ctrl+V"),
        new("edit.formatCopy", "편집", "모양 복사", "Alt+C"),
        new("edit.selectAll", "편집", "모두 선택", "Ctrl+A"),
        new("edit.find", "편집", "찾기", "Ctrl+F"),
        new("edit.replace", "편집", "바꾸기", "Ctrl+H", "Ctrl+F2"),
        new("edit.history", "편집", "문서 이력 관리", "Ctrl+Shift+H"),
        new("format.bold", "서식", "진하게", "Ctrl+B"),
        new("format.italic", "서식", "기울임", "Ctrl+I"),
        new("format.underline", "서식", "밑줄", "Ctrl+U"),
        new("format.grow", "서식", "글자 크기 크게", "Ctrl+]"),
        new("format.shrink", "서식", "글자 크기 작게", "Ctrl+["),
        new("format.style", "서식", "문단 양식", "F6"),
        new("format.character", "서식", "글자 모양", "Alt+L"),
        new("format.paragraph", "서식", "문단 모양", "Alt+T"),
        new("insert.symbol", "입력 및 쪽", "문자표", "Alt+F10"),
        new("page.setup", "입력 및 쪽", "쪽 설정", "F7"),
        new("page.break", "입력 및 쪽", "쪽 나누기", "Ctrl+Enter"),
        new("page.columnBreak", "입력 및 쪽", "단 나누기", "Ctrl+Shift+Enter"),
        new("view.toolbar", "보기", "도구 모음 접기·펼치기", "Ctrl+F1"),
        new("view.zoomIn", "보기", "확대", "Ctrl+Up", "Ctrl+Right", "Ctrl+NumAdd"),
        new("view.zoomOut", "보기", "축소", "Ctrl+Down", "Ctrl+Left", "Ctrl+NumSubtract"),
        new("view.actual", "보기", "100%", "Ctrl+0", "Ctrl+Num0"),
        new("view.fullscreen", "보기", "전체 화면", "F11"),
    ];
    private static readonly Dictionary<string, int> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = 13, ["Tab"] = 9, ["Space"] = 32, ["Left"] = 37, ["Up"] = 38,
        ["Right"] = 39, ["Down"] = 40, ["Home"] = 36, ["End"] = 35,
        ["PageUp"] = 33, ["PageDown"] = 34, ["Insert"] = 45, ["Delete"] = 46,
        ["Num0"] = 96, ["Backspace"] = 8, ["Escape"] = 27, ["NumAdd"] = 107, ["NumSubtract"] = 109,
        ["["] = 0xDB, ["]"] = 0xDD, ["="] = 0xBB, ["-"] = 0xBD,
    };

    internal static readonly HashSet<ShortcutGesture> DefaultGestures =
        Resolve(new Dictionary<string, string>()).Select(binding => binding.Gesture).ToHashSet();

    internal static string KeyName(int key) => key is >= 65 and <= 90 or >= 48 and <= 57 ? ((char)key).ToString() :
        key is >= 112 and <= 135 ? "F" + (key - 111) :
        NamedKeys.FirstOrDefault(item => item.Value == key).Key ?? "?";

    internal static bool TryParse(string? text, out ShortcutGesture gesture, out string? error)
    {
        gesture = default;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        string[] parts = text.Replace(" ", "", StringComparison.Ordinal).Split('+');
        ShortcutModifiers modifiers = ShortcutModifiers.None;
        foreach (string token in parts[..^1])
        {
            ShortcutModifiers modifier = token.ToUpperInvariant() switch
            { "CTRL" or "CONTROL" => ShortcutModifiers.Control, "ALT" => ShortcutModifiers.Alt, "SHIFT" => ShortcutModifiers.Shift, _ => ShortcutModifiers.None };
            if (modifier == ShortcutModifiers.None || modifiers.HasFlag(modifier))
            { error = "Ctrl, Alt, Shift와 하나의 키를 입력하세요."; return false; }
            modifiers |= modifier;
        }
        string name = parts[^1].ToUpperInvariant();
        int key = name.Length == 1 && name[0] is >= 'A' and <= 'Z' or >= '0' and <= '9' ? name[0] :
            name.StartsWith('F') && int.TryParse(name.AsSpan(1), out int number) && number is >= 1 and <= 24 ? 111 + number :
            NamedKeys.GetValueOrDefault(name);
        if (key == 0 || (modifiers & (ShortcutModifiers.Control | ShortcutModifiers.Alt)) == 0 && key is not (>= 112 and <= 135))
        { error = "문자 입력을 위해 Ctrl 또는 Alt를 포함하거나 F1~F24를 사용하세요."; return false; }
        if (modifiers == ShortcutModifiers.Alt && key is 9 or 27 or 32 or 115 ||
            modifiers == ShortcutModifiers.Control && key is 27 or 32 ||
            modifiers == (ShortcutModifiers.Control | ShortcutModifiers.Shift) && key == 27 ||
            modifiers == (ShortcutModifiers.Control | ShortcutModifiers.Alt) && key == 46 ||
            key == 32)
        { error = "Windows 또는 입력기가 사용하는 키 조합입니다."; return false; }
        gesture = new(key, modifiers);
        return true;
    }

    internal static IEnumerable<(EditorShortcutCommand Command, ShortcutGesture Gesture)> Resolve(IReadOnlyDictionary<string, string> overrides)
    {
        foreach (EditorShortcutCommand command in Commands)
            foreach (string key in overrides.TryGetValue(command.Id, out string? custom) ? [custom] : command.Defaults)
                if (TryParse(key, out ShortcutGesture gesture, out _) && gesture != default) yield return (command, gesture);
    }

    internal static Dictionary<string, string> Normalize(IReadOnlyDictionary<string, string>? overrides)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (overrides is null) return result;
        foreach (EditorShortcutCommand command in Commands)
            if (overrides.TryGetValue(command.Id, out string? text) && text is not null && TryParse(text, out var gesture, out _))
                result[command.Id] = gesture == default ? "" : gesture.ToString();
        while (Resolve(result).GroupBy(binding => binding.Gesture).FirstOrDefault(group => group.Select(binding => binding.Command.Id).Distinct().Count() > 1) is { } conflict)
            foreach (var binding in conflict) result.Remove(binding.Command.Id);
        return result;
    }

    internal static bool TryChange(IReadOnlyDictionary<string, string> current, string commandId, string? value,
        out Dictionary<string, string> changed, out string? error)
    {
        changed = new(current, StringComparer.Ordinal);
        error = null;
        if (!Commands.Any(command => command.Id == commandId)) { error = "알 수 없는 명령입니다."; return false; }
        if (value is null) changed.Remove(commandId);
        else
        {
            if (!TryParse(value, out var gesture, out error)) return false;
            changed[commandId] = gesture == default ? "" : gesture.ToString();
        }
        var conflict = Resolve(changed).GroupBy(binding => binding.Gesture)
            .FirstOrDefault(group => group.Select(binding => binding.Command.Id).Distinct().Count() > 1);
        if (conflict is not null)
        {
            error = conflict.Key + ": " + string.Join(" / ", conflict.Select(binding => binding.Command.Label)) + " 명령이 겹칩니다.";
            return false;
        }
        return true;
    }

    internal static string Label(string id, IReadOnlyDictionary<string, string> overrides) =>
        string.Join(" / ", Resolve(overrides).Where(binding => binding.Command.Id == id).Select(binding => binding.Gesture.ToString()));
}
