using Rhwp.WinUI;

internal static class EquationPropertiesSmoke
{
    internal static async Task RunAsync(bool expectSupport)
    {
        var worker = new NativeWorkerDispatcher();
        var token = CancellationToken.None;
        try
        {
            PageInfo page = await worker.NewAsync(token);
            if (worker.EquationPropertiesAvailable != expectSupport)
                throw new InvalidDataException("Unexpected equation capability");
            var start = new TextPosition(0, 0, 0, []);
            await worker.BeginEditAsync(page.Target, new(start, start), token);
            PageCaret caret = await worker.CaretAsync(page.Target, start, token)
                ?? throw new InvalidDataException("Missing insertion caret");
            var inserted = await worker.InsertEquationAsync(page.Target, "a over b", 1500, 0x563412, token);
            page = page with { Target = inserted.Target };
            if (!expectSupport)
            {
                if ((await worker.GetDrawingObjectAtAsync(page, caret.X + 2, caret.Y + 2, true, token))?.Equation is not null)
                    throw new InvalidDataException("Legacy library returned an equation");
                return;
            }

            for (int dy = 0; dy <= 160; dy += 4)
            for (int dx = 0; dx <= 128; dx += 4)
            {
                var hit = await worker.GetDrawingObjectAtAsync(page, caret.X + dx, caret.Y + dy, true, token);
                if (hit?.Equation is not { } equation) continue;
                if (!equation.Editable || equation.Properties is not { Script: "a over b", FontSize: 1500 })
                    throw new InvalidDataException("Equation hit has incorrect properties");

                var updated = await worker.UpdateEquationAsync(page.Target, equation.Address, "c over d", 1600, token);
                if (!updated.Outcome.DocumentChanged || !updated.Outcome.HistoryChanged)
                    throw new InvalidDataException("Equation change was not recorded");
                var undo = await worker.UndoAsync(updated.Target, token);
                var restored = await worker.GetDrawingObjectAtAsync(page with { Target = undo.Target },
                    caret.X + dx, caret.Y + dy, true, token);
                if (restored?.Equation is not { Properties.Script: "a over b", Properties.FontSize: 1500 } previous ||
                    previous.Address != equation.Address)
                    throw new InvalidDataException("Undo did not restore the same equation");
                return;
            }
            throw new InvalidDataException("No equation hit near the insertion point");
        }
        finally
        {
            await worker.CloseAsync();
        }
    }
}
