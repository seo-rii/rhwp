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
        return ExplorerPreviewRegistration.Inspect(registry, DirectoryPath, IsCurrent, () => QueryAssociations(registry));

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

    internal static void UpgradeIfEnabled()
    {
        using var registry = new ExplorerRegistry();
        if (ExplorerPreviewRegistration.NeedsThumbnailUpgrade(registry, DirectoryPath))
            SetEnabled(true, upgradeOnly: true);
    }

    internal static void SetEnabled(bool enabled, bool upgradeOnly = false)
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
            if (upgradeOnly)
            {
                using var registry = new ExplorerRegistry();
                if (!ExplorerPreviewRegistration.NeedsThumbnailUpgrade(registry, DirectoryPath)) return;
            }
            string? server = enabled ? Payload.Value.Install(DirectoryPath) : null;
            using (var registry = new ExplorerRegistry(writable: true))
            {
                ExplorerPreviewRegistration.Configure(registry, DirectoryPath, server);
                registry.Commit();
            }
            NotifyShell();
            if (enabled)
            {
                // Shell queries see committed registry values. The first receipt can already undo
                // the whole base registration if the app exits before this supplementary transaction.
                using var snapshot = new ExplorerRegistry();
                var associations = QueryAssociations(snapshot);
                using var supplement = new ExplorerRegistry(writable: true);
                ExplorerPreviewRegistration.ConfigureEffective(supplement, associations);
                supplement.Commit();
                NotifyShell();
            }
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

    private static void NotifyShell() => SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x1000 /* SHCNF_FLUSH */, 0, 0);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid kind, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IQueryAssociations associations);
    }

    [ComImport, Guid("C46CA590-3C3F-11D2-BEE6-0000F805CA57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IQueryAssociations
    {
        [PreserveSig] int Init(uint flags, [MarshalAs(UnmanagedType.LPWStr)] string name, nint key, nint window);
        [PreserveSig] int GetString(uint flags, uint type, [MarshalAs(UnmanagedType.LPWStr)] string? extra,
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder output, ref uint length);
    }

    [ComImport, Guid("4E530B0A-E611-4C77-A3AC-9031D022281B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationAssociationRegistration
    {
        [PreserveSig] int QueryCurrentDefault([MarshalAs(UnmanagedType.LPWStr)] string extension, int type, int level,
            [MarshalAs(UnmanagedType.LPWStr)] out string? progId);
    }

    private static string? ReadString(RegistryKey? key, string name = "") =>
        key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

    private static string? EffectiveProgId(string extension)
    {
        var output = new StringBuilder(256);
        uint length = (uint)output.Capacity;
        return AssocQueryStringW(0, 20 /* ASSOCSTR_PROGID */, extension, null, output, ref length) == 0 ?
            output.ToString() : null;
    }

    private static List<PreviewAssociation> QueryAssociations(IPreviewRegistry registry)
    {
        int hr = CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
        if (hr < 0 && hr != unchecked((int)0x80010106) /* already STA */) Marshal.ThrowExceptionForHR(hr);
        try { return FileAssociations(registry); }
        finally { if (hr >= 0) CoUninitialize(); }
    }

    private static List<PreviewAssociation> FileAssociations(IPreviewRegistry registry)
    {
        // Ask for the actual file-system item's ordered association array. A lookup on just
        // ".hwp" can see a different slot from Explorer when the default application has a ProgID.
        using var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
        var result = new List<PreviewAssociation>(4);
        var directory = Directory.CreateTempSubdirectory("rhwp-preview-associations-");
        try
        {
            foreach (string extension in ExplorerPreviewRegistration.Extensions)
            {
                string file = Path.Combine(directory.FullName, "document" + extension);
                using (File.Create(file)) { }
                SHCreateItemFromParsingName(file, 0, typeof(IShellItem).GUID, out var item);
                string? handler, thumbnail, progId;
                try
                {
                    item.BindToHandler(0, new Guid("BEA9EF17-82F1-4F60-9284-4F8DB75C3BE9"), typeof(IQueryAssociations).GUID, out var array);
                    try
                    {
                        string? Get(uint field, string? extra = null)
                        {
                            var output = new StringBuilder(256);
                            uint length = (uint)output.Capacity;
                            return array.GetString(0, field, extra, output, ref length) == 0 ? output.ToString() : null;
                        }
                        handler = Get(16 /* ASSOCSTR_SHELLEXTENSION */, ExplorerPreviewRegistration.InterfaceId);
                        thumbnail = Get(16, ExplorerPreviewRegistration.ThumbnailInterfaceId);
                        progId = Get(20 /* ASSOCSTR_PROGID */) ?? EffectiveProgId(extension);
                        if (string.IsNullOrEmpty(progId))
                        {
                            var regType = Type.GetTypeFromCLSID(new Guid("591209C7-767B-42B2-9FBA-44EE4615F2C7"), true)!;
                            var registration = (IApplicationAssociationRegistration)Activator.CreateInstance(regType)!;
                            try { if (registration.QueryCurrentDefault(extension, 0 /* AT_FILEEXTENSION */, 1 /* AL_EFFECTIVE */, out progId) != 0) progId = null; }
                            finally { Marshal.ReleaseComObject(registration); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(array); }
                }
                finally { Marshal.ReleaseComObject(item); }
                AddAssociation(handler, ExplorerPreviewRegistration.InterfaceId, false);
                AddAssociation(thumbnail, ExplorerPreviewRegistration.ThumbnailInterfaceId, true);

                void AddAssociation(string? chosen, string interfaceId, bool isThumbnail)
                {
                    string? resolvedProgId = progId;
                    bool safe = ExplorerPreviewRegistration.SafeProgId(resolvedProgId);
                    // A version-independent ProgID can refer to the provider through CurVer. Generic
                    // application classes may also be read to explain a limit, but are never modified.
                    string? preview = null;
                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (string? id = resolvedProgId; id is { Length: > 0 and <= 255 } && !id.StartsWith('\\') &&
                        !id.Contains("..", StringComparison.Ordinal) && visited.Add(id);)
                    {
                        using var slot = classes.OpenSubKey(id + @"\shellex\" + interfaceId);
                        if (slot?.GetValue("") is string provider && string.Equals(provider, chosen, StringComparison.OrdinalIgnoreCase))
                        {
                            resolvedProgId = id;
                            safe &= ExplorerPreviewRegistration.SafeProgId(id);
                            preview = provider;
                            break;
                        }
                        using var version = classes.OpenSubKey(id + @"\CurVer");
                        id = ReadString(version);
                    }
                    result.Add(new(extension, chosen, resolvedProgId, preview, safe, isThumbnail));
                }
            }
        }
        finally { directory.Delete(recursive: true); }

        // Ordinary document opens never enter here. Check the registered universe only for a
        // ProgID that actually supplies the current preview and that we might need to override.
        var candidates = result.Where(a => a.Dedicated && a.ProgIdHandler is not null &&
            string.Equals(a.ProgIdHandler, a.Handler, StringComparison.OrdinalIgnoreCase) &&
            (!string.Equals(a.Handler, a.ClassId, StringComparison.OrdinalIgnoreCase) ||
                ExplorerPreviewRegistration.HasProgIdBackup(registry, a.ProgId!, a.Thumbnail)))
            .Select(a => a.ProgId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (candidates.Count != 0)
        {
            var exclusive = ExclusiveProgIds(candidates, classes);
            for (int i = 0; i < result.Count; i++)
                if (candidates.Contains(result[i].ProgId!)) result[i] = result[i] with { Dedicated = exclusive.Contains(result[i].ProgId!) };
        }
        return result;
    }

    // A ProgID can also be offered as a non-default handler for another extension. Include
    // HKCU and HKLM defaults, OpenWithProgids, active file choices and app capability mappings.
    private static HashSet<string> ExclusiveProgIds(HashSet<string> candidates, RegistryKey classes)
    {
        try
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var userClasses = user.OpenSubKey(@"Software\Classes");
            using var machineClasses = machine.OpenSubKey(@"Software\Classes");
            using var userExt = user.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts");
            var roots = new[] { userClasses, machineClasses, userExt };
            IEnumerable<(string, string?)> Registrations()
            {
                var extensions = roots.SelectMany(key => key?.GetSubKeyNames() ?? []).Where(k => k.StartsWith('.'))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Except(ExplorerPreviewRegistration.Extensions, StringComparer.OrdinalIgnoreCase);
                foreach (string extension in extensions)
                {
                    yield return (extension, EffectiveProgId(extension));
                    foreach (var root in roots)
                    {
                        using var ext = root?.OpenSubKey(extension);
                        yield return (extension, ReadString(ext));
                        yield return (extension, ReadString(ext, "PerceivedType"));
                        using var available = ext?.OpenSubKey("OpenWithProgids");
                        foreach (string id in available?.GetValueNames() ?? []) yield return (extension, id);
                        if (ReferenceEquals(root, userExt))
                        {
                            using var choice = ext?.OpenSubKey("UserChoice");
                            yield return (extension, ReadString(choice, "ProgId"));
                        }
                    }
                }
                using var user32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
                using var machine32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                foreach (var root in new[] { user, machine, user32, machine32 })
                {
                    using var registered = root.OpenSubKey(@"Software\RegisteredApplications");
                    foreach (string name in registered?.GetValueNames() ?? [])
                    {
                        if (ReadString(registered, name) is not { Length: > 0 } path) continue;
                        using var formats = root.OpenSubKey(path + @"\FileAssociations");
                        foreach (string extension in formats?.GetValueNames() ?? [])
                            if (extension.StartsWith('.')) yield return (extension, ReadString(formats, extension));
                    }
                }
            }
            return ExplorerPreviewRegistration.ExclusiveProgIds(candidates, Registrations(), id =>
            {
                using var curVer = classes.OpenSubKey(id + @"\CurVer");
                return ReadString(curVer);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // If an association cannot be inspected, do not claim this ProgID is exclusive.
            return [];
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint mode);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string file, nint context, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetModuleFileNameW(nint module, StringBuilder path, uint count);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint type, string extension, string? extra,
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
