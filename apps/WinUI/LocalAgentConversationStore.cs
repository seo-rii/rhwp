using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

// Archives contain display text and decisions, never executable commands or old native addresses.
// Resuming always starts a fresh MCP observation against the newly opened document.
internal sealed record LocalAgentArchivedEdit(int Id, string Location, string Before, string After,
    string Status, string? Failure);
internal sealed record LocalAgentArchivedTurn(string Instruction, string Reply, string? Notice,
    LocalAgentArchivedEdit[] Edits, string[] Tools);
internal sealed record LocalAgentConversation(int Schema, string DocumentKey, string SessionId,
    DateTimeOffset Updated, DocumentFileFingerprint? Fingerprint, LocalAgentProvider Provider,
    LocalAgentTurn[] Context, LocalAgentArchivedTurn[] Turns);

internal sealed class LocalAgentConversationStore(string directory)
{
    internal const int MaxTurns = 48;
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> lastWrites = [];

    internal static string DocumentKey(string path) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));

    internal static string RecoveryKey(string id) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes("recovery:" + id)));

    internal Task SaveAsync(LocalAgentConversation value, CancellationToken token = default) =>
        Task.Run(() => SaveCoreAsync(value, token), token);

    private async Task SaveCoreAsync(LocalAgentConversation value, CancellationToken token)
    {
        Validate(value);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        while (bytes.Length > MaxBytes && value.Turns.Length > 1)
        {
            value = value with { Turns = value.Turns[1..] };
            bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        }
        if (bytes.Length > MaxBytes)
        {
            value = value with { Turns = value.Turns.Select(t => t with { Edits = t.Edits.Select(e => e with
                { Before = Abbreviate(e.Before), After = Abbreviate(e.After) }).ToArray() }).ToArray() };
            bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        }
        if (bytes.Length > MaxBytes) throw new InvalidDataException("AI 대화 기록의 크기 제한을 넘었습니다.");
        await writes.WaitAsync(token).ConfigureAwait(false);
        string? staged = null;
        try
        {
            EnsureDirectory(create: true);
            string path = Path.Combine(directory, value.DocumentKey + "-" + value.SessionId + ".json");
            if (lastWrites.TryGetValue(path, out var previous) && previous > value.Updated) return;
            staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(staged, options))
            {
                await file.WriteAsync(bytes, token).ConfigureAwait(false);
                await file.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staged, path, overwrite: true);
            staged = null;
            lastWrites[path] = value.Updated;
            if (lastWrites.Count > 256) lastWrites.Remove(lastWrites.Keys.First());
            // Each window owns a different session file. Retention never overwrites another window.
            foreach (var old in Files(value.DocumentKey).OrderByDescending(File.GetLastWriteTimeUtc).Skip(12))
                TryDelete(old);
            foreach (var old in Files(null).OrderByDescending(File.GetLastWriteTimeUtc).Skip(256))
                TryDelete(old);
        }
        finally
        {
            if (staged is not null) TryDelete(staged);
            writes.Release();
        }
    }

    internal async Task<LocalAgentConversation?> ReadLatestAsync(string key, CancellationToken token = default) =>
        (await ReadRecentAsync(key, 1, token).ConfigureAwait(false)).FirstOrDefault();

    internal async Task<LocalAgentConversation[]> ReadRecentAsync(string key, int count = 12, CancellationToken token = default)
    {
        if (!ValidKey(key)) throw new ArgumentException("잘못된 문서 기록 식별자입니다.", nameof(key));
        if (count is < 1 or > 12) throw new ArgumentOutOfRangeException(nameof(count));
        if (!EnsureDirectory(create: false)) return [];
        var found = new List<LocalAgentConversation>();
        foreach (string path in Files(key).OrderByDescending(File.GetLastWriteTimeUtc).Take(12))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    8192, FileOptions.Asynchronous);
                if (file.Length is <= 0 or > MaxBytes) continue;
                var bytes = new byte[(int)file.Length];
                await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                var value = JsonSerializer.Deserialize<LocalAgentConversation>(bytes, Json);
                if (value is null || value.DocumentKey != key) continue;
                Validate(value);
                found.Add(value);
                if (found.Count == count) break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // A damaged or concurrently removed archive must not prevent opening the document.
            }
        }
        return found.ToArray();
    }

    private IEnumerable<string> Files(string? key) => Directory.EnumerateFiles(directory, (key ?? "*") + "-*.json")
        .Where(path => Path.GetFileName(path) is { Length: 102 } name && ValidKey(name[..64]) &&
            Guid.TryParseExact(name.Substring(65, 32), "N", out _));

    private bool EnsureDirectory(bool create)
    {
        if (create) Directory.CreateDirectory(directory);
        else if (!Directory.Exists(directory)) return false;
        if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("AI 기록 위치가 일반 폴더가 아닙니다.");
        return true;
    }

    private static bool ValidKey(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigit);
    internal static string ArchiveText(string text) => Abbreviate(text);
    private static string Abbreviate(string text) => text.Length <= 1024 ? text :
        text[..(char.IsHighSurrogate(text[1023]) ? 1023 : 1024)] + "\n(긴 내용은 기록에서 생략됨)";
    private static void Validate(LocalAgentConversation value)
    {
        if (value.Schema != 1 || !ValidKey(value.DocumentKey) || !Guid.TryParseExact(value.SessionId, "N", out _) ||
            !Enum.IsDefined(value.Provider) || value.Context is not { Length: <= 12 } ||
            value.Turns is not { Length: <= MaxTurns } || value.Context.Any(t => t is null ||
                t.Instruction is null || t.Reply is null || t.Instruction.Length > LocalAgentCli.MaxInstructionLength ||
                t.Reply.Length > LocalAgentCli.MaxResponseLength) || value.Turns.Any(t => t is null ||
                t.Instruction is null || t.Reply is null || t.Instruction.Length > LocalAgentCli.MaxInstructionLength ||
                t.Reply.Length > LocalAgentCli.MaxResponseLength || t.Edits is not { Length: <= LocalAgentContext.MaxTargets } ||
                t.Tools is not { Length: <= 192 } || t.Edits.Any(e => e is null || e.Location is null || e.Before is null ||
                    e.After is null || e.Status is null) || t.Tools.Any(s => s is null)))
            throw new InvalidDataException("AI 대화 기록의 형식이 올바르지 않습니다.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
