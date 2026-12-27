using System.Text.Json;
using Rhwp.WinUI;

internal static class PinchZoomSmoke
{
    internal static void Run()
    {
        var pinch = new PinchZoomState();
        Check(!pinch.ObserveScale(1) && !pinch.OwnsViewport, "two-finger pan keeps the normal scroll path");
        Check(pinch.ObserveScale(1.25f) && !pinch.ObserveScale(1.4f) && pinch.OwnsViewport,
            "one gesture claims the viewport only once");
        Check(!pinch.ObserveScale(1) && pinch.OwnsViewport && !pinch.Settle(1) && !pinch.OwnsViewport,
            "a gesture may cross or end at its starting scale");
        Check(pinch.ObserveScale(1.5f) && pinch.Settle(1.5f) && pinch.Scale == 1.5f && !pinch.OwnsViewport,
            "the final composited scale stays on screen");
        Check(!pinch.ObserveScale(1.5f) && !pinch.Settle(1.5f),
            "panning after zoom does not start another gesture");
        Check(pinch.ObserveScale(1.2f) && pinch.Settle(1.2f) && pinch.Scale == 1.2f,
            "the next gesture continues from the last native transform");
        Check(pinch.ObserveScale(1) && pinch.Settle(1) && pinch.Scale == 1,
            "a subsequent gesture can return exactly to the canvas scale");

        ResponsivePaintSmoke.CheckPixelWindows();
        ContinuousPageLayoutSmoke.Run();
        ViewportTilePlanSmoke.Run();

        var at = new ViewportOffset(110, 240);
        Check(at.Reveal(125, 300, 20, 320, 200) == at, "a visible caret never moves the viewport");
        Check(at.Reveal(430, 429, 20, 320, 200) == new ViewportOffset(128, 273),
            "crossing the right or bottom edge reveals the caret by the minimum padded amount");
        Check(at.Reveal(100, 239, 18, 320, 200) == new ViewportOffset(84, 215),
            "backward movement reveals the preceding line");
        Check(at.Reveal(0, 0, 18, 320, 200) == new ViewportOffset(0, 0),
            "scrolling toward the start never produces negative offsets");
        ViewportOffset tall = at.Reveal(125, 500, 450, 320, 200);
        Check(tall.Top == 476 && tall.Reveal(125, 500, 450, 320, 200) == tall,
            "a glyph taller than the viewport anchors once");
        Check(at == at.Reveal(900, 900, 40, 0, 0), "an unmeasured viewport does not move");
        Check(at.Clamp(80, 160) == new ViewportOffset(80, 160), "the last partial page clamps both axes");
        Check(at.IsNear(new(110.2, 239.7)) && !at.IsNear(new(111, 240)), "fractional settle tolerance");

        // Every editor applies Default before it can load any saved preferences.
        var defaultActions = EditorPreferences.Default.QuickActions;
        Check(defaultActions is { Length: > 0 } && defaultActions.SequenceEqual(EditorPreferences.DefaultQuickActions) &&
            JsonSerializer.Deserialize<EditorPreferences>("{}")!.QuickActions.SequenceEqual(defaultActions),
            "the first editor and legacy settings both have the initial quick toolbar commands");

        Check(EditorPreferences.Default.SmoothKeyboardNavigation &&
            JsonSerializer.Deserialize<EditorPreferences>("{}")!.SmoothKeyboardNavigation,
            "new installations and existing settings both enable smooth navigation");
        var off = EditorPreferences.Default with { SmoothKeyboardNavigation = false };
        Check(!JsonSerializer.Deserialize<EditorPreferences>(JsonSerializer.Serialize(off))!.SmoothKeyboardNavigation,
            "disabling smooth navigation survives a settings round trip");
        Console.WriteLine("Pinch frame, keyboard navigation and preferences passed.");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}
