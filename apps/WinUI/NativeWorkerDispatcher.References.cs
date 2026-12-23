using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

[JsonConverter(typeof(CamelCaseEnumConverter<NativeLinkKind>))]
internal enum NativeLinkKind { Web, Mail, DocumentAnchor, RelativeFile, LocalFile, RegisteredApplication }

/// <summary>글에 걸린 링크. 책갈피 링크면 Url이 없고, 열면 안 되는 주소는 Destination이 없다.</summary>
internal sealed record NativeDocumentLink([property: JsonRequired] uint FieldId, TextSelection Selection, string Text,
    string? Url, string? Bookmark, NativeLinkKind? Destination);

/// <summary>문서의 책갈피. Place와 Control은 고치거나 지울 때 그대로 돌려준다.</summary>
internal sealed record NativeBookmark(string Name, bool Block, [property: JsonRequired] JsonElement Place,
    [property: JsonRequired] uint Control, TextSelection? Selection);

internal sealed record NativeFieldProperties(string Name, string Guide, string Memo, bool Editable);
internal sealed record NativeFormField([property: JsonRequired] uint FieldId, TextSelection Selection, bool Empty,
    NativeFieldProperties Properties);
internal sealed record NativeFilledField([property: JsonRequired] uint FieldId, string Name, string Guide, string Value);
internal sealed record NativeFieldValue(uint FieldId, string Value);

/// <summary>엔진이 받는 길이. UTF-8 바이트로 센다.</summary>
internal static class ReferenceText
{
    public const int NameBytes = 256;
    public const int LinkBytes = 2048;
    public const int GuideBytes = 2048;
    public const int ValueBytes = 8192;

    public static bool Fits(string text, int maxBytes, bool allowEmpty = false) =>
        (allowEmpty || !string.IsNullOrWhiteSpace(text)) && !text.Any(char.IsControl) &&
        Encoding.UTF8.GetByteCount(text) <= maxBytes;

    /// <summary>앞부분을 줄여 쓴 웹 주소와 메일 주소를 완전한 주소로 바꾼다.</summary>
    public static string CompleteAddress(string typed)
    {
        string address = typed.Trim();
        if (address.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return "https://" + address;
        int at = address.IndexOf('@');
        return at > 0 && at < address.Length - 1 && address.AsSpan().IndexOfAny(":/\\ ") < 0
            ? "mailto:" + address : address;
    }
}

internal sealed partial class NativeWorkerDispatcher
{
    public Task<bool> SupportsReferenceEditingAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(report.RootElement, "referenceEditing") &&
            HasCapability(report.RootElement, "documentQuery");
    }, cancellation);

    public Task<EditResult> EditReferenceAsync(DocumentTarget expected, object action, CancellationToken cancellation) =>
        EditCommandAsync(expected, new { command = "editReference", action }, cancellation);

    public async Task<NativeDocumentLink?> FindLinkAsync(DocumentTarget expected, TextPosition position,
        CancellationToken cancellation) => (await QueryDocumentAsync<LinkAnswer>(expected,
            new { kind = "linkAt", position }, cancellation).ConfigureAwait(false)).Link;

    public async Task<NativeBookmark[]> GetBookmarksAsync(DocumentTarget expected, CancellationToken cancellation) =>
        (await QueryDocumentAsync<BookmarkAnswer>(expected, new { kind = "bookmarks" }, cancellation)
            .ConfigureAwait(false)).Bookmarks;

    public async Task<NativeFormField?> FindFieldAsync(DocumentTarget expected, TextPosition position,
        CancellationToken cancellation) => (await QueryDocumentAsync<FieldAnswer>(expected,
            new { kind = "fieldAt", position }, cancellation).ConfigureAwait(false)).Field;

    public async Task<NativeFilledField[]> GetFieldsAsync(DocumentTarget expected, CancellationToken cancellation) =>
        (await QueryDocumentAsync<FieldsAnswer>(expected, new { kind = "fields" }, cancellation)
            .ConfigureAwait(false)).Fields;

    private sealed record LinkAnswer(NativeDocumentLink? Link);
    private sealed record BookmarkAnswer([property: JsonRequired] NativeBookmark[] Bookmarks);
    private sealed record FieldAnswer(NativeFormField? Field);
    private sealed record FieldsAnswer([property: JsonRequired] NativeFilledField[] Fields);
}
