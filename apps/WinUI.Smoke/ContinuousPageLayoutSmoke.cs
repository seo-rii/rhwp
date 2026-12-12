using Rhwp.WinUI;

internal static class ContinuousPageLayoutSmoke
{
    internal static void Run()
    {
        var layout = new ContinuousPageLayout();
        var document = new PageInfo(new(1, 2), 0, 0, 8, 400, 600);
        layout.UpdateDocument(document, 816);
        PagePlacement Sheet(uint i) => layout.TryGet(i, out var placement) ? placement :
            throw new InvalidOperationException($"Missing page {i}");
        void Visible(double top, double bottom, params uint[] expected) =>
            Check(layout.Intersecting(top, bottom).Select(p => p.Index).SequenceEqual(expected),
                $"Visible pages in [{top}, {bottom})");

        Check(layout.Width == 816 && layout.Height == 2448, "two 400-wide sheets plus the gutter fit exactly");
        Visible(0, 600, 0, 1);
        Visible(600, 616);
        Visible(616, 1216, 2, 3);
        Check(layout.AtOffset(617, 3).Index == 3 && layout.AtOffset(617, 7).Index == 2,
            "the current column survives scroll, page commands and workspace capture");
        Check(layout.TryHit(416, 620, out var hit) && hit.Index == 3 &&
            (416 - hit.Left, 620 - hit.Top) == (0, 4), "right-page input translates to page-local coordinates");
        Check(!layout.TryHit(408, 620, out _) && !layout.TryHit(410, 608, out _) &&
            layout.NearestPage(414, 620).Index == 3 && layout.NearestPage(402, 620).Index == 2 &&
            layout.NearestPage(550, 614).Index == 3, "captured selections cross both kinds of gutter");

        ulong version = layout.PlacementVersion;
        Check(!layout.SetAvailableWidth(1200) && layout.PlacementVersion == version,
            "a resize that fits the same rows keeps in-flight tile placements valid");
        Check(layout.SetAvailableWidth(1232) && layout.Width == 1232 && layout.Height == 1832,
            "zooming out or widening the window fits a third page");
        Check(Sheet(6).Left == 208 && Sheet(7).Left == 624, "the short final row is centered");
        Visible(1232, 1832, 6, 7);
        Check(layout.SetAvailableWidth(815.99) && Sheet(7).Top == 7 * 616,
            "falling below the exact threshold returns to one column");
        Check(!layout.TryHit(-1, 0, out _) && !layout.TryHit(400, 0, out _),
            "paper bounds exclude the margin and right edge");

        layout.SetAvailableWidth(840);
        var anchor = layout.CaptureAnchor(new(0, 1170), 1, 840, 600, 200);
        Check(anchor == new PageViewAnchor(5, 172, 138, 600, 200), "zoom anchor includes centered-canvas inset");
        layout.SetAvailableWidth(840 / 1.5);
        var restored = layout.RestoreAnchor(anchor, 1.5, 840);
        Check(restored.Left == 0 && (Sheet(5).Top + anchor.Y) * 1.5 - restored.Top == 200,
            "the reading point stays at the same screen height after its page changes rows");
        var pan = layout.CaptureAnchor(new(40, 3), 1, 300, 150, 30);
        Check(layout.RestoreAnchor(pan, 1.5, 300) == new ViewportOffset(135, 19.5),
            "horizontal and vertical anchors survive zoom on oversized paper");
        Check(Sheet(0).ScrollLeft(240, 300, 1) == 100 && Sheet(0).ScrollLeft(42, 300, 1) == 42,
            "navigation retains a valid horizontal pan inside an oversized sheet");

        document = new PageInfo(new(2, 0), 1, 0, 5, 300, 420);
        layout.UpdateDocument(document, 900);
        layout.Measure(document with { Page = 1, Width = 520, Height = 240 });
        layout.Measure(document with { Page = 2, Width = 150, Height = 650 });
        layout.Measure(document with { Page = 3, Width = 520, Height = 300 });
        layout.Rebuild();
        Check(Sheet(0).Top == 0 && Sheet(1).Left == 316 && Sheet(2).Top == 436 &&
            Sheet(3).Left == 241 && Sheet(4).Top == 1102, "mixed paper sizes wrap by actual width and tallest row member");
        Visible(241, 420, 0);
        Check(!layout.TryHit(400, 260, out _) && layout.NearestPage(400, 260).Index == 1 &&
            layout.NearestPage(400, 420).Index == 3, "short paper and empty space below it hit the nearest real sheet");
        layout.Measure(document with { Page = 4, Width = 3000 });
        layout.Rebuild();
        Check(layout.Width == 3000 && Sheet(0).Left == 0 && Sheet(1).Right == 836 && Sheet(4).Left == 0,
            "one oversized landscape sheet does not push facing portrait pages outside the viewport");
        var revised = document with { Target = new(2, 1), PageCount = 1 };
        layout.UpdateDocument(revised, 900);
        Check(!layout.TryGet(1, out _) && layout.Measured(revised, 0) == revised && layout.Height == 420 &&
            layout.RestoreAnchor(anchor, 1, 900).Top == 0, "shrinking the document discards removed rows safely");
        layout.UpdateDocument(revised with { PageCount = 0 }, 900);
        Visible(0, 600);
        Check(!layout.TryHit(0, 0, out _), "an empty document has no hit targets");

        Console.WriteLine("Auto page rows, mixed paper, selection gutters, visible tiles and zoom anchors passed.");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
