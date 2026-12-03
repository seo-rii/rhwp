using System.Text.Json;

namespace Rhwp.WinUI;

internal readonly record struct PreviewSlot(string Key, string Name = "");
// A null Text represents a non-string value that belongs to another application.
internal sealed record PreviewValue(string? Text, bool Expand = false);
internal sealed record ExplorerPreviewState(bool Registered, bool NeedsRepair, string Description);

internal sealed record PreviewAssociation(string Extension, string? Handler, string? ProgId, string? ProgIdHandler, bool Dedicated, bool Thumbnail = false)
{
    internal string ClassId => Thumbnail ? ExplorerPreviewRegistration.ThumbnailClassId : ExplorerPreviewRegistration.ClassId;
}

internal interface IPreviewRegistry
{
    PreviewValue? Read(PreviewSlot slot);
    void Write(PreviewSlot slot, PreviewValue? value);
    bool KeyExists(string key);
    void RemoveIfEmpty(string key);
}

internal static class ExplorerPreviewRegistration
{
    internal const string ClassId = "{E9B092C1-CAFB-4F07-8F2E-9058990E8526}";
    internal const string InterfaceId = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    internal const string ThumbnailClassId = "{6B75C145-6A40-41F3-9E0A-17FB3A2B25B5}";
    internal const string ThumbnailInterfaceId = "{E357FCCD-A995-4576-B01F-234630154E96}";
    internal const string SurrogateId = "{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}";
    private const string Classes = @"Software\Classes\";
    internal const string ClassKey = Classes + @"CLSID\" + ClassId;
    private const string ServerKey = ClassKey + @"\InprocServer32";
    internal const string HandlerList = @"Software\Microsoft\Windows\CurrentVersion\PreviewHandlers";
    internal const string StateKey = @"Software\rhwp\ExplorerPreview";
    private const string Name = "RHWP 한글 문서 미리 보기";
    private const string ThumbnailKey = Classes + @"CLSID\" + ThumbnailClassId;
    private const string ThumbnailServerKey = ThumbnailKey + @"\InprocServer32";
    internal static readonly PreviewSlot ThumbnailServer = new(ThumbnailServerKey);
    internal static readonly PreviewSlot Server = new(ServerKey);
    internal static readonly PreviewSlot ReceiptSlot = new(StateKey, "Registration");
    internal static readonly string[] Extensions = [".hwp", ".hwpx"];
    internal static PreviewSlot Association(string extension, bool thumbnail = false) =>
        new(Classes + extension + @"\shellex\" + (thumbnail ? ThumbnailInterfaceId : InterfaceId));

    private static string SlotClass(PreviewSlot slot) =>
        slot.Key.EndsWith(ThumbnailInterfaceId, StringComparison.OrdinalIgnoreCase) ? ThumbnailClassId : ClassId;

    private static IEnumerable<(string Id, PreviewSlot Slot)> ExtensionSlots() =>
        Extensions.SelectMany(ext => new[] { (ext, Association(ext)), ("thumbnail:" + ext, Association(ext, true)) });

    // Version 1 contains only Server, Previous (the two extension values) and CreatedKeys.
    private sealed record Receipt(string Server, Dictionary<string, PreviewValue?> Previous, HashSet<string> CreatedKeys,
        Dictionary<string, PreviewValue?>? Additional = null, int Version = 1);

    private static bool IsClassName(string? id) =>
        id is { Length: > 0 and <= 255 } && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    // The Shell consults these general classes for files, folders, perceived types or system objects.
    // A dedicated legacy document class is also legal without the customary vendor.component dots.
    private static readonly HashSet<string> GeneralClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Unknown", "AllFilesystemObjects", "Directory", "Folder", "Drive", "Drives", "Network", "Results", "DesktopBackground",
        "Applications", "AppID", "CLSID", "Interface", "TypeLib", "MIME", "SystemFileAssociations", "System", "Kind",
        "text", "image", "audio", "video", "compressed", "document", "application", "gamemedia", "contacts",
    };

    internal static bool SafeProgId(string? id) =>
        id is not null && IsClassName(id) && !GeneralClasses.Contains(id) &&
        !id.StartsWith("Kind.", StringComparison.OrdinalIgnoreCase) && !id.StartsWith("System.", StringComparison.OrdinalIgnoreCase) &&
        !id.StartsWith("AppX", StringComparison.OrdinalIgnoreCase);

