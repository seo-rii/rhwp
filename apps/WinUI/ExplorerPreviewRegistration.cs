using System.Text.Json;

namespace Rhwp.WinUI;

internal readonly record struct PreviewSlot(string Key, string Name = "");
// A null Text represents a non-string value that belongs to another application.
internal sealed record PreviewValue(string? Text, bool Expand = false);
internal sealed record ExplorerPreviewState(bool Registered, bool NeedsRepair, string Description);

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
    internal const string SurrogateId = "{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}";
    private const string Classes = @"Software\Classes\";
    internal const string ClassKey = Classes + @"CLSID\" + ClassId;
    private const string ServerKey = ClassKey + @"\InprocServer32";
    internal const string HandlerList = @"Software\Microsoft\Windows\CurrentVersion\PreviewHandlers";
    internal const string StateKey = @"Software\rhwp\ExplorerPreview";
    private const string Name = "RHWP 한글 문서 미리 보기";
    internal static readonly PreviewSlot Server = new(ServerKey);
    internal static readonly PreviewSlot ReceiptSlot = new(StateKey, "Registration");
    private static readonly string[] Extensions = [".hwp", ".hwpx"];
    internal static PreviewSlot Association(string extension) => new(Classes + extension + @"\shellex\" + InterfaceId);

    private sealed record Receipt(string Server, Dictionary<string, PreviewValue?> Previous, HashSet<string> CreatedKeys);

    private static (PreviewSlot Slot, string Value)[] ClassValues(string path) =>
    [
        (new(ClassKey), Name), (new(ClassKey, "AppID"), SurrogateId),
        (Server, path), (new(ServerKey, "ThreadingModel"), "Apartment"), (new(HandlerList, ClassId), Name),
    ];

    // Remember exactly which keys we introduce. In particular an empty HKCU extension key
    // left behind on uninstall can shadow a machine default owned by a different program.
    private static IEnumerable<string> KeysForRemoval()
    {
        foreach (string extension in Extensions)
        {
            yield return Association(extension).Key;
            yield return Classes + extension + @"\shellex";
            yield return Classes + extension;
        }
        yield return ServerKey;
        yield return ClassKey;
        yield return HandlerList;
        yield return StateKey;
    }

    private static Receipt? ReadReceipt(IPreviewRegistry registry)
    {
        if (registry.Read(ReceiptSlot) is not { } value) return null;
        if (value.Text is not null && JsonSerializer.Deserialize<Receipt>(value.Text) is
            { Server: not null, Previous: not null, CreatedKeys: not null } receipt)
            return receipt;
        throw new InvalidDataException("미리 보기 등록의 백업 정보를 읽을 수 없습니다.");
    }

    private static bool Is(PreviewValue? value, string? expected) => expected is not null &&
        value is { Expand: false, Text: not null } && string.Equals(value.Text, expected, StringComparison.OrdinalIgnoreCase);

    internal static ExplorerPreviewState Inspect(IPreviewRegistry registry, string directory,
        Func<string, bool> currentPayload, Func<string, bool> shellUsesRhwp)
    {
        string? server = registry.Read(Server)?.Text;
        bool owned = ExplorerPreviewPayload.IsManagedPath(directory, server);
        bool[] connected = Extensions.Select(ext => Is(registry.Read(Association(ext)), ClassId)).ToArray();
        if (!owned && !connected.Any(value => value) && registry.Read(ReceiptSlot) is null)
            return new(false, false, "현재 사용자의 HWP와 HWPX 미리 보기가 꺼져 있습니다.");
        if (!owned || !ClassValues(server!).All(pair => Is(registry.Read(pair.Slot), pair.Value)) || !currentPayload(server!))
            return new(true, true, "등록된 미리 보기 파일을 현재 버전으로 복구할 수 있습니다.");
        string[] missing = Extensions.Where((ext, index) => !connected[index] || !shellUsesRhwp(ext))
            .Select(ext => ext[1..].ToUpperInvariant()).ToArray();
        if (missing.Length > 0)
            return new(true, true, $"탐색기가 {string.Join(", ", missing)} 미리 보기에 RHWP를 사용하지 않습니다.");
        return new(true, false, "탐색기가 HWP와 HWPX 미리 보기에 RHWP를 사용합니다.");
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
            foreach (string key in KeysForRemoval())
                if (!registry.KeyExists(key)) created.Add(key);
            foreach (var (slot, expected) in ClassValues(install))
            {
                var current = registry.Read(slot);
                if (Is(current, expected)) continue;
                if (current is not null && !(slot == Server &&
                    (Is(current, receipt?.Server) || ExplorerPreviewPayload.IsManagedPath(directory, current.Text))))
                    throw new InvalidDataException("이 미리 보기 클래스의 등록 정보를 다른 프로그램에서 사용하고 있습니다.");
                registry.Write(slot, new(expected));
            }
            foreach (string extension in Extensions)
            {
                var slot = Association(extension);
                var current = registry.Read(slot);
                if (Is(current, ClassId)) continue;
                if (current is { Text: null })
                    throw new InvalidDataException($"{extension}의 기존 미리 보기 제공자 값을 보관할 수 없습니다.");
                previous[extension] = current;
                registry.Write(slot, new(ClassId));
            }
            registry.Write(ReceiptSlot, new(JsonSerializer.Serialize(new Receipt(install, previous, created))));
        }
        else
        {
            foreach (string extension in Extensions)
            {
                var slot = Association(extension);
                if (Is(registry.Read(slot), ClassId))
                    registry.Write(slot, receipt?.Previous.GetValueOrDefault(extension));
            }
            string? ownedServer = receipt?.Server ?? previousServer;
            if (ExplorerPreviewPayload.IsManagedPath(directory, ownedServer) &&
                (previousServer is null || Is(registry.Read(Server), ownedServer)))
                foreach (var (slot, expected) in ClassValues(ownedServer!))
                    if (Is(registry.Read(slot), expected)) registry.Write(slot, null);
            registry.Write(ReceiptSlot, null);
            if (receipt is not null)
                foreach (string key in KeysForRemoval().Where(receipt.CreatedKeys.Contains))
                    registry.RemoveIfEmpty(key);
        }
    }
}
