using System.Text.Json.Nodes;
using Rhwp.WinUI;

/// <summary>표 도구·개체 정렬·스타일·번호·메모·구역 설정의 앱 쪽 계약.</summary>
internal static class EditingToolsSmoke
{
    private static readonly CancellationToken Token = CancellationToken.None;

    public static async Task RunAsync()
    {
        CheckFormulaText();
        CheckListFormats();
        CheckChartTable();
        CheckPropertyDraft();

        var worker = new NativeWorkerDispatcher();
        try
        {
            Assert(await worker.ReadEditingToolsAsync(Token) == new NativeEditingTools(true, true, true, true, true),
                "the engine reports every editing tool");
            await CheckTablesAsync(worker);
            await CheckObjectsAsync(worker);
            await CheckStylesAsync(worker);
            await CheckMemosAsync(worker);
            await CheckSectionsAsync(worker);
        }
        finally
        {
            await worker.CloseAsync();
        }
    }

    private static async Task<DocumentTarget> BeginAsync(NativeWorkerDispatcher worker, string text = "")
    {
        DocumentTarget target = (await worker.NewAsync(Token, discardChanges: true)).Target;
        await worker.BeginEditAsync(target, Caret(0), Token);
        return text.Length == 0 ? target : (await worker.ReplaceAsync(target, text, Token)).Target;
    }

    private static DocumentTarget Changed(EditResult edit)
    {
        Assert(edit.Outcome.DocumentChanged && edit.Outcome.HistoryChanged, "an edit is one undo step");
        return edit.Target;
    }

    private static async Task CheckTablesAsync(NativeWorkerDispatcher worker)
    {
        DocumentTarget target = await BeginAsync(worker);
        EditResult made = await worker.CreateTableAsync(target, 2, 3, Token);
        target = made.Target;
        TextPosition first = made.Outcome.Selection.Focus;
        TextPosition Cell(uint cell) => first with { CellPath = [first.CellPath[^1] with { Cell = cell }] };
        foreach ((uint cell, string value) in new[] { (0u, "1200"), (1u, "34") })
        {
            target = (await worker.SetSelectionAsync(target, new(Cell(cell), Cell(cell)), Token)).Target;
            target = Changed(await worker.ReplaceAsync(target, value, Token));
        }

        TextSelection sum = new(Cell(2), Cell(2));
        string format = TableFormulaText.Format(0, thousands: true);
        NativeFormulaPreview preview = await worker.PreviewFormulaAsync(target, Cell(2), "=SUM(left)", format, Token);
        Assert(preview is { Text: "1,234", Error: null }, "a formula is previewed before it is written");
        preview = await worker.PreviewFormulaAsync(target, Cell(2), "=NOTHING(left)", format, Token);
        Assert(preview is { Text: null, Error.Length: > 0 }, "a wrong formula reports why");
        target = Changed(await worker.EditTableToolsAsync(target, sum, false,
            new { kind = "setFormula", formula = "=SUM(left)", format }, Token));
        NativeCellFormula? formula = await worker.GetCellFormulaAsync(target, Cell(2), Token);
        Assert(formula is { Formula: "=SUM(left)", Text: "1,234" } && TableFormulaText.ReadFormat(formula.Format) == (0, true),
            "a cell keeps its formula");
        Assert(await worker.GetCellFormulaAsync(target, Cell(0), Token) is null, "a plain cell has no formula");

        EditResult copied = await worker.EditTableToolsAsync(target, new(Cell(0), Cell(2)), false, new { kind = "copyTransposed" }, Token);
        Assert(!copied.Outcome.DocumentChanged, "copying does not change the document");
        EditResult even = await worker.EditTableToolsAsync(copied.Target, sum, true, new { kind = "equalizeWidths" }, Token);
        Assert(!even.Outcome.HistoryChanged, "columns that are already even leave no undo step");
        EditResult split = await worker.EditTableToolsAsync(even.Target, new(Cell(3), Cell(3)), false, new { kind = "split" }, Token);
        Assert(split.Outcome.Selection.Focus.Paragraph != first.Paragraph, "the second table is a new paragraph");
        Changed(split);
    }

