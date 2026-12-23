using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    /// <summary>암호가 걸린 문서면 물어서 다시 연다. 취소하면 열기를 취소한 것과 같다.</summary>
    private async Task<OpenedDocument> OpenAskingPasswordAsync(string name, CancellationToken token,
        Func<string?, Task<OpenedDocument>> open)
    {
        string? password = null;
        while (true)
        {
            try
            {
                return await open(password);
            }
            catch (Exception error) when (!closing && !restoringWorkspaceTab && Root.XamlRoot is not null &&
                DocumentPassword.Classify(error) is not null)
            {
                PasswordFailure failure = DocumentPassword.Classify(error)!.Value;
                if (!DocumentPassword.AskAgain(failure, password is not null, out string? notice))
                    throw new NotSupportedException("암호가 걸린 이 형식의 문서는 아직 열 수 없습니다.", error);
                token.ThrowIfCancellationRequested();
                password = await AskDocumentPasswordAsync(name, notice);
                if (password is null)
                    documentRequest?.Cancel();
                token.ThrowIfCancellationRequested();
            }
        }
    }

    private async Task<string?> AskDocumentPasswordAsync(string name, string? notice)
    {
        var input = new PasswordBox { Header = "암호", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(input, "DocumentPassword");
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = $"{name} 문서는 암호가 있어야 열립니다.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(input);
        if (notice is not null)
        {
            var warning = new TextBlock { Text = notice, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(warning, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
            panel.Children.Add(warning);
        }
        var dialog = new ContentDialog
        {
            Title = "문서 암호",
            XamlRoot = Root.XamlRoot,
            Content = panel,
            PrimaryButtonText = "열기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        input.PasswordChanged += (_, _) => dialog.IsPrimaryButtonEnabled = input.Password.Length != 0;
        dialog.Opened += (_, _) => input.Focus(FocusState.Programmatic);
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? input.Password : null;
        }
        finally
        {
            input.Password = "";
        }
    }
}
