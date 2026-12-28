using Rhwp.WinUI;

/// <summary>링크·책갈피·누름틀과 문장 안 수식, 도형 종류의 앱 쪽 계약.</summary>
internal static class ReferenceSmoke
{
    private static readonly CancellationToken Token = CancellationToken.None;

    public static async Task RunAsync()
    {
        CheckReferenceText();
        CheckShapeChoices();

        var worker = new NativeWorkerDispatcher();
        try
        {
            Assert(await worker.SupportsReferenceEditingAsync(Token), "the engine reports reference editing");
            PageInfo page = await worker.NewAsync(Token);
            DocumentTarget target = page.Target;
            await worker.BeginEditAsync(target, Caret(0), Token);

            async Task<TextPosition> Refer(object action)
            {
                EditResult edit = await worker.EditReferenceAsync(target, action, Token);
                Assert(edit.Outcome.DocumentChanged && edit.Outcome.HistoryChanged, "a reference edit is one undo step");
                target = edit.Target;
                return edit.Outcome.Selection.Focus;
            }

            // 링크: 글과 함께 넣고, 고치고, 글은 남긴 채 지운다.
            await Refer(new { kind = "insertLink", destination = new { url = "https://example.com" }, text = "누리집" });
            NativeDocumentLink? link = await worker.FindLinkAsync(target, At(1), Token);
            Assert(link is { Text: "누리집", Url: "https://example.com", Bookmark: null, Destination: NativeLinkKind.Web } &&
                link.Selection.Focus.ScalarOffset == 3, "a link is found inside its text");
            await Refer(new { kind = "updateLink", position = At(1), fieldId = link!.FieldId,
                destination = new { url = "mailto:a@example.com" }, text = (string?)null });
            link = await worker.FindLinkAsync(target, At(1), Token);
            Assert(link is { Text: "누리집", Destination: NativeLinkKind.Mail }, "a link keeps its text when only the address changes");
            await Refer(new { kind = "removeLink", position = At(1), fieldId = link!.FieldId });
            Assert(await worker.FindLinkAsync(target, At(1), Token) is null, "a removed link is gone");

            // 책갈피: 목록이 준 자리를 그대로 돌려주어 고치고 지운다.
            await Refer(new { kind = "insertBookmark", name = "자리" });
            NativeBookmark mark = (await worker.GetBookmarksAsync(target, Token)).Single();
            Assert(mark is { Name: "자리", Block: false, Selection: not null }, "a bookmark reports where it is");
            await Refer(new { kind = "renameBookmark", place = mark.Place, control = mark.Control, name = "새 자리" });
            mark = (await worker.GetBookmarksAsync(target, Token)).Single();
            Assert(mark.Name == "새 자리", "a bookmark is renamed");
            await Refer(new { kind = "deleteBookmark", place = mark.Place, control = mark.Control });
            Assert((await worker.GetBookmarksAsync(target, Token)).Length == 0, "a bookmark is deleted");

            // 누름틀: 넣고, 여럿을 한꺼번에 채우고, 고치고 지운다.
            var properties = new NativeFieldProperties("이름", "이름을 쓰세요", "도움말", true);
            target = (await worker.SetSelectionAsync(target, Caret(0), Token)).Target;
            await Refer(new { kind = "insertField", field = properties });
            NativeFilledField field = (await worker.GetFieldsAsync(target, Token)).Single();
            NativeFormField? found = await worker.FindFieldAsync(target, At(0), Token);
            Assert(found is { Empty: true } && found.Properties == properties && found.FieldId == field.FieldId,
                "an empty field shows its guide");
            await Refer(new { kind = "fillFields", values = new[] { new NativeFieldValue(field.FieldId, "홍길동") } });
            field = (await worker.GetFieldsAsync(target, Token)).Single();
            Assert(field is { Name: "이름", Guide: "이름을 쓰세요", Value: "홍길동" }, "a field keeps the filled value");
            await Refer(new { kind = "updateField", fieldId = field.FieldId, field = properties with { Name = "성명" } });
            Assert((await worker.FindFieldAsync(target, At(1), Token))?.Properties.Name == "성명", "a field is renamed");
            await Refer(new { kind = "removeField", position = At(1) });
            Assert((await worker.GetFieldsAsync(target, Token)).Length == 0, "a field is removed");

            try
            {
                await worker.EditReferenceAsync(target, new { kind = "insertBookmark", name = "" }, Token);
                throw new Exception("Reference smoke: an empty name was accepted");
            }
            catch (NativeRequestException error)
            {
                Assert(error.Code == "invalidArgument", "an empty bookmark name is refused");
            }

            target = (await worker.SetSelectionAsync(target, Caret(1), Token)).Target;
            EditResult equation = await worker.InsertEquationAsync(target, "x over 2", 1000, null, Token, inline: true);
            Assert(equation.Outcome.Selection.Focus is { Paragraph: 0, ScalarOffset: 1, InlineAffinity: 1 },
                "an inline equation stays in its sentence");
            EditResult box = await worker.InsertDrawingShapeAsync(equation.Target, NativeDrawingShape.TextBox, 14400, 7200, Token);
            Assert(box.Outcome.Selection.Focus.CellPath.Length == 1, "the caret enters a new text box");
            EditResult written = await worker.ReplaceAsync(box.Target, "상자 속 누리집", Token);
            Assert(await worker.CanSearchAsync(Token) &&
                (await worker.SearchAsync(written.Target, "상자 속", false, Token)).Matches is
                    [{ Selection.Focus.CellPath.Length: 1 }],
                "searching reaches the text box");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static void CheckReferenceText()
    {
        Assert(ReferenceText.CompleteAddress(" www.example.com ") == "https://www.example.com" &&
            ReferenceText.CompleteAddress("someone@example.com") == "mailto:someone@example.com" &&
            ReferenceText.CompleteAddress("https://example.com/@a") == "https://example.com/@a" &&
            ReferenceText.CompleteAddress("@example") == "@example", "short addresses are completed");
        Assert(ReferenceText.Fits("이름", 6) && !ReferenceText.Fits("이름표", 6) && !ReferenceText.Fits(" ", 6) &&
            !ReferenceText.Fits("이\n름", 16) && ReferenceText.Fits("", 6, allowEmpty: true), "names are measured in UTF-8");
    }

    private static void CheckShapeChoices()
    {
        Assert(new NativeShapeLimits(1, 2).Choices.Count() == 3, "an older engine offers three shapes");
        Assert(new NativeShapeLimits(1, 2, AllKinds: true).Choices.Select(choice => choice.Kind).Order()
            .SequenceEqual(Enum.GetValues<NativeDrawingShape>()), "every shape has a menu label");
    }

    private static TextPosition At(uint offset) => new(0, 0, offset, []);
    private static TextSelection Caret(uint offset) => new(At(offset), At(offset));

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Reference smoke: " + message);
    }
}
