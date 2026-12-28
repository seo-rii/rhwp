using Rhwp.WinUI;

/// <summary>쪽 위에서 고치는 머리말·꼬리말과 각주·미주의 앱 쪽 계약.</summary>
internal static class StorySmoke
{
    private static readonly CancellationToken Token = CancellationToken.None;

    public static async Task RunAsync()
    {
        var worker = new NativeWorkerDispatcher();
        try
        {
            Assert(await worker.SupportsStoryTextAsync(Token), "the engine reports direct story editing");
            PageInfo page = await worker.NewAsync(Token);
            var start = new TextPosition(0, 0, 0, []);
            await worker.BeginEditAsync(page.Target, new(start, start), Token);
            DocumentTarget target = (await worker.ReplaceAsync(page.Target, "본문", Token)).Target;
            PageInfo Current() => page with { Target = target };

            EditResult opened = await worker.OpenHeaderFooterAsync(Current(), isHeader: true, applyTo: null, Token);
            target = opened.Target;
            TextPosition header = opened.Outcome.Selection.Focus;
            Assert(header.CellPath.Length == 1 && opened.Outcome.HistoryChanged, "opening a missing header creates it");
            target = (await worker.ReplaceAsync(target, "머리말", Token)).Target;
            PageCaret caret = await worker.CaretAsync(target, header with { ScalarOffset = 3 }, Token, page: 0) ??
                throw new Exception("header caret");
            Assert(caret.Story is { Kind: NativeStoryKind.Header, Section: 0, ApplyTo: 0, PathLength: 1, IsHeaderFooter: true } story &&
                story.Scope == "머리말 · 1구역 · 양쪽" && !story.IsNested(header), "the caret names the header it is in");
            var typed = new TextSelection(header, header with { ScalarOffset = 3 });
            SelectionRectangle[] marks = await worker.GetSelectionRectanglesAsync(Current(), typed, Token, storyPage: 0);
            Assert(marks is [{ Page: 0, Bounds.Width: > 0 }], "a header range is drawn on the edited page");

            double middle = caret.Y + caret.Height / 2;
            TextHit? inside = await worker.HitTestAsync(Current(), caret.X + 1, middle, Token, headerFooter: true);
            Assert(inside is { Position.CellPath.Length: 1, Position.ScalarOffset: 3, Caret.Story.Kind: NativeStoryKind.Header },
                "pressing the header area reaches its text");
            TextHit? outside = await worker.HitTestAsync(Current(), caret.X + 1, middle, Token);
            Assert(outside is { Position.CellPath.Length: 0, Caret.Story: null }, "an ordinary press stays in the body");
            TextHit? dragged = await worker.HitTestAsync(Current(), caret.X + 1, page.Height / 2, Token, within: header);
            Assert(dragged is { Position.CellPath.Length: 1 }, "a drag that starts in the header stays there");

            target = (await worker.EditStoryAsync(target, new { kind = "insertField", field = "pageNumber" }, Token)).Target;
            target = (await worker.ExecuteEditCommandAsync(target, NativeEditKey.SplitParagraph, Token)).Edit.Target;
            Assert((await worker.GetHeaderFooterAsync(Current(), true, Token)).Paragraphs.Length == 2,
                "a header holds several paragraphs");
            Assert(await worker.FindHeaderFooterPageAsync(Current(), 0, true, forward: true, Token) is null,
                "one page has no next header");

            EditResult left = await worker.EditStoryAsync(target, new { kind = "leave" }, Token);
            target = left.Target;
            Assert(left.Outcome.Selection.Focus.CellPath.Length == 0 && !left.Outcome.HistoryChanged,
                "leaving returns to the body without an edit");

            foreach (bool endnote in new[] { false, true })
            {
                var end = start with { ScalarOffset = 2 };
                target = (await worker.SetSelectionAsync(target, new(end, end), Token)).Target;
                EditResult inserted = await worker.EditStoryAsync(target, new { kind = "insertNote", endnote }, Token);
                target = inserted.Target;
                TextPosition note = inserted.Outcome.Selection.Focus;
                NativeStoryKind kind = endnote ? NativeStoryKind.Endnote : NativeStoryKind.Footnote;
                target = (await worker.ReplaceAsync(target, "주석", Token)).Target;
                PageCaret at = await worker.CaretAsync(target, note, Token) ?? throw new Exception("note caret");
                Assert(at.Story?.Kind == kind, "an inserted note takes the caret");
                left = await worker.EditStoryAsync(target, new { kind = "leave" }, Token);
                target = left.Target;
                Assert(await worker.FindNoteAsync(target, left.Outcome.Selection.Focus, Token) == kind,
                    "leaving a note lands beside its number");
                target = (await worker.EditStoryAsync(target, new { kind = "openNote" }, Token)).Target;
                target = (await worker.EditStoryAsync(target, new { kind = "deleteNote" }, Token)).Target;
                Assert(await worker.FindNoteAsync(target, end, Token) is null, "a deleted note takes its number away");
            }

            var hide = new NativePageHide(true, false, false, false, false, true);
            target = (await worker.EditStoryAsync(target, new { kind = "setPageHide", page = 0, hide }, Token)).Target;
            Assert(await worker.GetPageHideAsync(Current(), Token) == hide, "page hiding is read back");
            target = (await worker.EditStoryAsync(target,
                new { kind = "deleteHeaderFooter", section = 0, isHeader = true, applyTo = 0 }, Token)).Target;
            Assert((await worker.GetHeaderFooterAsync(Current(), true, Token)).Paragraphs is [{ Text: "" }],
                "a deleted header reads as empty");
            Console.WriteLine("Story editing: header text, fields, notes, and page hiding verified.");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("Story editing smoke failed: " + message);
    }
}
