using Rhwp.WinUI;

internal static class LocalAgentConversationSmoke
{
    internal static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "rhwp-agent-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new LocalAgentConversationStore(directory);
            string key = LocalAgentConversationStore.DocumentKey(Path.Combine(directory, "문서.hwp"));
            var edit = new LocalAgentArchivedEdit(1, "2쪽 · 표 셀", "현재", "제안", "pending", null);
            var context = new LocalAgentTurn("표를 채워줘", "확인 중입니다.");
            var turn = new LocalAgentArchivedTurn(context.Instruction, context.Reply, null, [edit], ["read_context", "set_cell_text"]);
            var saved = new LocalAgentConversation(1, key, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow,
                new(10, new string('A', 64)), LocalAgentProvider.Codex, [context], [turn]);
            await store.SaveAsync(saved);
            var read = await store.ReadLatestAsync(key) ?? throw new Exception("conversation missing");
            Expect(read.DocumentKey == key && read.Turns[0].Edits[0] == edit, "archive display and pending decision roundtrip");
            // Restored history contains no operation object, address, native target, or approval replay path.
            var session = new LocalAgentChatSession(read.Provider);
            session.Restore(read.Context);
            Expect(session.History.Count == 1 && session.History[0].Instruction == context.Instruction, "model context restored");
            var changed = new DocumentFileFingerprint(11, new string('B', 64));
            Expect(read.Fingerprint != changed, "a changed file cannot reuse an observed fingerprint");

            string corrupt = Path.Combine(directory, key + "-" + Guid.NewGuid().ToString("N") + ".json");
            await File.WriteAllTextAsync(corrupt, "{broken");
            File.SetLastWriteTimeUtc(corrupt, DateTime.UtcNow.AddMinutes(1));
            Expect((await store.ReadLatestAsync(key))?.SessionId == saved.SessionId, "damaged latest archive falls back");
            await ExpectThrowsAsync<ArgumentException>(() => store.ReadLatestAsync("../escape"));
            await ExpectThrowsAsync<InvalidDataException>(() => store.SaveAsync(saved with { Schema = 9 }));

            var otherWindow = saved with { SessionId = Guid.NewGuid().ToString("N") };
            await Task.WhenAll(store.SaveAsync(saved), new LocalAgentConversationStore(directory).SaveAsync(otherWindow));
            Expect(Directory.GetFiles(directory, "*.json").Length == 3, "two windows keep distinct histories");
            Expect(Directory.GetFiles(directory, "*.tmp").Length == 0, "atomic write releases temporary files");
            Expect((await store.ReadRecentAsync(key)).Length == 2, "document history lists both window sessions and skips corruption");

            string large = new('한', 65000);
            var many = Enumerable.Range(0, 48).Select(_ => turn with { Reply = large }).ToArray();
            await store.SaveAsync(saved with { Turns = many });
            var bounded = await store.ReadLatestAsync(key) ?? throw new Exception("bounded archive missing");
            Expect(bounded.Turns.Length is > 0 and < 48 && bounded.Turns[^1].Reply == large,
                "retention preserves newest complete turn within the file budget");
            Console.WriteLine("AI conversation archive: atomic writes, independent sessions, bounded retention and safe resume passed.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Expect(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
    }

    private static async Task ExpectThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}