    private static async Task CheckObjectsAsync(NativeWorkerDispatcher worker)
    {
        PageInfo page = await worker.NewAsync(Token, discardChanges: true);
        await worker.BeginEditAsync(page.Target, Caret(0), Token);
        DocumentTarget target = (await worker.ReplaceAsync(page.Target, "앞", Token)).Target;
        for (int shape = 0; shape < 2; shape++)
        {
            target = (await worker.SetSelectionAsync(target, Caret(0), Token)).Target;
            target = Changed(await worker.InsertDrawingShapeAsync(target, NativeDrawingShape.Rectangle, 7200, 3600, Token));
        }

        async Task<NativePictureAddress[]> Shapes()
        {
            var found = new List<NativePictureAddress>();
            for (uint paragraph = 0; paragraph < 3; paragraph++)
            for (uint control = 0; control < 6; control++)
            {
                try
                {
                    var address = new NativePictureAddress(0, paragraph, control);
                    NativeObjectState state = await worker.GetObjectStateAsync(target, address, Token);
                    if (state is { CanOrder: true } && !state.CanUngroup)
                        found.Add(address);
                }
                catch (NativeRequestException) { }
            }
            return [.. found];
        }
        NativePictureAddress[] shapes = await Shapes();
        Assert(shapes.Length == 2, "both shapes report what can be done with them");
        var layout = new NativeCaptionLayout(NativeCaptionSide.Top, NativeCaptionAlign.Center, 8504, 850);
        (EditResult edit, _) = await worker.ArrangeObjectsAsync(target, new { kind = "setCaption", @object = shapes[0], layout }, Token);
        target = Changed(edit);
        NativeCaption? caption = (await worker.GetObjectStateAsync(target, shapes[0], Token)).Caption;
        Assert(caption?.Layout == layout && caption.Start.CellPath.Length == 1, "a caption keeps its place and has a text position");
        target = (await worker.SetSelectionAsync(target, new(caption!.Start, caption.Start), Token)).Target;
        target = Changed(await worker.ReplaceAsync(target, "설명", Token));
        Assert((await worker.GetObjectStateAsync(target, shapes[0], Token)).Caption?.Text.Contains("설명") == true, "a caption is typed in place");
        (edit, _) = await worker.ArrangeObjectsAsync(target, new { kind = "removeCaption", @object = shapes[0] }, Token);
        target = Changed(edit);
        (edit, NativePictureAddress? group) = await worker.ArrangeObjectsAsync(target, new { kind = "group", objects = shapes }, Token);
        target = Changed(edit);
        Assert(group is not null && await worker.GetObjectStateAsync(target, group, Token) is { CanUngroup: true, CanCaption: false, Caption: null },
            "a group says where it went");
        NativeDrawingShapeObject? drawn = null;
        for (double y = 0; drawn is null && y < 800; y += 10)
            drawn = (await worker.GetDrawingObjectAtAsync(page with { Target = target }, 150, y, includePictures: false, Token))?.Shape;
        Assert(drawn is { ShapeType: "group" } && (drawn.Address.Paragraph, drawn.Address.Control) == (group!.Paragraph, group.Control),
            "a click finds the whole group");
        (edit, _) = await worker.ArrangeObjectsAsync(target, new { kind = "ungroup", @object = group }, Token);
        target = Changed(edit);
        shapes = await Shapes();
        Assert(shapes.Length == 2, "ungrouping gives both shapes back");
        Assert((await worker.GetObjectStateAsync(target, shapes[1], Token)).CanDelete, "a shape can be deleted");
        (edit, _) = await worker.ArrangeObjectsAsync(target, new { kind = "delete", @object = shapes[1] }, Token);
        target = Changed(edit);
        Assert((await Shapes()).Length == 1, "only the chosen shape is deleted");
    }

