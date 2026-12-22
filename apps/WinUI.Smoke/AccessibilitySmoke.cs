using System.Text.Json;
using Rhwp.WinUI;

internal static class AccessibilitySmoke
{
    internal static void CheckContract()
    {
        PageInfo page = new(new DocumentTarget(1, 2), 3, 520, 521, 640, 800);
        using var reply = JsonDocument.Parse("""
            {"kind":"accessibility","target":{"documentId":1,"revision":2},"snapshot":{
              "revision":2,"fontGeneration":3,"scope":"bodyAndTableCellText","page":520,
              "complete":true,"truncated":false,"nodes":[{
                "key":"later","role":"tableCellParagraph",
                "start":{"section":0,"paragraph":520,"scalarOffset":0,
                  "cellPath":[{"control":0,"cell":0,"paragraph":0}]},
                "text":"후반 쪽 셀","textComplete":true,
                "cellLayout":{"row":0,"column":0,"rowSpan":10,"columnSpan":1,"rowCount":2,"columnCount":1},
                "pageBounds":[{"x":30,"y":20,"width":20,"height":10},
                  {"x":60,"y":40,"width":10,"height":10}]
              }]
            }}
            """);
        var snapshot = NativeWorkerDispatcher.ReadAutomationDocument(reply.RootElement, page, page.Page);
        var root = DocumentAutomationNode.Build(snapshot);
        var cell = root.Children.Single().Children.Single();
        if (cell.Children.Single().Name != "후반 쪽 셀" || cell.Layout is not null)
            throw new InvalidOperationException("Accessibility text must survive invalid optional grid metadata.");

        if (root.VisibleBounds(new CaretBounds(38, 25, 20, 10)) != new CaretBounds(38, 25, 12, 5) ||
            root.VisibleBounds(new CaretBounds(50, 30, 10, 10)) is not null)
            throw new InvalidOperationException("Accessibility bounds must clip visible text fragments.");

        if (root.Role != DocumentAutomationRole.Page || root.Name != "521쪽" ||
            root.Bounds != new CaretBounds(30, 20, 40, 30))
            throw new InvalidOperationException("Accessibility text must stay grouped by its laid-out page.");
        CheckContinuation(page);
    }

    // One paragraph spans two pages, and the second page needs two responses.
    private static void CheckContinuation(PageInfo page)
    {
        DocumentAutomationSnapshot Read(uint index, string text, uint start, string rest)
        {
            using var reply = JsonDocument.Parse($$"""
                {"kind":"accessibility","target":{"documentId":1,"revision":2},"snapshot":{
                  "revision":2,"fontGeneration":3,"scope":"bodyAndTableCellText","page":{{index}},"nodes":[{
                    "key":"r2:s0:p0","role":"bodyParagraph",
                    "start":{"section":0,"paragraph":0,"scalarOffset":{{start}},"cellPath":[]},
                    "text":"{{text}}","textComplete":true}],
                  {{rest}}
                } }
                """);
            return NativeWorkerDispatcher.ReadAutomationDocument(reply.RootElement, page with { Page = index }, index);
        }

        DocumentAutomationSnapshot first = Read(0, "앞쪽", 0, "\"complete\":true,\"truncated\":false");
        DocumentAutomationSnapshot second = Read(1, "뒤쪽", 2,
            "\"complete\":false,\"truncated\":true,\"limitations\":[\"nodeLimit\"],\"nextNodeOffset\":1");
        if (DocumentAutomationNode.Build(first).Children.Single().Key ==
            DocumentAutomationNode.Build(second).Children.Single().Key)
            throw new InvalidOperationException("A paragraph on two pages needs two automation identities.");
        if (second.Truncated || second.NextNodeOffset != 1)
            throw new InvalidOperationException("A continued response is not an omission.");
        if (!Read(1, "뒤쪽", 2, "\"complete\":false,\"truncated\":false,\"limitations\":[\"notes\"]").Truncated)
            throw new InvalidOperationException("Omitted page content must be reported.");
    }
}
