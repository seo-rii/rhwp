using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.WinUI;

internal sealed record SearchMatch(TextSelection Selection, [property: JsonRequired] bool Editable);
internal sealed record DocumentSearchResult(DocumentTarget Target, SearchMatch[] Matches, bool Truncated,
    bool OmittedContent);
internal sealed record ReplaceAllResult(EditResult Edit, int ReplacedCount, int SkippedReadOnly, bool OmittedContent);
internal sealed record SearchRectangle([property: JsonRequired] uint Page, CaretBounds Bounds);

// MoveAsync can advance the cursor before the corresponding selectionRects
// or page measurement finishes. Only the displayed selection is replaceable.
internal sealed record SearchHighlight(SearchNavigation Owner, DocumentSearchResult Results, int Index,
    ulong FontGeneration, SearchRectangle[] Rectangles)
{
    internal bool IsCurrent(SearchNavigation? navigation, PageInfo? active) =>
        ReferenceEquals(navigation, Owner) && ReferenceEquals(Owner.Results, Results) && Owner.Index == Index &&
        active is not null && active.Target == Results.Target && active.FontGeneration == FontGeneration;

    internal bool CanReplace(SearchNavigation? navigation, PageInfo? active) =>
        IsCurrent(navigation, active) && Rectangles.Length > 0 && (uint)Index < Results.Matches.Length &&
        Results.Matches[Index].Editable;
}

// Keep the first, current and known last pages. Native offsets include read-only
// matches, while highlights and replaceRange use a page-local index.
internal sealed class SearchNavigation(DocumentTarget target, string query, bool caseSensitive, bool paging)
{
    private const int Size = NativeWorkerDispatcher.MaxSearchMatches;
    private sealed record Page(int Offset, DocumentSearchResult Result)
    {
        public int End => Offset + Result.Matches.Length;
        public bool IsLast => !Result.Truncated || Result.Matches.Length < Size;
    }

    private Page? first, current, last;
    public DocumentSearchResult? Results => current?.Result;
    public int Index { get; private set; }
    public int Number => (current?.Offset ?? 0) + Index + 1;
    public int? Count => last?.End;
    public int Found { get; private set; }
    public bool Limited => last?.Result.Truncated == true;

    public bool Matches(DocumentTarget document, string text, bool sensitive) =>
        target == document && query == text && caseSensitive == sensitive;

    public async Task MoveAsync(int step, Func<int, Task<DocumentSearchResult>> load, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        async Task<Page> Read(int offset)
        {
            if (first?.Offset == offset) return first;
            if (current?.Offset == offset) return current;
            if (last?.Offset == offset) return last;
            DocumentSearchResult result = await load(offset);
            token.ThrowIfCancellationRequested();
            if (result.Target != target)
                throw new InvalidDataException("검색 결과의 문서가 변경되었습니다.");
            return new Page(offset, result);
        }

        first ??= await Read(0);
        if (!paging || first.IsLast)
            last = first;
        int next = current is null ? (step < 0 ? -1 : 0) : Number - 1 + step;
        if (next < 0 && last is null)
            last = await FindLastAsync(first, Read);
        if (last is not null)
            next = next < 0 ? Math.Max(0, last.End - 1) : next >= last.End ? 0 : next;

        Page page = await Read(next / Size * Size);
        if (page.Offset > 0 && page.Result.Matches.Length == 0)
        {
            // Truncated also describes a traversal limit. An empty continuation
            // ends the search even if it still reports truncated.
            last = current;
            page = first;
            next = 0;
        }
        else if (page.IsLast)
            last = page;
        current = page;
        Index = next - page.Offset;
        Found = Math.Max(Found, page.End);
    }

    private static async Task<Page> FindLastAsync(Page first, Func<int, Task<Page>> read)
    {
        // Previous from the first hit requires an unknown tail. Probe powers of
        // two, then bisect the remaining gap, bounded by Native's 256 KiB index.
        const int maxPages = 256 * 1024 / Size;
        Page lower = first;
        int upper = 1;
        while (upper < maxPages)
        {
            Page probe = await read(upper * Size);
            if (probe.Result.Matches.Length == 0) break;
            if (probe.IsLast) return probe;
            lower = probe;
            upper *= 2;
        }
        while (upper - lower.Offset / Size > 1)
        {
            int middle = (upper + lower.Offset / Size) / 2;
            Page probe = await read(middle * Size);
            if (probe.Result.Matches.Length == 0) upper = middle;
            else if (probe.IsLast) return probe;
            else lower = probe;
        }
        return lower;
    }
}

internal sealed partial class NativeWorkerDispatcher
{
    internal const int MaxSearchQueryBytes = 256;
    internal const int MaxSearchMatches = 128;
    private const int MaxNativeCellDepth = 32;
    private bool? workerTextSearch;
    private bool? workerReplaceAll;
    private bool searchStories;
    internal bool CanPageSearch { get; private set; }

    public Task<bool> CanSearchAsync(CancellationToken cancellation) => Dispatch(token =>
    {
        if (workerTextSearch is bool supported)
            return supported;

        using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
        workerTextSearch = HasCapability(capabilities.RootElement, "workerTextSearch");
        CanPageSearch = HasCapability(capabilities.RootElement, "workerSearchTextPage");
        searchStories = HasCapability(capabilities.RootElement, "storySearch");
        return workerTextSearch.Value;
    }, cancellation);

