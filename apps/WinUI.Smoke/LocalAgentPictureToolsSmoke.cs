using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    public static async Task CheckPictureToolAsync(string? template)
    {
        var worker = new NativeWorkerDispatcher();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAIAAADwyuo0AAAAEklEQVR42mN86KbMAANMDEgAAB/8AU6Xru/FAAAAAElFTkSuQmCC");
        try
        {
            var page = await worker.NewAsync(token);
            var first = new TextPosition(0,0,0,[]);
            await worker.BeginEditAsync(page.Target, new(first,first), token);
            var body = await worker.PasteTextAsync(page.Target, "제목\n앞😀기준뒤", token);
            page = page with { Target = body.Target };
            var before = new TextSelection(first,first with { ScalarOffset = 1 });
            await worker.SetSelectionAsync(page.Target, before, token);

            async Task<LocalAgentPictureChoice> Choose(object arguments)
            {
                var context = await worker.ReadAgentWritingContextAsync(page, null, token);
                var tool = LocalAgentDocumentTools.For(context).Single(t => t.Name == "insert_picture");
                var review = new LocalAgentReview(context);
                review.Read();
                var proposal = tool.Propose!(context, JsonSerializer.SerializeToElement(arguments));
                var entry = review.Propose(proposal);
                Assert(entry.Status == LocalAgentEditStatus.Pending, "no file request mutates the document before review");
                Assert(review.Begin(entry), "approved picture requests are distinct from picking a file");
                var choice = (LocalAgentPictureChoice)proposal.Operation!;
                var result = await choice.InsertChosenAsync(worker, page, context, context.RangeFor(proposal)!, png, token);
                Assert(result.Outcome.HistoryChanged, "placing and sizing the chosen image records one edit");
                page = page with { Target = result.Target };
                review.Finish(entry, LocalAgentEditStatus.Applied);
                return choice;
            }
            async Task<(XElement Root, bool Original)> Saved()
            {
                var saved = await worker.PrepareSaveAsync(page.Target, DocumentFormat.Hwpx, token);
                try
                {
                    using var archive = new ZipArchive(new MemoryStream(saved.Bytes));
                    using var section = archive.GetEntry("Contents/section0.xml")!.Open();
                    bool embedded = archive.Entries.Where(e => e.FullName.StartsWith("BinData/", StringComparison.Ordinal)).Any(entry => {
                        using var data = entry.Open();
                        using var memory = new MemoryStream();
                        data.CopyTo(memory);
                        return memory.ToArray().SequenceEqual(png);
                    });
                    return (XDocument.Load(section).Root!, embedded);
                }
                finally { await worker.CancelSaveAsync(saved); }
            }

            var selected = await Choose(new { position = "after", after = "기준", widthMm = 25.4 });
            var bodyPicture = await worker.GetPictureObjectAsync(page, new NativePictureAddress(0, 1, 0), token)
                ?? throw new InvalidOperationException("inserted picture was not found");
            Assert(bodyPicture.DeletionAllowed && !(bodyPicture with { CanDelete = false }).DeletionAllowed,
                "the editor respects native deletion availability for a selected picture");
            Assert(!(bodyPicture with { CanDelete = null, Properties = bodyPicture.Properties with { Locked = true } }).DeletionAllowed &&
                (bodyPicture with { CanDelete = null, CanResize = false }).DeletionAllowed,
                "old libraries protect locked pictures and permit deleting size-protected pictures");
            if (bodyPicture.Properties.Transform is { } originalTransform)
            {
                var transformed = originalTransform with { RotationAngle = 90, HorzFlip = true, CropLeft = 1 };
                var edited = await worker.TransformPictureAsync(page.Target, bodyPicture.Address, transformed, token);
                page = page with { Target = edited.Target };
                var updated = await worker.GetPictureObjectAsync(page, bodyPicture.Address, token);
                Assert(updated?.Properties.Transform == transformed && edited.Outcome.HistoryChanged,
                    "combined picture transformations reach the worker as one edit");
                var reverted = await worker.UndoAsync(page.Target, token);
                page = page with { Target = reverted.Target };
                var restored = await worker.GetPictureObjectAsync(page, bodyPicture.Address, token);
                Assert(restored?.Properties.Transform == originalTransform, "one undo restores every picture transform");
            }
            Assert(selected.Anchor.ScalarOffset == 4 && selected.WidthMm == 25.4, "match offset counts Unicode scalars and width is retained without a purpose");
            var document = await Saved();
            var paragraph = document.Root.Elements().Where(e => e.Name.LocalName == "p").ElementAt(1);
            var flow = paragraph.Descendants().Where(e => e.Name.LocalName is "t" or "pic")
                .Select(e => e.Name.LocalName == "pic" ? "<pic>" : e.Value);
            Assert(string.Concat(flow) == "앞😀기준<pic>뒤" && document.Original, "saved binary is placed inline at the matched text");
            var size = paragraph.Descendants().Single(e => e.Name.LocalName == "pic").Elements().Single(e => e.Name.LocalName == "sz");
            Assert((int)size.Attribute("width")! == 7200 && (int)size.Attribute("height")! == 3600, "4×2 source is 25.4×12.7 mm");
            var undo = await worker.UndoAsync(page.Target,token);
            page = page with { Target = undo.Target };
            Assert(undo.Outcome.Selection.Anchor.Paragraph == 0 && undo.Outcome.Selection.Focus.ScalarOffset == 1 &&
                !(await Saved()).Original, "one undo restores the user's other selection and removes the image");

            page = await worker.NewAsync(token, discardChanges: true);
            await worker.BeginEditAsync(page.Target, new(first, first), token);
            async Task<TextPosition> Advance(Task<EditResult> task)
            {
                var changed = await task;
                page = page with { Target = changed.Target };
                return changed.Outcome.Selection.Focus;
            }
            async Task Select(TextPosition position) =>
                await worker.SetSelectionAsync(page.Target, new(position, position), token);
            var outer = await Advance(worker.CreateTableAsync(page.Target, 1, 2, token));
            var outerNeighbor = outer with { CellPath = [outer.CellPath[0] with { Cell = 1 }] };
            await Select(outerNeighbor);
            await Advance(worker.PasteTextAsync(page.Target, "바깥 이웃", token));
            await Select(outer);
            var inner = await Advance(worker.CreateTableAsync(page.Target, 1, 2, token));
            var innerNeighbor = inner with { CellPath = [inner.CellPath[0], inner.CellPath[1] with { Cell = 1 }] };
            await Select(innerNeighbor);
            await Advance(worker.PasteTextAsync(page.Target, "안쪽 이웃", token));
            await Select(outerNeighbor);

            foreach (string marker in new[] { "", "한글😀" })
            {
                if (marker.Length > 0)
                {
                    await Select(inner);
                    await Advance(worker.PasteTextAsync(page.Target, marker + "뒤", token));
                    await Select(outerNeighbor);
                }
                var context = await worker.ReadAgentWritingContextAsync(page, null, token);
                var observed = context.Targets!.Single(target => target.Range is { } r &&
                    LocalAgentDocumentTools.SameTextLeaf(r.Anchor, inner) && context.TextAt(target) == (marker.Length == 0 ? "" : marker + "뒤"));
                var args = marker.Length == 0 ? JsonSerializer.SerializeToElement(new { position = "after", targetId = observed.Id, widthMm = 400 })
                    : JsonSerializer.SerializeToElement(new { position = "after", after = marker, targetId = observed.Id, widthMm = 400 });
                var tool = LocalAgentDocumentTools.For(context).Single(t => t.Name == "insert_picture");
                var proposal = tool.Propose!(context, args);
                var choice = (LocalAgentPictureChoice)proposal.Operation!;
                Assert(choice.Anchor.CellPath.SequenceEqual(inner.CellPath) && choice.Anchor.ScalarOffset == (marker.Length == 0 ? 0 : 3),
                    "review preview identifies the observed nested cell and Unicode scalar insertion point");
                var cancel = new LocalAgentReview(context);
                cancel.Read();
                var pending = cancel.Propose(proposal);
                Assert(cancel.Begin(pending), "approved nested proposal can open the picker");
                cancel.Finish(pending, LocalAgentEditStatus.Rejected, context);
                Assert((await worker.GetDocumentInfoAsync(page.Target, token)).Target == page.Target && !(await Saved()).Original,
                    "canceling the nested picture request leaves the revision and image resources alone");
                var legacy = context with { CanInsertPictureAtCell = false };
                bool refused = false;
                try { tool.Propose!(legacy, args); } catch (InvalidDataException) { refused = true; }
                Assert(refused, "legacy addressed-picture DLL only receives verified body requests");
                await Choose(args);
                var placed = await Saved();
                var tables = placed.Root.Descendants().Where(e => e.Name.LocalName == "tbl").ToArray();
                var cells = tables[1].Elements().Where(e => e.Name.LocalName == "tr").SelectMany(row => row.Elements().Where(e => e.Name.LocalName == "tc")).ToArray();
                var p = cells[0].Descendants().Single(e => e.Name.LocalName == "p");
                string textFlow = string.Concat(p.Descendants().Where(e => e.Name.LocalName is "t" or "pic").Select(e => e.Name.LocalName == "pic" ? "<pic>" : e.Value));
                string CellText(XElement node) => string.Concat(node.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                var outside = tables[0].Elements().Single(e => e.Name.LocalName == "tr").Elements().Where(e => e.Name.LocalName == "tc").Last();
                Assert(placed.Original && textFlow == marker + "<pic>" + (marker.Length == 0 ? "" : "뒤") &&
                    CellText(cells[1]) == "안쪽 이웃" && CellText(outside) == "바깥 이웃", "inline image is saved only in the chosen nested paragraph");
                var restored = await Advance(worker.UndoAsync(page.Target, token));
                Assert(LocalAgentDocumentTools.SameTextLeaf(restored, outerNeighbor) && !(await Saved()).Original,
                    "one undo removes the image and restores the independent outer-cell caret");
            }

            if (template is not null)
            {
                page = await worker.OpenAsync(template, token, discardChanges:true);
                var original = (await Saved()).Root.Descendants().Count(e => e.Name.LocalName == "tbl");
                Assert(original > 0 && !(await worker.GetDocumentInfoAsync(page.Target,token)).Editing, "opened template has tables");
                await Choose(new { position = "end" });
                document = await Saved();
                var tail = document.Root.Elements().Last(e => e.Name.LocalName == "p");
                var picture = tail.Elements().Where(e => e.Name.LocalName == "run").SelectMany(e => e.Elements()).Single(e => e.Name.LocalName == "pic");
                size = picture.Elements().Single(e => e.Name.LocalName == "sz");
                Assert(document.Original && (int)size.Attribute("width")! == 300 && (int)size.Attribute("height")! == 150 &&
                    document.Root.Descendants().Count(e => e.Name.LocalName == "tbl") == original, "a natural-size picture follows the last table in the document body");
                page = page with { Target = (await worker.UndoAsync(page.Target,token)).Target };
                Assert(!(await Saved()).Original,"single undo removes the appended image");
            }
        }
        finally { await worker.CloseAsync(); }
    }
}