    private static async Task CheckStylesAsync(NativeWorkerDispatcher worker)
    {
        DocumentTarget target = await BeginAsync(worker, "첫 문단");
        int before = (await worker.GetStylesAsync(target, Token)).Length;
        target = Changed(await worker.EditStyleAsync(target, new { kind = "create", name = "내 양식", englishName = "Mine",
            characterStyle = false, character = new { bold = true }, paragraph = new { alignment = "center" } }, Token));
        NativeStyle style = (await worker.GetStylesAsync(target, Token))[^1];
        Assert(style.Id == before && style is { Name: "내 양식", EnglishName: "Mine", CharacterStyle: false }, "a style is listed");
        JsonObject shape = await worker.GetStyleShapeAsync(target, style.Id, Token);
        Assert(shape["character"]!["bold"]!.GetValue<bool>() && shape["paragraph"]!["alignment"]!.GetValue<string>() == "center",
            "a style reads back its shapes");
        target = Changed(await worker.EditStyleAsync(target, new { kind = "delete", id = style.Id }, Token));

        // 번호 모양을 만들어 쓰고, 수준을 바꾸고, 다시 읽는다.
        NativeNumberingLevel[] levels = ListFormats.FromPreset(0);
        target = Changed(await worker.EditStyleAsync(target, new { kind = "defineNumbering", levels }, Token));
        NativeListDefinitions lists = await worker.GetListDefinitionsAsync(target, Token);
        Assert(ListFormats.Summary(lists.Numberings[^1].Levels) == ListFormats.Summary(levels), "a numbering reads back its levels");
        target = Changed(await worker.EditStyleAsync(target, new { kind = "changeLevel", down = true }, Token));
        target = Changed(await worker.EditStyleAsync(target, new { kind = "restartNumbering", restart = new { kind = "new", start = 3 } }, Token));

        // 모양 복사: 굵은 글의 모양을 다른 글에 옮긴다.
        TextSelection head = new(At(0), At(1)), tail = new(At(2), At(4));
        target = (await worker.SetSelectionAsync(target, head, Token)).Target;
        target = Changed(await worker.FormatTextShapeAsync(target, head, false, paragraph: false, new JsonObject { ["bold"] = true }, Token));
        EditResult copied = await worker.CopyFormatAsync(target, At(1), Token);
        Assert(!copied.Outcome.DocumentChanged && !copied.Outcome.HistoryChanged, "copying a format leaves the document alone");
        target = (await worker.SetSelectionAsync(copied.Target, tail, Token)).Target;
        target = Changed(await worker.PasteFormatAsync(target, tail, false, Token));
        Assert(!(await worker.PasteFormatAsync(target, tail, false, Token)).Outcome.DocumentChanged, "the same format changes nothing");
    }

    private static async Task CheckMemosAsync(NativeWorkerDispatcher worker)
    {
        DocumentTarget target = await BeginAsync(worker, "메모를 단 글");
        target = (await worker.SetSelectionAsync(target, new(At(0), At(2)), Token)).Target;
        target = Changed(await worker.EditMemoAsync(target, new { kind = "insert", author = "가", text = "첫 줄\n둘째 줄" }, Token));
        NativeMemo memo = (await worker.GetMemosAsync(target, Token)).Single();
        Assert(memo is { Author: "가", Text: "첫 줄\n둘째 줄", AnchorText: "메모", Editable: true, Parent: null, Anchor.ScalarOffset: 0, AnchorEnd.ScalarOffset: 2 },
            "a memo reports its text and place");
        target = Changed(await worker.EditMemoAsync(target, new { kind = "reply", id = memo.Id, author = "나", text = "답" }, Token));
        NativeMemo reply = (await worker.GetMemosAsync(target, Token)).Single(item => item.Parent is not null);
        Assert(reply is { Author: "나", Text: "답" } && reply.Parent == memo.Id, "a reply knows its memo");
        target = Changed(await worker.EditMemoAsync(target, new { kind = "setText", id = memo.Id, text = "고친 글" }, Token));
        target = Changed(await worker.EditMemoAsync(target, new { kind = "remove", id = memo.Id }, Token));
        Assert((await worker.GetMemosAsync(target, Token)).Length == 0, "removing a memo removes its replies");
        NativeMemoShape shape = await worker.GetMemoShapeAsync(target, 0, Token);
        target = Changed(await worker.EditMemoAsync(target,
            new { kind = "setShape", section = (uint?)null, shape = shape with { FillColor = "#FFEECC" } }, Token));
        Assert(await worker.GetMemoShapeAsync(target, 0, Token) == shape with { FillColor = "#FFEECC" }, "a memo shape is kept");
    }

    private static async Task CheckSectionsAsync(NativeWorkerDispatcher worker)
    {
        DocumentTarget target = await BeginAsync(worker, "본문");
        var draft = new PropertyDraft(await worker.GetSectionSettingsAsync(target, 0, Token));
        draft.Set("pageNum", 7);
        draft.Set("hideHeader", !draft.Flag("hideHeader"));
        target = Changed(await worker.EditSectionAsync(target, new { kind = "setSection", section = 0, properties = draft.Changes }, Token));
        JsonObject saved = await worker.GetSectionSettingsAsync(target, 0, Token);
        Assert(saved["pageNum"]!.GetValue<int>() == 7 && saved["hideHeader"]!.GetValue<bool>() != draft.Flag("hideHeader"), "section settings are kept");
        foreach (bool endnote in new[] { false, true })
        {
            draft = new(await worker.GetNoteShapeAsync(target, 0, endnote, Token));
            draft.Set("numberFormat", "circledDigit");
            draft.Set("suffixChar", "]");
            draft.Set("separatorColor", "#112233");
            draft.SetLength("noteSpacing", 12.5);
            Assert(draft.Changes.Count == 4, "every note property is known");
            target = Changed(await worker.EditSectionAsync(target,
                new { kind = "setNoteShape", section = (uint?)null, endnote, properties = draft.Changes }, Token));
            JsonObject shape = await worker.GetNoteShapeAsync(target, 0, endnote, Token);
            Assert(draft.Changes.All(change => JsonNode.DeepEquals(shape[change.Key], change.Value)), "a note shape is kept");
        }
    }

