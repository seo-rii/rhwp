using System.Security.Cryptography;
using System.Text;

namespace Rhwp.WinUI;

internal sealed class ExplorerPreviewPayload
{
    internal const string FileName = "rhwp_native_ffi.dll";
    // The x64 native core imports the VC++ runtime. A portable bundle may ship those libraries
    // beside the core; an installed system runtime stays in System32 and needs no private copy.
    private static readonly string[] RuntimeNames =
    [
        "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll", "msvcp140_atomic_wait.dll",
        "msvcp140_codecvt_ids.dll", "vcruntime140.dll", "vcruntime140_1.dll",
    ];

    private sealed record Part(string Name, string Source, long Length, byte[] Digest)
    {
        internal bool Matches(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists || IsLink(file) || file.Length != Length) return false;
            using var input = file.OpenRead();
            return Digest.AsSpan().SequenceEqual(SHA256.HashData(input));
        }
    }

    private readonly Part[] parts;
    private readonly string hash;

    internal ExplorerPreviewPayload(string source)
    {
        string parent = Path.GetDirectoryName(source)!;
        var files = new List<Part>();
        using var manifest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string name in RuntimeNames.Prepend(FileName))
        {
            string path = name == FileName ? source : Path.Combine(parent, name);
            if (name != FileName && !File.Exists(path)) continue;
            if (IsLink(new FileInfo(path))) throw new IOException("미리 보기 원본 파일이 다른 경로를 가리킵니다.");
            using var input = File.OpenRead(path);
            byte[] digest = SHA256.HashData(input);
            files.Add(new(name, path, input.Length, digest));
            manifest.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
            manifest.AppendData(digest);
        }
        parts = files.ToArray();
        hash = Convert.ToHexStringLower(parts.Length == 1 ? parts[0].Digest : manifest.GetHashAndReset());
    }

    private static bool IsHash(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigit);

    internal static bool IsManagedPath(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFileName(path), FileName, StringComparison.OrdinalIgnoreCase))
            return false;
        string? folder = Path.GetDirectoryName(path);
        return folder is not null && IsHash(Path.GetFileName(folder)) &&
            string.Equals(Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLink(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private bool HasUnexpectedLibrary(DirectoryInfo folder) => folder.EnumerateFiles().Any(file =>
        string.Equals(file.Extension, ".dll", StringComparison.OrdinalIgnoreCase) &&
        !parts.Any(part => string.Equals(part.Name, file.Name, StringComparison.OrdinalIgnoreCase)));

    internal bool IsCurrent(string root, string path)
    {
        if (!string.Equals(Path.Combine(root, hash, FileName), path, StringComparison.OrdinalIgnoreCase)) return false;
        var parent = new DirectoryInfo(root);
        var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
        return parent.Exists && !IsLink(parent) && folder.Exists && !IsLink(folder) && !HasUnexpectedLibrary(folder) &&
            parts.All(part => part.Matches(Path.Combine(folder.FullName, part.Name)));
    }

    internal string Install(string root)
    {
        var parent = Directory.CreateDirectory(root);
        if (IsLink(parent)) throw new IOException("미리 보기 보관 폴더가 다른 경로를 가리킵니다.");
        var folder = parent.CreateSubdirectory(hash);
        if (IsLink(folder) || HasUnexpectedLibrary(folder))
            throw new IOException("미리 보기 버전 폴더에 배포 파일과 다른 라이브러리 또는 경로가 있습니다.");
        foreach (var part in parts)
        {
            string destination = Path.Combine(folder.FullName, part.Name);
            if (part.Matches(destination)) continue;
            string temporary = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(part.Source, temporary);
                if (!part.Matches(temporary)) throw new IOException("복사한 미리 보기 파일의 내용이 달라졌습니다.");
                File.Move(temporary, destination, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        return Path.Combine(folder.FullName, FileName);
    }

    // A preview host may still have the old version loaded. Leave its copy until a later change.
    internal static void CleanUnused(string root, string? registered)
    {
        try
        {
            var parent = new DirectoryInfo(root);
            if (!parent.Exists || IsLink(parent)) return;
            foreach (var folder in parent.EnumerateDirectories())
            {
                if (!IsHash(folder.Name) || IsLink(folder)) continue;
                string path = Path.Combine(folder.FullName, FileName);
                if (string.Equals(path, registered, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(path);
                    foreach (string name in RuntimeNames) File.Delete(Path.Combine(folder.FullName, name));
                    if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
