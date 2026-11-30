using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rhwp.WinUI;

internal static class AppUpdateSmoke
{
    private static readonly InstalledAppIdentity Identity = new("Rhwp.WinUI", "CN=RHWP", new(1, 0, 0, 0), "Rhwp.WinUI_family", "previous");
    private const string FileName = "rhwp-winui-1.0.1.0-x64.msix";
    private static readonly Uri Asset = new("https://github.com/edwardkim/rhwp/releases/download/v1.0.1/" + FileName);

    internal static async Task RunAsync()
    {
        var tmp = Directory.CreateTempSubdirectory("rhwp-update-");
        try
        {
            byte[] package = Package("CN=RHWP");
            var handler = new ReleaseHandler(package);
            using var http = new HttpClient(handler);
            var service = new AppUpdateService(http);
            AppUpdateRelease release = (await service.FindLatestAsync(Identity.Version, default))!;
            string directory = Path.Combine(tmp.FullName, "success");
            var update = await service.DownloadAsync(release, Identity, directory, null, default);
            Check(File.ReadAllBytes(update.Path).SequenceEqual(package), "verified download");
            Check(await service.FindLatestAsync(release.Version, default) is null, "no downgrade or repeated version");
            Check(!AppUpdateService.AllowedOrigin(new("http://github.com/edwardkim/rhwp/releases/download/x/y")) &&
                !AppUpdateService.AllowedOrigin(new("https://github.com/attacker/rhwp/releases/download/x/y")) &&
                !AppUpdateService.AllowedOrigin(new("https://release-assets.githubusercontent.com.evil/x")) &&
                !AppUpdateService.AllowedOrigin(new("https://api.github.com/repos/attacker/rhwp/releases/latest")), "origin restrictions");
            handler.AssetId++;
            await RejectAsync(() => service.DownloadAsync(release, Identity, Path.Combine(tmp.FullName, "stale"), null, default));
            handler.AssetId--;
            handler.DownloadBytes = (byte[])package.Clone(); handler.DownloadBytes[^1] ^= 1;
            string damaged = Path.Combine(tmp.FullName, "damaged");
            await RejectAsync(() => service.DownloadAsync(release, Identity, damaged, null, default));
            Check(!File.Exists(Path.Combine(damaged, FileName)), "damaged download cleanup");
            handler.DownloadBytes = package;
            handler.Redirect = new("https://attacker.example/package.msix");
            await RejectAsync(() => service.DownloadAsync(release, Identity, Path.Combine(tmp.FullName, "redirect"), null, default));
            handler.Redirect = null;
            var cancel = new CancellationTokenSource();
            string canceled = Path.Combine(tmp.FullName, "cancel");
            try { await service.DownloadAsync(release, Identity, canceled, new ImmediateProgress(_ => cancel.Cancel()), cancel.Token); throw new Exception("cancel accepted"); }
            catch (OperationCanceledException) { }
            Check(!File.Exists(Path.Combine(canceled, FileName)), "cancel removes only partial download");
            string existing = Path.Combine(tmp.FullName, "existing"); Directory.CreateDirectory(existing);
            string ownedByUser = Path.Combine(existing, FileName); await File.WriteAllTextAsync(ownedByUser, "keep existing");
            try { await service.DownloadAsync(release, Identity, existing, null, default); throw new Exception("existing file overwritten"); }
            catch (IOException) { }
            Check(await File.ReadAllTextAsync(ownedByUser) == "keep existing", "existing file retained on create failure");
            string wrong = Path.Combine(tmp.FullName, "wrong.msix");
            await File.WriteAllBytesAsync(wrong, Package("CN=Other"));
            try { AppUpdateService.ValidatePackage(wrong, Identity, release.Version); throw new Exception("wrong publisher accepted"); }
            catch (InvalidDataException) { }
            await File.WriteAllBytesAsync(wrong, Package("CN=RHWP", duplicate: true));
            try { AppUpdateService.ValidatePackage(wrong, Identity, release.Version); throw new Exception("duplicate manifest accepted"); }
            catch (InvalidDataException) { }
            await File.WriteAllBytesAsync(wrong, package);
            try { AppUpdateService.ValidatePackage(wrong, Identity with { Version = release.Version }, release.Version); throw new Exception("stale package accepted"); }
            catch (InvalidDataException) { }
            Check(AppUpdateService.ParseRelease(handler.Release(prerelease: true), Identity.Version) is null, "prerelease excluded");
            Console.WriteLine("Updates: official origin, version, publisher, hash, stale metadata, cancellation and file ownership passed.");
        }
        finally { tmp.Delete(true); }
    }

    private static byte[] Package(string publisher, bool duplicate = false)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Manifest(string name)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write($"<Package xmlns='http://schemas.microsoft.com/appx/manifest/foundation/windows10'><Identity Name='Rhwp.WinUI' Publisher='{publisher}' Version='1.0.1.0' ProcessorArchitecture='x64'/></Package>");
            }
            Manifest("AppxManifest.xml");
            if (duplicate) Manifest("appxmanifest.xml");
            using var signature = zip.CreateEntry("AppxSignature.p7x").Open();
            signature.Write("fixture only; Windows signature verification is a separate acceptance gate"u8);
        }
        return bytes.ToArray();
    }

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        private readonly byte[] package;
        internal ReleaseHandler(byte[] contents) { package = contents; DownloadBytes = contents; }
        internal long AssetId = 25;
        internal byte[] DownloadBytes;
        internal Uri? Redirect;
        internal byte[] Release(bool prerelease = false) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = 12, draft = false, prerelease, published_at = DateTimeOffset.UtcNow.AddDays(-1),
            assets = new object[]
            {
                new { id = AssetId, name = FileName, state = "uploaded", size = package.Length,
                    browser_download_url = Asset.AbsoluteUri, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(package)) },
                new { id = 26, name = FileName + ".sha256", state = "uploaded", size = 100,
                    browser_download_url = Asset.AbsoluteUri + ".sha256" },
            },
        });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.RequestUri == AppUpdateService.Releases) return Reply(new ByteArrayContent(Release()));
            if (request.RequestUri!.AbsoluteUri.EndsWith(".sha256", StringComparison.Ordinal))
                return Reply(new StringContent(Convert.ToHexString(SHA256.HashData(package)) + "  " + FileName));
            if (request.RequestUri == Asset)
            {
                if (Redirect is { } location)
                { var moved = new HttpResponseMessage(HttpStatusCode.Redirect); moved.Headers.Location = location; return Task.FromResult(moved); }
                return Reply(new ByteArrayContent(DownloadBytes));
            }
            throw new Exception("Unexpected external update request: " + request.RequestUri?.Host);
        }
        private static Task<HttpResponseMessage> Reply(HttpContent content) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
    private sealed class ImmediateProgress(Action<AppUpdateProgress> action) : IProgress<AppUpdateProgress>
    { public void Report(AppUpdateProgress value) => action(value); }
    private static async Task RejectAsync(Func<Task<DownloadedAppUpdate>> action)
    { try { await action(); throw new Exception("untrusted update accepted"); } catch (InvalidDataException) { } }
    private static void Check(bool success, string name)
    { if (!success) throw new Exception("App update contract failed: " + name); }
}
