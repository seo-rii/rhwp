using System.Diagnostics;
using System.Text.Json;

namespace Rhwp.WinUI;

internal enum EditorTheme { System, Light, Dark }

internal sealed record EditorPreferences(EditorTheme Theme, LocalAgentProvider DefaultAgent)
{
    public static readonly EditorPreferences Default = new(EditorTheme.System, LocalAgentProvider.Codex);

    private static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "settings.json");

    public static EditorPreferences Load()
    {
        try
        {
            using FileStream file = File.OpenRead(SettingsFile);
            if (file.Length > 16 * 1024 || JsonSerializer.Deserialize<EditorPreferences>(file) is not { } saved ||
                !Enum.IsDefined(saved.Theme) || !Enum.IsDefined(saved.DefaultAgent))
                return Default;
            return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine(error);
            return Default;
        }
    }

    public async Task SaveAsync()
    {
        string path = SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
