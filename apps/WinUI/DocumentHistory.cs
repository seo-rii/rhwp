using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record HistoryControl(string Kind, uint Slot, string Hash, string Preview);
internal sealed record HistoryParagraph(uint Section, uint Paragraph, string Identity, string Text, string TextHash,
    string FormatHash, HistoryControl[] Controls);
internal sealed record HistoryEntry(Guid Id, string Label, string Source, DateTimeOffset Created)
{
    public long Bytes { get; init; }
    public int SchemaVersion { get; init; } = 1;
    public DocumentFormat? SnapshotFormat { get; init; }
    public int SnapshotBytes { get; init; }
    public string? SnapshotSha256 { get; init; }
    public bool CanRestore => SchemaVersion == 2 && SnapshotFormat is not null && SnapshotBytes > 0;
    public string Description => $"{Label} · {Source} · {Created.ToLocalTime():g} · {Bytes / 1024.0:N1} KB";
}
internal sealed record HistoryDifference(string Kind, string Change, string Before, string After, HistoryParagraph? Anchor, HistoryControl? CurrentObject = null)
{
    public string Description => Caption + (Before.Length > 0 ? "\n이전  " + Before : "") + (After.Length > 0 ? "\n현재  " + After : "");
    public string Caption => Anchor is { } p ? $"{Kind} {Change} · {p.Section + 1}구역 {p.Paragraph + 1}문단" : $"{Kind} {Change}";
}

