using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

internal enum EditorTheme { System, Light, Dark }
internal enum ObjectPropertiesPresentation { Side, Window }
internal enum DocumentTabPlacement { BesideMenu, BelowMenu }

internal sealed record EditorFontSet(string Name, string[] Families)
{
    public static readonly string[] Languages = ["한글", "영문", "한자", "일어", "외국어", "기호", "사용자"];

    public static readonly EditorFontSet[] BuiltIn =
    [
        Uniform("함초롬", "함초롬바탕"),
        Uniform("함초롬돋움", "함초롬돋움"),
        Uniform("맑은 고딕", "맑은 고딕"),
        Uniform("바탕", "바탕"),
    ];

    [JsonIgnore]
    public bool IsValid => !string.IsNullOrWhiteSpace(Name) && Families is { Length: 7 } &&
        Families.All(family => !string.IsNullOrWhiteSpace(family));

    private static EditorFontSet Uniform(string name, string family) =>
        new(name, Enumerable.Repeat(family, Languages.Length).ToArray());
}

internal sealed record EditorPreferences(EditorTheme Theme, LocalAgentProvider DefaultAgent)
{
    public const int MaxRecentFonts = 5;
    public const int MinRecoveryIntervalMinutes = 1;
    public const int MaxRecoveryIntervalMinutes = 120;
    public const int MinIdleDelaySeconds = 5;
    public const int MaxIdleDelaySeconds = 600;

    public ObjectPropertiesPresentation ObjectProperties { get; init; } = ObjectPropertiesPresentation.Side;
    public const double DefaultSidePanelWidth = 392;
    public const double MinSidePanelWidth = 280;
    public const double MaxSidePanelWidth = 752;
    public double SidePanelWidth { get; init; } = DefaultSidePanelWidth;
    public static readonly string[] DefaultQuickActions =
        ["NewButton", "OpenButton", "SaveButton", "UndoButton", "RedoButton", "QuickCut", "QuickCopy", "QuickPaste", "FindToolbarButton"];
    public static readonly EditorPreferences Default = new(EditorTheme.System, LocalAgentProvider.Codex);

    public LocalAgentModelOptions CodexModel { get; init; } = new();
    public LocalAgentModelOptions ClaudeModel { get; init; } = new();

    public bool ToolbarCollapsed { get; init; }
    public string[] QuickActions { get; init; } = DefaultQuickActions;
    public bool OpenDocumentsInTabs { get; init; } = true;
    public bool RestoreWorkspaceOnStartup { get; init; } = true;
    public Dictionary<string, string> ShortcutOverrides { get; init; } = new(StringComparer.Ordinal);
    public DocumentTabPlacement TabPlacement { get; init; } = DocumentTabPlacement.BesideMenu;
    public bool ShowRecentFonts { get; init; } = true;
    public int RecentFontCount { get; init; } = 3;
    public string[] RecentFonts { get; init; } = [];
    public EditorFontSet[] FontSets { get; init; } = [];
    public bool AutoSaveOriginal { get; init; }
    public int AutoSaveIntervalMinutes { get; init; } = 5;
    public bool BackupOnManualSave { get; init; }
    public bool RecoveryEnabled { get; init; } = true;
    public int RecoveryIntervalMinutes { get; init; } = 10;
    public bool SmoothKeyboardNavigation { get; init; } = true;
    public bool IdleSaveEnabled { get; init; } = true;
    public int IdleDelaySeconds { get; init; } = 10;

    private static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "settings.json");

    public static EditorPreferences Load()
    {
        try
        {
            using FileStream file = File.OpenRead(SettingsFile);
            if (file.Length > 1024 * 1024 || JsonSerializer.Deserialize<EditorPreferences>(file) is not { } saved)
                return Default;

            var fontSetNames = new HashSet<string>(EditorFontSet.BuiltIn.Select(set => set.Name),
                StringComparer.OrdinalIgnoreCase);
            return saved with
            {
                ShortcutOverrides = EditorShortcutRegistry.Normalize(saved.ShortcutOverrides),
                Theme = Enum.IsDefined(saved.Theme) ? saved.Theme : Default.Theme,
                DefaultAgent = Enum.IsDefined(saved.DefaultAgent) ? saved.DefaultAgent : Default.DefaultAgent,
                ObjectProperties = Enum.IsDefined(saved.ObjectProperties) ? saved.ObjectProperties : Default.ObjectProperties,
                SidePanelWidth = double.IsFinite(saved.SidePanelWidth)
                    ? Math.Clamp(saved.SidePanelWidth, MinSidePanelWidth, MaxSidePanelWidth) : DefaultSidePanelWidth,
                QuickActions = (saved.QuickActions ?? DefaultQuickActions).Distinct(StringComparer.Ordinal).ToArray(),
                TabPlacement = Enum.IsDefined(saved.TabPlacement) ? saved.TabPlacement : Default.TabPlacement,
                RecentFontCount = Math.Clamp(saved.RecentFontCount, 1, MaxRecentFonts),
                RecentFonts = (saved.RecentFonts ?? []).Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRecentFonts).ToArray(),
                FontSets = (saved.FontSets ?? []).Where(set => set is { IsValid: true } && fontSetNames.Add(set.Name))
                    .ToArray(),
                AutoSaveIntervalMinutes = Math.Clamp(saved.AutoSaveIntervalMinutes,
                    MinRecoveryIntervalMinutes, MaxRecoveryIntervalMinutes),
                RecoveryIntervalMinutes = Math.Clamp(saved.RecoveryIntervalMinutes,
                    MinRecoveryIntervalMinutes, MaxRecoveryIntervalMinutes),
                IdleDelaySeconds = Math.Clamp(saved.IdleDelaySeconds, MinIdleDelaySeconds, MaxIdleDelaySeconds),
            };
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
