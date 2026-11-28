using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;
using Windows.Storage;

namespace Rhwp.WinUI;

public partial class App : Application
{
    private MainWindow? window;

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

        MainWindow current = window ??= new MainWindow();
        current.Activate();
        DocumentEditor editor = current.Editor;
        await editor.WaitForLoadedAsync();
        if (await editor.RestoreRecoveryAtStartupAsync())
            return;

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        string? path = activation?.Data is IFileActivatedEventArgs files
            ? FileActivation.FirstDocumentPath(files.Files.OfType<StorageFile>().Select(file => file.Path))
            : FileActivation.FirstDocumentPath(commandLine.Skip(1));
        if (path is not null)
            await editor.OpenFileAsync(path);
        else
            await editor.OpenNewDocumentAtStartupAsync();
    }
}
