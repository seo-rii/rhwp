using System.Text.Json;
using Rhwp.WinUI;

internal static class EditorSmoke
{
    public static async Task CheckBlankTabContractAsync()
    {
        EditorPreferences? migrated = JsonSerializer.Deserialize<EditorPreferences>("""{"Theme":2,"DefaultAgent":0}""");
        Assert(migrated is { TabPlacement: DocumentTabPlacement.BesideMenu, OpenDocumentsInTabs: true },
            "legacy settings place tabs beside the menu by default");
        var separateRow = EditorPreferences.Default with { TabPlacement = DocumentTabPlacement.BelowMenu };
        Assert(JsonSerializer.Deserialize<EditorPreferences>(JsonSerializer.Serialize(separateRow)) is
            { TabPlacement: DocumentTabPlacement.BelowMenu },
            "separate tab row survives serialization");
        var worker = new NativeWorkerDispatcher();
        CancellationToken token = CancellationToken.None;
        string file = Path.Combine(Path.GetTempPath(), $"rhwp-blank-tab-{Guid.NewGuid():N}.hwpx");
        try
        {
            var origin = new TextPosition(0, 0, 0, []);
            PageInfo blank = await worker.NewAsync(token);
            await worker.BeginEditAsync(blank.Target, new(origin, origin), token);
            Assert(!(await worker.GetDocumentInfoAsync(blank.Target, token)).IsDirty &&
                await worker.IsBlankNewDocumentAsync(blank.Target, token), "new tab starts clean and disposable");
            EditResult typed = await worker.ReplaceAsync(blank.Target, "한글", token);
            Assert((await worker.GetDocumentInfoAsync(typed.Target, token)).IsDirty &&
                !await worker.IsBlankNewDocumentAsync(typed.Target, token), "typed tab is dirty");
            EditResult undone = await worker.UndoAsync(typed.Target, token);
            NativeDocumentInfo clean = await worker.GetDocumentInfoAsync(undone.Target, token);
            Assert(!clean.IsDirty && clean.CanRedo && await worker.IsBlankNewDocumentAsync(undone.Target, token),
                "undoing to the initial blank clears the dirty indicator while retaining redo");
            EditResult redone = await worker.RedoAsync(undone.Target, token);
            Assert((await worker.GetDocumentInfoAsync(redone.Target, token)).IsDirty &&
                !await worker.IsBlankNewDocumentAsync(redone.Target, token), "redo protects the edited tab again");
            await worker.SetSelectionAsync(redone.Target, new(origin, origin), token);
            EditResult prefix = await worker.ReplaceAsync(redone.Target, "앞", token);
            EditResult remainingText = await worker.UndoAsync(prefix.Target, token);
            Assert((await worker.GetDocumentInfoAsync(remainingText.Target, token)).IsDirty &&
                !await worker.IsBlankNewDocumentAsync(remainingText.Target, token),
                "undo with the caret at zero keeps remaining content dirty");

            undone = await worker.UndoAsync(remainingText.Target, token);
            await File.WriteAllTextAsync(file, "invalid HWPX", token);
            await Reject(worker.OpenWithLocationAsync(file, token), "documentError");
            Assert((await worker.GetDocumentInfoAsync(undone.Target, token)).CanRedo &&
                await worker.IsBlankNewDocumentAsync(undone.Target, token), "failed open preserves the original blank tab");
            PreparedDocumentSave saved = await worker.PrepareSaveAsync(undone.Target, DocumentFormat.Hwpx, token);
            await File.WriteAllBytesAsync(file, saved.Bytes, token);
            await worker.AcknowledgeSaveAsync(saved);
            Assert(!await worker.IsBlankNewDocumentAsync(undone.Target, token), "saving a blank tab makes it a real file");

            blank = await worker.NewAsync(token);
            Assert(await worker.IsBlankNewDocumentAsync(blank.Target, token), "next new tab is disposable");
            OpenedDocument opened = await worker.OpenWithLocationAsync(file, token);
            Assert(!await worker.IsBlankNewDocumentAsync(opened.Page.Target, token), "opened empty file stays in its tab");
            RecoveredDocument restored = await worker.OpenRecoveryAsync(saved.Bytes, token);
            Assert(restored.Info.IsDirty && !await worker.IsBlankNewDocumentAsync(restored.Page.Target, token),
                "an empty recovery is still an unsaved document");
            await worker.BeginEditAsync(restored.Page.Target, new(origin, origin), token);
            EditResult recoveryEdit = await worker.ReplaceAsync(restored.Page.Target, "복구", token);
            EditResult recoveryUndo = await worker.UndoAsync(recoveryEdit.Target, token);
            Assert((await worker.GetDocumentInfoAsync(recoveryUndo.Target, token)).IsDirty,
                "undo to a recovered snapshot still requires a save");
            foreach (DocumentFormat format in Enum.GetValues<DocumentFormat>())
                await CheckSavedUndoAsync(format, token);
            Console.WriteLine("Blank tab: undo/redo, partial undo, failed open, save, open and recovery passed.");
        }
        finally
        {
            File.Delete(file);
            await worker.CloseAsync();
        }
    }