    private static void CheckFormulaText()
    {
        Assert(TableFormulaText.InsertFunction("", 0, 0, "SUM") == ("=SUM()", 5) &&
            TableFormulaText.InsertRange("=SUM()", 5, 0, "left") == ("=SUM(left)", 9), "a formula is built from the lists");
        Assert(TableFormulaText.Format(3, thousands: true) == "%.2f," && TableFormulaText.ReadFormat("%.2f,") == (3, true) &&
            TableFormulaText.ReadFormat("%g") == (0, false), "a number format reads back");
        Assert(!TableFormulaText.Fits(" ") && TableFormulaText.Fits("=1") && !TableFormulaText.Fits("=" + new string('1', 1024)),
            "a formula has a size limit");
    }

    private static void CheckListFormats()
    {
        Assert(ListFormats.Presets.All(preset => preset.Length == ListFormats.Levels), "every preset has seven levels");
        Assert(ListFormats.Number(0, 12) == "12" && ListFormats.Number(1, 3) == "③" && ListFormats.Number(2, 14) == "XIV" &&
            ListFormats.Number(5, 2) == "b" && ListFormats.Number(8, 3) == "다", "numbers are shown in their own letters");
        NativeNumberingLevel level = ListFormats.FromPreset(0)[0] with { Format = "제^1장", NumberFormat = 0, Start = 5 };
        Assert(ListFormats.Sample([level], 0) == "제5장", "a sample starts at the chosen number");
    }

    private static void CheckChartTable()
    {
        NativeChartSeries[] series = [new("가", ["1", "2"]), new("나", ["3", "4"])];
        var table = new ChartTable(new(["봄", "여름"], series));
        Assert(!table.Changed && table is { Problem: null, LabelsEditable: true, RowsResizable: true }, "an untouched chart needs no edit");
        table.AddRow(1);
        table.AddColumn(1);
        Assert(table is { Rows: 3, Columns: 3, Changed: true, Problem: null } && table.Values[2].Count == 3, "a new row and column are filled");
        table.Values[0][0] = "글자";
        Assert(table.Problem is not null, "a value must be a number");
        // 항목이 계열마다 다르면 항목은 두고 값만 보낸다.
        table = new(new(["봄", "여름"], series, LabelsShared: false));
        table.Values[1][0] = "9";
        JsonNode sent = System.Text.Json.JsonSerializer.SerializeToNode(table.ToData())!;
        Assert(!table.LabelsEditable && table is { Changed: true, Problem: null } && sent["labels"] is null &&
            sent["series"]![1]!["values"]![0]!.GetValue<string>() == "9", "labels that cannot be edited are not sent");
        // 캔들 차트는 양 끝 계열을 지킨다.
        table = new(new(["봄", "여름"], series, HasUpDownBars: true));
        Assert(table.CanAddColumn(0) && !table.CanAddColumn(1) && !table.CanRemoveColumn(0), "a candle chart keeps its ends");
    }

    private static void CheckPropertyDraft()
    {
        var draft = new PropertyDraft(JsonNode.Parse("""{"on":true,"count":3,"name":"가","length":1001}""")!.AsObject());
        draft.Set("on", true);
        draft.Set("count", 3);
        draft.Set("name", "가");
        draft.SetLength("length", Math.Round(1001 / 7200d * 25.4, 2));
        draft.Set("unknown", 1);
        Assert(draft.Changes.Count == 0, "values left alone are not sent");
        draft.SetLength("length", 10);
        draft.Set("on", false);
        Assert(draft.Changes.Count == 2 && draft.Changes["length"]!.GetValue<int>() == 2835, "only changed values are sent");
    }

    private static TextPosition At(uint offset) => new(0, 0, offset, []);
    private static TextSelection Caret(uint offset) => new(At(offset), At(offset));

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Editing tools smoke: " + message);
    }
}
