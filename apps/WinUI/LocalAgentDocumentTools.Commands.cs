using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal sealed record LocalAgentEditorCommand(string Id, string Label, string? Character = null, string? Alignment = null,
    bool Break = false, Func<LocalAgentContext, TextSelection, bool>? CanRun = null,
    Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, TextSelection, CancellationToken, Task<EditResult>>? Apply = null,
    string? Requires = null, Func<LocalAgentContext, bool>? Available = null,
    Func<JsonElement, LocalAgentOperation>? PrepareArguments = null, bool SelectTargetBeforeApply = true,
    Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, TextSelection, CancellationToken, Task<bool>>? CanRunAt = null);

internal static partial class LocalAgentDocumentTools
{
    static partial void AddStyleCommands(List<LocalAgentEditorCommand> commands);
    static partial void AddTableCommands(List<LocalAgentEditorCommand> commands);
    static partial void AddInsertionCommands(List<LocalAgentEditorCommand> commands);

    internal static bool CommandBodyCaret(TextSelection range) => SameTextLeaf(range.Anchor, range.Focus) &&
        range.Anchor.CellPath.Length == 0 && range.Anchor.ScalarOffset == range.Focus.ScalarOffset &&
        range.Anchor.InlineAffinity == range.Focus.InlineAffinity;

    private static LocalAgentEditorCommand[] SupportedEditorCommands()
    {
        List<LocalAgentEditorCommand> commands =
        [
        new("format:bold", "굵게", "bold"), new("format:italic", "기울임", "italic"),
        new("format:underline", "밑줄", "underline"), new("format:strikethrough", "취소선", "strikethrough"),
        new("format:superscript", "위 첨자", "superscript"), new("format:subscript", "아래 첨자", "subscript"),
        new("format:align-left", "왼쪽 정렬", Alignment: "left"), new("format:align-center", "가운데 정렬", Alignment: "center"),
        new("format:align-right", "오른쪽 정렬", Alignment: "right"), new("format:align-justify", "양쪽 정렬", Alignment: "justify"),
        new("format:align-distribute", "배분 정렬", Alignment: "distribute"), new("format:align-split", "나눔 정렬", Alignment: "split"),
        new("page:break", "쪽 나누기", Break: true), new("page:column-break", "단 나누기", Break: true)
        ];
        AddStyleCommands(commands);
        AddTableCommands(commands);
        AddInsertionCommands(commands);
        return commands.ToArray();
    }

