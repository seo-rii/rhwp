using System.Text.Json;
using Rhwp.WinUI;

/// <summary>
/// Checks the PDF open path the window uses: the layout option, the
/// protection of the opened PDF's bytes, and the new HWPX and PDF outputs.
/// </summary>
internal static class PdfOpenSmoke
{
    private const string Query = "편집";
    private const string Correction = "교정";

    public static async Task RunAsync(string tablePdf, string hwpx)
    {
        CheckContract();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("rhwp-winui-pdf-open-");
        var worker = new NativeWorkerDispatcher();
        CancellationToken token = CancellationToken.None;
        try
        {
            // A PDF under an HWP name must be known by its bytes, not its extension.
            string source = Path.Combine(directory.FullName, "이름만 바꾼 문서.hwp");
            File.Copy(tablePdf, source);
            byte[] original = await File.ReadAllBytesAsync(source, token);

            OpenedDocument fidelity = await worker.OpenWithLocationAsync(source, token);
            Assert(fidelity.PdfLayout == PdfOpenLayout.Fidelity && fidelity.Location.Format is null &&
                fidelity.Page.PageCount >= 2, "ordinary open keeps the page layout and has no save format");
            PageInfo lastPage = await worker.GetPageAsync(fidelity.Page, fidelity.Page.PageCount - 1, token);
            Assert(lastPage.Page == fidelity.Page.PageCount - 1, "page navigation reaches the last PDF page");

            // Rejected requests leave the open document and its target in place.
            await RejectAsync<InvalidOperationException>(
                worker.OpenWithLocationAsync(hwpx, token, pdfEditable: true), PdfOpenContract.NotPdfMessage);
            string damaged = Path.Combine(directory.FullName, "손상.pdf");
            await File.WriteAllTextAsync(damaged, "%PDF-1.7\nnot a document\n", token);
            await RejectAsync<InvalidOperationException>(worker.OpenWithLocationAsync(damaged, token), "documentError");
            await RejectAsync<InvalidOperationException>(
                worker.OpenWithLocationAsync(damaged, token, pdfEditable: true), "documentError");
            Assert((await worker.GetDocumentInfoAsync(fidelity.Page.Target, token)).Target == fidelity.Page.Target,
                "rejected opens keep the current document");

            OpenedDocument editable = await worker.OpenWithLocationAsync(source, token, pdfEditable: true);
            Assert(editable.PdfLayout == PdfOpenLayout.Editable && editable.Location.Format is null &&
                editable.Page.Target != fidelity.Page.Target && editable.Page.PageCount == fidelity.Page.PageCount,
                "editing open replaces the document and keeps every page");

            DocumentSearchResult found = await worker.SearchAsync(editable.Page.Target, Query, true, token);
            int index = Array.FindIndex(found.Matches, match => match.Editable);
            Assert(index >= 0, "recognized PDF text is editable");
            await worker.BeginEditAsync(editable.Page.Target, found.Matches[index].Selection, token);
            EditResult changed = await worker.ReplaceSearchMatchAsync(found, index, Correction, token);
            Assert(changed.Outcome.DocumentChanged && changed.Outcome.HistoryChanged, "replacement is recorded");
            EditResult undone = await worker.UndoAsync(changed.Target, token);
            Assert((await worker.SearchAsync(undone.Target, Query, true, token)).Matches.Length == found.Matches.Length,
                "undo restores the PDF text");
            EditResult redone = await worker.RedoAsync(undone.Target, token);
            Assert((await worker.SearchAsync(redone.Target, Correction, true, token)).Matches.Length == 1,
                "redo applies the correction again");
            NativeDocumentInfo edited = await worker.GetDocumentInfoAsync(redone.Target, token);
            Assert(edited.IsDirty && edited.CanUndo, "edited PDF import is unsaved");

            var (limits, _, _) = await worker.GetDocumentExportCapabilitiesAsync(token);
            int budget = limits?.MaxDocumentOutputBytes ??
                throw new InvalidOperationException("Expected full-document PDF export in the desktop package.");
            await CheckNewPdfAsync(worker, budget, editable.Page, edited, source, directory.FullName, token);

            // The first save has no original to replace: it publishes a new HWPX
            // and refuses the PDF's own path, whatever that file is called.
            PreparedDocumentSave conflict = await worker.PrepareSaveAsync(redone.Target, DocumentFormat.Hwpx, token);
            try
            {
                await DocumentSaveCopy.PublishAsync(worker, conflict, source, _ => Task.FromResult(true), token);
                throw new Exception("The opened PDF was overwritten.");
            }
            catch (DocumentFileConflictException)
            {
            }

            string saved = Path.Combine(directory.FullName, "교정한 문서.hwpx");
            PreparedDocumentSave prepared = await worker.PrepareSaveAsync(redone.Target, DocumentFormat.Hwpx, token);
            PublishedDocumentCopy copy = await DocumentSaveCopy.PublishAsync(worker, prepared, saved,
                _ => Task.FromResult(true), token) ?? throw new Exception("Expected a published HWPX.");
            Assert(!copy.Status.Dirty, "the new HWPX settles the unsaved state");
            Assert((await File.ReadAllBytesAsync(source, token)).AsSpan().SequenceEqual(original),
                "the opened PDF keeps its bytes");

            OpenedDocument reopened = await worker.OpenWithLocationAsync(saved, token);
            Assert(reopened.PdfLayout is null && reopened.Location.Format == DocumentFormat.Hwpx,
                "the saved copy is an ordinary HWPX");
            Assert((await worker.SearchAsync(reopened.Page.Target, Correction, true, token)).Matches.Length == 1 &&
                (await worker.SearchAsync(reopened.Page.Target, Query, true, token)).Matches.Length ==
                found.Matches.Length - 1, "the HWPX reopens with the correction");
            Console.WriteLine($"PDF open: {fidelity.Page.PageCount} pages in both layouts; rejected opens kept the " +
                "document; correction undone, redone and saved to a new HWPX and a new PDF.");
        }
        finally
        {
            await worker.CloseAsync();
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckNewPdfAsync(NativeWorkerDispatcher worker, int budget, PageInfo opened,
        NativeDocumentInfo edited, string source, string directory, CancellationToken token)
    {
        PageInfo current = await worker.GetPageAsync(opened with
        {
            Target = edited.Target, FontGeneration = edited.FontGeneration, PageCount = edited.PageCount,
        }, 0, token);
        byte[] pdf = await worker.ExportDocumentPdfAsync(current, budget, token);
        LivePdfContract.ValidateBytes(pdf);
        NativeDocumentInfo after = await worker.GetDocumentInfoAsync(edited.Target, token);
        Assert(after.Target == edited.Target && after.IsDirty && after.CanUndo == edited.CanUndo &&
            after.CanRedo == edited.CanRedo, "PDF output leaves the unsaved mark and the history");

        byte[] original = await File.ReadAllBytesAsync(source, token);
        try
        {
            await DocumentFileStore.PublishAsync(source, pdf, expectedDestination: null, cancellationToken: token);
            throw new Exception("An existing path was replaced by the PDF output.");
        }
        catch (DocumentFileConflictException)
        {
            Assert((await File.ReadAllBytesAsync(source, token)).AsSpan().SequenceEqual(original),
                "PDF output never replaces an existing file");
        }

        string destination = Path.Combine(directory, "교정한 문서 수정본.pdf");
        await DocumentFileStore.PublishAsync(destination, pdf, expectedDestination: null, cancellationToken: token);
        OpenedDocument exported = await OpenCopyAsync(destination, current.PageCount, token);
        Assert(exported.PdfLayout == PdfOpenLayout.Fidelity, "the new PDF opens again");

        await RejectAsync<InvalidOperationException>(worker.ExportDocumentPdfAsync(current, 1, token),
            "limitExceeded");
    }

    private static async Task<OpenedDocument> OpenCopyAsync(string path, uint pageCount, CancellationToken token)
    {
        var second = new NativeWorkerDispatcher();
        try
        {
            OpenedDocument opened = await second.OpenWithLocationAsync(path, token);
            Assert(opened.Page.PageCount == pageCount, "the new PDF has every page");
            return opened;
        }
        finally
        {
            await second.CloseAsync();
        }
    }

    private static void CheckContract()
    {
        Assert(FileActivation.FirstDocumentPath(["사진.png", "보고서.PDF", "기타.hwp"]) == "보고서.PDF",
            "PDF file activation accepts mixed-case extensions");
        Assert(PdfOpenContract.IsPdf("%PDF-1.7\n"u8) && !PdfOpenContract.IsPdf("PK\x03\x04"u8) &&
            !PdfOpenContract.IsPdf(" %PDF-1.7"u8), "PDF is known by its leading signature");
        Assert(DocumentFileLocation.FromOpenedBytes("문서.hwp", "%PDF-1.7\n"u8).Format is null &&
            DocumentFileLocation.FromOpenedBytes("문서.hwpx", "%PDF-1.7\n"u8).Format is null &&
            DocumentFileLocation.FromOpenedBytes("문서.pdf", "%PDF-1.7\n"u8).Format is null,
            "a PDF never becomes a path that plain save replaces");

        using var absent = JsonDocument.Parse("{}");
        using var empty = JsonDocument.Parse("""{"pdfImportLayouts":[]}""");
        using var malformed = JsonDocument.Parse("""{"pdfImportLayouts":"editable"}""");
        using var both = JsonDocument.Parse("""{"pdfImportLayouts":["fidelity","editable"]}""");
        foreach (JsonDocument without in new[] { absent, empty, malformed })
        {
            Assert(PdfOpenContract.Select(without.RootElement, editable: false) is null,
                "ordinary open falls back to format detection");
            try
            {
                PdfOpenContract.Select(without.RootElement, editable: true);
                throw new Exception("Editing open was offered without the capability.");
            }
            catch (NotSupportedException)
            {
            }
        }
        Assert(PdfOpenContract.Select(both.RootElement, editable: false) == PdfOpenLayout.Fidelity &&
            PdfOpenContract.Select(both.RootElement, editable: true) == PdfOpenLayout.Editable &&
            PdfOpenContract.WireName(PdfOpenLayout.Fidelity) == "fidelity" &&
            PdfOpenContract.WireName(PdfOpenLayout.Editable) == "editable", "advertised layouts use the wire names");

        const string unsupported = "유효하지 않은 파일: PDF 오류: PDF_TEXT_UNSUPPORTED: text paint (documentError)";
        string explained = PdfOpenContract.Explain(unsupported);
        Assert(explained != unsupported && explained.Contains(unsupported, StringComparison.Ordinal) &&
            PdfOpenContract.Explain("다른 오류") == "다른 오류", "PDF failures name the reason and keep the detail");
    }

    private static async Task RejectAsync<TError>(Task request, string message) where TError : Exception
    {
        try
        {
            await request;
        }
        catch (TError error) when (error.Message.Contains(message, StringComparison.Ordinal))
        {
            return;
        }

        throw new Exception("Expected rejection: " + message);
    }

    private static void Assert(bool condition, string check)
    {
        if (!condition)
            throw new InvalidOperationException("PDF open: " + check);
    }
}
