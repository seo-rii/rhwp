using System.Text.Json;
using Rhwp.WinUI;

internal static class EditorShortcutSmoke
{
    internal static void Run()
    {
        var defaults = new Dictionary<string, string>();
        var bindings = EditorShortcutRegistry.Resolve(defaults).ToArray();
        Check(bindings.Length > 32 && bindings.Select(binding => binding.Gesture).Distinct().Count() == bindings.Length, "default aliases are unique");
        Check(bindings.Single(binding => binding.Gesture.ToString() == "Ctrl+W").Command.Id == "file.close", "default close");
        Check(EditorShortcutRegistry.TryChange(defaults, "file.close", " ctrl + alt + w ", out var changed, out _) &&
            EditorShortcutRegistry.Label("file.close", changed) == "Ctrl+Alt+W" &&
            !EditorShortcutRegistry.Resolve(changed).Any(binding => binding.Gesture.ToString() == "Ctrl+W"), "rebind removes old key");
        Check(!EditorShortcutRegistry.TryChange(changed, "file.close", "Ctrl+O", out _, out string? conflict) &&
            conflict!.Contains("열기") && conflict.Contains("문서 닫기"), "default collision feedback");
        Check(EditorShortcutRegistry.TryChange(changed, "file.open", "", out changed, out _) &&
            EditorShortcutRegistry.TryChange(changed, "file.close", "Ctrl+O", out changed, out _), "explicitly disable old owner");
        Check(!EditorShortcutRegistry.TryChange(changed, "file.save", "Ctrl+O", out _, out conflict) &&
            conflict!.Contains("문서 닫기"), "custom collision feedback");
        Check(!EditorShortcutRegistry.TryChange(changed, "file.open", null, out _, out _), "reset cannot steal another command");
        foreach (string invalid in new[] { "Q", "Shift+Q", "Alt+F4", "Ctrl+Space", "Ctrl+Alt+Delete", "Ctrl+Shift+Escape", "Win+W", "Ctrl+Ctrl+S", "Ctrl+?" })
            Check(!EditorShortcutRegistry.TryParse(invalid, out _, out _), "typing, IME and system reserved: " + invalid);
        foreach (string valid in new[] { "Ctrl+Shift+F12", "Alt+Q", "Ctrl+3", "Ctrl+]", "F6", "Shift+F7", "Ctrl+Num0" })
        {
            Check(EditorShortcutRegistry.TryParse(valid, out var gesture, out _), "valid chord: " + valid);
            Check(EditorShortcutRegistry.TryParse(gesture.ToString(), out var roundTrip, out _) && roundTrip == gesture, "chord roundtrip");
        }
        var settings = EditorPreferences.Default with { ShortcutOverrides = changed };
        var reopened = JsonSerializer.Deserialize<EditorPreferences>(JsonSerializer.Serialize(settings))!;
        Check(EditorShortcutRegistry.Label("file.close", reopened.ShortcutOverrides) == "Ctrl+O" &&
            EditorShortcutRegistry.Label("file.open", reopened.ShortcutOverrides) == "", "settings serialization");
        var corrupt = EditorShortcutRegistry.Normalize(new Dictionary<string, string>
        { ["file.save"] = "Ctrl+O", ["file.close"] = "Ctrl+Alt+W", ["unknown"] = "Ctrl+J", ["edit.copy"] = "Q" });
        Check(corrupt.Count == 1 && corrupt["file.close"] == "Ctrl+Alt+W", "corrupt preferences keep valid independent customization");
        Check(EditorShortcutRegistry.Normalize(changed).Count == changed.Count, "valid customization survives restart");
        Console.WriteLine("Shortcuts: commands, default close, rebinding, aliases, conflicts, reserved keys and persistence passed.");
    }
    private static void Check(bool success, string name)
    {
        if (!success) throw new Exception("Editor shortcuts failed: " + name);
    }
}