    static partial void AddCommandTools(List<LocalAgentMcpTool> tools)
    {
        var commands = SupportedEditorCommands();
        tools.Add(new("list_commands", "List the native document commands offered by run_command. Breaks require a body-text caret.",
            new { type = "object", properties = new { }, additionalProperties = false }, _ => true,
            Read: async (worker, page, ctx, _, token) =>
            {
                var target = ctx.SelectedRange ?? (ctx.Caret is { } caret ? new TextSelection(caret, caret) : null);
                var offered = new List<object>();
                foreach (var command in commands.Where(c => c.Available?.Invoke(ctx) != false))
                {
                    bool enabled = ctx.CanPropose && (command.Break ? target is not null && CommandBodyCaret(target) :
                        command.CanRun is null || target is not null && command.CanRun(ctx, target));
                    if (enabled && command.CanRunAt is { } check)
                        enabled = target is not null && await check(worker, page, ctx, target, token);
                    offered.Add(new { id = command.Id, label = command.Label, enabled });
                }
                return new { commands = offered };
            }));
        tools.Add(new("run_command", "Propose one listed editor command at the current selection, targetId or exact find. table:delete removes the table directly containing the addressed cell, including when the cell is empty. For page breaks, set place to before or after the matched body text. Header/footer field commands require headerFooter; paragraph and offset default to zero.",
            WriteSchema(new {
                command = new { type = "string", minLength = 1, maxLength = 100, description = "Use an id returned by list_commands for this document." }, targetId = new { type = "string" },
                find = new { type = "string", minLength = 1, maxLength = 500 }, occurrence = new { type = "integer", minimum = 1 },
                place = new { type = "string", @enum = new[] { "select", "before", "after" } },
                headerFooter = new { type = "string", @enum = new[] { "header", "footer" } },
                paragraph = new { type = "integer", minimum = 0, description = "Zero-based header/footer paragraph." },
                offset = new { type = "integer", minimum = 0, description = "Unicode scalar offset within that header/footer paragraph." }
            }, "command"), ctx => ctx.CanPropose,
            (context, args) =>
            {
                if (args.EnumerateObject().Any(p => p.Name is not ("command" or "targetId" or "find" or "occurrence" or "place" or "expectedSha256"
                    or "headerFooter" or "paragraph" or "offset")))
                    throw new InvalidDataException("Unrecognized run_command argument.");
                var id = args.GetProperty("command").GetString();
                var command = commands.SingleOrDefault(c => c.Id == id && c.Available?.Invoke(context) != false) ?? throw new InvalidDataException("Choose a command from list_commands.");
                bool headerArguments = args.TryGetProperty("headerFooter", out _) || args.TryGetProperty("paragraph", out _) || args.TryGetProperty("offset", out _);
                if (command.PrepareArguments is { } prepare)
                {
                    if (args.TryGetProperty("find", out _) || args.TryGetProperty("place", out _) || args.TryGetProperty("occurrence", out _))
                        throw new InvalidDataException("Address this command by its header/footer paragraph and offset.");
                    var reviewed = FormatTarget(context, args, page: true, wholeDocument: true);
                    var operation = prepare(args);
                    return new(context.ComputeHash(), operation.Label, reviewed.Id) { Operation = operation };
                }
                if (headerArguments) throw new InvalidDataException("Only header/footer field commands accept a header/footer position.");
                var target = FormatTarget(context, args, false);
                var match = target.Match;
                string? place = args.TryGetProperty("place", out var p) ? p.GetString() : "select";
                if (place == "select" && context.Scope == "page" && !args.TryGetProperty("find", out _) &&
                    !args.TryGetProperty("targetId", out _) && context.Caret is { } caret && ContainsCaret(match, caret))
                    match = new(caret, caret);
                if (place is "before" or "after")
                {
                    if (!SameTextLeaf(match.Anchor, match.Focus)) throw new InvalidDataException("Place a cursor within one body paragraph.");
                    bool forward = match.Anchor.ScalarOffset < match.Focus.ScalarOffset ||
                        match.Anchor.ScalarOffset == match.Focus.ScalarOffset && match.Anchor.InlineAffinity <= match.Focus.InlineAffinity;
                    var position = (place == "before") == forward ? match.Anchor : match.Focus;
                    match = new(position, position);
                }
                else if (place != "select") throw new InvalidDataException("Unknown command placement.");
                if (command.Break && !CommandBodyCaret(match))
                    throw new InvalidDataException("A break requires a body caret. Use place before or after the text.");
                if (command.CanRun is not null && !command.CanRun(context, match))
                    throw new InvalidDataException(command.Requires ?? "This command is unavailable at the captured target.");
                return new(context.ComputeHash(), command.Label, target.Id) { Operation = new EditorCommandOperation(command, target.Id, target.Range, match) };
            }));
    }

    private sealed record EditorCommandOperation(LocalAgentEditorCommand Command, string? TargetId, TextSelection Original,
        TextSelection Match, bool TargetChecked = false) : LocalAgentOperation(Command.Label)
    {
        internal override TextSelection PreviewRange(TextSelection target) => Match;
        internal override Func<NativeWorkerDispatcher, PageInfo, LocalAgentContext, JsonElement, CancellationToken, Task<object>>? Prepare =>
            Command.CanRunAt is not null && !TargetChecked ? CheckTarget : null;

        private async Task<object> CheckTarget(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            JsonElement args, CancellationToken token)
        {
            if (!await Command.CanRunAt!(worker, page, context, Match, token))
                throw new InvalidOperationException($"{Label} 명령을 이 위치에 적용할 수 없습니다. 보호 설정을 확인하세요.");
            return new LocalAgentProposal(context.ComputeHash(), Label, TargetId) { Operation = this with { TargetChecked = true } };
        }

        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token)
        {
            VerifyFormatTarget(Original, range);
            if (Command.CanRunAt is not null && !TargetChecked) throw new InvalidOperationException("명령의 대상 위치를 다시 확인하세요.");
            await ActivateFormatRange(worker, page, context, Match, Command.SelectTargetBeforeApply, token);
            if (Command.Apply is not null) return await Command.Apply(worker, page, context, Match, token);
            if (Command.Break) return await worker.InsertLayoutBreakAsync(page.Target, Command.Id == "page:column-break", token);
            if (Command.Alignment is { } align)
                return await worker.FormatTextShapeAsync(page.Target, Match, false, true, new() { ["alignment"] = align }, token);
            string key = Command.Character!;
            var (values, editable) = await worker.ReadTextShapeAsync(page.Target, Match, false, token);
            if (!editable) throw new InvalidOperationException("보호된 선택 영역입니다.");
            bool enable = values["character"]?[key]?.GetValue<bool>() != true;
            var patch = new JsonObject { [key] = enable };
            if (enable && key is "superscript" or "subscript") patch[key == "superscript" ? "subscript" : "superscript"] = false;
            return await worker.FormatTextShapeAsync(page.Target, Match, false, false, patch, token);
        }
    }
}
