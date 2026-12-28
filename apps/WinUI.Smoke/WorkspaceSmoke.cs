using Rhwp.WinUI;
using System.Drawing;

internal static class WorkspaceSmoke
{
    internal static async Task RunAsync()
    {
        CheckWindowPlacement();
        var directory = Directory.CreateTempSubdirectory("rhwp-workspace-");
        try
        {
            using var store = WorkspaceStore.TryOpen(directory.FullName) ?? throw new Exception("workspace ownership");
            using var second = WorkspaceStore.TryOpen(directory.FullName);
            Check(second is null && await store.ReadAsync() is null, "exclusive journal ownership");
            byte[] original = "unsaved 문서 😀"u8.ToArray();
            WorkspaceSnapshot payload = await store.SaveSnapshotAsync(new(DocumentFormat.Hwpx, original));
            WorkspaceSnapshot orphan = await store.SaveSnapshotAsync(new(DocumentFormat.Hwp, "unreferenced"u8.ToArray()));
            Guid window = Guid.NewGuid(), active = Guid.NewGuid(), lazy = Guid.NewGuid();
            var selected = new TextPosition(0, 1, 3, []);
            var view = new WorkspaceView(1.25, 4, 12, 108, new(selected, selected), ["Chat", "Properties"],
                "Chat", "표 속성", new("table", 4, selected, null, 0, 0));
            var cell1 = selected with { CellPath = [new CellPathEntry(0, 1, 0)] };
            var cell3 = selected with { CellPath = [new CellPathEntry(0, 3, 0)] };
            var cells = new WorkspaceCells(4, "Set", new(cell1, cell3), [1, 3]);
            WorkspaceTab tab = new(active, "미저장.hwpx", null, payload, true, view);
            WorkspaceState state = new(1, window, [new(window, -900, 10, 1200, 800, "maximized", active,
                [tab, new(lazy, "빈 문서.hwpx", null, null, false, view with { Panels = [], ActivePanel = null, Object = null, Cells = cells })])]);
            string unrelated = Path.Combine(directory.FullName, "사용자.workspace-document");
            await File.WriteAllTextAsync(unrelated, "do not delete");
            await store.SaveAsync(state);
            Check(!File.Exists(Path.Combine(directory.FullName, orphan.File)) && File.Exists(unrelated), "owned orphan cleanup");
            string manifest = Path.Combine(directory.FullName, "workspace.json");
            File.SetLastWriteTimeUtc(manifest, DateTime.UtcNow.AddDays(-1));
            DateTime originalWriteTime = File.GetLastWriteTimeUtc(manifest);
            orphan = await store.SaveSnapshotAsync(new(DocumentFormat.Hwp, "not in the published manifest"u8.ToArray()));
            await store.SaveAsync(state, skipUnchangedManifest: true);
            Check(File.GetLastWriteTimeUtc(manifest) == originalWriteTime &&
                !File.Exists(Path.Combine(directory.FullName, orphan.File)), "idle checkpoint leaves the manifest alone and collects orphans");

            WorkspaceWindow current = state.Windows[0];
            WorkspaceState scrolled = state with { Windows = [current with { Tabs = [tab with { View = view with { Top = 109 } }, current.Tabs[1]] }] };
            await store.SaveAsync(scrolled, skipUnchangedManifest: true);
            Check(File.GetLastWriteTimeUtc(manifest) > originalWriteTime, "idle checkpoint publishes a change of the same byte length");
            WorkspaceState restored = (await store.ReadAsync())!;
            Check(restored.ActiveWindow == window && restored.Windows[0].ActiveTab == active &&
                restored.Windows[0].Tabs.Select(item => item.Id).SequenceEqual([active, lazy]), "window, tab order, active tab");
            WorkspaceView back = restored.Windows[0].Tabs[0].View;
            Check(back.Zoom == 1.25 && back.Page == 4 && back.Top == 109 && back.Selection!.Focus.ScalarOffset == 3 &&
                back.Panels.SequenceEqual(["Chat", "Properties"]) && back.ActivePanel == "Chat", "viewport, selection, panel state");
            WorkspaceCells set = restored.Windows[0].Tabs[1].View.Cells!;
            Check(set.Page == 4 && set.Phase == "Set" && set.Indices!.SequenceEqual([1u, 3u]) &&
                set.Selection.Anchor.CellPath[^1].Cell == 1 && set.Selection.Focus.CellPath[^1].Cell == 3,
                "noncontiguous cell selection round trip");
            foreach (var invalid in new[] { cells with { Indices = [] }, cells with { Indices = [1, 1, 3] },
                cells with { Indices = [1, 2] }, cells with { Phase = "WholeTable" }, cells with { Phase = "unknown" } })
            {
                var brokenView = view with { Object = null, Cells = invalid };
                try { WorkspaceStore.Validate(state with { Windows = [state.Windows[0] with { Tabs = [tab with { View = brokenView }] }] }); throw new Exception("invalid cell selection accepted"); }
                catch (InvalidDataException) { }
            }
            Check((await store.LoadSnapshotAsync(restored.Windows[0].Tabs[0].Snapshot!)).Bytes.SequenceEqual(original), "unsaved payload");
            await RejectAsync(() => store.LoadSnapshotAsync(payload with { File = "../outside.workspace-document" }));
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, payload.File), new byte[original.Length]);
            await RejectAsync(() => store.LoadSnapshotAsync(payload));
            try { WorkspaceStore.Validate(state with { Windows = [state.Windows[0], state.Windows[0]] }); throw new Exception("duplicate accepted"); }
            catch (InvalidDataException) { }
            try { WorkspaceStore.Validate(state with { Windows = [state.Windows[0] with { Tabs = [tab with { View = view with { Zoom = double.NaN } }] }] }); throw new Exception("nonfinite accepted"); }
            catch (InvalidDataException) { }
            await store.SaveAsync(WorkspaceState.Empty);
            Check((await store.ReadAsync())!.Windows.Length == 0 && !File.Exists(Path.Combine(directory.FullName, payload.File)) &&
                File.Exists(unrelated), "disabled/closed workspace removes only its data");

