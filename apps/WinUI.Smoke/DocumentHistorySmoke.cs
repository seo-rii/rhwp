using Rhwp.WinUI;

internal static class DocumentHistorySmoke
{
    internal static async Task RunAsync()
    {
        var tmp = Directory.CreateTempSubdirectory("rhwp-history-");
        try
        {
            var store = new DocumentHistoryStore(tmp.FullName);
            HistoryParagraph A(uint i, string text, string id = "") => new(0, i, id, text, text, "기본", []);
            HistoryParagraph[] original = [A(0, "준비"), A(1, "양식", "13"), A(2, "제출"), A(3, "끝")];
            var entry = await store.SaveAsync("제출 전", "학생 신청서.hwp", original, default);
            var reopened = new DocumentHistoryStore(tmp.FullName);
            var index = await reopened.ListAsync(default);
            Check(index.Count == 1 && index[0].Label == "제출 전" && index[0].Source == "학생 신청서.hwp" && index[0].Bytes > 0);
            var restored = await reopened.LoadAsync(entry.Id, default);
            Check(DocumentHistoryComparison.Compare(original, restored).Count == 0);
            HistoryParagraph[] changed = [A(0, "추가"), A(1, "준비"), A(2, "휴일 양식", "13") with
            {
                FormatHash = "문단 여백 수정", Controls = [new("table", 0, "셀배경", "2행 × 4열")],
            }, A(3, "제출")];
            var result = DocumentHistoryComparison.Compare(restored, changed);
            Check(result.Count == 5 && result.Any(x => x.Kind == "문단" && x.Change == "추가" && x.Anchor?.Paragraph == 0) &&
                result.Any(x => x.Kind == "본문" && x.Before == "양식" && x.After == "휴일 양식" && x.Anchor?.Paragraph == 2) &&
                result.Any(x => x.Kind == "표" && x.Change == "추가" && x.CurrentObject is { Kind: "table", Slot: 0 }) &&
                result.Any(x => x.Kind == "문단 서식") && result.Any(x => x.Change == "삭제" && x.Before == "끝"));
            foreach (bool hasIds in new[] { false, true })
            {
                var first = A(0, "첫째", hasIds ? "10" : "");
                var second = A(1, "둘째", hasIds ? "20" : "");
                var reordered = DocumentHistoryComparison.Compare([first, second],
                    [second with { Paragraph = 0 }, first with { Paragraph = 1 }]);
                Check(reordered.Count == 2 && reordered.All(d => d.Kind == "문단 순서") &&
                    reordered[0].Before == "첫째" && reordered[0].After == "둘째" &&
                    reordered[0].Anchor?.Paragraph == 0 && reordered[1].Anchor?.Paragraph == 1);
                var shifted = DocumentHistoryComparison.Compare([first, second],
                    [A(0, "새 문단"), first with { Paragraph = 1 }, second with { Paragraph = 2 }]);
                Check(shifted.Count == 1 && shifted[0].Change == "추가");
            }
            byte[] documentBytes = "edited document bytes"u8.ToArray();
            var complete = await store.SaveAsync("복원", "원본.hwpx", original, default,
                new DocumentSnapshot(DocumentFormat.Hwpx, documentBytes));
            Check((await reopened.ListAsync(default)).Single(item => item.Id == complete.Id).CanRestore);
            var document = await reopened.LoadSnapshotAsync(complete.Id, default);
            Check(document.Format == DocumentFormat.Hwpx && document.Bytes.AsSpan().SequenceEqual(documentBytes));
            string completePath = Path.Combine(tmp.FullName, complete.Id.ToString("N") + ".history");
            using (var corruptedPayload = new FileStream(completePath, FileMode.Open, FileAccess.ReadWrite))
            {
                corruptedPayload.Position = corruptedPayload.Length - 1;
                int last = corruptedPayload.ReadByte();
                corruptedPayload.Position--;
                corruptedPayload.WriteByte((byte)(last ^ 1));
            }
            try { await reopened.LoadSnapshotAsync(complete.Id, default); throw new InvalidOperationException("Corrupt history was accepted."); }
            catch (InvalidDataException) { }
            await store.DeleteAsync(complete.Id, default);
            var legacy = new HistoryEntry(Guid.NewGuid(), "이전 기록", "이전.hwpx", DateTimeOffset.Now);
            using (var oldFile = File.Create(Path.Combine(tmp.FullName, legacy.Id.ToString("N") + ".history")))
            {
                using var writer = new BinaryWriter(oldFile, System.Text.Encoding.UTF8, leaveOpen: true);
                byte[] header = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(legacy);
                writer.Write(header.Length); writer.Write(header);
                System.Text.Json.JsonSerializer.Serialize(oldFile, original);
            }
            Check(!(await reopened.ListAsync(default)).Single(item => item.Id == legacy.Id).CanRestore &&
                DocumentHistoryComparison.Compare(original, await store.LoadAsync(legacy.Id, default)).Count == 0);
            await store.DeleteAsync(legacy.Id, default);
            var priorObjects = A(0, "") with { Controls = [new("image", 0, "a", "사진"), new("chart", 1, "b", "차트")] };
            var newObjects = priorObjects with { Controls = [new("image", 0, "c", "새 사진"), new("shape", 1, "d", "글상자")] };
            Check(DocumentHistoryComparison.Compare([priorObjects], [newObjects]).Count == 3);
            Check(index.Single().Description.Contains("제출 전") && index.Single().Description.Contains("학생 신청서.hwp"));
            var textChange = result.Single(d => d.Kind == "본문");
            Check(textChange.Description.Contains("이전  양식") && textChange.Description.Contains("현재  휴일 양식"));
            await reopened.DeleteAsync(entry.Id, default);
            Check((await store.ListAsync(default)).Count == 0);
            for (int i = 0; i <= DocumentHistoryStore.Capacity; i++)
                await store.SaveAsync(i.ToString(), "문서.hwpx", [], default);
            index = await store.ListAsync(default);
            Check(index.Count == 24 && index[0].Label == "24" && index[^1].Label == "1");
            await reopened.DeleteAsync(null, default);
            Check((await store.ListAsync(default)).Count == 0);
            string damaged = Path.Combine(tmp.FullName, Guid.NewGuid().ToString("N") + ".history");
            string unrelated = Path.Combine(tmp.FullName, "사용자.history");
            await File.WriteAllBytesAsync(damaged, [1, 2, 3]);
            await File.WriteAllTextAsync(unrelated, "사용자가 보관한 파일");
            var corrupted = await store.ReadCatalogAsync(default);
            Check(corrupted.Entries.Count == 0 && corrupted.CanClear);
            await store.DeleteAsync(null, default);
            Check(!File.Exists(damaged) && File.Exists(unrelated) && !(await store.ReadCatalogAsync(default)).CanClear);
        }
        finally { tmp.Delete(recursive: true); }
    }
    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidOperationException("문서 이력의 보관 또는 비교 결과가 올바르지 않습니다.");
    }
}