internal sealed class DocumentHistoryStore(string directory)
{
    internal const int Capacity = 24;
    private const long MaxEntryBytes = 256L * 1024 * 1024;
    private const int MaxPayloadBytes = 128 * 1024 * 1024;
    private string EntryPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".history");

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, ".history.lock");
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 60) { await Task.Delay(50, token).ConfigureAwait(false); }
        }
    }

    internal async Task<List<HistoryEntry>> ListAsync(CancellationToken token)
    {
        var catalog = await ReadCatalogAsync(token).ConfigureAwait(false);
        return catalog.Entries;
    }

    internal async Task<(List<HistoryEntry> Entries, bool CanClear)> ReadCatalogAsync(CancellationToken token)
    {
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        var entries = ReadIndex(token, out bool canClear);
        return (entries, canClear);
    }

    private IEnumerable<string> OwnedFiles() => Directory.EnumerateFiles(directory, "*.history")
        .Where(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _));

    private List<HistoryEntry> ReadIndex(CancellationToken token, out bool canClear)
    {
        var entries = new List<HistoryEntry>();
        canClear = false;
        foreach (string path in OwnedFiles())
        {
            token.ThrowIfCancellationRequested();
            canClear = true;
            var id = Guid.ParseExact(Path.GetFileNameWithoutExtension(path), "N");
            using var stream = File.OpenRead(path);
            if (stream.Length is < 6 or > MaxEntryBytes) continue;
            try
            {
                HistoryEntry entry = ReadHeader(stream);
                if (entry.Id == id) entries.Add(entry with { Bytes = stream.Length });
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or EndOfStreamException)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
        }
        return entries.OrderByDescending(e => e.Created).ThenByDescending(e => e.Id).ToList();
    }

    private static HistoryEntry ReadHeader(Stream stream)
    {
        using var input = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int length = input.ReadInt32();
        if (length is < 1 or > 16_384) throw new InvalidDataException("문서 이력 머리말이 손상되었습니다.");
        return JsonSerializer.Deserialize<HistoryEntry>(input.ReadBytes(length))
            ?? throw new InvalidDataException("문서 이력 정보를 읽을 수 없습니다.");
    }

    internal async Task<HistoryEntry> SaveAsync(string label, string fileName, HistoryParagraph[] paragraphs, CancellationToken token,
        DocumentSnapshot? snapshot = null)
    {
        var now = DateTimeOffset.Now;
        var entry = new HistoryEntry(Guid.NewGuid(), string.IsNullOrWhiteSpace(label) ? now.ToString("g") : label.Trim(),
            Path.GetFileName(fileName), now)
        {
            SchemaVersion = 2,
            SnapshotFormat = snapshot?.Format,
            SnapshotBytes = snapshot?.Bytes.Length ?? 0,
            SnapshotSha256 = snapshot is null ? null : Convert.ToHexString(SHA256.HashData(snapshot.Bytes)),
        };
        if (snapshot is { Bytes.Length: <= 0 or > MaxPayloadBytes })
            throw new InvalidDataException("이력 문서의 크기가 허용 범위를 벗어났습니다.");
        byte[] rows = JsonSerializer.SerializeToUtf8Bytes(paragraphs);
        if (rows.Length > MaxPayloadBytes)
            throw new InvalidDataException("이력 비교 자료의 크기가 허용 범위를 벗어났습니다.");
        if (entry.Label.Length > 160) throw new ArgumentException("이력 이름은 160자까지 입력할 수 있습니다.");
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        string temp = Path.Combine(directory, "." + entry.Id.ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] header = JsonSerializer.SerializeToUtf8Bytes(entry);
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(header.Length);
                writer.Write(header);
                writer.Write(rows.Length);
                await stream.WriteAsync(rows, token).ConfigureAwait(false);
                if (snapshot is not null)
                    await stream.WriteAsync(snapshot.Bytes, token).ConfigureAwait(false);
                if (stream.Length > MaxEntryBytes) throw new IOException("이 버전은 이력 파일의 크기 한도를 초과했습니다.");
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, EntryPath(entry.Id));
            foreach (HistoryEntry expired in ReadIndex(CancellationToken.None, out _).Skip(Capacity))
                File.Delete(EntryPath(expired.Id));
            return entry;
        }
        finally { File.Delete(temp); }
    }

    internal async Task<HistoryParagraph[]> LoadAsync(Guid id, CancellationToken token)
    {
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        using var stream = File.OpenRead(EntryPath(id));
        HistoryEntry entry = ReadHeader(stream);
        ValidateEntry(stream, entry, id);
        if (entry.SchemaVersion == 1)
            return await JsonSerializer.DeserializeAsync<HistoryParagraph[]>(stream, cancellationToken: token).ConfigureAwait(false)
                ?? throw new InvalidDataException("문서 이력 본문을 읽을 수 없습니다.");
        byte[] rows = await ReadRowsAsync(stream, entry, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<HistoryParagraph[]>(rows)
            ?? throw new InvalidDataException("문서 이력 본문을 읽을 수 없습니다.");
    }

    internal async Task<DocumentSnapshot> LoadSnapshotAsync(Guid id, CancellationToken token)
    {
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        using var stream = File.OpenRead(EntryPath(id));
        HistoryEntry entry = ReadHeader(stream);
        ValidateEntry(stream, entry, id);
        if (!entry.CanRestore)
            throw new InvalidOperationException("이 버전에는 복원할 문서 사본이 없습니다.");
        _ = await ReadRowsAsync(stream, entry, token).ConfigureAwait(false);
        byte[] bytes = new byte[entry.SnapshotBytes];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), entry.SnapshotSha256, StringComparison.Ordinal))
            throw new InvalidDataException("문서 이력 사본의 내용이 손상되었습니다.");
        return new(entry.SnapshotFormat!.Value, bytes);
    }

    private static void ValidateEntry(Stream stream, HistoryEntry entry, Guid id)
    {
        if (stream.Length > MaxEntryBytes || entry.Id != id || entry.SchemaVersion is not (1 or 2) ||
            entry.SnapshotBytes is < 0 or > MaxPayloadBytes ||
            entry.SnapshotFormat is { } format && !Enum.IsDefined(format))
            throw new InvalidDataException("선택한 문서 이력을 확인할 수 없습니다.");
    }

    private static async Task<byte[]> ReadRowsAsync(Stream stream, HistoryEntry entry, CancellationToken token)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int length = reader.ReadInt32();
        if (length is < 1 or > MaxPayloadBytes || stream.Length - stream.Position != (long)length + entry.SnapshotBytes)
            throw new InvalidDataException("문서 이력 본문의 길이가 올바르지 않습니다.");
        byte[] rows = new byte[length];
        await stream.ReadExactlyAsync(rows, token).ConfigureAwait(false);
        return rows;
    }

    internal async Task DeleteAsync(Guid? id, CancellationToken token)
    {
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        if (id is { } selected) File.Delete(EntryPath(selected));
        else foreach (string path in OwnedFiles())
        {
            token.ThrowIfCancellationRequested();
            File.Delete(path);
        }
    }
}