    public Task<DocumentSearchResult> SearchAsync(DocumentTarget expected, string query, bool caseSensitive,
        CancellationToken cancellation, int maxMatches = MaxSearchMatches, int offset = 0) => Dispatch(token =>
    {
        ValidateSearchQuery(query);
        if (maxMatches is < 1 or > MaxSearchMatches)
            throw new ArgumentOutOfRangeException(nameof(maxMatches));

        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        object request = SearchRequest(query, caseSensitive, maxMatches);
        object command = offset == 0
            ? new { op = "searchText", target = expected, request }
            : new { op = "searchTextPage", target = expected, request, offset };
        JsonElement reply = Submit(EnsureWorker(), command, token);
        // Both commands return the Native SearchText output variant.
        RequireSearchTarget(reply, "searchText", expected);
        SearchData result = Read<SearchData>(reply.GetProperty("result"));
        if (result.Matches is null || result.Matches.Length > maxMatches ||
            result.Matches.Any(match => match?.Selection is not TextSelection span ||
                span.Anchor?.CellPath is not { Length: <= MaxNativeCellDepth } address ||
                span.Focus?.CellPath is not { } focusAddress ||
                span.Anchor.Section != span.Focus.Section || span.Anchor.Paragraph != span.Focus.Paragraph ||
                address.Any(entry => entry is null) || !address.SequenceEqual(focusAddress) ||
                span.Anchor.ScalarOffset >= span.Focus.ScalarOffset))
            throw new InvalidDataException("Native 검색 결과의 텍스트 범위가 올바르지 않습니다.");

        return new DocumentSearchResult(expected, result.Matches, result.Truncated, result.OmittedContent);
    }, cancellation);

    public Task<SearchRectangle[]> GetSearchRectanglesAsync(PageInfo page, DocumentSearchResult result, int index,
        CancellationToken cancellation) => Dispatch(token =>
    {
        if (page.Target != result.Target)
            throw new InvalidOperationException("문서가 변경되었습니다. 다시 검색하세요.");

        JsonElement reply = Submit(EnsureWorker(),
            new { op = "selectionRects", target = result.Target, selection = result.Matches[index].Selection }, token);
        RequireSearchTarget(reply, "selectionRects", result.Target);
        SearchRectangle[] rectangles = Read<SearchRectangle[]>(reply.GetProperty("rects"));
        if (rectangles.Length > MaxSearchQueryBytes || rectangles.Any(rectangle =>
            rectangle is null || rectangle.Page >= page.PageCount ||
            rectangle.Bounds is not { } bounds ||
            !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            bounds.Width <= 0 || bounds.Height <= 0))
            throw new InvalidDataException("Native 검색 결과의 쪽 위치가 올바르지 않습니다.");

        return rectangles;
    }, cancellation);

    public Task<EditResult> ReplaceSearchMatchAsync(DocumentSearchResult result, int index, string text,
        CancellationToken cancellation)
    {
        SearchMatch match = result.Matches[index];
        if (!match.Editable)
            throw new InvalidOperationException("이 검색 결과는 편집할 수 없습니다.");

        return ApplyEdit(result.Target,
            new { op = "replaceRange", target = result.Target, selection = match.Selection, text }, cancellation);
    }

    public Task<bool> CanReplaceAllAsync(CancellationToken cancellation) => Dispatch(_ =>
    {
        if (workerReplaceAll is bool supported)
            return supported;

        using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
        supported = HasCapability(capabilities.RootElement, "replaceAllMatches");
        workerReplaceAll = supported;
        return supported;
    }, cancellation);

    public Task<ReplaceAllResult> ReplaceAllMatchesAsync(DocumentTarget expected, string query, bool caseSensitive,
        string text, CancellationToken cancellation) => Dispatch(token =>
    {
        ValidateSearchQuery(query);
        JsonElement reply = Submit(EnsureWorker(), new
        {
            op = "replaceAllMatches", target = expected,
            request = SearchRequest(query, caseSensitive, MaxSearchMatches), text,
        }, token);
        RequireSearchTarget(reply, "replaceAllMatches", expected);
        JsonElement result = reply.GetProperty("result");
        int replaced = result.GetProperty("replacedCount").GetInt32();
        int skipped = result.GetProperty("skippedReadOnly").GetInt32();
        bool omitted = result.GetProperty("omittedContent").GetBoolean();
        if (replaced is < 0 or > MaxSearchMatches || skipped < 0 || skipped > MaxSearchMatches - replaced)
            throw new InvalidDataException("Native 전체 바꾸기 결과의 항목 수가 올바르지 않습니다.");

        return new ReplaceAllResult(AdoptEditOutcome(expected, result), replaced, skipped, omitted);
    }, cancellation);

    /// <summary>엔진이 할 수 있으면 머리말·꼬리말과 주석, 글상자까지 찾는다.</summary>
    private object SearchRequest(string query, bool caseSensitive, int maxMatches)
    {
        if (workerTextSearch is null)
        {
            using JsonDocument capabilities = ReadSuccess(RhwpNative.SessionCapabilities());
            searchStories = HasCapability(capabilities.RootElement, "storySearch");
        }
        return searchStories
            ? new { query, caseSensitive, maxMatches, includeStories = true }
            : new { query, caseSensitive, maxMatches };
    }

    private static void ValidateSearchQuery(string query)
    {
        if (Encoding.UTF8.GetByteCount(query) is < 1 or > MaxSearchQueryBytes)
            throw new ArgumentException($"검색어는 UTF-8 기준 1~{MaxSearchQueryBytes}바이트여야 합니다.", nameof(query));
    }

    private static void RequireSearchTarget(JsonElement reply, string operation, DocumentTarget expected)
    {
        if (reply.GetProperty("kind").GetString() != operation ||
            Read<DocumentTarget>(reply.GetProperty("target")) != expected)
            throw new InvalidDataException("Native 검색 응답의 문서가 바뀌었습니다.");
    }

    private sealed record SearchData(SearchMatch[] Matches, [property: JsonRequired] bool Truncated,
        [property: JsonRequired] bool OmittedContent);
}
