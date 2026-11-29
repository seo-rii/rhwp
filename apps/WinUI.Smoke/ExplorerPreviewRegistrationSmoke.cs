using System.Runtime.Versioning;
using Microsoft.Win32;
using Rhwp.WinUI;

internal static class ExplorerPreviewRegistrationSmoke
{
    private sealed class MemoryRegistry : IPreviewRegistry
    {
        internal readonly Dictionary<PreviewSlot, PreviewValue> Values = [];
        internal readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase);
        public PreviewValue? Read(PreviewSlot slot) => Values.GetValueOrDefault(slot);
        public bool KeyExists(string key) => Keys.Contains(key);

        public void Write(PreviewSlot slot, PreviewValue? value)
        {
            if (value is null) { Values.Remove(slot); return; }
            string key = slot.Key;
            while (true)
            {
                Keys.Add(key);
                int last = key.LastIndexOf('\\');
                if (last < 0) break;
                key = key[..last];
            }
            Values[slot] = value;
        }

        public void RemoveIfEmpty(string key)
        {
            if (Values.Keys.Any(value => value.Key == key) ||
                Keys.Any(child => child.StartsWith(key + @"\", StringComparison.OrdinalIgnoreCase)))
                return;
            Keys.Remove(key);
        }
    }

    internal static void Run()
    {
        string temporary = Directory.CreateTempSubdirectory("rhwp-preview-option-").FullName;
        try
        {
            string root = Path.Combine(temporary, "ExplorerPreview");
            string source = Path.Combine(temporary, ExplorerPreviewPayload.FileName);
            File.WriteAllText(source, "first bundled native payload");
            var registry = new MemoryRegistry();
            var hwp = ExplorerPreviewRegistration.Association(".hwp");
            var hwpx = ExplorerPreviewRegistration.Association(".hwpx");
            var progId = new PreviewSlot(@"Software\Classes\.hwp");
            var userChoice = new PreviewSlot(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.hwp\UserChoice", "ProgId");
            var otherProvider = new PreviewValue("{6870DFBD-6AE9-4C24-B500-0C2026EBE985}", Expand: true);
            var otherProgram = new PreviewValue("Hancom.Document");
            registry.Write(progId, otherProgram);
            registry.Write(userChoice, otherProgram);
            registry.Write(hwp, otherProvider);

            var state = ExplorerPreviewRegistration.Inspect(registry, root,
                _ => throw new Exception("default-off hashed a DLL"), _ => throw new Exception("default-off queried Shell"));
            Check(!state.Registered && !state.NeedsRepair && !Directory.Exists(root), "fresh install stays off without staging");
            var first = new ExplorerPreviewPayload(source);
            string server = first.Install(root);
            Check(ExplorerPreviewPayload.IsManagedPath(root, server) && first.IsCurrent(root, server), "hashed native copy");
            ExplorerPreviewRegistration.Configure(registry, root, server);
            ExplorerPreviewRegistration.Configure(registry, root, server);
            state = ExplorerPreviewRegistration.Inspect(registry, root, path => first.IsCurrent(root, path), _ => true);
            Check(state.Registered && !state.NeedsRepair &&
                registry.Read(hwp)?.Text == ExplorerPreviewRegistration.ClassId && registry.Read(hwpx)?.Text == ExplorerPreviewRegistration.ClassId,
                "idempotent enable, both extensions and class settings");
            state = ExplorerPreviewRegistration.Inspect(registry, root, _ => true, ext => ext != ".hwp");
            Check(state.Registered && state.NeedsRepair && state.Description.Contains("HWP ", StringComparison.Ordinal),
                "effective Shell association checked");
            string relocated = Path.Combine(temporary, "relocated");
            Directory.CreateDirectory(relocated);
            string moved = Path.Combine(relocated, ExplorerPreviewPayload.FileName);
            File.Move(source, moved);
            Check(new ExplorerPreviewPayload(moved).IsCurrent(root, server), "portable executable location independent");

            File.WriteAllText(Path.Combine(relocated, "vcruntime140.dll"), "private VC runtime");
            File.WriteAllText(Path.Combine(relocated, "unrelated.dll"), "other bundled plugin");
            var portable = new ExplorerPreviewPayload(moved);
            string newServer = portable.Install(root);
            string runtimeCopy = Path.Combine(Path.GetDirectoryName(newServer)!, "vcruntime140.dll");
            Check(server != newServer && File.ReadAllText(runtimeCopy) == "private VC runtime" &&
                !File.Exists(Path.Combine(Path.GetDirectoryName(newServer)!, "unrelated.dll")), "only bundled VC dependencies are installed");
            File.WriteAllText(runtimeCopy, "private VC runtimx");
            Check(!portable.IsCurrent(root, newServer) && portable.Install(root) == newServer && portable.IsCurrent(root, newServer),
                "corrupt dependency repaired with verified bytes");
            state = ExplorerPreviewRegistration.Inspect(registry, root, path => portable.IsCurrent(root, path), _ => true);
            Check(state.Registered && state.NeedsRepair, "previous bundle can be explicitly upgraded");
            ExplorerPreviewRegistration.Configure(registry, root, newServer);
            ExplorerPreviewPayload.CleanUnused(root, newServer);
            Check(!File.Exists(server) && File.Exists(newServer), "obsolete payload removed");
            File.Delete(newServer);
            state = ExplorerPreviewRegistration.Inspect(registry, root, path => portable.IsCurrent(root, path), _ => true);
            Check(state.Registered && state.NeedsRepair && portable.Install(root) == newServer, "missing registered core repaired");

            var laterProvider = new PreviewValue("{2A01F047-AD92-46EA-A69D-1FB52575EAF9}");
            registry.Write(hwpx, laterProvider);
            ExplorerPreviewRegistration.Configure(registry, root, null);
            Check(registry.Read(hwp) == otherProvider && registry.Read(hwpx) == laterProvider &&
                registry.Read(progId) == otherProgram && registry.Read(userChoice) == otherProgram,
                "original provider restored with its type, later choice and default program preserved");
            Check(registry.Read(ExplorerPreviewRegistration.Server) is null &&
                !registry.KeyExists(ExplorerPreviewRegistration.ClassKey), "owned COM class removed");
            ExplorerPreviewRegistration.Configure(registry, root, newServer);
            registry.Write(hwpx, new("later provider during repair"));
            ExplorerPreviewRegistration.Configure(registry, root, newServer);
            ExplorerPreviewRegistration.Configure(registry, root, null);
            Check(registry.Read(hwpx) == new PreviewValue("later provider during repair"), "repair preserves latest prior choice");
            var fresh = new MemoryRegistry();
            ExplorerPreviewRegistration.Configure(fresh, root, newServer);
            ExplorerPreviewRegistration.Configure(fresh, root, null);
            Check(!fresh.KeyExists(@"Software\Classes\.hwp") && !fresh.KeyExists(@"Software\Classes\.hwpx"),
                "no empty per-user extension keys shadow machine associations");
            if (OperatingSystem.IsWindows()) CheckWindowsRollback(root, newServer);
            ExplorerPreviewPayload.CleanUnused(root, null);
            Check(!File.Exists(newServer) && !File.Exists(runtimeCopy), "disable cleans inactive payload");
            Console.WriteLine("Explorer preview registration, Shell selection, portable VC payload, repair and provider restoration passed.");
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckWindowsRollback(string root, string server)
    {
        string prefix = @"Software\rhwp\ExplorerPreviewSmoke-" + Guid.NewGuid().ToString("N");
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        try
        {
            using (var aborted = new ExplorerRegistry(writable: true, prefix + @"\"))
                ExplorerPreviewRegistration.Configure(aborted, root, server);
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(read.Read(ExplorerPreviewRegistration.Server) is null, "Windows rolls back uncommitted COM and extensions");
            string hwpx = prefix + @"\" + ExplorerPreviewRegistration.Association(".hwpx").Key;
            using (var wrongType = user.CreateSubKey(hwpx)) wrongType.SetValue("", 7, RegistryValueKind.DWord);
            try
            {
                using var rejected = new ExplorerRegistry(writable: true, prefix + @"\");
                ExplorerPreviewRegistration.Configure(rejected, root, server);
                throw new InvalidOperationException("Unexpected provider type was overwritten");
            }
            catch (InvalidDataException) { }
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(read.Read(ExplorerPreviewRegistration.Server) is null &&
                    read.Read(ExplorerPreviewRegistration.Association(".hwp")) is null, "Windows rolls back a partially executed registration");
            using (var protectedValue = user.OpenSubKey(hwpx))
                Check(protectedValue?.GetValue("") is 7, "existing unusual provider value preserved");
            user.DeleteSubKeyTree(prefix + @"\Software\Classes\.hwpx");
            using (var write = new ExplorerRegistry(writable: true, prefix + @"\"))
            {
                ExplorerPreviewRegistration.Configure(write, root, server);
                write.Commit();
            }
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(read.Read(ExplorerPreviewRegistration.Server)?.Text == server &&
                    read.Read(ExplorerPreviewRegistration.Association(".hwpx"))?.Text == ExplorerPreviewRegistration.ClassId, "Windows committed both");
            using (var write = new ExplorerRegistry(writable: true, prefix + @"\"))
            {
                ExplorerPreviewRegistration.Configure(write, root, null);
                write.Commit();
            }
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(!read.KeyExists(@"Software\Classes\.hwpx") && !read.KeyExists(ExplorerPreviewRegistration.ClassKey), "Windows removed only created empty keys");
        }
        finally { user.DeleteSubKeyTree(prefix, throwOnMissingSubKey: false); }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Explorer preview: " + label);
    }
}
