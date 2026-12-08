using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal static class LocalAgentMcpServer
{
    internal const string Command = "--rhwp-local-agent-mcp";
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
            using var pipe = new NamedPipeClientStream(".", PipeName(session), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.Connect(15_000);
            using var stdout = Console.OpenStandardOutput();
            Task input = Console.OpenStandardInput().CopyToAsync(pipe);
            Task output = pipe.CopyToAsync(stdout);
            Task.WhenAny(input, output).GetAwaiter().GetResult().GetAwaiter().GetResult();
            stdout.Flush();
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return 2;
        }
    }

    private static string PipeName(Guid session) => $"rhwp-document-agent-{session:N}";

    internal static async Task ServeAsync(Guid session, LocalAgentReview review, CancellationToken token)
    {
        var clients = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(PipeName(session), PipeDirection.InOut, 8,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
                catch { pipe.Dispose(); throw; }
                clients.Add(ServeClientAsync(pipe, review, token));
                for (int i = clients.Count - 1; i >= 0; --i)
                    if (clients[i].IsCompleted)
                    {
                        await clients[i].ConfigureAwait(false);
                        clients.RemoveAt(i);
                    }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients).ConfigureAwait(false); }
    }

    private static async Task ServeClientAsync(NamedPipeServerStream pipe, LocalAgentReview review, CancellationToken token)
    {
        using (pipe)
        using (var reader = new StreamReader(pipe, Utf8, leaveOpen: true))
        using (var writer = new StreamWriter(pipe, Utf8, leaveOpen: true) { AutoFlush = true })
        {
            try { await RunAsync(reader, writer, review, token).ConfigureAwait(false); }
            catch (IOException) { }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal static bool IsValidReplacement(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= LocalAgentCli.MaxSelectionLength &&
        !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n'));

    internal static async Task RunAsync(TextReader input, TextWriter output, LocalAgentReview review, CancellationToken token)
    {
        bool initialized = false;
        var allowed = ToolNames(review.Initial, review.ImageOnly).ToHashSet(StringComparer.Ordinal);
        await foreach (string line in ReadLinesAsync(input, MaxMessageLength, token).ConfigureAwait(false))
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
                if (root.TryGetProperty("id", out JsonElement rpcId) &&
                    rpcId.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    id = rpcId.Clone();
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
                        result = new { tools = Tools(review.Initial, allowed, review.ImageOnly) };
                        review.Discovered = true;
                        break;
                    case "tools/call" when initialized:
                        result = await CallTool(parameters).ConfigureAwait(false);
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

        async Task<object> CallTool(JsonElement parameters)
        {
            string? name = GetString(parameters, "name");
            if (name is null || !allowed.Contains(name))
                return TextResult("This tool is unavailable for the current request.", isError: true);
            var call = review.StartTool(name);
            try { return await ExecuteTool(parameters, name, call).ConfigureAwait(false); }
            finally { review.FinishTool(call); }
        }

        async Task<object> ExecuteTool(JsonElement parameters, string? name, LocalAgentToolCall? call)
        {
            if (name == "read_context")
            {
                var (context, digest) = review.Read();
                return TextResult(JsonSerializer.Serialize(new
                {
                    scope = context.Scope,
                    text = context.Text,
                    truncated = context.Truncated,
                    page = context.PageNumber, pageCount = context.DocumentPageCount,
                    supportsPageAuthoring = context.CanAuthorPages,
                    supportsStyledCellParagraphs = context.CanInsertCellParagraphs,
                    supportsPictureCellAnchors = context.CanInsertPictureAtCell,
                    supportsInsertTableAtCell = context.CanInsertTableAtCell,
                    supportsNestedTableGrid = context.CanEditNestedTableGrid,
                    supportsTableObjectDeletion = context.CanDeleteTableObject,
                    supportsNestedTableObjectDeletion = context.CanDeleteNestedTableObject,
                    supportsNestedCellParagraphStyles = context.NestedCellParagraphStyles,
                    caret = context.Caret is { } cursor && context.Targets?.FirstOrDefault(t => t.Range is { } r &&
                        LocalAgentDocumentTools.ContainsCaret(r, cursor)) is { Range: { } range } active
                        ? new { targetId = active.Id, offset = cursor.ScalarOffset - Math.Min(range.Anchor.ScalarOffset, range.Focus.ScalarOffset) } : null,
                    sha256 = digest,
                    targets = context.Targets?.Select(item => new
                    {
                        id = item.Id, location = item.Location, text = context.TextAt(item), editable = item.Range is not null,
                    }),
                }, LocalAgentCli.PromptJson));
            }

            if (name == "review_edits" && review.Initial.CanPropose)
            {
                bool wait = parameters.TryGetProperty("arguments", out var options) &&
                    options.ValueKind == JsonValueKind.Object && options.TryGetProperty("wait", out var value) &&
                    value.ValueKind == JsonValueKind.True;
                object decisions = await review.DecisionsAsync(wait, token).ConfigureAwait(false);
                return TextResult(JsonSerializer.Serialize(decisions));
            }

            var extra = LocalAgentDocumentTools.For(review.Initial).FirstOrDefault(t => t.Name == name);
            if (extra is not null)
            {
                try
                {
                    var args = parameters.TryGetProperty("arguments", out var supplied) ? supplied : JsonSerializer.SerializeToElement(new { });
                    if (args.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected an arguments object.");
                    var schema = JsonSerializer.SerializeToElement(extra.InputSchema);
                    if (schema.TryGetProperty("required", out var required) &&
                        required.EnumerateArray().Any(field => !args.TryGetProperty(field.GetString()!, out _)))
                        throw new InvalidDataException("Required tool arguments are missing.");
                    if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False &&
                        schema.TryGetProperty("properties", out var allowed) && args.EnumerateObject().Any(v => !allowed.TryGetProperty(v.Name, out _)))
                        throw new InvalidDataException("Unexpected tool argument.");
                    if (extra.Read is not null && review.ReadDocument is not null)
                    {
                        var context = review.Context;
                        if (!extra.Available(context)) throw new InvalidOperationException("The captured document is no longer available.");
                        object result = await review.ReadDocument(review, extra, context, args, token).ConfigureAwait(false);
                        if (result is LocalAgentPageImage image)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!review.IsCurrent(context)) throw new InvalidOperationException("The captured document has changed.");
                            string description = image.NormalizedRegion is { } box
                                ? FormattableString.Invariant($"Document page {image.Page} region x={box.X}, y={box.Y}, width={box.Width}, height={box.Height} ({image.Width} × {image.Height} pixels).")
                                : $"Document page {image.Page} ({image.Width} × {image.Height} pixels).";
                            return new
                            {
                                content = new object[]
                                {
                                    new { type = "text", text = description },
                                    new { type = "image", mimeType = "image/png", data = image.Png },
                                },
                                isError = false,
                            };
                        }
                        return TextResult(JsonSerializer.Serialize(result, LocalAgentCli.PromptJson));
                    }
                    if (extra.Propose is null || GetString(args, "expectedSha256") is not { } digest)
                        throw new InvalidDataException("Read the current context and pass its expectedSha256.");
                    var source = review.Observed(digest);
                    if (!extra.Available(source)) throw new InvalidOperationException("This tool is unavailable for the target.");
                    var proposal = LocalAgentDocumentTools.PrepareAtDocumentMatch(extra, source, args);
                    if (proposal.Operation is null || proposal.ContextSha256 != digest)
                        throw new InvalidDataException("The typed proposal did not match the captured document.");
                    if (proposal.Operation.Prepare is { } prepare)
                    {
                        if (review.ReadDocument is null || !review.IsCurrent(source))
                            throw new InvalidOperationException("Read the current native document before proposing this change.");
                        proposal = (LocalAgentProposal)await review.ReadDocument(review, extra with { Read = prepare },
                            source, args, token).ConfigureAwait(false);
                        if (proposal.Operation?.Prepare is not null || proposal.Operation is null || proposal.ContextSha256 != digest)
                            throw new InvalidDataException("The edit preview did not match the observed document.");
                    }
                    var entry = review.Propose(proposal, call);
                    return TextResult(JsonSerializer.Serialize(new { id = entry.Id, status = entry.Status.ToString().ToLowerInvariant() }));
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException or JsonException or OverflowException or FormatException or NotSupportedException or KeyNotFoundException)
                {
                    return TextResult(ex.Message, isError: true);
                }
            }

            if (name is not ("propose_page_edit" or "propose_replacement") ||
                name != ProposalTool(review.Initial) || !parameters.TryGetProperty("arguments", out var arguments) ||
                GetString(arguments, "expectedSha256") is not { } expected ||
                GetString(arguments, "replacement") is not { } replacement)
                return TextResult("Read the current context and supply its digest, target and replacement.", isError: true);
            try
            {
                var entry = review.Propose(new(expected, replacement, GetString(arguments, "targetId")), call);
                return TextResult(JsonSerializer.Serialize(new { id = entry.Id, status = entry.Status.ToString().ToLowerInvariant() }));
            }
            catch (InvalidOperationException error)
            {
                return TextResult(error.Message, isError: true);
            }
        }
    }

    private static string ProposalTool(LocalAgentContext context) =>
        context.Scope == "page" ? "propose_page_edit" : "propose_replacement";

    internal static string[] ToolNames(LocalAgentContext context, bool imageOnly = false) =>
        imageOnly ? ["read_page_image"] :
        [.. (context.CanPropose ? new[] { "read_context", ProposalTool(context), "review_edits" } : ["read_context"]),
         .. LocalAgentDocumentTools.For(context).Select(t => t.Name)];

    private static object[] Tools(LocalAgentContext context, HashSet<string> allowed, bool imageOnly) =>
        [.. (imageOnly ? [] : CoreTools(context)),
         .. LocalAgentDocumentTools.For(context).Where(t => allowed.Contains(t.Name)).Select(t => (object)new
        {
            name = t.Name, description = t.Description, inputSchema = t.InputSchema,
            annotations = new { readOnlyHint = t.Read is not null, openWorldHint = false },
        })];

    private static object[] CoreTools(LocalAgentContext context)
    {
        var read = new
        {
            name = "read_context",
            description = "Read the current RHWP selection or visible page excerpt for this chat turn. " +
                "An empty context reports that no text is available.",
            inputSchema = new { type = "object", additionalProperties = false },
            annotations = new { readOnlyHint = true },
        };
        if (!context.CanPropose)
            return [read];

        bool page = context.Scope == "page";
        var properties = new Dictionary<string, object>
        {
            ["expectedSha256"] = new { type = "string", pattern = "^[a-f0-9]{64}$" },
            ["replacement"] = new { type = "string", maxLength = LocalAgentCli.MaxSelectionLength },
        };
        if (page)
            properties["targetId"] = new { type = "string", description = "Editable paragraph id from read_context.targets." };
        return [read, new
        {
            name = ProposalTool(context),
            description = page ? "Propose new plain text for one paragraph or empty table cell on this page. Call again for each independent paragraph or cell."
                : "Suggest a replacement for the shared selection.",
            inputSchema = new
            {
                type = "object",
                properties,
                required = properties.Keys.ToArray(),
                additionalProperties = false,
            },
            annotations = new { destructiveHint = false, openWorldHint = false },
        }, new
        {
            name = "review_edits",
            description = "Get the individual decisions for the edits in this turn. After submitting all independent " +
                "edits, pass wait=true to await every user decision before continuing. Read context again after edits.",
            inputSchema = new { type = "object", properties = new { wait = new { type = "boolean" } }, additionalProperties = false },
            annotations = new { readOnlyHint = true },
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

    internal static async IAsyncEnumerable<string> ReadLinesAsync(TextReader input, int limit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            int offset = 0;
            while (offset < count)
            {
                int end = Array.IndexOf(buffer, '\n', offset, count - offset);
                int length = (end < 0 ? count : end) - offset;
                if (length > limit - line.Length)
                    throw new InvalidDataException("AI 메시지 크기가 허용 범위를 벗어났습니다.");
                line.Append(buffer, offset, length);
                if (end < 0) break;
                if (line.Length != 0) yield return line.ToString();
                line.Clear();
                offset = end + 1;
            }
        }
        if (line.Length != 0) yield return line.ToString();
    }
}
