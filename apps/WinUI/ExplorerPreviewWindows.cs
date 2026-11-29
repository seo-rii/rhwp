using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Rhwp.WinUI;

[SupportedOSPlatform("windows")]
internal static class ExplorerPreviewWindows
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rhwp", "ExplorerPreview");
    private static readonly Lazy<ExplorerPreviewPayload> Payload = new(LoadBundledPayload, LazyThreadSafetyMode.PublicationOnly);

    internal static ExplorerPreviewState Read()
    {
        using var registry = new ExplorerRegistry();
        return ExplorerPreviewRegistration.Inspect(registry, DirectoryPath, IsCurrent, ShellUsesRhwp);

        static bool IsCurrent(string path)
        {
            try { return File.Exists(path) && Payload.Value.IsCurrent(DirectoryPath, path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or DllNotFoundException or InvalidDataException)
            {
                // Even a build with a missing payload can turn off a previous installation.
                return false;
            }
        }
    }

    internal static void SetEnabled(bool enabled)
    {
        // Serialize cache cleanup and registration across portable copies and login sessions.
        using var identity = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(false, "Rhwp.ExplorerPreview.Registration." + identity.User!.Value,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15)))
                throw new IOException("다른 RHWP 창에서 미리 보기 설정을 변경하고 있습니다.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            string? server = enabled ? Payload.Value.Install(DirectoryPath) : null;
            using (var registry = new ExplorerRegistry(writable: true))
            {
                ExplorerPreviewRegistration.Configure(registry, DirectoryPath, server);
                registry.Commit();
            }
            SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x1000 /* SHCNF_FLUSH */, 0, 0);
        }
        finally
        {
            try
            {
                using var registry = new ExplorerRegistry();
                ExplorerPreviewPayload.CleanUnused(DirectoryPath, registry.Read(ExplorerPreviewRegistration.Server)?.Text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or System.Security.SecurityException) { }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static ExplorerPreviewPayload LoadBundledPayload()
    {
        // Let the same .NET loader as RhwpNative resolve the single-file extraction directory.
        // PATH and the working directory are not distribution directories.
        nint module = NativeLibrary.Load("rhwp_native_ffi", typeof(Rhwp.RhwpNative).Assembly,
            DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32);
        try
        {
            if (!NativeLibrary.TryGetExport(module, "DllGetClassObject", out _) ||
                !NativeLibrary.TryGetExport(module, "DllCanUnloadNow", out _))
                throw new InvalidDataException("현재 앱의 네이티브 라이브러리에는 탐색기 미리 보기 기능이 없습니다.");
            for (int capacity = 512; capacity <= 32768; capacity *= 2)
            {
                var name = new StringBuilder(capacity);
                uint count = GetModuleFileNameW(module, name, (uint)capacity);
                if (count == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (count == capacity) continue;
                string path = Path.GetFullPath(name.ToString());
                var search = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "")
                    .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(AppContext.BaseDirectory);
                if (string.Equals(Path.GetFileName(path), ExplorerPreviewPayload.FileName, StringComparison.OrdinalIgnoreCase) &&
                    search.Where(Path.IsPathFullyQualified).Any(dir => string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)), Path.GetDirectoryName(path),
                        StringComparison.OrdinalIgnoreCase)))
                    return new(path);
                throw new InvalidDataException("현재 앱에 포함된 미리 보기 파일을 확인할 수 없습니다.");
            }
            throw new PathTooLongException();
        }
        finally { NativeLibrary.Free(module); }
    }

    private static bool ShellUsesRhwp(string extension)
    {
        var result = new StringBuilder(64);
        uint count = (uint)result.Capacity;
        return AssocQueryStringW(0, 16 /* ASSOCSTR_SHELLEXTENSION */, extension,
            ExplorerPreviewRegistration.InterfaceId, result, ref count) == 0 &&
            string.Equals(result.ToString(), ExplorerPreviewRegistration.ClassId, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetModuleFileNameW(nint module, StringBuilder path, uint count);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint type, string extension, string extra,
        StringBuilder output, ref uint length);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(int change, uint flags, nint first, nint second);
}

