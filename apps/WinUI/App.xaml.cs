using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;
using Windows.Storage;

namespace Rhwp.WinUI;

public partial class App : Application
{
    private readonly List<MainWindow> windows = [];
    private readonly SemaphoreSlim preferencesWrite = new(1);
    private MainWindow? moveSource;
    internal MainWindow? TabMoveWindow { get; private set; }
    internal EditorPreferences Preferences { get; private set; } = EditorPreferences.Load();

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        string[] commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length > 1 && commandLine[1] == LocalAgentMcpServer.Command)
        {
            Environment.Exit(await Task.Run(() => LocalAgentMcpServer.RunChild(commandLine)));
            return;
        }

        MainWindow current = CreateWindow();
        DocumentEditor editor = current.AddEditor();
        current.Activate();
        await editor.WaitForLoadedAsync();
        if (await editor.RestoreRecoveryAtStartupAsync())
            return;

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        string? path = activation?.Data is IFileActivatedEventArgs files
            ? FileActivation.FirstDocumentPath(files.Files.OfType<StorageFile>().Select(file => file.Path))
            : FileActivation.FirstDocumentPath(commandLine.Skip(1));
        if (path is not null)
            await editor.OpenFileInEditorAsync(path);
        else
            await editor.OpenNewDocumentAtStartupAsync();
    }

    internal MainWindow CreateWindow(bool tearOut = false)
    {
        var window = new MainWindow(this, tearOut);
        windows.Add(window);
        window.Closed += (_, _) =>
        {
            windows.Remove(window);
            if (windows.Count == 0)
                Exit();
        };
        return window;
    }

    internal void StartWindowMove(MainWindow source)
    {
        moveSource = source;
        TabMoveWindow = source;
    }

    internal MainWindow CreateTabMoveWindow()
    {
        MainWindow preview = CreateWindow(tearOut: true);
        TabMoveWindow = preview;
        return preview;
    }

    internal void FinishWindowMove(MainWindow source)
    {
        if (moveSource != source && TabMoveWindow != source)
            return;

        moveSource = null;
        TabMoveWindow = null;
        foreach (MainWindow window in windows.ToArray())
            window.FinishWindowMove();
    }

    internal async Task SavePreferencesAsync(Func<EditorPreferences, EditorPreferences> change)
    {
        await preferencesWrite.WaitAsync();
        try
        {
            EditorPreferences updated = change(Preferences);
            await updated.SaveAsync();
            Preferences = updated;
            foreach (MainWindow window in windows)
                window.ApplyPreferences(updated);
        }
        finally
        {
            preferencesWrite.Release();
        }
    }
}
