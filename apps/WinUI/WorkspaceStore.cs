using System.Security.Cryptography;
using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record WorkspaceSnapshot(string File, DocumentFormat Format, int ByteLength, string Sha256);
internal sealed record WorkspaceObject(string Kind, uint Page, TextPosition? Table, NativePictureAddress? Drawing, double X, double Y);
internal sealed record WorkspaceCells(uint Page, string Phase, TextSelection Selection, uint[]? Indices);
internal sealed record WorkspaceView(double Zoom, uint Page, double Left, double Top, TextSelection? Selection,
    string[] Panels, string? ActivePanel, string? PropertyTitle, WorkspaceObject? Object, WorkspaceCells? Cells = null);
internal sealed record WorkspaceTab(Guid Id, string Title, DocumentFileLocation? Location, WorkspaceSnapshot? Snapshot,
    bool Dirty, WorkspaceView View);
internal sealed record WorkspaceWindow(Guid Id, int X, int Y, int Width, int Height, string Presentation,
    Guid? ActiveTab, WorkspaceTab[] Tabs);
internal sealed record WorkspaceState(int Version, Guid? ActiveWindow, WorkspaceWindow[] Windows)
{
    internal static readonly WorkspaceState Empty = new(1, null, []);
}

/// <summary>An exclusive per-profile journal with immutable document payloads and one atomic manifest.</summary>
internal sealed class WorkspaceStore : IDisposable
{
    internal const int MaxSnapshotBytes = 128 * 1024 * 1024;
    private const long MaxWorkspaceBytes = 1024L * 1024 * 1024;
    private const int MaxManifestBytes = 1024 * 1024;
    private const string SnapshotSuffix = ".workspace-document";
    private readonly string directory;
    private readonly FileStream ownership;
    private bool hasPublishedManifest;

    private WorkspaceStore(string directory, FileStream ownership)
    {
        this.directory = directory;
        this.ownership = ownership;
    }

    internal static WorkspaceStore? TryOpen(string directory)
    {
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("작업공간 폴더를 확인할 수 없습니다.");
        try
        {
            return new(directory, new FileStream(Path.Combine(directory, ".workspace.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException) { return null; }
    }

    internal Task<WorkspaceState?> ReadAsync() => Task.Run(async () =>
    {
        string path = Path.Combine(directory, "workspace.json");
        if (!File.Exists(path)) return null;
        await using var file = File.OpenRead(path);
        if (file.Length is < 2 or > MaxManifestBytes) throw new InvalidDataException("작업공간 기록의 크기가 올바르지 않습니다.");
        WorkspaceState value = await JsonSerializer.DeserializeAsync<WorkspaceState>(file)
            ?? throw new InvalidDataException("작업공간 기록을 읽을 수 없습니다.");
        Validate(value);
        return value;
    });

    internal Task<WorkspaceSnapshot> SaveSnapshotAsync(DocumentSnapshot snapshot) => Task.Run(async () =>
    {
        if (snapshot.Bytes.Length is < 1 or > MaxSnapshotBytes || !Enum.IsDefined(snapshot.Format))
            throw new InvalidDataException("작업공간 문서의 크기 또는 형식이 올바르지 않습니다.");
        string hash = Convert.ToHexString(SHA256.HashData(snapshot.Bytes));
        string name = hash + SnapshotSuffix;
        string path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            string staged = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await file.WriteAsync(snapshot.Bytes);
                    file.Flush(flushToDisk: true);
                }
                File.Move(staged, path);
            }
            finally { File.Delete(staged); }
        }
        return new WorkspaceSnapshot(name, snapshot.Format, snapshot.Bytes.Length, hash);
    });

    internal Task<DocumentSnapshot> LoadSnapshotAsync(WorkspaceSnapshot snapshot) => Task.Run(async () =>
    {
        ValidateSnapshot(snapshot);
        string path = Path.Combine(directory, snapshot.File);
        await using var file = File.OpenRead(path);
        if (file.Length != snapshot.ByteLength)
            throw new InvalidDataException("작업공간 문서의 길이가 변경되었습니다.");
        byte[] bytes = new byte[snapshot.ByteLength];
        await file.ReadExactlyAsync(bytes);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), snapshot.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("작업공간 문서의 내용이 손상되었습니다.");
        return new DocumentSnapshot(snapshot.Format, bytes);
    });

