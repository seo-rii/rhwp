using System.Text;
using Rhwp.WinUI;

/// <summary>탭·낱말·덮어쓰기 입력과 개체가 든 붙여넣기의 앱 쪽 계약.</summary>
internal static class TypingSmoke
{
    private static readonly CancellationToken Token = CancellationToken.None;

    private const string Pixel =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    public static async Task RunAsync()
    {
        CheckClipboardHtml();
        CheckPasswordFailures();

        var worker = new NativeWorkerDispatcher();
        try
        {
            NativeTypingFeatures features = await worker.ReadTypingFeaturesAsync(Token);
            Assert(features is { TextControls: true, Words: true, Overwrite: true, TabKey: true, DocumentEdges: true,
                HtmlObjectBytes: > 0 },
                "the engine reports direct typing commands");
            PageInfo page = await worker.NewAsync(Token);
            var start = new TextPosition(0, 0, 0, []);
            await worker.BeginEditAsync(page.Target, new(start, start), Token);
            DocumentTarget target = (await worker.ReplaceAsync(page.Target, "하나 둘 셋", Token)).Target;

            async Task<TextPosition> Key(NativeEditKey key, bool extend = false)
            {
                NativeCommandResult result = await worker.ExecuteEditCommandAsync(target, key, Token, extend);
                target = result.Edit.Target;
                return result.Edit.Outcome.Selection.Focus;
            }

            Assert((await Key(NativeEditKey.MoveWordLeft)).ScalarOffset == 5, "a word step lands at the word start");
            Assert((await Key(NativeEditKey.MoveWordLeft, extend: true)).ScalarOffset == 3, "a word step can extend the selection");
            Assert((await Key(NativeEditKey.MoveWordRight)).ScalarOffset == 5, "a word step passes the trailing space");
            Assert((await Key(NativeEditKey.MoveDocumentStart)).ScalarOffset == 0, "the first position of the document");
            Assert((await Key(NativeEditKey.MoveDocumentEnd)).ScalarOffset == 6, "the last position of the document");
            await Key(NativeEditKey.MoveWordLeft);
            Assert((await Key(NativeEditKey.DeleteWordForward)).ScalarOffset == 5, "deleting a word keeps the caret");
            Assert((await Key(NativeEditKey.DeleteWordBackward)).ScalarOffset == 3, "deleting back removes the previous word");

            EditResult edit = await worker.InsertTextControlAsync(target, NativeTextControl.Tab, Token);
            edit = await worker.InsertTextControlAsync(edit.Target, NativeTextControl.LineBreak, Token);
            Assert(edit.Outcome.Selection.Focus is { Paragraph: 0, ScalarOffset: 5 }, "tabs and line breaks stay in the paragraph");

            edit = await worker.SetSelectionAsync(edit.Target, new(start, start), Token);
            edit = await worker.OverwriteTextAsync(edit.Target, "가나", Token);
            Assert(edit.Outcome.Selection.Focus.ScalarOffset == 2 && await TextAsync(edit.Target, 0, 5) == "가나 \t\n",
                "overwriting replaces the following characters");
            var next = start with { ScalarOffset = 2 };
            edit = await worker.SetSelectionAsync(edit.Target, new(next, next), Token);
            edit = await worker.BeginOverwriteCompositionAsync(edit.Target, Token);
            ulong composition = edit.Outcome.CompositionId ?? throw new Exception("overwrite composition");
            edit = await worker.UpdateCompositionAsync(edit.Target, composition, "다", Token);
            edit = await worker.CommitCompositionAsync(edit.Target, composition, Token);
            Assert(await TextAsync(edit.Target, 0, 5) == "가나다\t\n", "a composition can overwrite too");

            async Task<string> TextAsync(DocumentTarget at, uint from, uint to)
            {
                var range = new TextSelection(start with { ScalarOffset = from }, start with { ScalarOffset = to });
                EditResult selected = await worker.SetSelectionAsync(at, range, Token);
                return await worker.ReadAgentSelectionTextAsync(selected.Target, range, Token);
            }

            edit = await worker.PasteHtmlObjectsAsync(edit.Target,
                $"<table><tr><td>칸<img src=\"data:image/png;base64,{Pixel}\"></td><td>둘</td></tr></table>", Token);
            Assert(edit.Outcome.DocumentChanged && edit.Outcome.HistoryChanged, "a table with a picture is pasted as one edit");
            Assert((await worker.GetDocumentInfoAsync(edit.Target, Token)).Target == edit.Target, "the pasted document is current");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static void CheckClipboardHtml()
    {
        Assert(ClipboardHtml.HasObjects("<P><TABLE></TABLE>") && !ClipboardHtml.HasObjects("<p>tablet img</p>"),
            "objects are found by their tags");
        Assert(ClipboardHtml.IsUnreadableImageOnly("<!-- x --><div>&nbsp;<img src='https://example.com/a.png'></div>") &&
            !ClipboardHtml.IsUnreadableImageOnly("<p>글<img src='https://example.com/a.png'></p>") &&
            !ClipboardHtml.IsUnreadableImageOnly($"<img src=\"data:image/png;base64,{Pixel}\">") &&
            !ClipboardHtml.IsUnreadableImageOnly("<p></p>"), "a lone web picture is left to the clipboard bitmap");

        string folder = Directory.CreateTempSubdirectory("rhwp-paste-").FullName;
        try
        {
            string inside = Directory.CreateDirectory(Path.Combine(folder, "temp dir")).FullName;
            string picture = Path.Combine(inside, "그림 1.png"), outsider = Path.Combine(folder, "outside.png");
            File.WriteAllBytes(picture, Convert.FromBase64String(Pixel));
            File.Copy(picture, outsider);
            File.WriteAllText(Path.Combine(inside, "notes.png"), "not a picture");
            string Tag(string path) => $"<p>가<IMG width=3 SRC=\"{new Uri(path).AbsoluteUri}\" alt='x'>나</p>";

            Assert(ClipboardHtml.EmbedImages(Tag(picture), inside, 1 << 20) ==
                $"<p>가<IMG width=3 src=\"data:image/png;base64,{Pixel}\" alt='x'>나</p>", "a temporary picture is embedded");
            foreach (string kept in new[]
            {
                Tag(outsider), Tag(Path.Combine(inside, "..", "outside.png")), Tag(Path.Combine(inside, "notes.png")),
                Tag(Path.Combine(inside, "missing.png")), "<img src=\"file://server/share/a.png\">",
                "<img src=\"https://example.com/a.png\">", "<img alt=x>",
            })
                Assert(ClipboardHtml.EmbedImages(kept, inside, 1 << 20) == kept, "other addresses are left alone: " + kept);
            string small = Tag(picture);
            Assert(ClipboardHtml.EmbedImages(small, inside, Encoding.UTF8.GetByteCount(small) + 10) == small,
                "embedding stops at the size limit");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckPasswordFailures()
    {
        Assert(DocumentPassword.Classify(new InvalidOperationException("damaged (documentError)")) is null,
            "an ordinary failure does not ask for a password");
        Assert(DocumentPassword.AskAgain(PasswordFailure.Required, supplied: false, out string? first) && first is null,
            "the first question has no warning");
        Assert(DocumentPassword.AskAgain(PasswordFailure.Wrong, supplied: true, out string? again) && again is not null,
            "a wrong password is asked again");
        Assert(!DocumentPassword.AskAgain(PasswordFailure.Required, supplied: true, out _),
            "a format that cannot be decrypted is not asked again");
    }

    /// <summary>실제 암호 문서로 묻는 조건과 여는 경로를 확인한다.</summary>
    public static async Task RunPasswordFilesAsync(string samples)
    {
        foreach (string name in new[] { "HWP5-password-123456.hwpx", "hwp3-sample16-hwp5-2024-password-123456.hwp" })
        {
            string path = Path.Combine(samples, name);
            var worker = new NativeWorkerDispatcher();
            try
            {
                foreach ((string? password, PasswordFailure expected) in new (string?, PasswordFailure)[]
                    { (null, PasswordFailure.Required), ("틀림", PasswordFailure.Wrong) })
                {
                    try
                    {
                        await worker.OpenWithLocationAsync(path, Token, preferViewport: true, password: password);
                        throw new Exception("a protected file opened without its password: " + name);
                    }
                    catch (NativeRequestException error)
                    {
                        Assert(DocumentPassword.Classify(error) == expected, $"{name}: {expected} ({error.Message})");
                    }
                }
                OpenedDocument opened = await worker.OpenWithLocationAsync(path, Token, preferViewport: true, password: "123456");
                Assert(opened.Page.PageCount > 0, "the right password opens " + name);
            }
            finally
            {
                await worker.CloseAsync();
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Typing smoke: " + message);
    }
}
