using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal static class LocalAgentMcpServer
{
    internal const string Command = "--rhwp-local-agent-mcp";
    internal const string ContextFile = "context.json";
    internal const string ProposalFile = "proposal.json";
    internal const string ReadyFile = "mcp-ready";
    private const string Protocol = "2025-11-25";
    private const int MaxMessageLength = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    internal static string WorkspaceRoot()
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(localData))
            throw new IOException("로컬 AI 작업 폴더를 찾을 수 없습니다.");
        return Path.Combine(localData, "RHWP", "LocalAgent");
    }

    internal static int RunChild(string[] args)
    {
        if (args.Length != 3 || !Guid.TryParseExact(args[2], "N", out var session))
            return 2;

        try
        {
            string workspace = Path.Combine(WorkspaceRoot(), session.ToString("N"));
            LocalAgentContext context = ReadBoundedFile<LocalAgentContext>(Path.Combine(workspace, ContextFile));
            if (context.Text is not { Length: <= LocalAgentCli.MaxSelectionLength } ||
                context.Scope is not ("none" or "page" or "selection") ||
                (context.Scope == "none" && context != LocalAgentContext.NoDocument) ||
                (context.CanPropose && (context.Scope != "selection" || context.Truncated ||
                    string.IsNullOrWhiteSpace(context.Text))))
                return 2;

            using var input = new StreamReader(Console.OpenStandardInput(), Utf8);
            using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };
            Run(input, output, context, proposal =>
            {
                using var file = File.Open(Path.Combine(workspace, ProposalFile), FileMode.CreateNew);
                JsonSerializer.Serialize(file, proposal, LocalAgentCli.PromptJson);
            }, () => File.WriteAllText(Path.Combine(workspace, ReadyFile), ""));
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return 2;
        }
    }

    internal static T ReadBoundedFile<T>(string path) where T : class
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxMessageLength)
            throw new InvalidDataException("AI 요청 데이터가 허용 크기를 초과했습니다.");
        return JsonSerializer.Deserialize<T>(file) ?? throw new InvalidDataException("AI 요청 데이터를 읽을 수 없습니다.");
    }

    internal static bool IsValidReplacement(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= LocalAgentCli.MaxSelectionLength &&
        !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n'));

    internal static void Run(TextReader input, TextWriter output, LocalAgentContext context,
        Action<LocalAgentProposal> saveProposal, Action? markReady = null)
    {
        bool initialized = false;
        bool proposed = false;
        string digest = context.ComputeHash();
        string? line;
        while ((line = ReadMessage(input)) is not null)
        {
            JsonElement? id = null;
            try
            {
                using JsonDocument message = JsonDocument.Parse(line);
                JsonElement root = message.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    WriteError(output, null, -32600, "Invalid request.");
                    continue;
                }
                if (root.TryGetProperty("id", out JsonElement token) &&
                    token.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    id = token.Clone();
                if (GetString(root, "jsonrpc") != "2.0" || GetString(root, "method") is not { } method)
                {
                    WriteError(output, id, -32600, "Invalid request.");
                    continue;
                }
                if (id is null)
                    continue;

                root.TryGetProperty("params", out JsonElement parameters);
                object result;
                switch (method)
                {
                    case "initialize" when !initialized:
                        initialized = true;
                        string? requested = GetString(parameters, "protocolVersion");
                        result = new
                        {
                            protocolVersion = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" ? requested : Protocol,
                            capabilities = new { tools = new { listChanged = false } },
                            serverInfo = new { name = "rhwp", version = "1.0.0" },
                        };
                        break;
                    case "ping":
                        result = new { };
                        break;
                    case "tools/list" when initialized:
                        result = new { tools = Tools(context.CanPropose) };
                        markReady?.Invoke();
                        markReady = null;
                        break;
                    case "tools/call" when initialized:
                        result = CallTool(parameters);
                        break;
                    default:
                        WriteError(output, id, -32601, "Method not found.");
                        continue;
                }

                output.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, LocalAgentCli.PromptJson));
            }
            catch (JsonException)
            {
                WriteError(output, id, -32700, "Invalid JSON.");
            }
        }

        object CallTool(JsonElement parameters)
        {
            string? name = GetString(parameters, "name");
            if (name == "read_context")
            {
                return TextResult(JsonSerializer.Serialize(new
                {
                    scope = context.Scope,
                    text = context.Text,
                    truncated = context.Truncated,
                    page = context.PageNumber,
                    sha256 = digest,
                }, LocalAgentCli.PromptJson));
            }

            if (name != "propose_replacement" || !context.CanPropose)
                return TextResult("This tool is unavailable.", isError: true);
            if (proposed)
                return TextResult("This request already has a proposal.", isError: true);
            if (!parameters.TryGetProperty("arguments", out JsonElement arguments) ||
                !string.Equals(GetString(arguments, "expectedSha256"), digest, StringComparison.Ordinal) ||
                GetString(arguments, "replacement") is not { } replacement || !IsValidReplacement(replacement))
                return TextResult("Read the selection first and provide its SHA-256 and valid replacement text.", isError: true);

            try
            {
                saveProposal(new LocalAgentProposal(digest, replacement));
                proposed = true;
                return TextResult("Proposal recorded for review. The document has not changed.");
            }
            catch (IOException)
            {
                return TextResult("The proposal could not be recorded.", isError: true);
            }
        }
    }

    private static object[] Tools(bool canPropose)
    {
        var read = new
        {
            name = "read_context",
            description = "Read the current RHWP selection or visible page excerpt for this chat turn. " +
                "An empty context reports that no text is available.",
            inputSchema = new { type = "object", additionalProperties = false },
            annotations = new { readOnlyHint = true },
        };
        if (!canPropose)
            return [read];

        return [read, new
        {
            name = "propose_replacement",
            description = "Record one suggested replacement for the shared selection. Requires user review.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    expectedSha256 = new { type = "string", pattern = "^[a-f0-9]{64}$" },
                    replacement = new { type = "string", maxLength = LocalAgentCli.MaxSelectionLength },
                },
                required = new[] { "expectedSha256", "replacement" },
                additionalProperties = false,
            },
            annotations = new { destructiveHint = false, openWorldHint = false },
        }];
    }

    private static object TextResult(string text, bool isError = false) => new
    {
        content = new[] { new { type = "text", text } },
        isError,
    };

    private static string? GetString(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out JsonElement property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static void WriteError(TextWriter output, JsonElement? id, int code, string message) =>
        output.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }));

    private static string? ReadMessage(TextReader input)
    {
        var buffer = new StringBuilder();
        for (int value; (value = input.Read()) != -1;)
        {
            if (value == '\n')
                return buffer.ToString();
            if (buffer.Length == MaxMessageLength)
                throw new InvalidDataException("MCP message exceeds its length limit.");
            buffer.Append((char)value);
        }
        return buffer.Length > 0 ? buffer.ToString() : null;
    }
}
