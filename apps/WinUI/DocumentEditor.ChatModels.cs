using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private const string CliDefaultChoice = "CLI 기본값";
    private bool changingChatModels;
    private LocalAgentProvider? displayedProvider;
    private LocalAgentModelOptions displayedModel = new();
    private Dictionary<string, string[]>? codexModels;

    private static Dictionary<string, string[]> ReadCodexModels()
    {
        var choices = new Dictionary<string, string[]>(StringComparer.Ordinal);
        try
        {
            string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
            string cache = Path.Combine(string.IsNullOrWhiteSpace(home) ?
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : home,
                "models_cache.json");
            using var file = File.OpenRead(cache);
            if (file.Length > 4 * 1024 * 1024) return choices;
            using var document = JsonDocument.Parse(file);
            foreach (var entry in document.RootElement.GetProperty("models").EnumerateArray())
            {
                if (entry.TryGetProperty("visibility", out var visibility) && visibility.GetString() == "hide") continue;
                if (!entry.TryGetProperty("slug", out var slug) || slug.GetString() is not { Length: > 0 } model) continue;
                var levels = entry.TryGetProperty("supported_reasoning_levels", out var supported)
                    ? supported.EnumerateArray().Select(item => item.GetProperty("effort").GetString())
                        .OfType<string>().Intersect(LocalAgentModelOptions.CodexEfforts).ToArray()
                    : LocalAgentModelOptions.CodexEfforts;
                choices.TryAdd(model, levels);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException) { }
        return choices;
    }

    private async void OnChatProviderChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ChatProvider.SelectedIndex < 0 || ChatModel is null || ChatEffort is null) return;
        var provider = (LocalAgentProvider)ChatProvider.SelectedIndex;
        displayedProvider = provider;
        displayedModel = (provider == LocalAgentProvider.Codex ? preferences.CodexModel : preferences.ClaudeModel) ?? new();
        ShowChatModels(provider);
        if (provider == LocalAgentProvider.Codex && codexModels is null)
        {
            codexModels = await Task.Run(ReadCodexModels);
            if (displayedProvider == provider && !closing && ChatModel.FocusState == FocusState.Unfocused)
                ShowChatModels(provider);
        }
    }

    private void ShowChatModels(LocalAgentProvider provider)
    {
        changingChatModels = true;
        try
        {
            IEnumerable<string> models = provider == LocalAgentProvider.Codex
                ? codexModels?.Keys.AsEnumerable() ?? [] : ["sonnet", "opus", "haiku"];
            string choice = displayedModel.Model is { Length: > 0 } name ? name : CliDefaultChoice;
            ChatModel.ItemsSource = new[] { CliDefaultChoice }.Concat(models).Append(choice).Distinct().ToArray();
            ChatModel.SelectedItem = choice;
            ChatModel.Text = choice;
            ShowChatEfforts(provider);
        }
        finally { changingChatModels = false; }
    }

    private void ShowChatEfforts(LocalAgentProvider provider)
    {
        var levels = provider == LocalAgentProvider.Claude ? LocalAgentModelOptions.ClaudeEfforts
            : codexModels?.GetValueOrDefault(displayedModel.Model) ?? LocalAgentModelOptions.CodexEfforts;
        if (!levels.Contains(displayedModel.Effort))
            displayedModel = displayedModel with { Effort = "" };
        ChatEffort.ItemsSource = new[] { CliDefaultChoice }.Concat(levels).ToArray();
        ChatEffort.SelectedItem = displayedModel.Effort.Length == 0 ? CliDefaultChoice : displayedModel.Effort;
    }

    private void OnChatModelChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!changingChatModels && ChatModel.SelectedItem is string selected) SetChatModel(selected);
    }

    private void OnChatModelSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        args.Handled = true;
        SetChatModel(args.Text);
    }

    private void OnChatModelLostFocus(object sender, RoutedEventArgs args)
    {
        if (!changingChatModels) SetChatModel(ChatModel.Text);
    }

    private void SetChatModel(string text)
    {
        if (displayedProvider is not { } provider || changingChatModels) return;
        string model = text.Trim() == CliDefaultChoice ? "" : text.Trim();
        if (model == displayedModel.Model) return;
        string effort = displayedModel.Effort;
        if (provider == LocalAgentProvider.Codex && codexModels?.TryGetValue(model, out var supported) == true &&
            !supported.Contains(effort)) effort = "";
        SaveChatModel(provider, new(model, effort));
    }

    private void OnChatEffortChanged(object sender, SelectionChangedEventArgs args)
    {
        if (changingChatModels || displayedProvider is not { } provider || ChatEffort.SelectedItem is not string selected) return;
        string effort = selected == CliDefaultChoice ? "" : selected;
        if (effort != displayedModel.Effort) SaveChatModel(provider, displayedModel with { Effort = effort });
    }

    private async void SaveChatModel(LocalAgentProvider provider, LocalAgentModelOptions options)
    {
        try
        {
            var previous = displayedModel;
            displayedModel = options.Validated(provider);
            if (previous.Model != displayedModel.Model)
            {
                string choice = displayedModel.Model.Length == 0 ? CliDefaultChoice : displayedModel.Model;
                if (ChatModel.SelectedItem as string != choice)
                    ShowChatModels(provider);
                else
                {
                    changingChatModels = true;
                    try { ShowChatEfforts(provider); }
                    finally { changingChatModels = false; }
                }
            }
            options = displayedModel;
            await OwnerWindow.SavePreferencesAsync(p => provider == LocalAgentProvider.Codex
                ? p with { CodexModel = options } : p with { ClaudeModel = options });
        }
        catch (Exception ex)
        {
            if (!closing) SetChatStatus(ex.Message);
        }
    }

    private LocalAgentModelOptions CurrentAgentModelOptions(LocalAgentProvider provider) =>
        (displayedProvider == provider ? displayedModel :
            (provider == LocalAgentProvider.Codex ? preferences.CodexModel : preferences.ClaudeModel)) ?? new();
}
