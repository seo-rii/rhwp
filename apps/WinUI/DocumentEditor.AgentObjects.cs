using Microsoft.Windows.Storage.Pickers;

namespace Rhwp.WinUI;

public sealed partial class DocumentEditor
{
    private async Task OpenAgentDocumentTabAsync(string text)
    {
        var editor = OwnerWindow.AddEditor();
        try
        {
            await editor.WaitForLoadedAsync();
            await editor.OpenNewDocumentAtStartupAsync();
            if (editor.page is not { } blank) throw new InvalidOperationException("새 문서를 만들 수 없습니다.");
            if (text.Length != 0)
            {
                var start = new TextPosition(0,0,0,[]);
                await editor.worker.EnsureAgentEditorAsync(blank.Target, new(start,start), CancellationToken.None);
                var edit = await editor.worker.PasteTextAsync(blank.Target, text, CancellationToken.None);
                editor.directEditing = true;
                await editor.RefreshEditedPageAsync(blank, edit);
                await editor.UpdateDirectGeometryAsync(followCaret: true);
            }
        }
        catch
        {
            if (!editor.HasDocument || await editor.IsDisposableBlankAsync()) await OwnerWindow.CloseDocumentAsync(editor);
            throw;
        }
    }

    private async Task<EditResult?> ChooseAgentPictureAsync(LocalAgentReview review, LocalAgentContext context,
        PageInfo requested, TextSelection original, LocalAgentPictureChoice picture)
    {
        if (pictureLimits is not { InputBytes: > 0 } limits) throw new InvalidOperationException("그림 삽입을 사용할 수 없습니다.");
        var picker = new FileOpenPicker(AppWindow.Id);
        foreach (string extension in FileActivation.PictureExtensions) picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return null;

        byte[] data;
        await using (var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync:true))
        {
            if (stream.Length <= 0 || stream.Length > limits.InputBytes) throw new InvalidDataException("그림 크기가 지원 범위를 벗어났습니다.");
            data = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(data);
            if (stream.ReadByte() != -1) throw new IOException("읽는 중에 그림 파일의 크기가 바뀌었습니다.");
        }
        if (closing || !ReferenceEquals(chatReview, review) || !review.IsCurrent(context) ||
            page is not { } current || current.Target != requested.Target || current.FontGeneration != requested.FontGeneration)
            throw new InvalidOperationException(StaleChatProposal);
        var insert = picture.Anchor.Focus;
        if (picture.AtEnd)
        {
            var info = await worker.AgentInspectAsync(current.Target, new { kind = "info" }, CancellationToken.None);
            insert = System.Text.Json.JsonSerializer.Deserialize<TextPosition>(info.GetProperty("lastBody"), LocalAgentCli.PromptJson)
                ?? throw new InvalidDataException("본문 끝을 찾을 수 없습니다.");
        }
        await worker.EnsureAgentEditorAsync(current.Target, original, CancellationToken.None);
        var before = await worker.GetDocumentInfoAsync(current.Target, CancellationToken.None);
        await worker.SetSelectionAsync(current.Target, new(insert,insert), CancellationToken.None);
        try { return await worker.InsertPictureAsync(current.Target, data, CancellationToken.None); }
        catch
        {
            if (before.Selection is { } selection) await worker.SetSelectionAsync(current.Target, selection, CancellationToken.None);
            throw;
        }
    }
}
