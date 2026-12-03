using System.Text.Json;
using Rhwp.WinUI;

internal static class DrawingInteractionSmoke
{
    internal static void Run()
    {
        Assert(TableResizeMotion.Delta(0, 4, 1, -100, 200) == 0 &&
            TableResizeMotion.Delta(3.99, 4, 1, -100, 200) == 0 &&
            TableResizeMotion.Delta(-1, 4, 2, -100, 200) == 0, "click and pointer jitter preserve cell size");
        Assert(TableResizeMotion.Delta(8, 4, 2, -900, 900) == 300 &&
            TableResizeMotion.Delta(-8, 4, 0.5, -500, 900) == -500, "zoomed drag uses its constrained document delta");
        Assert(TableResizeMotion.Delta(-20, 4, 1, 0, 900) == 0 &&
            TableResizeMotion.Delta(20, 4, 1, -900, 0) == 0, "a minimum-size edge remains unchanged");

        var root = new NativeDrawingShapeAddress(1, 5, 3);
        var cell = new CellPathEntry(4, 2, 0);
        var nested = new NativeDrawingShapeAddress(1, 5, 3, [cell]);
        var first = new CellPathEntry(3, 0, 0);
        var last = new CellPathEntry(3, 0, 4);
        Assert(root.OwnsText(new(1, 5, 12, [first])) && nested.OwnsText(new(1, 5, 0, [cell, last])),
            "existing shape text is editable in every paragraph");
        var innerTable = new TextPosition(1, 5, 0, [cell, first, new(2, 1, 0)]);
        Assert(nested.IsTextBoxParagraph(new(1, 5, 0, [cell, last])) && nested.OwnsText(innerTable) &&
            !nested.IsTextBoxParagraph(innerTable), "table keyboard commands belong only to the nested table");
        Assert(!root.OwnsText(new(1, 5, 0, [])) && !root.OwnsText(new(1, 6, 0, [first])),
            "nearby body text is not an interior hit");
        Assert(!nested.OwnsText(new(1, 5, 0, [cell])) &&
            !nested.OwnsText(new(1, 5, 0, [cell with { Cell = 1 }, first])),
            "editing a nested shape cannot target the surrounding or adjacent cell");
        Assert(nested.Matches(nested with { CellPath = [cell] }) && !root.Matches(nested),
            "selection identity includes the complete stable address");
        var json = JsonSerializer.Serialize(root, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert(!json.Contains("cellPath"), "the root address keeps its optional path omitted");

        var rect = new NativeDrawingShapeObject(root, new(10, 20, 100, 60), "rectangle");
        Assert(rect.IsInsideTextArea(28, 40, 4) && !rect.IsInsideTextArea(12, 40, 4),
            "interior edits and outline selections have separate hit zones");
        var ellipse = rect with { ShapeType = "ellipse" };
        Assert(ellipse.IsInsideTextArea(60, 50, 4) && !ellipse.IsInsideTextArea(16, 26, 4),
            "the corners of an ellipse bounding box remain object hits");
        Assert(!(rect with { Bounds = new(10, 20, 100, 1) }).IsInsideTextArea(60, 20.5, 4),
            "a horizontal line cannot become a text-area click");

        Assert(OriginalPicture.FileExtension("jpeg") == ".jpeg" && OriginalPicture.FileExtension("wmf") == ".wmf",
            "original raster and vector extensions are retained");
        foreach (string extension in new[] { "", "..", "a/b", "png:stream" })
        {
            try { OriginalPicture.FileExtension(extension); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("An invalid picture extension was accepted.");
        }
        foreach (int x in new[] { -1, 0, 1 })
        foreach (int y in new[] { -1, 0, 1 })
        {
            var size = PictureResizeGeometry.ResizeGrip(1500, 750, 200_000, 20, 10,
                4 * x, 2 * y, x, y, independent: false);
            Assert(size == (x == 0 ? 1500u : 1800u, y == 0 ? 750u : 900u),
                $"handle ({x},{y}) scales only its requested dimensions");
        }
        Assert(PictureResizeGeometry.ResizeGrip(1500, 750, 200_000, 20, 10, -4, 0, -1, -1,
            independent: true) == (1800u, 750u), "Shift releases the corner aspect lock");
        Assert(PictureResizeGeometry.ResizeOffset(4000, "Left", -1, 300, 200_000) == 3700 &&
            PictureResizeGeometry.ResizeOffset(4000, "Right", -1, 300, 200_000) == 4000 &&
            PictureResizeGeometry.ResizeOffset(4000, "Right", 1, 300, 200_000) == 3700 &&
            PictureResizeGeometry.ResizeOffset(4000, "Center", -1, 300, 200_000) == 3850 &&
            PictureResizeGeometry.ResizeOffset(4000, "Bottom", 1, -150, 200_000) == 4150,
            "resize retains the opposite physical edge with start, middle and end alignment");
        Console.WriteLine("Drawing selection, text ownership, original-picture format and eight resize directions passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