internal static class DocumentHistoryComparison
{
    internal static List<HistoryDifference> Compare(HistoryParagraph[] before, HistoryParagraph[] after)
    {
        var differences = new List<HistoryDifference>();
        var oldSections = before.ToLookup(p => p.Section);
        var newSections = after.ToLookup(p => p.Section);
        foreach (uint sec in oldSections.Select(g => g.Key).Union(newSections.Select(g => g.Key)).Order())
        {
            var left = oldSections[sec].ToArray();
            var right = newSections[sec].ToArray();
            int[] matches = Enumerable.Repeat(-1, left.Length).ToArray();
            bool[] used = new bool[right.Length];
            // IDs can be absent or repeated in imported HWP. Match unique IDs
            // first, unchanged contents second, then pair adjacent edits.
            Align(p => p.Identity, unique: true);
            Align(p => p.TextHash + "/" + string.Join("/", p.Controls.Select(c => c.Hash)), unique: false);
            int cursor = 0;
            for (int i = 0; i < left.Length;)
            {
                if (matches[i] >= 0) { cursor = Math.Max(cursor, matches[i++] + 1); continue; }
                int end = i + 1;
                while (end < left.Length && matches[end] < 0) end++;
                int limit = end == left.Length ? right.Length : matches[end];
                while (i < end)
                {
                    while (cursor < limit && used[cursor]) cursor++;
                    if (cursor < limit) { used[cursor] = true; matches[i] = cursor++; }
                    i++;
                }
            }
            HistoryParagraph? next = right.LastOrDefault() ?? after.FirstOrDefault(p => p.Section > sec) ?? after.LastOrDefault();
            var deletionAnchors = new HistoryParagraph?[left.Length];
            for (int i = left.Length - 1; i >= 0; i--)
            {
                if (matches[i] >= 0) next = right[matches[i]];
                deletionAnchors[i] = next;
            }
            // Compare the relative order of surviving paragraphs. Insertions and
            // deletions shift absolute indices without changing that order.
            int ordered = 0;
            for (int i = 0; i < left.Length; i++)
            {
                var old = left[i];
                if (matches[i] < 0)
                {
                    differences.Add(new("문단", "삭제", old.Text, "", deletionAnchors[i]));
                    continue;
                }
                // Each match owns exactly one used slot, including adjacent edits.
                while (!used[ordered]) ordered++;
                if (matches[i] != ordered)
                    differences.Add(new("문단 순서", "변경", old.Text, right[ordered].Text, right[ordered]));
                ordered++;

                var current = right[matches[i]];
                if (old.TextHash != current.TextHash)
                    differences.Add(new("본문", "변경", old.Text, current.Text, current));
                if (old.FormatHash != current.FormatHash)
                    differences.Add(new("문단 서식", "변경", old.Text, current.Text, current));
                var oldObjects = old.Controls.ToDictionary(c => (c.Kind, c.Slot));
                foreach (var control in current.Controls)
                {
                    oldObjects.Remove((control.Kind, control.Slot), out var previous);
                    if (previous?.Hash != control.Hash)
                        differences.Add(new(Kind(control.Kind), previous is null ? "추가" : "변경", previous?.Preview ?? "", control.Preview, current, control));
                }
                foreach (var control in oldObjects.Values)
                    differences.Add(new(Kind(control.Kind), "삭제", control.Preview, "", current));
            }
            for (int i = 0; i < right.Length; i++)
                if (!used[i]) differences.Add(new("문단", "추가", "", right[i].Text, right[i]));

            void Align(Func<HistoryParagraph, string> key, bool unique)
            {
                var candidates = Enumerable.Range(0, right.Length).Where(i => !used[i])
                    .GroupBy(i => key(right[i])).Where(g => g.Key.Length > 0 && (!unique || g.Count() == 1))
                    .ToDictionary(g => g.Key, g => new Queue<int>(g));
                var duplicateIds = unique ? left.GroupBy(key).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet() : null;
                for (int i = 0; i < left.Length; i++)
                {
                    if (matches[i] >= 0) continue;
                    string k = key(left[i]);
                    if (duplicateIds?.Contains(k) == true || !candidates.TryGetValue(k, out var queue) || !queue.TryDequeue(out int j)) continue;
                    matches[i] = j;
                    used[j] = true;
                }
            }
        }
        return differences.OrderBy(d => d.Anchor?.Section).ThenBy(d => d.Anchor?.Paragraph).ToList();
    }

    private static string Kind(string kind) => kind switch
    {
        "table" => "표", "image" => "그림", "shape" => "도형", "chart" => "차트", _ => "개체",
    };
}
