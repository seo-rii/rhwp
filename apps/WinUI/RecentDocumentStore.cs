using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed class RecentDocumentStore(string path)
{
    public const int Capacity = 20;
    public static readonly RecentDocumentStore Current = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "recent-documents.json"));
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public Task<string[]> ListAsync() => Task.Run(Read);

    public Task RecordAsync(string openedPath) => Normalize(openedPath) is { } fullPath
        ? ChangeAsync(previous => previous.Prepend(fullPath).Distinct(Paths).Take(Capacity).ToArray())
        : Task.CompletedTask;

    public Task RemoveAsync(string missingPath) =>
        ChangeAsync(previous => previous.Where(entry => !Paths.Equals(entry, missingPath)).ToArray());

    public Task ClearAsync() => ChangeAsync(_ => []);

    private static string? Normalize(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry) || !Path.IsPathFullyQualified(entry) || !FileActivation.IsDocumentPath(entry))
            return null;
        try
        {
            return Path.GetFullPath(entry);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private string[] Read()
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Covers twenty maximum-length Windows paths even with JSON Unicode escaping.
            if (file.Length > 4 * 1024 * 1024)
                return [];
            return (JsonSerializer.Deserialize<string?[]>(file) ?? []).Select(Normalize).OfType<string>()
                .Distinct(Paths).Take(Capacity).ToArray();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return [];
        }
    }

    private Task ChangeAsync(Func<string[], string[]> update) => Task.Run(() =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A second application process can open or clear history while this one is running.
        using FileStream gate = AcquireWriteLock();
        string[] previous = Read();
        string[] next = update(previous);
        if (next.Length == 0)
        {
            File.Delete(path);
            return;
        }
        if (next.SequenceEqual(previous, StringComparer.Ordinal))
            return;

        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, next);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    });

    private FileStream AcquireWriteLock()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (attempt < 50 && (error.HResult & 0xffff) is 11 or 32 or 33)
            {
                Thread.Sleep(20);
            }
        }
    }
}
