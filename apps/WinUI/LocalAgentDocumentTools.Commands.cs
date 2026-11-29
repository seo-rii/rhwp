using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhwp.WinUI;

internal static partial class LocalAgentDocumentTools
{
    private sealed record EditorCommand(string Id, string Label, string? Character = null, string? Alignment = null, bool Break = false);

    private static EditorCommand[] SupportedEditorCommands() =>
    [
        new("format:bold", "굵게", "bold"), new("format:italic", "기울임", "italic"),
        new("format:underline", "밑줄", "underline"), new("format:strikethrough", "취소선", "strikethrough"),
        new("format:superscript", "위 첨자", "superscript"), new("format:subscript", "아래 첨자", "subscript"),
        new("format:align-left", "왼쪽 정렬", Alignment: "left"), new("format:align-center", "가운데 정렬", Alignment: "center"),
        new("format:align-right", "오른쪽 정렬", Alignment: "right"), new("format:align-justify", "양쪽 정렬", Alignment: "justify"),
        new("format:align-distribute", "배분 정렬", Alignment: "distribute"), new("format:align-split", "나눔 정렬", Alignment: "split"),
        new("page:break", "쪽 나누기", Break: true), new("page:column-break", "단 나누기", Break: true)
    ];

    static partial void AddCommandTools(List<LocalAgentMcpTool> tools)
    {
        var commands = SupportedEditorCommands();
        tools.Add(new("list_commands", "List the native document commands offered by run_command. Breaks require a body-text caret.",
            new { type = "object", properties = new { }, additionalProperties = false }, _ => true,
            Read: (_, _, ctx, _, _) => Task.FromResult<object>(new { commands = commands.Select(cmd => new { id = cmd.Id, label = cmd.Label,
                enabled = ctx.CanPropose && (!cmd.Break || (ctx.SelectedRange?.Anchor ?? ctx.Caret)?.CellPath is not { Length: > 0 }) }) })));
        tools.Add(new("run_command", "Propose one listed editor command at the current selection, targetId or exact find. For page breaks, set place to before or after the matched body text.",
            WriteSchema(new {
                command = new { type = "string", @enum = commands.Select(c => c.Id) }, targetId = new { type = "string" },
                find = new { type = "string", minLength = 1, maxLength = 500 }, occurrence = new { type = "integer", minimum = 1 },
                place = new { type = "string", @enum = new[] { "select", "before", "after" } }
            }, "command"), ctx => ctx.CanPropose,
            (context, args) =>
            {
                if (args.EnumerateObject().Any(p => p.Name is not ("command" or "targetId" or "find" or "occurrence" or "place" or "expectedSha256")))
                    throw new InvalidDataException("Unrecognized run_command argument.");
                var id = args.GetProperty("command").GetString();
                var command = commands.SingleOrDefault(c => c.Id == id) ?? throw new InvalidDataException("Choose a command from list_commands.");
                var target = FormatTarget(context, args, false);
                var match = target.Match;
                string? place = args.TryGetProperty("place", out var p) ? p.GetString() : "select";
                if (place == "select" && context.Scope == "page" && !args.TryGetProperty("find", out _) &&
                    !args.TryGetProperty("targetId", out _) && context.Caret is { } caret && ContainsCaret(match, caret))
                    match = new(caret, caret);
                if (place is "before" or "after")
                {
                    if (!SameTextLeaf(match.Anchor, match.Focus)) throw new InvalidDataException("Place a cursor within one body paragraph.");
                    bool forward = match.Anchor.ScalarOffset <= match.Focus.ScalarOffset;
                    var position = (place == "before") == forward ? match.Anchor : match.Focus;
                    match = new(position, position);
                }
                else if (place != "select") throw new InvalidDataException("Unknown command placement.");
                if (command.Break && (!SameTextLeaf(match.Anchor, match.Focus) || match.Focus.ScalarOffset != match.Anchor.ScalarOffset ||
                    match.Anchor.CellPath.Length != 0)) throw new InvalidDataException("A break requires a body caret. Use place before or after the text.");
                return new(context.ComputeHash(), command.Label, target.Id) { Operation = new EditorCommandOperation(command, target.Range, match) };
            }));
    }

    private sealed record EditorCommandOperation(EditorCommand Command, TextSelection Original, TextSelection Match) : LocalAgentOperation(Command.Label)
    {
        internal override TextSelection PreviewRange(TextSelection target) => Match;
        internal override async Task<EditResult> ApplyAsync(NativeWorkerDispatcher worker, PageInfo page, LocalAgentContext context,
            TextSelection range, CancellationToken token)
        {
            VerifyFormatTarget(Original, range);
            await ActivateFormatRange(worker, page, context, Match, true, token);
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
