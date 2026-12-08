using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record LocalAgentMcpTool(string Name, string Description, object InputSchema,
    Func<LocalAgentContext, bool> Available,
    Func<LocalAgentContext, JsonElement, LocalAgentProposal>? Propose = null,
    Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Read = null, string? DocumentMatch = null);

internal abstract record LocalAgentOperation(string Label)
{
    // Only a command whose complete precondition is the same addressed text may
    // opt into the existing independent-cell rebase after another accepted edit.
    internal virtual bool CanRebase => false;
    internal virtual bool RechecksRemoteTarget => false;
    internal virtual string DisplayBefore(string original) => original;
    internal virtual string? DisplayLocation => null;
    internal virtual string DisplayAfter(string replacement) => replacement.Length == 0 ? "(비우기)" : replacement;
    internal virtual string? EmptyPreviewHint => null;
    internal virtual TextSelection PreviewRange(TextSelection target) => target;
    internal virtual IReadOnlyList<TextSelection> PreviewRanges(TextSelection target) => [PreviewRange(target)];
    internal virtual Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare => null;
    internal abstract Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page,
        LocalAgentContext context, TextSelection range, CancellationToken token);
}

internal static partial class LocalAgentDocumentTools
{
    private static readonly Dictionary<string, LocalAgentMcpTool> Registered;

    // Tool schemas capture fields declared in other parts of this class.
    static LocalAgentDocumentTools() => Registered = Build();

    private static Dictionary<string, LocalAgentMcpTool> Build()
    {
        var tools = new List<LocalAgentMcpTool>();
        AddBodyTools(tools);
        AddPageAuthoringTools(tools);
        AddCellParagraphRead(tools);
        AddReadTools(tools);
        AddHeaderFooterTools(tools);
        AddFormattingTools(tools);
        AddTableTools(tools);
        AddObjectTools(tools);
        AddCommandTools(tools);
        if (tools.Any(t => (t.Propose is null) == (t.Read is null)))
            throw new InvalidOperationException("A document tool must provide one typed read or proposal handler.");
        return tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }
    internal static IEnumerable<LocalAgentMcpTool> For(LocalAgentContext context) =>
        context.Source is null ? [] : Registered.Values.Where(t => t.Available(context) && (t.Read is not null || context.CanPropose));
    static partial void AddBodyTools(List<LocalAgentMcpTool> tools);
    static partial void AddReadTools(List<LocalAgentMcpTool> tools);
    static partial void AddFormattingTools(List<LocalAgentMcpTool> tools);
    static partial void AddTableTools(List<LocalAgentMcpTool> tools);
    static partial void AddObjectTools(List<LocalAgentMcpTool> tools);
    static partial void AddCommandTools(List<LocalAgentMcpTool> tools);
}