    internal Task SaveAsync(WorkspaceState state, bool skipUnchangedManifest = false) => Task.Run(async () =>
    {
        Validate(state);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(state);
        if (manifest.Length > MaxManifestBytes) throw new IOException("작업공간 기록의 크기 한도를 초과했습니다.");
        string path = Path.Combine(directory, "workspace.json");
        // Publish the first checkpoint under this journal ownership, including
        // when it matches the state restored from the previous process.
        if (!skipUnchangedManifest || !hasPublishedManifest || !await ManifestMatchesAsync(path, manifest))
        {
            string staged = Path.Combine(directory, ".workspace-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, true))
                {
                    await file.WriteAsync(manifest);
                    file.Flush(flushToDisk: true);
                }
                File.Move(staged, path, overwrite: true);
                hasPublishedManifest = true;
            }
            finally { File.Delete(staged); }
        }

        // Only unreferenced, content-addressed payloads created by this store are eligible.
        var retained = state.Windows.SelectMany(window => window.Tabs).Select(tab => tab.Snapshot?.File)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(directory, "*" + SnapshotSuffix))
        {
            string name = Path.GetFileName(file);
            if (IsSnapshotName(name) && !retained.Contains(name)) File.Delete(file);
        }
    });

    private static async Task<bool> ManifestMatchesAsync(string path, byte[] expected)
    {
        FileStream existing;
        try
        {
            existing = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        }
        catch (FileNotFoundException) { return false; }

        await using (existing)
        {
            if (existing.Length != expected.Length)
                return false;

            byte[] buffer = new byte[Math.Min(expected.Length, 4096)];
            for (int offset = 0; offset < expected.Length; offset += buffer.Length)
            {
                int count = Math.Min(buffer.Length, expected.Length - offset);
                if (await existing.ReadAtLeastAsync(buffer.AsMemory(0, count), count, throwOnEndOfStream: false) != count ||
                    !buffer.AsSpan(0, count).SequenceEqual(expected.AsSpan(offset, count)))
                    return false;
            }
            return true;
        }
    }

    internal static void Validate(WorkspaceState state)
    {
        if (state.Version != 1 || state.Windows is null || state.Windows.Length > 16)
            throw new InvalidDataException("지원하지 않는 작업공간 기록입니다.");
        var windows = new HashSet<Guid>();
        var tabs = new HashSet<Guid>();
        long bytes = 0;
        foreach (var window in state.Windows)
        {
            if (window is null || window.Id == Guid.Empty || !windows.Add(window.Id) ||
                window.Tabs is null || window.Tabs.Length > 64 || window.Width <= 0 || window.Height <= 0 ||
                window.Presentation is not ("normal" or "maximized" or "fullscreen"))
                throw new InvalidDataException("작업공간 창 정보를 확인할 수 없습니다.");
            foreach (var tab in window.Tabs)
            {
                if (tab is null || tab.Id == Guid.Empty || !tabs.Add(tab.Id) || tab.Title is null || tab.Title.Length > 4096 ||
                    tab.View is not { Panels: not null } view || view.Panels.Length > 2 ||
                    view.Panels.Any(panel => panel is not ("Chat" or "Properties")) ||
                    view.ActivePanel is not (null or "Chat" or "Properties") ||
                    !double.IsFinite(view.Zoom) || view.Zoom is < 0.1 or > 8 ||
                    !double.IsFinite(view.Left) || !double.IsFinite(view.Top) || view.Left < 0 || view.Top < 0 ||
                    view.Selection is { } selection && (!ValidPosition(selection.Anchor) || !ValidPosition(selection.Focus)) ||
                    view.Cells is { } cells && (view.Object is not null || !ValidCells(cells)) ||
                    tab.Location is { } location && (!Path.IsPathFullyQualified(location.Path) ||
                        location.Fingerprint is null || location.Fingerprint.ByteLength < 0))
                    throw new InvalidDataException("작업공간 탭 정보를 확인할 수 없습니다.");
                if (tab.Snapshot is { } snapshot)
                {
                    ValidateSnapshot(snapshot);
                    bytes += snapshot.ByteLength;
                }
                if (tabs.Count > 64 || bytes > MaxWorkspaceBytes)
                    throw new InvalidDataException("작업공간 문서 보관 한도를 초과했습니다.");
            }
            if (window.ActiveTab is { } active && !window.Tabs.Any(tab => tab.Id == active))
                throw new InvalidDataException("작업공간의 선택한 탭을 찾을 수 없습니다.");
        }
        if (state.ActiveWindow is { } selected && !windows.Contains(selected))
            throw new InvalidDataException("작업공간의 선택한 창을 찾을 수 없습니다.");
    }

    private static bool ValidPosition(TextPosition? position) =>
        position is { CellPath.Length: <= 8 } && Array.TrueForAll(position.CellPath, step => step is not null);

    private static bool ValidCells(WorkspaceCells cells)
    {
        if (cells.Selection is not { } selected || !ValidPosition(selected.Anchor) || !ValidPosition(selected.Focus) ||
            selected.Anchor.CellPath.Length == 0 || selected.Focus.CellPath.Length == 0) return false;
        if (cells.Phase != "Set")
            return cells.Phase is "Cell" or "Range" or "WholeTable" && cells.Indices is null;
        return cells.Indices is { Length: > 0 and <= 16_384 } indices &&
            indices.Distinct().Count() == indices.Length &&
            indices.Contains(selected.Anchor.CellPath[^1].Cell) && indices.Contains(selected.Focus.CellPath[^1].Cell);
    }

    private static bool IsSnapshotName(string value) =>
        value is not null && value.Length == 64 + SnapshotSuffix.Length && value.EndsWith(SnapshotSuffix, StringComparison.Ordinal) &&
        value.AsSpan(0, 64).ContainsAnyExcept("0123456789ABCDEF".AsSpan()) == false;

    private static void ValidateSnapshot(WorkspaceSnapshot snapshot)
    {
        if (!IsSnapshotName(snapshot.File) || !Enum.IsDefined(snapshot.Format) ||
            snapshot.ByteLength is < 1 or > MaxSnapshotBytes || snapshot.Sha256 != snapshot.File[..64])
            throw new InvalidDataException("작업공간 문서 사본을 확인할 수 없습니다.");
    }

    public void Dispose() => ownership.Dispose();
}
