using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

[JsonConverter(typeof(CamelCaseEnumConverter<NativeStoryKind>))]
internal enum NativeStoryKind { Header, Footer, Footnote, Endnote }

/// <summary>본문 밖에 따로 놓인 글. 표 칸 경로와 같은 주소를 쓰므로 종류로 구분한다.</summary>
internal sealed record NativeStory([property: JsonRequired] NativeStoryKind Kind,
    [property: JsonRequired] uint Section, byte? ApplyTo, [property: JsonRequired] uint PathLength)
{
    public bool IsHeaderFooter => Kind is NativeStoryKind.Header or NativeStoryKind.Footer;
    public string Label => Kind switch
    {
        NativeStoryKind.Header => "머리말",
        NativeStoryKind.Footer => "꼬리말",
        NativeStoryKind.Footnote => "각주",
        _ => "미주",
    };
    public string Scope => IsHeaderFooter
        ? $"{Label} · {Section + 1}구역 · {RangeLabel(ApplyTo ?? 0)}" : Label;

    /// <summary>이 글 안의 표 칸이나 글상자에 있는 자리.</summary>
    public bool IsNested(TextPosition position) => position.CellPath.Length > PathLength;

    public static string RangeLabel(byte applyTo) => applyTo switch { 1 => "짝수 쪽", 2 => "홀수 쪽", _ => "양쪽" };
}

internal sealed record NativePageHide(bool Header, bool Footer, bool MasterPage, bool Border, bool Fill, bool PageNumber);

internal sealed class CamelCaseEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase)
    where T : struct, Enum;

internal sealed partial class NativeWorkerDispatcher
{
    public Task<bool> SupportsStoryTextAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        using JsonDocument report = ReadSuccess(RhwpNative.SessionCapabilities());
        return HasCapability(report.RootElement, "storyTextEditing") &&
            HasCapability(report.RootElement, "documentQuery");
    }, cancellation);

    public Task<EditResult> EditStoryAsync(DocumentTarget expected, object action, CancellationToken cancellation) =>
        Dispatch(token => AdoptEditOutcome(expected, SubmitEditCommand(expected,
            new { command = "editStory", action }, token)), cancellation);

    public Task<EditResult> OpenHeaderFooterAsync(PageInfo current, bool isHeader, byte? applyTo,
        CancellationToken cancellation) => EditStoryAsync(current.Target,
            new { kind = "openHeaderFooter", page = current.Page, isHeader, applyTo }, cancellation);

    public Task<NativePageHide> GetPageHideAsync(PageInfo current, CancellationToken cancellation) =>
        QueryDocumentAsync<NativePageHide>(current.Target, new { kind = "pageHide", page = current.Page }, cancellation);

    public async Task<uint?> FindHeaderFooterPageAsync(PageInfo current, uint from, bool isHeader, bool forward,
        CancellationToken cancellation) => (await QueryDocumentAsync<NeighborPage>(current.Target,
            new { kind = "headerFooterNeighbor", page = from, isHeader, forward }, cancellation).ConfigureAwait(false)).Page;

    /// <summary>그 자리에 붙은 주석 번호의 종류.</summary>
    public async Task<NativeStoryKind?> FindNoteAsync(DocumentTarget expected, TextPosition position,
        CancellationToken cancellation) => (await QueryDocumentAsync<NoteMarker>(expected,
            new { kind = "noteAt", position }, cancellation).ConfigureAwait(false)).Note;

    /// <summary>문서를 바꾸지 않는 읽기 물음 하나.</summary>
    internal Task<T> QueryDocumentAsync<T>(DocumentTarget expected, object query, CancellationToken cancellation)
        where T : class => Dispatch(token =>
    {
        JsonElement reply = Submit(EnsureWorker(), new { op = "documentQuery", target = expected, query }, token,
            interactive: true);
        if (reply.GetProperty("kind").GetString() != "documentQuery" ||
            Read<DocumentTarget>(reply.GetProperty("target")) != expected)
            throw new InvalidDataException("조회하는 동안 문서가 바뀌었습니다.");
        return Read<T>(reply.GetProperty("data"));
    }, cancellation);

    private sealed record NeighborPage(uint? Page);
    private sealed record NoteMarker(NativeStoryKind? Note);
}