    private static async Task CheckSavedUndoAsync(DocumentFormat format, CancellationToken token)
    {
        var worker = new NativeWorkerDispatcher();
        string path = Path.Combine(Path.GetTempPath(), $"rhwp-savepoint-{Guid.NewGuid():N}.{format.ToString().ToLowerInvariant()}");
        var start = new TextPosition(0, 0, 0, []);
        var middle = start with { ScalarOffset = 1 };
        try
        {
            PageInfo page = await worker.NewAsync(token);
            await worker.BeginEditAsync(page.Target, new(start, start), token);
            EditResult first = await worker.ReplaceAsync(page.Target, "기존 문서", token);
            PreparedDocumentSave file = await worker.PrepareSaveAsync(first.Target, format, token);
            await File.WriteAllBytesAsync(path, file.Bytes, token);
            await worker.AcknowledgeSaveAsync(file);
            await worker.CloseDocumentAsync(token);

            page = await worker.OpenAsync(path, token);
            await worker.BeginEditAsync(page.Target, new(middle, middle), token);
            EditResult added = await worker.ReplaceAsync(page.Target, "추가", token);
            EditResult original = await worker.UndoAsync(added.Target, token);
            var originalInfo = await worker.GetDocumentInfoAsync(original.Target, token);
            Assert(!originalInfo.IsDirty && originalInfo.CanRedo &&
                (await worker.ReadImeEditContextAsync(original.Target, token)).Context.Text == "기존 문서",
                $"{format}: undo inside reopened text returns to the saved content");
            await worker.CloseDocumentAsync(token);

            page = await worker.OpenAsync(path, token);
            await worker.BeginEditAsync(page.Target, new(middle, middle), token);
            added = await worker.ReplaceAsync(page.Target, "가", token);
            file = await worker.PrepareSaveAsync(added.Target, format, token);
            EditResult later = await worker.ReplaceAsync(added.Target, "나", token);
            await File.WriteAllBytesAsync(path, file.Bytes, token);
            Assert((await worker.AcknowledgeSaveAsync(file)).Dirty, "newer edits survive delayed acknowledgement");
            EditResult saved = await worker.UndoAsync(later.Target, token);
            Assert(!(await worker.GetDocumentInfoAsync(saved.Target, token)).IsDirty, "undo returns to the published savepoint");
            var preedit = await worker.BeginCompositionAsync(saved.Target, token);
            ulong composition = preedit.Outcome.CompositionId!.Value;
            preedit = await worker.UpdateCompositionAsync(preedit.Target, composition, "ㅎ", token);
            Assert(!(await worker.GetDocumentInfoAsync(preedit.Target, token)).IsDirty, "IME preview preserves the savepoint");
            var cancelled = await worker.CancelCompositionAsync(preedit.Target, composition, token);
            Assert(!(await worker.GetDocumentInfoAsync(cancelled.Target, token)).IsDirty, "IME cancellation preserves the savepoint");
            var beforeSave = await worker.UndoAsync(cancelled.Target, token);
            Assert((await worker.GetDocumentInfoAsync(beforeSave.Target, token)).IsDirty, "undo before the savepoint is dirty");
            var backToSave = await worker.RedoAsync(beforeSave.Target, token);
            Assert(!(await worker.GetDocumentInfoAsync(backToSave.Target, token)).IsDirty, "redo to the savepoint is clean");
            var afterSave = await worker.RedoAsync(backToSave.Target, token);
            Assert((await worker.GetDocumentInfoAsync(afterSave.Target, token)).IsDirty, "redo past the savepoint is dirty");
            file = await worker.PrepareSaveAsync(afterSave.Target, format, token);
            saved = await worker.UndoAsync(afterSave.Target, token);
            beforeSave = await worker.UndoAsync(saved.Target, token);
            var branch = await worker.ReplaceAsync(beforeSave.Target, "다", token);
            Assert((await worker.GetDocumentInfoAsync(branch.Target, token)).IsDirty, "sibling of a saved edit is dirty");
            branch = await worker.ReplaceAsync(branch.Target, "라", token);
            await File.WriteAllBytesAsync(path, file.Bytes, token);
            Assert((await worker.AcknowledgeSaveAsync(file)).Dirty, "publishing an abandoned branch keeps its sibling dirty");

            page = await worker.NewAsync(token, discardChanges: true);
            await worker.BeginEditAsync(page.Target, new(start, start), token);
            first = await worker.ReplaceAsync(page.Target, "입력", token);
            file = await worker.PrepareSaveAsync(first.Target, format, token);
            Assert(!await worker.IsBlankNewDocumentAsync(first.Target, token), "a pending save still contains text");
            await File.WriteAllBytesAsync(path, file.Bytes, token);
            Assert(!(await worker.AcknowledgeSaveAsync(file)).Dirty, "checking a blank tab preserves the pending save");

            page = await worker.NewAsync(token);
            await worker.BeginEditAsync(page.Target, new(start, start), token);
            first = await worker.ReplaceAsync(page.Target, "입력", token);
            await worker.SetSelectionAsync(first.Target, new(start, start with { ScalarOffset = 2 }), token);
            var erased = await worker.ReplaceAsync(first.Target, "", token);
            Assert(await worker.IsBlankNewDocumentAsync(erased.Target, token) &&
                !(await worker.GetDocumentInfoAsync(erased.Target, token)).IsDirty,
                "removing all typed text leaves an unchanged untitled document disposable");
            await worker.CloseDocumentAsync(token);
        }
        finally
        {
            File.Delete(path);
            await worker.CloseAsync();
        }
    }

