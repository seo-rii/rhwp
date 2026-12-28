using Microsoft.Windows.Storage.Pickers;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async Task SaveOriginalPictureAsync(PictureContext context)
    {
        await SettleDirectInputAsync();
        if (!DocumentActionsAvailable || !worker.OriginalPictureAvailable ||
            !ReferenceEquals(selectedPicture, context) || !IsCurrentPicture(context))
            return;

        editorBusy = true;
        RefreshButtons();
        try
        {
            OriginalPicture original = await worker.ExportOriginalPictureAsync(context.Page.Target, context.Picture.Address,
                CancellationToken.None);
            if (closing || !IsCurrentPicture(context))
                return;
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = $"그림 {context.Picture.Address.Control + 1}",
                DefaultFileExtension = original.Extension,
                ShowOverwritePrompt = true,
            };
            picker.FileTypeChoices.Add($"{original.Extension[1..].ToUpperInvariant()} 원본 그림", new List<string> { original.Extension });
            string? path = (await picker.PickSaveFileAsync())?.Path;
            if (path is null || closing || !IsCurrentPicture(context))
                return;
            if (!string.Equals(Path.GetExtension(path), original.Extension, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"원본 그림의 확장자는 {original.Extension}입니다.");

            DocumentFileFingerprint? expected = await DocumentFileStore.ReadFingerprintAsync(path);
            await DocumentFileStore.PublishAsync(path, original.Bytes, expected);
            StatusText.Text = $"원본 그림을 저장했습니다. {Path.GetFileName(path)}";
        }
        catch (DocumentFileConflictException)
        {
            StatusText.Text = "저장하는 동안 대상 파일이 변경되었습니다. 다시 저장하세요.";
        }
        catch (Exception error)
        {
            if (!closing)
                StatusText.Text = "원본 그림을 저장할 수 없습니다. " + error.Message;
        }
        finally
        {
            editorBusy = false;
            if (!closing)
            {
                RefreshButtons();
                RestorePageEditFocus();
            }
        }
    }
}
