using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Rhwp.WinUI;

internal static partial class LocalAgentCli
{
    // A review may stay open while the user compares several cells. Cancellation still stops immediately.
    private static readonly TimeSpan ChatTimeout = TimeSpan.FromMinutes(30);

    private static async Task<string> RunStreamingAsync(LocalAgentProvider provider, ProcessStartInfo start, string prompt,
        string[] documentTools, Action<string>? onText, LocalAgentReview review, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var overflow = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, overflow.Token);
        deadline.CancelAfter(ChatTimeout);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new InvalidOperationException("AI를 시작할 수 없습니다.");
        var stderr = ReadBoundedAsync(child.StandardError, MaxErrorLength, false, overflow, token);
        var output = new ChatOutput(onText, review.NotifyText);
        try
        {
            if (provider == LocalAgentProvider.Codex)
            {
                await ReadCodexAsync(child, prompt, documentTools, output, token).ConfigureAwait(false);
                child.StandardInput.Close();
                // turn/completed is authoritative. Give the session's private server time
                // to flush notifications and exit, even if a CLI version stays alive on EOF.
                var draining = ReadBoundedAsync(child.StandardOutput, MaxErrorLength, false, overflow, token);
                try { await child.WaitForExitAsync(token).WaitAsync(CleanupTimeout, token).ConfigureAwait(false); }
                catch (TimeoutException) { return output.Finish(); }
                await draining.WaitAsync(CleanupTimeout, token).ConfigureAwait(false);
            }
            else
            {
                Task<bool> input = WriteInputAsync(child.StandardInput, prompt, token);
                await ReadClaudeAsync(child.StandardOutput, output, token).ConfigureAwait(false);
                if (!await input.ConfigureAwait(false)) throw new IOException("Claude Code가 입력을 받기 전에 종료됐습니다.");
            }
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (child.ExitCode != 0) throw new InvalidOperationException($"{DisplayName(provider)} 종료 코드 {child.ExitCode}. CLI 로그인을 확인하세요.");
            return output.Finish();
        }
        catch (OperationCanceledException) when (overflow.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new InvalidDataException("AI의 진단 출력이 허용 범위를 벗어났습니다.");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("AI 요청 시간이 초과됐습니다.");
        }
        finally
        {
            try
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException) { }
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await stderr.ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
    }

    private static async IAsyncEnumerable<JsonElement> MessagesAsync(StreamReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        const int maxLine = 1024 * 1024;
        int remaining = 16 * maxLine;
        await foreach (string line in LocalAgentMcpServer.ReadLinesAsync(reader, maxLine, token).ConfigureAwait(false))
        {
            remaining -= line.Length;
            if (remaining < 0) throw new InvalidDataException("AI 이벤트의 크기가 허용 범위를 벗어났습니다.");
            using var message = JsonDocument.Parse(line);
            if (message.RootElement.ValueKind == JsonValueKind.Object) yield return message.RootElement;
        }
    }

    private static JsonElement Property(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    private static string? String(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static async Task ReadClaudeAsync(StreamReader reader, ChatOutput output, CancellationToken token)
    {
        string messageId = "initial";
        bool completed = false;
        await foreach (var message in MessagesAsync(reader, token).ConfigureAwait(false))
        {
            switch (String(message, "type"))
            {
                case "stream_event":
                    var item = Property(message, "event");
                    if (String(item, "type") == "message_start")
                        messageId = String(Property(item, "message"), "id") ?? Guid.NewGuid().ToString("N");
                    else if (String(item, "type") == "content_block_delta" && Property(item, "delta") is var delta &&
                        String(delta, "type") == "text_delta" && String(delta, "text") is { } text)
                        output.Delta(messageId, text, Property(item, "index") is { ValueKind: JsonValueKind.Number } indexValue && indexValue.TryGetInt32(out int index) ? index : 0);
                    break;
                case "assistant":
                    var assistant = Property(message, "message");
                    if (Property(assistant, "content") is { ValueKind: JsonValueKind.Array } content)
                    {
                        int blockIndex = 0;
                        foreach (var block in content.EnumerateArray())
                        {
                            if (String(block, "type") == "text" && String(block, "text") is { } canonical)
                                output.Complete(String(assistant, "id") ?? messageId, canonical, blockIndex);
                            blockIndex++;
                        }
                    }
                    break;
                case "result":
                    if (Property(message, "is_error").ValueKind == JsonValueKind.True || String(message, "subtype") != "success")
                        throw new InvalidOperationException("Claude Code가 요청을 완료하지 못했습니다. 로그인 상태와 요청 한도를 확인하세요.");
                    if (output.Empty && String(message, "result") is { } final) output.Complete(messageId, final);
                    completed = true;
                    break;
            }
        }
        if (!completed) throw new EndOfStreamException("Claude Code의 응답 완료 이벤트를 받지 못했습니다.");
    }

    private static async Task ReadCodexAsync(Process child, string prompt, string[] documentTools, ChatOutput output, CancellationToken token)
    {
        var writer = child.StandardInput;
        string? thread = null;
        var discovery = new Stopwatch();
        async Task Send(object message)
        {
            string line = JsonSerializer.Serialize(message, PromptJson);
            await writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
        }

        await Send(new { id = 1, method = "initialize", @params = new {
            clientInfo = new { name = "rhwp_editor", title = "RHWP", version = "1.0" }, capabilities = new { } } }).ConfigureAwait(false);
        await foreach (var message in MessagesAsync(child.StandardOutput, token).ConfigureAwait(false))
        {
            string? method = String(message, "method");
            var parameters = Property(message, "params");
            var id = Property(message, "id");
            if (method is not null && id.ValueKind != JsonValueKind.Undefined)
            {
                // This document assistant exposes no command, file-change, or user-input approvals.
                await Send(new { id, error = new { code = -32601, message = "Only RHWP document tools are available." } }).ConfigureAwait(false);
                continue;
            }
            if (method is null && id.ValueKind == JsonValueKind.Number)
            {
                if (Property(message, "error").ValueKind != JsonValueKind.Undefined)
                    throw new InvalidOperationException("Codex가 대화를 시작하지 못했습니다. CLI 버전과 로그인을 확인하세요.");
                var result = Property(message, "result");
                switch (id.GetInt32())
                {
                    case 1:
                        await Send(new { method = "initialized" }).ConfigureAwait(false);
                        await Send(new { id = 2, method = "thread/start", @params = new {
                            cwd = child.StartInfo.WorkingDirectory, approvalPolicy = "never", sandbox = "read-only", ephemeral = true } }).ConfigureAwait(false);
                        break;
                    case 2:
                        thread = String(Property(result, "thread"), "id") ?? throw new InvalidDataException("Codex 대화 ID가 없습니다.");
                        discovery.Start();
                        await InspectTools().ConfigureAwait(false);
                        break;
                    case 3:
                        if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } servers ||
                            !servers.EnumerateArray().Select(s => String(s, "name")).SequenceEqual(["rhwp"]) ||
                            String(result, "nextCursor") is not null)
                            throw new InvalidOperationException("이 대화에 연결한 RHWP 문서 MCP 설정을 확인할 수 없습니다.");
                        var tools = Property(servers[0], "tools");
                        if (tools.ValueKind != JsonValueKind.Object || !documentTools.All(name => tools.TryGetProperty(name, out _)))
                        {
                            if (discovery.Elapsed >= TimeSpan.FromSeconds(30) || String(servers[0], "runtimeStatus") == "failed")
                                throw new InvalidOperationException("Codex가 문서 MCP 도구에 연결하지 못했습니다. CLI 버전과 설치 경로를 확인하세요.");
                            await Task.Delay(250, token).ConfigureAwait(false);
                            await InspectTools().ConfigureAwait(false);
                            break;
                        }
                        await Send(new { id = 4, method = "turn/start", @params = new { threadId = thread,
                            input = new[] { new { type = "text", text = prompt, text_elements = Array.Empty<object>() } } } }).ConfigureAwait(false);
                        break;
                }
                continue;
            }
            if (thread is null || String(parameters, "threadId") != thread) continue;
            if (method == "item/agentMessage/delta" && String(parameters, "itemId") is { } itemId &&
                String(parameters, "delta") is { } text)
                output.Delta(itemId, text);
            else if (method == "item/completed" && Property(parameters, "item") is var item &&
                String(item, "type") == "agentMessage" && String(item, "id") is { } key && String(item, "text") is { } full)
                output.Complete(key, full);
            else if (method == "turn/completed")
            {
                if (String(Property(parameters, "turn"), "status") != "completed")
                    throw new InvalidOperationException("Codex가 요청을 완료하지 못했습니다. 로그인 상태와 요청 한도를 확인하세요.");
                return;
            }
        }
        throw new EndOfStreamException("Codex의 응답 완료 이벤트를 받지 못했습니다.");

        Task InspectTools() => Send(new { id = 3, method = "mcpServerStatus/list", @params = new { threadId = thread, limit = 100 } });
    }

    private sealed class ChatOutput(Action<string>? progress, Action<LocalAgentTextPart> partChanged)
    {
        private readonly Dictionary<(string Message, int Block), StringBuilder> messages = [];
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private int length;
        public bool Empty => length == 0;
        public void Delta(string id, string text, int index = 0) => Update(id, index, text, append: true);
        public void Complete(string id, string text, int index = 0) => Update(id, index, text, append: false);
        private void Update(string id, int index, string text, bool append)
        {
            bool first = !messages.TryGetValue((id, index), out var block);
            if (text.Length == 0 && (append || first)) return;
            if (first)
            {
                if (messages.Count >= 256) throw new InvalidDataException("AI 응답 항목 수가 허용 범위를 벗어났습니다.");
                if (messages.Count > 0 && !messages.Keys.Any(k => k.Message == id)) length += 2;
                messages.Add((id, index), block = new());
            }
            if (!append) { length -= block!.Length; block.Clear(); }
            if (text.Length > MaxResponseLength - length || text.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t')))
                throw new InvalidDataException("AI 응답의 텍스트가 허용 범위를 벗어났습니다.");
            block!.Append(text);
            length += text.Length;
            partChanged(new(id, index, text, append));
            if (progress is not null && (first || clock.ElapsedMilliseconds >= 32 || !append))
            {
                progress(ToString());
                clock.Restart();
            }
        }

        public override string ToString() => string.Join("\n\n", messages.GroupBy(entry => entry.Key.Message)
            .Select(group => string.Concat(group.OrderBy(entry => entry.Key.Block).Select(entry => entry.Value))));
        public string Finish()
        {
            string response = ToString();
            if (string.IsNullOrWhiteSpace(response)) throw new InvalidDataException("AI가 빈 응답을 보냈습니다.");
            progress?.Invoke(response);
            return response;
        }
    }
}
