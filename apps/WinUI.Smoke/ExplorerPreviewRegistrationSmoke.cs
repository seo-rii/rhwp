using System.Runtime.Versioning;
using System.Text.Json.Nodes;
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

    private static IReadOnlyList<PreviewAssociation> Resolved(Func<string, bool> ours) =>
        WithThumbnails(ExplorerPreviewRegistration.Extensions.Select(ext =>
            new PreviewAssociation(ext, ours(ext) ? ExplorerPreviewRegistration.ClassId : null, null, null, false)));

    private static IReadOnlyList<PreviewAssociation> WithThumbnails(IEnumerable<PreviewAssociation> previews) =>
        previews.Concat(ExplorerPreviewRegistration.Extensions.Select(ext =>
            new PreviewAssociation(ext, ExplorerPreviewRegistration.ThumbnailClassId, null, null, false, true))).ToArray();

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
            var thumb = ExplorerPreviewRegistration.Association(".hwp", true);
            var thumbnailOwner = new PreviewValue("Previous.Thumbnail");
            registry.Write(thumb, thumbnailOwner);

            var state = ExplorerPreviewRegistration.Inspect(registry, root,
                _ => throw new Exception("default-off hashed a DLL"), () => throw new Exception("default-off queried Shell"));
            Check(!state.Registered && !state.NeedsRepair && !Directory.Exists(root), "fresh install stays off without staging");
            var first = new ExplorerPreviewPayload(source);
            string server = first.Install(root);
            Check(ExplorerPreviewPayload.IsManagedPath(root, server) && first.IsCurrent(root, server), "hashed native copy");
            ExplorerPreviewRegistration.Configure(registry, root, server);
            var legacy = JsonNode.Parse(registry.Read(ExplorerPreviewRegistration.ReceiptSlot)!.Text!)!.AsObject();
            legacy["Version"] = 2;
            registry.Write(ExplorerPreviewRegistration.ReceiptSlot, new(legacy.ToJsonString()));
            registry.Write(thumb, thumbnailOwner);
            Check(ExplorerPreviewRegistration.NeedsThumbnailUpgrade(registry, root), "prior preview opt-in is eligible for migration");
            ExplorerPreviewRegistration.Configure(registry, root, server);
            Check(!ExplorerPreviewRegistration.NeedsThumbnailUpgrade(registry, root) &&
                registry.Read(thumb)?.Text == ExplorerPreviewRegistration.ThumbnailClassId &&
                registry.Read(ExplorerPreviewRegistration.ThumbnailServer)?.Text == server, "first-page thumbnail installed beside preview");
            state = ExplorerPreviewRegistration.Inspect(registry, root, path => first.IsCurrent(root, path), () => Resolved(_ => true));
            Check(state.Registered && !state.NeedsRepair &&
                registry.Read(hwp)?.Text == ExplorerPreviewRegistration.ClassId && registry.Read(hwpx)?.Text == ExplorerPreviewRegistration.ClassId,
                "idempotent enable, both extensions and class settings");
            state = ExplorerPreviewRegistration.Inspect(registry, root, _ => true, () => Resolved(ext => ext != ".hwp"));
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
            state = ExplorerPreviewRegistration.Inspect(registry, root, path => portable.IsCurrent(root, path), () => Resolved(_ => true));
            Check(state.Registered && state.NeedsRepair, "previous bundle can be explicitly upgraded");
            ExplorerPreviewRegistration.Configure(registry, root, newServer);
            ExplorerPreviewPayload.CleanUnused(root, newServer);
            Check(!File.Exists(server) && File.Exists(newServer), "obsolete payload removed");
            File.Delete(newServer);
            state = ExplorerPreviewRegistration.Inspect(registry, root, path => portable.IsCurrent(root, path), () => Resolved(_ => true));
            Check(state.Registered && state.NeedsRepair && portable.Install(root) == newServer, "missing registered core repaired");

            var laterProvider = new PreviewValue("{2A01F047-AD92-46EA-A69D-1FB52575EAF9}");
            registry.Write(hwpx, laterProvider);
            ExplorerPreviewRegistration.Configure(registry, root, null);
            Check(registry.Read(thumb) == thumbnailOwner && registry.Read(hwp) == otherProvider && registry.Read(hwpx) == laterProvider &&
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
            CheckPrecedence(root, newServer);
            if (OperatingSystem.IsWindows()) CheckWindowsRollback(root, newServer);
            ExplorerPreviewPayload.CleanUnused(root, null);
            Check(!File.Exists(newServer) && !File.Exists(runtimeCopy), "disable cleans inactive payload");
            Console.WriteLine("Explorer preview registration, Shell selection, portable VC payload, repair and provider restoration passed.");
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    private static void CheckPrecedence(string root, string server)
    {
        Check(ExplorerPreviewRegistration.SafeProgId("HancomLegacyDocument") && !ExplorerPreviewRegistration.SafeProgId("image") &&
            !ExplorerPreviewRegistration.SafeProgId("AllFilesystemObjects"), "dedicated legacy ProgIDs and general Shell classes distinguished");
        var candidates = new[] { "Format.Private", "Format.Shared.1", "Format.Shared.2" };
        var exclusive = ExplorerPreviewRegistration.ExclusiveProgIds(candidates,
            [(".HWp", "Format.Private"), (".hwpx", "Format.Shared.1"), (".pdf", "Format.shared.1"),
             (".txt", "textfile"), (".txt", "Format.Cycle")], id => id switch
             {
                 "textfile" => "Format.Shared.2", "Format.Cycle" => "Format.Cycle", _ => null,
             });
        Check(exclusive.SetEquals(["Format.Private"]), "case-insensitive foreign defaults, compatible associations and current-version aliases");
        const string progId = "Hancom.Document.2024", original = "{11000000-0000-0000-0000-000000000001}";
        const string later = "{11000000-0000-0000-0000-000000000002}";
        string ours = ExplorerPreviewRegistration.ClassId;
        var registry = new MemoryRegistry();
        var prog = ExplorerPreviewRegistration.Association(progId);
        var sfa = ExplorerPreviewRegistration.Association(@"SystemFileAssociations\.hwpx");
        var old = new PreviewValue(original, Expand: true);
        registry.Write(prog, old);
        ExplorerPreviewRegistration.Configure(registry, root, server);
        ExplorerPreviewRegistration.ConfigureEffective(registry, Resolved(_ => true));
        Check(registry.Read(prog) == old && registry.Read(sfa) is null, "extension registration is sufficient without another override");
        var unreadable = ExplorerPreviewRegistration.Inspect(registry, root, _ => true, () => throw new IOException("read error"));
        Check(unreadable.Registered && unreadable.NeedsRepair && unreadable.Description.Contains("확인할 수 없습니다"), "failed Shell lookup still permits disabling");
        // The v1 backup is exactly the tuple used by the original single-file build.
        var legacy = JsonNode.Parse(registry.Read(ExplorerPreviewRegistration.ReceiptSlot)!.Text!)!.AsObject();
        legacy.Remove("Version"); legacy.Remove("Additional");
        registry.Write(ExplorerPreviewRegistration.ReceiptSlot, new(legacy.ToJsonString()));
        IReadOnlyList<PreviewAssociation> Shared(bool exclusive) => ExplorerPreviewRegistration.Extensions.Select(ext =>
            new PreviewAssociation(ext, registry.Read(prog)?.Text ?? original, progId, registry.Read(prog)?.Text ?? original, exclusive)).ToArray();
        ExplorerPreviewRegistration.ConfigureEffective(registry, Shared(true));
        ExplorerPreviewRegistration.ConfigureEffective(registry, Shared(true));
        Check(registry.Read(prog)?.Text == ours && registry.Read(sfa) is null, "one shared HWP/HWPX ProgID, v1 receipt and idempotent repair");
        var state = ExplorerPreviewRegistration.Inspect(registry, root, _ => true, () => WithThumbnails(Shared(true)));
        Check(state.Registered && !state.NeedsRepair, "the actual file resolves the dedicated ProgID");
        registry.Write(prog, new(later));
        ExplorerPreviewRegistration.ConfigureEffective(registry, Shared(true));
        ExplorerPreviewRegistration.Configure(registry, root, null);
        Check(registry.Read(prog) == new PreviewValue(later), "repair restores the latest third-party ProgID provider");

        registry.Write(prog, old);
        ExplorerPreviewRegistration.Configure(registry, root, server);
        ExplorerPreviewRegistration.ConfigureEffective(registry, Shared(true));
        ExplorerPreviewRegistration.ConfigureEffective(registry, Shared(false)); // A third file type now uses the same class.
        state = ExplorerPreviewRegistration.Inspect(registry, root, _ => true, () => WithThumbnails(Shared(false)));
        Check(registry.Read(prog) == old && state.Registered && !state.NeedsRepair && state.Description.Contains("공유"),
            "a shared non-HWP class is restored, with an actionable limit instead of endless repair");
        ExplorerPreviewRegistration.Configure(registry, root, null);

        var mixed = new MemoryRegistry();
        mixed.Write(sfa, old);
        ExplorerPreviewRegistration.Configure(mixed, root, server);
        IReadOnlyList<PreviewAssociation> Mixed() =>
        [
            new(".hwp", mixed.Read(prog)?.Text ?? original, progId, mixed.Read(prog)?.Text ?? original, true),
            new(".hwpx", mixed.Read(sfa)?.Text, null, null, false),
        ];
        ExplorerPreviewRegistration.ConfigureEffective(mixed, Mixed());
        Check(mixed.Read(prog)?.Text == ours && mixed.Read(sfa)?.Text == ours, "HKLM-only ProgID masked and precise SystemFileAssociations fallback");
        mixed.Write(sfa, new(later));
        var backup = JsonNode.Parse(mixed.Read(ExplorerPreviewRegistration.ReceiptSlot)!.Text!)!.AsObject();
        var keys = backup["CreatedKeys"]!.AsArray();
        for (int i = 0; i < keys.Count; i++) keys[i] = keys[i]!.GetValue<string>().ToUpperInvariant();
        mixed.Write(ExplorerPreviewRegistration.ReceiptSlot, new(backup.ToJsonString()));
        ExplorerPreviewRegistration.Configure(mixed, root, null);
        Check(mixed.Read(prog) is null && !mixed.KeyExists(@"Software\Classes\" + progId) && mixed.Read(sfa)?.Text == later,
            "remove the per-user overlay to reveal HKLM, preserve an external SFA change");
        foreach (string broad in new[] { @"Applications\app.exe", "*", "Unknown", "Kind.Document", "System.File", "AppXAbc" })
        {
            ExplorerPreviewRegistration.Configure(mixed, root, server);
            var queries = new PreviewAssociation[] { new(".hwp", original, broad, original, true), new(".hwpx", ours, null, null, false) };
            ExplorerPreviewRegistration.ConfigureEffective(mixed, queries);
            state = ExplorerPreviewRegistration.Inspect(mixed, root, _ => true, () => WithThumbnails(queries));
            Check(mixed.Read(ExplorerPreviewRegistration.Association(broad)) is null && state.Description.Contains("전용"), "protected class " + broad);
            ExplorerPreviewRegistration.Configure(mixed, root, null);
        }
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
            const string dedicatedClass = "PreviewSmoke.Hwp.1";
            var prioritySlot = ExplorerPreviewRegistration.Association(dedicatedClass);
            var queries = ExplorerPreviewRegistration.Extensions.Select(ext => new PreviewAssociation(ext, "prior", dedicatedClass, "prior", true)).ToArray();
            using (var aborted = new ExplorerRegistry(writable: true, prefix + @"\"))
                ExplorerPreviewRegistration.ConfigureEffective(aborted, queries);
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(read.Read(prioritySlot) is null && read.Read(ExplorerPreviewRegistration.Server)?.Text == server,
                    "interrupted supplemental transaction preserves the committed base registration");
            using (var write = new ExplorerRegistry(writable: true, prefix + @"\"))
            {
                ExplorerPreviewRegistration.ConfigureEffective(write, queries);
                write.Commit();
            }
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(read.Read(prioritySlot)?.Text == ExplorerPreviewRegistration.ClassId && ExplorerPreviewRegistration.HasProgIdBackup(read, dedicatedClass),
                    "Windows committed the supplemental ProgID with its backup");
            using (var write = new ExplorerRegistry(writable: true, prefix + @"\"))
            {
                ExplorerPreviewRegistration.Configure(write, root, null);
                write.Commit();
            }
            using (var read = new ExplorerRegistry(prefix: prefix + @"\"))
                Check(!read.KeyExists(@"Software\Classes\.hwpx") && !read.KeyExists(ExplorerPreviewRegistration.ClassKey) &&
                    !read.KeyExists(@"Software\Classes\" + dedicatedClass), "Windows removed only created empty keys");
        }
        finally { user.DeleteSubKeyTree(prefix, throwOnMissingSubKey: false); }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Explorer preview: " + label);
    }
}