// Transact the previous providers, both extensions and COM registration together. An error or a
// process exit before CommitTransaction rolls the whole change back in the user's registry.
[SupportedOSPlatform("windows")]
internal sealed class ExplorerRegistry : IPreviewRegistry, IDisposable
{
    private readonly RegistryKey user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
    private readonly SafeFileHandle? transaction;
    private readonly string prefix;
    private const int View64 = 0x0100, KeyRead = 0x20019, KeyWrite = 0x20006;

    internal ExplorerRegistry(bool writable = false, string prefix = "")
    {
        this.prefix = prefix;
        if (!writable) return;
        transaction = CreateTransaction(0, 0, 0, 0, 0, 0, "RHWP Explorer Preview");
        if (transaction.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            Dispose();
            throw new Win32Exception(error);
        }
    }

    private RegistryKey? Open(string key, bool writable = false, bool create = false)
    {
        string path = prefix + key;
        if (transaction is null)
        {
            if (writable) throw new InvalidOperationException();
            return user.OpenSubKey(path);
        }
        int access = View64 | KeyRead | (writable ? KeyWrite : 0);
        SafeRegistryHandle handle;
        int error = create
            ? RegCreateKeyTransactedW(user.Handle, path, 0, 0, 0, access, 0, out handle, out _, transaction, 0)
            : RegOpenKeyTransactedW(user.Handle, path, 0, access, out handle, transaction, 0);
        if (error == 0) return RegistryKey.FromHandle(handle, RegistryView.Registry64);
        handle.Dispose();
        if (!create && error is 2 or 3) return null;
        throw new Win32Exception(error);
    }

    public bool KeyExists(string path)
    {
        using var key = Open(path);
        return key is not null;
    }

    public PreviewValue? Read(PreviewSlot slot)
    {
        using var key = Open(slot.Key);
        var value = key?.GetValue(slot.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value switch
        {
            null => null,
            string text => new(text, key!.GetValueKind(slot.Name) == RegistryValueKind.ExpandString),
            _ => new(null),
        };
    }

    public void Write(PreviewSlot slot, PreviewValue? value)
    {
        using var key = Open(slot.Key, writable: true, create: value is not null);
        if (value is null) key?.DeleteValue(slot.Name, throwOnMissingValue: false);
        else if (value.Text is not null)
            key!.SetValue(slot.Name, value.Text, value.Expand ? RegistryValueKind.ExpandString : RegistryValueKind.String);
        else throw new InvalidDataException("보관한 미리 보기 제공자의 형식을 읽을 수 없습니다.");
    }

    public void RemoveIfEmpty(string path)
    {
        using (var key = Open(path))
            if (key is null || key.ValueCount != 0 || key.SubKeyCount != 0) return;
        int error = RegDeleteKeyTransactedW(user.Handle, prefix + path, View64, 0, transaction!, 0);
        if (error is not (0 or 2 or 3)) throw new Win32Exception(error);
    }

    internal void Commit()
    {
        if (!CommitTransaction(transaction!)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void Dispose()
    {
        transaction?.Dispose();
        user.Dispose();
    }

    [DllImport("ktmw32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(nint attributes, nint guid, uint options,
        uint isolationLevel, uint isolationFlags, uint timeout, string description);
    [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyTransactedW(SafeRegistryHandle user, string subKey, int options,
        int access, out SafeRegistryHandle result, SafeFileHandle transaction, nint reserved);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyTransactedW(SafeRegistryHandle user, string subKey, int reserved,
        nint keyClass, int options, int access, nint security, out SafeRegistryHandle result, out int disposition,
        SafeFileHandle transaction, nint extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyTransactedW(SafeRegistryHandle user, string subKey, int view,
        int reserved, SafeFileHandle transaction, nint extended);
}
