using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal static class LivePropertySmoke
{
    internal static void Run()
    {
        var baseline = JsonNode.Parse("""
            { "ratios":[100,null,90,100,110,100,100], "fontFamilies":["Han",null,"C",null,null,null,null],
              "borderLeft":{"type":2,"width":0,"color":"#112233"}, "margin":[100,null,100,100],
              "tabStops":[{"type":0,"position":500,"fill":0}], "bold":false }
            """)!.AsObject();
        var first = JsonNode.Parse("""
            { "metricSlots":[{},{"ratio":80},{},{},{},{},{}], "fontSlotNames":[null,"Example",null,null,null,null,null],
              "borderLeft":{"color":"#0000ff"}, "margin":[null,80,null,null], "tabStops":[], "bold":true }
            """)!.AsObject();
        TextShapePatch.Advance(baseline, first);
        Require(baseline["ratios"]![1]!.GetValue<int>() == 80 && baseline["ratios"]![2]!.GetValue<int>() == 90);
        Require(baseline["fontFamilies"]![0]!.GetValue<string>() == "Han" && baseline["fontFamilies"]![1]!.GetValue<string>() == "Example");
        Require(baseline["borderLeft"]!["type"]!.GetValue<int>() == 2 && baseline["borderLeft"]!["color"]!.GetValue<string>() == "#0000ff");
        Require(baseline["tabStops"]!.AsArray().Count == 0 && baseline["margin"]![1]!.GetValue<int>() == 80);
        TextShapePatch.Advance(baseline, new() { ["bold"] = false, ["borderLeft"] = new JsonObject { ["color"] = "#112233" } });
        Require(!baseline["bold"]!.GetValue<bool>() && baseline["borderLeft"]!["color"]!.GetValue<string>() == "#112233");
        Require(first["borderLeft"]!["color"]!.GetValue<string>() == "#0000ff");
        Console.WriteLine("Live formatting retains unrelated mixed fields, sparse language slots, and explicit reversions.");
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("The live formatting baseline lost or rewrote a field.");
    }
}