    // The names are read from Shell/registry declarations, never supplied as writable key paths.
    internal static HashSet<string> ExclusiveProgIds(IEnumerable<string> candidates,
        IEnumerable<(string Extension, string? ProgId)> registrations, Func<string, string?> currentVersion)
    {
        var result = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (extension, progId) in registrations)
        {
            if (Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) continue;
            string? id = progId;
            while (!string.IsNullOrEmpty(id) && visited.Add(id))
            {
                result.Remove(id);
                if (result.Count == 0) return result;
                id = IsClassName(id) ? currentVersion(id) : null;
            }
        }
        return result;
    }

    internal static bool HasProgIdBackup(IPreviewRegistry registry, string progId, bool thumbnail = false) =>
        ReadReceipt(registry)?.Additional?.ContainsKey((thumbnail ? "thumbnail:progid:" : "progid:") + progId) == true;

    private static PreviewSlot AdditionalSlot(string id)
    {
        bool thumbnail = id.StartsWith("thumbnail:", StringComparison.OrdinalIgnoreCase);
        if (thumbnail) id = id[10..];
        if (id.StartsWith("system:", StringComparison.OrdinalIgnoreCase) && Extensions.Contains(id[7..], StringComparer.OrdinalIgnoreCase))
            return Association(@"SystemFileAssociations\" + id[7..], thumbnail);
        if (id.StartsWith("progid:", StringComparison.OrdinalIgnoreCase) && SafeProgId(id[7..]))
            return Association(id[7..], thumbnail);
        throw new InvalidDataException("미리 보기 백업에 지원하지 않는 파일 연결이 있습니다.");
    }

    private static IEnumerable<string> AssociationKeys(PreviewSlot slot)
    {
        string key = slot.Key;
        while (key.Length >= Classes.Length)
        {
            yield return key;
            key = key[..key.LastIndexOf('\\')];
        }
    }

    private static void RememberKeys(IPreviewRegistry registry, IEnumerable<string> keys, HashSet<string> created)
    {
        foreach (string key in keys)
            if (!registry.KeyExists(key)) created.Add(key);
    }

    private static void Restore(IPreviewRegistry registry, PreviewSlot slot, PreviewValue? original)
    {
        if (Is(registry.Read(slot), SlotClass(slot))) registry.Write(slot, original);
    }

    private static void Own(IPreviewRegistry registry, PreviewSlot slot, string id, Dictionary<string, PreviewValue?> previous)
    {
        var value = registry.Read(slot);
        if (Is(value, SlotClass(slot))) return;
        if (value is { Text: null }) throw new InvalidDataException($"{id}의 기존 미리 보기 제공자 값을 보관할 수 없습니다.");
        previous[id] = value;
        registry.Write(slot, new(SlotClass(slot)));
    }

    private static bool Same(string? text, string? other) => text is not null && string.Equals(text, other, StringComparison.OrdinalIgnoreCase);

    private static (HashSet<string> Slots, List<string> Restricted) Plan(Receipt receipt, IEnumerable<PreviewAssociation> associations)
    {
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restricted = new List<string>();
        foreach (var entry in associations)
        {
            bool ours = Same(entry.Handler, entry.ClassId);
            string prefix = entry.Thumbnail ? "thumbnail:" : "";
            string perType = prefix + "system:" + entry.Extension;
            string prog = prefix + "progid:" + entry.ProgId;
            // A file-specific ProgID takes precedence over SystemFileAssociations. Only take its
            // default preview value if the actual Shell item chose that provider and it is exclusive.
            if (Same(entry.ProgIdHandler, entry.Handler))
            {
                if (entry.Dedicated && SafeProgId(entry.ProgId))
                {
                    if (!ours || receipt.Additional!.ContainsKey(prog)) slots.Add(prog);
                }
                else if (!ours)
                    restricted.Add(DisplayKind(entry));
            }
            else if (!ours || receipt.Additional!.ContainsKey(perType))
                slots.Add(perType);
        }
        return (slots, restricted);
    }

    private static string DisplayKind(PreviewAssociation entry) =>
        entry.Extension[1..].ToUpperInvariant() + (entry.Thumbnail ? " 축소판" : " 미리 보기");

    private static (PreviewSlot Slot, string Value)[] ClassValues(string path) =>
    [
        (new(ClassKey), Name), (new(ClassKey, "AppID"), SurrogateId),
        (Server, path), (new(ServerKey, "ThreadingModel"), "Apartment"), (new(HandlerList, ClassId), Name),
        (new(ThumbnailKey), "RHWP 한글 문서 축소판"), (ThumbnailServer, path),
        (new(ThumbnailServerKey, "ThreadingModel"), "Apartment"),
    ];

    // Remember exactly which keys we introduce. In particular an empty HKCU extension key
    // left behind on uninstall can shadow a machine default owned by a different program.
    private static IEnumerable<string> KeysForRemoval()
    {
        foreach (string extension in Extensions)
        {
            yield return Association(extension).Key;
            yield return Association(extension, true).Key;
            yield return Classes + extension + @"\shellex";
            yield return Classes + extension;
        }
        yield return ThumbnailServerKey;
        yield return ThumbnailKey;
        yield return ServerKey;
        yield return ClassKey;
        yield return HandlerList;
        yield return StateKey;
    }

    private static Receipt? ReadReceipt(IPreviewRegistry registry)
    {
        if (registry.Read(ReceiptSlot) is not { } value) return null;
        if (value.Text is not null && JsonSerializer.Deserialize<Receipt>(value.Text) is
            { Server: not null, Previous: not null, CreatedKeys: not null, Version: 1 or 2 or 3 } receipt)
        {
            var extras = new Dictionary<string, PreviewValue?>(receipt.Additional ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (string id in extras.Keys) _ = AdditionalSlot(id);
            return receipt with { Additional = extras, CreatedKeys = new(receipt.CreatedKeys, StringComparer.OrdinalIgnoreCase) };
        }
        throw new InvalidDataException("미리 보기 등록의 백업 정보를 읽을 수 없습니다.");
    }

    internal static bool NeedsThumbnailUpgrade(IPreviewRegistry registry, string directory) =>
        ReadReceipt(registry) is { Version: < 3 } receipt && ExplorerPreviewPayload.IsManagedPath(directory, receipt.Server) &&
        Is(registry.Read(Server), receipt.Server);

    private static bool Is(PreviewValue? value, string? expected) => expected is not null &&
        value is { Expand: false, Text: not null } && string.Equals(value.Text, expected, StringComparison.OrdinalIgnoreCase);

    internal static ExplorerPreviewState Inspect(IPreviewRegistry registry, string directory,
        Func<string, bool> currentPayload, Func<IReadOnlyList<PreviewAssociation>> queryShell)
    {
        string? server = registry.Read(Server)?.Text;
        bool owned = ExplorerPreviewPayload.IsManagedPath(directory, server);
        bool[] connected = ExtensionSlots().Select(pair => Is(registry.Read(pair.Slot), SlotClass(pair.Slot))).ToArray();
        if (!owned && !connected.Any(value => value) && registry.Read(ReceiptSlot) is null)
            return new(false, false, "현재 사용자의 HWP와 HWPX 미리 보기가 꺼져 있습니다.");
        if (!owned || !ClassValues(server!).All(pair => Is(registry.Read(pair.Slot), pair.Value)) || !currentPayload(server!))
            return new(true, true, "등록된 미리 보기 파일을 현재 버전으로 복구할 수 있습니다.");
        IReadOnlyList<PreviewAssociation> live;
        try { live = queryShell(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or System.Security.SecurityException)
        {
            return new(true, true, "미리 보기가 등록되어 있지만 탐색기의 현재 연결을 확인할 수 없습니다.");
        }
        if (Extensions.Any(ext => live.Count(item => item.Extension == ext && !item.Thumbnail) != 1 ||
            live.Count(item => item.Extension == ext && item.Thumbnail) != 1))
            throw new InvalidDataException("두 문서 형식의 탐색기 연결을 확인할 수 없습니다.");
        var receipt = ReadReceipt(registry);
        if (receipt is null) return new(true, true, "미리 보기 등록 정보를 복구할 수 있습니다.");
        var (slots, restricted) = Plan(receipt, live);
        bool obsolete = receipt.Additional!.Keys.Except(slots, StringComparer.OrdinalIgnoreCase).Any();
        var missing = live.Where(item => !Same(item.Handler, item.ClassId)).Select(DisplayKind).ToArray();
        bool needsRepair = obsolete || connected.Contains(false) || slots.Any(id => !Is(registry.Read(AdditionalSlot(id)), SlotClass(AdditionalSlot(id))));
        if (restricted.Count != 0)
        {
            var remaining = missing.Except(restricted).ToArray();
            string other = remaining.Length == 0 ? "" : $" 탐색기가 {string.Join(", ", remaining)}에도 RHWP를 사용하지 않습니다.";
            return new(true, needsRepair, $"{string.Join(", ", restricted)} 기본 앱의 미리 보기가 우선합니다. 다른 파일 형식과 공유되거나 전용 여부를 확인할 수 없는 연결입니다." + other);
        }
        if (missing.Length != 0)
            return new(true, needsRepair, $"탐색기가 {string.Join(", ", missing)}에 RHWP를 사용하지 않습니다.");
        if (needsRepair) return new(true, true, "변경된 기본 앱에 맞춰 미리 보기 연결을 복구할 수 있습니다.");
        return new(true, false, "탐색기가 HWP와 HWPX의 미리 보기와 축소판에 RHWP를 사용합니다.");
    }

    // Called after the extension transaction is visible to the Shell. Save each overridden HKCU
    // value with the write in the same transaction. A null backup reveals the HKLM value again.
    internal static void ConfigureEffective(IPreviewRegistry registry, IReadOnlyList<PreviewAssociation> live)
    {
        var receipt = ReadReceipt(registry) ?? throw new InvalidDataException("미리 보기 등록 정보를 찾을 수 없습니다.");
        var (desired, _) = Plan(receipt, live);
        var extras = receipt.Additional!;
        foreach (string id in extras.Keys.Except(desired, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var slot = AdditionalSlot(id);
            Restore(registry, slot, extras[id]);
            extras.Remove(id);
            foreach (string key in AssociationKeys(slot).Where(receipt.CreatedKeys.Contains)) registry.RemoveIfEmpty(key);
        }
        foreach (string id in desired)
        {
            var slot = AdditionalSlot(id);
            RememberKeys(registry, AssociationKeys(slot), receipt.CreatedKeys);
            Own(registry, slot, id, extras);
        }
        registry.Write(ReceiptSlot, new(JsonSerializer.Serialize(receipt with { Version = 3 })));
    }

    // The caller commits this whole change in one Windows registry transaction.
    internal static void Configure(IPreviewRegistry registry, string directory, string? install)
    {
        var receipt = ReadReceipt(registry);
        string? previousServer = registry.Read(Server)?.Text;
        if (install is not null)
        {
            if (!ExplorerPreviewPayload.IsManagedPath(directory, install))
                throw new InvalidDataException("미리 보기 파일 경로를 확인할 수 없습니다.");
            var previous = receipt?.Previous ?? [];
            var created = receipt?.CreatedKeys ?? [];
            RememberKeys(registry, KeysForRemoval(), created);
            foreach (var (slot, expected) in ClassValues(install))
            {
                var current = registry.Read(slot);
                if (Is(current, expected)) continue;
                if (current is not null && !((slot == Server || slot == ThumbnailServer) &&
                    (Is(current, receipt?.Server) || ExplorerPreviewPayload.IsManagedPath(directory, current.Text))))
                    throw new InvalidDataException("이 미리 보기 클래스의 등록 정보를 다른 프로그램에서 사용하고 있습니다.");
                registry.Write(slot, new(expected));
            }
            foreach (var (id, slot) in ExtensionSlots())
                Own(registry, slot, id, previous);
            registry.Write(ReceiptSlot, new(JsonSerializer.Serialize(new Receipt(install, previous, created, receipt?.Additional, 3))));
        }
        else
        {
            foreach (var (id, slot) in ExtensionSlots())
                Restore(registry, slot, receipt?.Previous.GetValueOrDefault(id));
            if (receipt?.Additional is { } extras)
                foreach (var (id, previous) in extras) Restore(registry, AdditionalSlot(id), previous);
            string? ownedServer = receipt?.Server ?? previousServer;
            if (ExplorerPreviewPayload.IsManagedPath(directory, ownedServer))
            {
                bool ownsPreview = previousServer is null || Is(registry.Read(Server), ownedServer);
                var thumbnailServer = registry.Read(ThumbnailServer);
                bool ownsThumbnail = thumbnailServer is null || Is(thumbnailServer, ownedServer);
                foreach (var (slot, expected) in ClassValues(ownedServer!))
                {
                    bool owned = slot.Key.StartsWith(ThumbnailKey, StringComparison.OrdinalIgnoreCase) ? ownsThumbnail : ownsPreview;
                    if (owned && Is(registry.Read(slot), expected)) registry.Write(slot, null);
                }
            }
            registry.Write(ReceiptSlot, null);
            if (receipt is not null)
                foreach (string key in KeysForRemoval().Concat(receipt.Additional!.Keys.SelectMany(id => AssociationKeys(AdditionalSlot(id))))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Where(receipt.CreatedKeys.Contains).OrderByDescending(key => key.Length))
                    registry.RemoveIfEmpty(key);
        }
    }
}
