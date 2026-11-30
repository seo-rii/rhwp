using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.ApplicationModel;

namespace Rhwp.WinUI;

internal static class AppUpdateWindows
{
    internal static string DirectoryPath
    {
        get
        {
            // Both the packaged UI and its independent installer use the physical LocalState path.
            try { return Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "updates"); }
            catch (Exception error) when (error is InvalidOperationException or COMException)
            { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "WinUI", "updates"); }
        }
    }
    internal static string ResultPath => Path.Combine(DirectoryPath, "last-result.json");

    internal static InstalledAppIdentity? InstalledIdentity()
    {
        try
        {
            var package = Package.Current;
            if (package.SignatureKind is PackageSignatureKind.None or PackageSignatureKind.Store) return null;
            var id = package.Id; var version = id.Version;
            return new(id.Name, id.Publisher, new(version.Major, version.Minor, version.Build, version.Revision), id.FamilyName, id.FullName);
        }
        catch (InvalidOperationException) { return null; }
        catch (COMException) { return null; }
    }

    internal static string? LastResult()
    {
        try
        {
            if (!File.Exists(ResultPath)) return null;
            using var file = new FileStream(ResultPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 64 * 1024) return null;
            using var json = JsonDocument.Parse(file);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var statusValue) ||
                statusValue.ValueKind != JsonValueKind.String) return null;
            string? status = statusValue.GetString();
            string? message = root.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            return status switch
            {
                "installed" => "업데이트가 설치되었습니다. " + message,
                "canceled" => "업데이트를 취소했습니다. 이전 버전을 계속 사용합니다.",
                "failed" => "업데이트를 설치하지 못했습니다. " + message +
                    (root.TryGetProperty("previousRetained", out var retained) && retained.ValueKind == JsonValueKind.True
                        ? " 이전 설치가 유지되었습니다." : " 설치 상태를 확인한 뒤 다시 시도하세요."),
                "waiting" => "이전 업데이트 설치가 완료되지 않았습니다. 다시 확인하세요.",
                _ => null,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { Debug.WriteLine(error); return null; }
    }

    internal static async Task VerifyDownloadAsync(DownloadedAppUpdate update, InstalledAppIdentity identity, CancellationToken token)
    {
        await using (var input = File.OpenRead(update.Path))
            if (Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != update.Sha256)
                throw new InvalidDataException("다운로드한 업데이트가 변경되었습니다.");
        AppUpdateService.ValidatePackage(update.Path, identity, update.Release.Version);
        await Task.Run(() => VerifyTrust(update.Path), token);
    }

    internal static async Task<Process> StartInstallerAsync(DownloadedAppUpdate update, InstalledAppIdentity identity, CancellationToken token)
    {
        Directory.CreateDirectory(DirectoryPath);
        string operation = Guid.NewGuid().ToString("N");
        string cancelPath = Path.Combine(DirectoryPath, operation + ".cancel");
        string script = Path.Combine(DirectoryPath, operation + ".ps1");
        using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("Rhwp.WinUI.ApplyUpdate.ps1")
            ?? throw new InvalidOperationException("업데이트 설치 도우미를 찾을 수 없습니다."))
        using (var file = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None)) source.CopyTo(file);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File", script,
            "-PackagePath", update.Path, "-ExpectedSha256", update.Sha256, "-IdentityName", identity.Name,
            "-Publisher", identity.Publisher, "-Version", update.Release.Version.ToString(), "-FamilyName", identity.FamilyName,
            "-PreviousFullName", identity.FullName, "-WaitProcessId", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-ResultPath", ResultPath, "-OperationId", operation, "-CancelPath", cancelPath }) start.ArgumentList.Add(argument);
        Process process = Process.Start(start) ?? throw new IOException("업데이트 설치 도우미를 시작할 수 없습니다.");
        try
        {
            _ = process.Handle; // Retain the live process handle before observing completion.
            long deadline = Environment.TickCount64 + 30000;
            while (Environment.TickCount64 < deadline)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new IOException($"업데이트 도우미가 종료되었습니다. ({process.ExitCode}) " + LastResult());
                try
                {
                    await using var resultFile = new FileStream(ResultPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var result = await JsonDocument.ParseAsync(resultFile, cancellationToken: token);
                    if (result.RootElement.GetProperty("operationId").GetString() == operation &&
                        result.RootElement.GetProperty("status").GetString() == "waiting") return process;
                }
                catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException) { }
                await Task.Delay(100, token);
            }
            throw new TimeoutException("업데이트 도우미를 준비하지 못했습니다. 앱은 계속 열려 있습니다.");
        }
        catch
        {
            try { await File.WriteAllTextAsync(cancelPath, operation, CancellationToken.None); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Debug.WriteLine(error); }
            process.Dispose();
            throw;
        }
    }

    // Windows' MSIX SIP verifies the package's Authenticode chain. Deployment also
    // checks that the signature publisher is bound to the manifest identity.
    private static void VerifyTrust(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        nint pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, pointer, false);
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2,
            Revocation = 1, UnionChoice = 1, File = pointer, StateAction = 1, Flags = 0x80 };
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        try
        {
            int status = WinVerifyTrust(new nint(-1), ref action, ref data);
            if (status != 0) throw new InvalidDataException($"업데이트 서명을 신뢰할 수 없습니다. (0x{status:X8})");
        }
        finally
        {
            data.StateAction = 2;
            _ = WinVerifyTrust(new nint(-1), ref action, ref data);
            Marshal.DestroyStructure<TrustFile>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public nint Handle; public nint Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size; public nint Callback; public nint Sip; public uint UiChoice; public uint Revocation;
        public uint UnionChoice; public nint File; public uint StateAction; public nint State;
        public nint Url; public uint Flags; public uint UiContext; public nint SignatureSettings;
    }
    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
}
