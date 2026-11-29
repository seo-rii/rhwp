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
