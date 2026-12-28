using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Rhwp.WinUI;

internal sealed record InstalledAppIdentity(string Name, string Publisher, Version Version, string FamilyName, string FullName);
internal sealed record AppUpdateRelease(long ReleaseId, long AssetId, Version Version, string FileName, long Bytes,
    Uri Download, Uri Checksum, string? Digest);
internal sealed record DownloadedAppUpdate(AppUpdateRelease Release, string Path, string Sha256);
internal sealed record AppUpdateProgress(long Bytes, long Total);

/// <summary>Only official release assets enter the native MSIX update path.</summary>
internal sealed class AppUpdateService(HttpClient client)
{
    internal const long MaxPackageBytes = 1024L * 1024 * 1024;
    internal static readonly Uri Releases = new("https://api.github.com/repos/edwardkim/rhwp/releases/latest");
    private static readonly Regex PackageName = new(@"^rhwp-winui-(\d+\.\d+\.\d+\.\d+)-x64\.msix$", RegexOptions.CultureInvariant);

    internal static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMinutes(15) };

    internal async Task<AppUpdateRelease?> FindLatestAsync(Version current, CancellationToken token)
    {
        using var response = await GetAsync(Releases, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        byte[] bytes = await ReadBoundedAsync(response.Content, 1024 * 1024, token);
        return ParseRelease(bytes, current);
    }

    internal static AppUpdateRelease? ParseRelease(byte[] bytes, Version current)
    {
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        long id = release.GetProperty("id").GetInt64();
        var published = release.GetProperty("published_at").GetDateTimeOffset();
        if (id <= 0 || published > DateTimeOffset.UtcNow.AddMinutes(10)) throw new InvalidDataException("업데이트 게시 정보를 확인할 수 없습니다.");
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        var candidates = new List<AppUpdateRelease>();
        foreach (var asset in assets)
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            Match match = PackageName.Match(name);
            if (!match.Success || !TryVersion(match.Groups[1].Value, out Version? version) || version <= current) continue;
            var checksums = assets.Where(item => item.GetProperty("name").GetString() == name + ".sha256").ToArray();
            if (checksums.Length != 1 || asset.GetProperty("state").GetString() != "uploaded") continue;
            long length = asset.GetProperty("size").GetInt64(), assetId = asset.GetProperty("id").GetInt64();
            var url = new Uri(asset.GetProperty("browser_download_url").GetString()!, UriKind.Absolute);
            var checksum = new Uri(checksums[0].GetProperty("browser_download_url").GetString()!, UriKind.Absolute);
            if (length is <= 0 or > MaxPackageBytes || assetId <= 0 || !IsReleaseAsset(url, name) ||
                !IsReleaseAsset(checksum, name + ".sha256")) throw new InvalidDataException("업데이트 파일의 출처 또는 크기가 올바르지 않습니다.");
            string? digest = asset.TryGetProperty("digest", out var hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
            candidates.Add(new(id, assetId, version!, name, length, url, checksum, digest));
        }
        return candidates.OrderByDescending(candidate => candidate.Version).FirstOrDefault();
    }

    internal async Task<DownloadedAppUpdate> DownloadAsync(AppUpdateRelease release, InstalledAppIdentity installed,
        string directory, IProgress<AppUpdateProgress>? progress, CancellationToken token)
    {
        AppUpdateRelease? latest = await FindLatestAsync(installed.Version, token);
        if (latest != release) throw new InvalidDataException("업데이트 정보가 바뀌었습니다. 다시 확인하세요.");
        using var checksum = await GetAsync(release.Checksum, token);
        checksum.EnsureSuccessStatusCode();
        string checksumText = System.Text.Encoding.UTF8.GetString(await ReadBoundedAsync(checksum.Content, 512, token)).Trim();
        string[] checksumParts = checksumText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (checksumParts.Length != 2 || checksumParts[0].Length != 64 || !checksumParts[0].All(char.IsAsciiHexDigit) ||
            checksumParts[1].TrimStart('*') != release.FileName)
            throw new InvalidDataException("업데이트 체크섬 파일이 올바르지 않습니다.");
        string expected = checksumParts[0].ToUpperInvariant();
        if (release.Digest is { } digest && !string.Equals(digest, "sha256:" + expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("릴리스 정보와 체크섬이 일치하지 않습니다.");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, release.FileName);
        bool owned = false;
        try
        {
            using var response = await GetAsync(release.Download, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != release.Bytes)
                throw new InvalidDataException("업데이트 다운로드 크기가 바뀌었습니다.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            owned = true;
            await using (var output = destination)
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            {
                byte[] buffer = new byte[65536]; long received = 0; int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    received += count;
                    if (received > release.Bytes) throw new InvalidDataException("업데이트 다운로드 크기를 초과했습니다.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    progress?.Report(new(received, release.Bytes));
                }
                if (received != release.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != expected)
                    throw new InvalidDataException("업데이트 다운로드가 손상되었습니다. 다시 다운로드하세요.");
                await output.FlushAsync(token);
            }
            ValidatePackage(path, installed, release.Version);
            return new(release, path, expected);
        }
        catch { if (owned) File.Delete(path); throw; }
    }

    internal static void ValidatePackage(string path, InstalledAppIdentity installed, Version expected)
    {
        using var archive = ZipFile.OpenRead(path);
        var manifests = archive.Entries.Where(entry => string.Equals(entry.FullName, "AppxManifest.xml", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (manifests.Length != 1 || manifests[0].Length is < 1 or > 1024 * 1024 || !archive.Entries.Any(entry => entry.FullName == "AppxSignature.p7x"))
            throw new InvalidDataException("서명된 MSIX 패키지를 확인할 수 없습니다.");
        using var stream = manifests[0].Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
        var manifest = XDocument.Load(reader);
        XNamespace ns = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        XElement identity = manifest.Root?.Element(ns + "Identity") ?? throw new InvalidDataException("MSIX 식별자가 없습니다.");
        if ((string?)identity.Attribute("Name") != installed.Name || (string?)identity.Attribute("Publisher") != installed.Publisher ||
            (string?)identity.Attribute("ProcessorArchitecture") != "x64" ||
            !TryVersion((string?)identity.Attribute("Version"), out Version? version) || version != expected || version <= installed.Version)
            throw new InvalidDataException("업데이트의 게시자, 앱 식별자 또는 버전이 현재 설치와 일치하지 않습니다.");
    }

    private static bool TryVersion(string? value, out Version? version) =>
        Version.TryParse(value, out version) && version.Revision >= 0 && version.Major <= 65535 && version.Minor <= 65535 &&
        version.Build <= 65535 && version.Revision <= 65535;

    private static bool IsReleaseAsset(Uri uri, string name) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Host == "github.com" && uri.AbsolutePath.StartsWith("/edwardkim/rhwp/releases/download/", StringComparison.Ordinal) &&
        Uri.UnescapeDataString(uri.Segments[^1]) == name;

    internal static bool AllowedOrigin(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0 && (uri.Host == "api.github.com" && uri.AbsolutePath == Releases.AbsolutePath ||
            uri.Host == "github.com" && uri.AbsolutePath.StartsWith("/edwardkim/rhwp/releases/download/", StringComparison.Ordinal) ||
            uri.Host == "release-assets.githubusercontent.com" || uri.Host == "objects.githubusercontent.com");

    private async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            if (!AllowedOrigin(uri)) throw new InvalidDataException("업데이트 다운로드의 출처가 바뀌었습니다.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("rhwp-winui/1.0");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                Uri? next = response.Headers.Location;
                response.Dispose();
                if (next is null) throw new InvalidDataException("업데이트 다운로드 주소가 없습니다.");
                uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                continue;
            }
            // Also reject an unexpected redirect if an injected handler redirects internally.
            if (response.RequestMessage?.RequestUri is { } actual && !AllowedOrigin(actual))
            { response.Dispose(); throw new InvalidDataException("업데이트 응답 출처가 올바르지 않습니다."); }
            return response;
        }
        throw new InvalidDataException("업데이트 다운로드 주소가 반복됩니다.");
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken token)
    {
        await using var input = await content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192]; int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("업데이트 응답의 크기를 초과했습니다.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