            // A restored process must publish its own first checkpoint even if it
            // loaded exactly the state left on disk by the previous process.
            store.Dispose();
            using var restarted = WorkspaceStore.TryOpen(directory.FullName) ?? throw new Exception("restarted journal ownership");
            File.SetLastWriteTimeUtc(manifest, originalWriteTime);
            WorkspaceState initial = (await restarted.ReadAsync())!;
            await restarted.SaveAsync(initial, skipUnchangedManifest: true);
            Check(File.GetLastWriteTimeUtc(manifest) > originalWriteTime, "first checkpoint after restart is published");
            File.SetLastWriteTimeUtc(manifest, originalWriteTime);
            await restarted.SaveAsync(initial, skipUnchangedManifest: true);
            Check(File.GetLastWriteTimeUtc(manifest) == originalWriteTime, "later identical checkpoints after restart are skipped");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckWindowPlacement()
    {
        var primary = new Rectangle(0, 0, 1366, 768);
        var leftDisplay = new Rectangle(-3840, 0, 3840, 2160);
        var saved = new Rectangle(-2500, 1100, 900, 700);
        Check(WorkspaceWindowPlacement.FitToDisplay(saved, leftDisplay, new(0, 0, 3840, 2112)) == saved,
            "restore on the left 4K display without moving into the gap below the primary");
        Check(WorkspaceWindowPlacement.FitToDisplay(saved, primary, new(0, 0, 1366, 720)) == new Rectangle(0, 20, 900, 700),
            "removed monitor moves the whole window into the surviving display");
        Check(WorkspaceWindowPlacement.FitToDisplay(new(int.MaxValue, int.MinValue, 3000, 1800),
            new(1366, -600, 1920, 1080), new(40, 32, 1880, 1048)) == new Rectangle(1406, -568, 1880, 1048),
            "clamp an oversized window within a monitor-relative taskbar inset");
        Check(WorkspaceWindowPlacement.FitToDisplay(saved, primary, Rectangle.Empty) is null &&
            WorkspaceWindowPlacement.FitToDisplay(saved, primary, new(20, 0, 1366, 720)) is null,
            "unavailable work areas preserve the default window placement");
    }

    private static async Task RejectAsync(Func<Task<DocumentSnapshot>> action)
    {
        try { await action(); throw new Exception("invalid snapshot accepted"); }
        catch (InvalidDataException) { }
    }
    private static void Check(bool success, string name)
    {
        if (!success) throw new Exception("Workspace restoration failed: " + name);
    }
}