    public static async Task RunAsync(string publicForm)
    {
        await CheckBlankTabContractAsync();
        CheckPageEditOffsets();
        AccessibilitySmoke.CheckContract();
        await CheckSavedHistoryAsync();
        var worker = new NativeWorkerDispatcher();
        CancellationToken token = CancellationToken.None;
        try
        {
            PageInfo form = await worker.OpenAsync(publicForm, token);
            var applicant = new TextPosition(0, 1, 3, [new(0, 1, 1), new(0, 3, 0)]);
            TextHit hit = await HitAtCaret(worker, form, applicant, token);
            Assert(hit.Position.Paragraph == applicant.Paragraph &&
                hit.Position.CellPath.SequenceEqual(applicant.CellPath) &&
                hit.Position.ScalarOffset == applicant.ScalarOffset, "public form applicant hit-test address");
            PageCaret clicked = hit.Caret ?? throw new InvalidOperationException("Missing applicant caret.");
            PageCaret? paragraphStart = await worker.CaretAsync(form.Target, applicant with { ScalarOffset = 0 }, token);
            InlineEditorPlacement placement = InlineEditorPlacement.Create(form, clicked, paragraphStart, 2, 480, 360)
                ?? throw new InvalidOperationException("Missing inline position for the applicant cell.");
            Assert(placement.Left >= 0 && placement.Left + placement.Width <= form.Width * 2 &&
                placement.Width <= 480 && placement.FitTop(form.Height * 2, 150) + 150 <= form.Height * 2,
                "nested text overlay fits the zoomed page and viewport");
            Assert(InlineEditorPlacement.Create(form, clicked with { Page = clicked.Page + 1 }, paragraphStart,
                2, 480, 360) is null, "inline overlay rejects a caret on a different page");
            var keyboardCaret = clicked with { X = 110, Y = 120, Height = 14 };
            Assert(InlineEditorPlacement.IsCaretVisible(keyboardCaret, 2, 200, 230, 80, 60),
                "F2 can reuse a caret in the zoomed viewport");
            Assert(!InlineEditorPlacement.IsCaretVisible(keyboardCaret, 2, 200, 280, 80, 60),
                "F2 ignores the previous caret after scrolling down");
            DocumentAutomationSnapshot formText = await ReadAutomation(worker, form, token);
            var dates = formText.Paragraphs.Where(node => node.Text == "생년월일" && node.CellPath.Count == 2).ToArray();
            Assert(dates.Length == 2 && dates[0].CellPath[1].TableKey != dates[1].CellPath[1].TableKey &&
                dates.All(node => node.TextComplete && node.CellPath[1] is { RowSpan: > 0, ColumnSpan: > 0 }),
                "applicant and child labels retain separate nested cell addresses and grid metadata");

            PageInfo blank = await worker.NewAsync(token);
            var start = new TextPosition(0, 0, 0, []);
            NativeDocumentInfo editor = await worker.BeginEditAsync(blank.Target, new(start, start), token);
            Assert(editor.Editing && editor.Target == blank.Target, "no document mutation on BeginEdit");
            EditResult seeded = await worker.ReplaceAsync(editor.Target, "가😀나", token);
            Assert(seeded.Outcome.Selection.Focus.ScalarOffset == 3, "insertion counts Unicode scalars");
            PageInfo page = await worker.GetPageAsync(blank with { Target = seeded.Target }, 0, token);
            var beforeEmoji = start with { ScalarOffset = 1 };
            var afterEmoji = start with { ScalarOffset = 2 };
            hit = await HitAtCaret(worker, page, afterEmoji, token);
            Assert(hit.Position.ScalarOffset == 2 && hit.Position.CellPath.Length == 0, "emoji hit results use scalars");

            EditResult selected = await worker.SetSelectionAsync(seeded.Target, new(afterEmoji, beforeEmoji), token);
            Assert(selected.Target == seeded.Target && !selected.Outcome.DocumentChanged,
                "selection preserves revision");
            ImeEditContext context = await worker.ReadImeEditContextAsync(selected.Target, token);
            Assert(context.Context.Text == "가😀나" && context.Context.SelectedText == "😀" &&
                context.Context.CursorScalar == 1 && context.Context.AnchorScalar == 2 &&
                context.FontGeneration == editor.FontGeneration && context.Revision == selected.Target.Revision,
                "typed reversed selection and native IME stamps");

            await Reject(worker.CommitImeAsync(selected.Target, context,
                new(new(2, 3), "한"), null, token), "surrogate pair");
            ImeReplacement replacement = PageEditText.Difference(context.Context.Text, "가한나")
                ?? throw new InvalidOperationException("Missing inline text delta.");
            Assert(replacement.Range == new Utf16Range(1, 3), "inline edit changes only the affected scalar");
            EditResult committed = await worker.CommitImeAsync(selected.Target, context,
                replacement, PageEditText.Selection("가한나", 2, 0), token);
            Assert(committed.Outcome.DocumentChanged && committed.Outcome.HistoryChanged &&
                committed.Outcome.Selection.Focus.ScalarOffset == 2, "one UTF-16 IME commit");
            Assert((await worker.ReadImeEditContextAsync(committed.Target, token)).Context.Text == "가한나",
                "same logical character replaced");
            await Reject(worker.ReadImeEditContextAsync(selected.Target, token), "staleRevision");
            await Reject(worker.GetAutomationDocumentAsync(page, token), "staleRevision");
            DocumentAutomationSnapshot editedText = await ReadAutomation(worker, page with { Target = committed.Target }, token);
            Assert(editedText.Paragraphs.Single().Text == "가한나", "accessibility shows the committed revision");

            NativeDocumentInfo editedVersion = await worker.GetDocumentInfoAsync(committed.Target, token);
            Assert(editedVersion.CanUndo && !editedVersion.CanRedo && editedVersion.IsDirty,
                "toolbar and dirty state come from the exact native revision");
            EditResult undone = await worker.UndoAsync(committed.Target, token);
            Assert((await worker.GetDocumentInfoAsync(undone.Target, token)).CanRedo, "redo available after undo");
            ImeEditContext restored = await worker.ReadImeEditContextAsync(undone.Target, token);
            Assert(restored.Context.Text == "가😀나" && restored.Context.SelectedText == "😀",
                "undo restores text and backwards selection");
            DocumentAutomationSnapshot restoredText = await ReadAutomation(worker, page with { Target = undone.Target }, token);
            Assert(restoredText.Paragraphs.Single().Text == "가😀나", "accessibility preserves surrogate pairs after undo");
            EditResult redone = await worker.RedoAsync(undone.Target, token);
            Assert((await worker.ReadImeEditContextAsync(redone.Target, token)).Context.Text == "가한나",
                "redo restores committed text");
            await Reject(worker.OpenAsync(publicForm, token), "변경 사항");
            await Reject(worker.CloseDocumentAsync(token), "변경 사항");
            string corrupt = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(corrupt, "invalid HWP", token);
                await Reject(worker.OpenAsync(corrupt, token, discardChanges: true), "documentError");
                Assert((await worker.ReadImeEditContextAsync(redone.Target, token)).Context.Text == "가한나",
                    "failed replacement retains the previous dirty document at the same target");
            }
            finally
            {
                File.Delete(corrupt);
            }
            await worker.CloseDocumentAsync(token, discardChanges: true);
            Assert((await worker.OpenAsync(publicForm, token)).Target != form.Target, "file reopen after explicit discard");
            Console.WriteLine("Editor ABI: public leaf hit-test; scalar selection; UTF-16 IME; undo/redo; dirty close guard.");
            Console.WriteLine("Accessibility ABI: nested cell paths and spans; committed Unicode; stale revision rejection.");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    internal static async Task CheckSavedHistoryAsync()
    {
        var worker = new NativeWorkerDispatcher();
        string path = Path.GetTempFileName();
        CancellationToken token = CancellationToken.None;
        var origin = new TextPosition(0, 0, 0, []);
        async Task<bool> Dirty(EditResult edit) =>
            (await worker.GetDocumentInfoAsync(edit.Target, token)).IsDirty;
        async Task<DocumentSaveStatus> Publish(PreparedDocumentSave save)
        {
            await File.WriteAllBytesAsync(path, save.Bytes, token);
            return await worker.AcknowledgeSaveAsync(save);
        }

        try
        {
            PageInfo page = await worker.NewAsync(token);
            await worker.BeginEditAsync(page.Target, new(origin, origin), token);
            EditResult first = await worker.ReplaceAsync(page.Target, "가", token);
            PreparedDocumentSave checkpoint = await worker.PrepareSaveAsync(first.Target, DocumentFormat.Hwpx, token);
            EditResult newer = await worker.ReplaceAsync(first.Target, "나", token);
            Assert(!await worker.IsBlankNewDocumentAsync(newer.Target, token),
                "a blank probe must not supersede a pending save");
            Assert((await Publish(checkpoint)).Dirty, "delayed acknowledgement leaves later content dirty");

            EditResult saved = await worker.UndoAsync(newer.Target, token);
            Assert(!await Dirty(saved), "undo reaches the exact published savepoint");
            EditResult noOp = await worker.ReplaceAsync(saved.Target, "", token);
            Assert(!noOp.Outcome.HistoryChanged && !await Dirty(noOp), "a no-op does not move the savepoint");
            EditResult older = await worker.UndoAsync(noOp.Target, token);
            Assert(await Dirty(older), "undo before the published savepoint is dirty");
            saved = await worker.RedoAsync(older.Target, token);
            Assert(!await Dirty(saved), "redo reaches the exact published savepoint");
            newer = await worker.RedoAsync(saved.Target, token);
            Assert(await Dirty(newer), "redo past the published savepoint is dirty");

            PreparedDocumentSave cancelled = await worker.PrepareSaveAsync(newer.Target, DocumentFormat.Hwpx, token);
            Assert((await worker.CancelSaveAsync(cancelled)).Dirty, "cancelling a token does not save its content");
            saved = await worker.UndoAsync(newer.Target, token);
            Assert(!await Dirty(saved), "cancellation preserves the prior savepoint");
            newer = await worker.RedoAsync(saved.Target, token);
            PreparedDocumentSave abandoned = await worker.PrepareSaveAsync(newer.Target, DocumentFormat.Hwpx, token);
            saved = await worker.UndoAsync(newer.Target, token);
            EditResult sibling = await worker.ReplaceAsync(saved.Target, "다", token);
            Assert((await Publish(abandoned)).Dirty && await Dirty(sibling),
                "a new branch at the same history depth is not the saved branch");
            EditResult noRedo = await worker.RedoAsync(sibling.Target, token);
            Assert(!noRedo.Outcome.HistoryChanged && await Dirty(noRedo), "no-op redo does not reconcile a discarded savepoint");
        }
        finally
        {
            File.Delete(path);
            await worker.CloseAsync();
        }
    }

    private static async Task<DocumentAutomationSnapshot> ReadAutomation(NativeWorkerDispatcher worker, PageInfo page,
        CancellationToken token) => await worker.GetAutomationDocumentAsync(page, token)
        ?? throw new InvalidOperationException("The native worker does not provide accessibility snapshots.");

    private static void CheckPageEditOffsets()
    {
        Assert(PageEditText.Utf16Offset("가😀나", 2) == 3, "offset before the last scalar");
        Assert(PageEditText.Difference("같음", "같음") is null, "unchanged inline text");
        Assert(PageEditText.Difference("가😀나", "가😁나") ==
            new ImeReplacement(new(1, 3), "😁"), "shared high surrogate");
        Assert(PageEditText.Difference("😀!", "\U0001FA00!") ==
            new ImeReplacement(new(0, 2), "\U0001FA00"), "shared low surrogate");
        Assert(PageEditText.Difference("문단", "문단 이름") ==
            new ImeReplacement(new(2, 2), " 이름"), "append");
        Assert(PageEditText.Difference("문단 이름", "문단") ==
            new ImeReplacement(new(2, 5), ""), "delete");
        Assert(PageEditText.Differences("abcdefghijklmno", "XbcdefghijklmnY").SequenceEqual(
            [new ImeReplacement(new(0, 1), "X"), new ImeReplacement(new(14, 15), "Y")]),
            "separate edits retain the untouched formatted span");
        Assert(PageEditText.Differences("가😀나😁다", "한😀나😁마").SequenceEqual(
            [new ImeReplacement(new(0, 1), "한"), new ImeReplacement(new(6, 7), "마")]),
            "unchanged supplementary characters retain their UTF-16 range");
        Assert(PageEditText.Selection("가😀나", 2, 0) is null &&
            PageEditText.Selection("가😀나", 1, 2) == new Utf16Selection(1, 3),
            "TextBox selection must remain on UTF-16 boundaries");
    }

    private static async Task<TextHit> HitAtCaret(NativeWorkerDispatcher worker, PageInfo page,
        TextPosition position, CancellationToken token)
    {
        PageCaret caret = await worker.CaretAsync(page.Target, position, token)
            ?? throw new InvalidOperationException("Missing real caret geometry.");
        return await worker.HitTestAsync(page, caret.X, caret.Y + caret.Height / 2, token)
            ?? throw new InvalidOperationException("No text hit at caret.");
    }

    private static async Task Reject(Task request, string message)
    {
        try
        {
            await request;
            throw new Exception("Expected editor request rejection: " + message);
        }
        catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal))
        {
        }
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException("Editor ABI: " + label);
    }
}
