using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Rhwp.WinUI;

internal static partial class LocalAgentSmoke
{
    private const string PageImageInstruction = "RHWP_TEST_READ_PAGE_IMAGES";
    private const string PageImageReply = "두 쪽의 배치를 확인했습니다.";

    internal static async Task CheckPageImagesAsync(NativeWorkerDispatcher worker, PageInfo page, CancellationToken token)
    {
        CheckImageEventBudget(token);
        var context = LocalAgentContext.FromPage(page, null); // No accessible text or editable targets.
        var selected = LocalAgentContext.FromSelection("한") with { Source = page.Target, FontGeneration = page.FontGeneration };
        Assert(!context.CanPropose && LocalAgentMcpServer.ToolNames(context).Contains("read_page_image") &&
            !LocalAgentMcpServer.ToolNames(selected).Contains("read_page_image") &&
            !LocalAgentMcpServer.ToolNames(LocalAgentContext.NoDocument).Contains("read_page_image"),
            "an image-only page can be read without requesting edits or revealing a selection-only page");
        var before = JsonSerializer.Serialize(await worker.GetDocumentInfoAsync(page.Target, token));
        byte[] saved = (await worker.ExportRecoverySnapshotAsync(page.Target, DocumentFormat.Hwpx, token)).Bytes;
        foreach (var provider in new[] { LocalAgentProvider.Codex, LocalAgentProvider.Claude })
        {
            string session = Guid.NewGuid().ToString("N");
            string folder = Directory.CreateDirectory(Path.Combine(LocalAgentMcpServer.WorkspaceRoot(), session)).FullName;
            try
            {
                var review = new LocalAgentReview(context) { ReadDocument = (_, tool, current, args, ct) => tool.Read!(worker, page, current, args, ct) };
                string[] flags = LocalAgentCli.ChatProviderArguments(provider, Environment.ProcessPath!, session, context);
                List<string> text = [];
                var reply = await LocalAgentCli.ExchangeChatAsync(provider, Stub(folder, ["mcp-provider", provider.ToString(), .. flags]),
                    PageImageInstruction, review, text.Add, token);
                Assert(reply.Text == PageImageReply && text.All(t => t.Length < 100) && review.Edits.Length == 0,
                    "echoed MCP image blocks stay out of transcript text and edits");
                for (uint number = 1; number <= 2; number++)
                {
                    byte[] png = await File.ReadAllBytesAsync(Path.Combine(folder, $"page-{number}.png"), token);
                    int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
                    int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
                    var expected = await worker.RenderAgentPageAsync(page, number - 1, token, Math.Max(width, height));
                    AssertPagePixels(png, expected);
                }
                var second = await worker.GetPageAsync(page, 1, token);
                var crop = new RenderRegion(second.Width / 8, second.Height / 16, second.Width / 8, second.Height / 8);
                var detail = await worker.RenderAsync(second, new PageViewport(crop, 4, 4), token);
                AssertPagePixels(await File.ReadAllBytesAsync(Path.Combine(folder, "detail.png"), token), detail);
            }
            finally { await LocalAgentCli.DeleteWorkspaceAsync(folder); }
        }
        Assert(JsonSerializer.Serialize(await worker.GetDocumentInfoAsync(page.Target, token)) == before &&
            (await worker.ExportRecoverySnapshotAsync(page.Target, DocumentFormat.Hwpx, token)).Bytes.AsSpan().SequenceEqual(saved),
            "reading images preserves the document, selection, revision and undo");
        var image = LocalAgentDocumentTools.For(context).Single(t => t.Name == "read_page_image");
        var args = JsonSerializer.SerializeToElement(new { page = 1 });
        foreach (var bad in new[] { context with { FontGeneration = page.FontGeneration + 1 },
            context with { Source = page.Target with { DocumentId = page.Target.DocumentId + 1 } },
            context with { Source = page.Target with { Revision = page.Target.Revision + 1 } }, selected })
        {
            try { await image.Read!(worker, page, bad, args, token); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("A stale or selection-only image request succeeded.");
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { await image.Read!(worker, page, context, args, canceled.Token); }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Native MCP page vision: real Skia page pixels, Codex and Claude stdio image blocks, repeated reads, stale/selection/cancel and unchanged document passed.");
            return;
        }
        throw new InvalidOperationException("A canceled page image request succeeded.");
    }

    private static async Task<string> ReadProviderPageImagesAsync(LocalAgentProvider provider,
        Func<string, object, Task<JsonElement>> call, Func<object, Task> emit, string thread)
    {
        byte[]? previous = null;
        foreach (int number in new[] { 1, 2, 2 })
        {
            var result = await call("read_page_image", new { page = number });
            var content = result.GetProperty("content");
            Assert(!result.GetProperty("isError").GetBoolean() && content.GetArrayLength() == 2 &&
                content[0].GetProperty("text").GetString()!.StartsWith($"Document page {number} (", StringComparison.Ordinal) &&
                content[1].GetProperty("type").GetString() == "image" && content[1].GetProperty("mimeType").GetString() == "image/png",
                "stdio returns a named document page and a real MCP image block");
            byte[] png = content[1].GetProperty("data").GetBytesFromBase64();
            string file = $"page-{number}.png";
            Assert(previous is null || png.AsSpan().SequenceEqual(previous) == File.Exists(file),
                "different pages have different pixels and a repeated page is identical");
            await File.WriteAllBytesAsync(file, png);
            previous = png;
            if (provider == LocalAgentProvider.Codex)
                await emit(new { method = "item/completed", @params = new { threadId = thread, item = new { type = "mcpToolCall", id = "vision", result } } });
            else
                await emit(ClaudeImageEcho(content[0].GetProperty("text").GetString()!, png));
        }
        var region = new { x = 0.125, y = 0.0625, width = 0.125, height = 0.125 };
        var detail = await call("read_page_image", new { page = 2, region });
        var blocks = detail.GetProperty("content");
        Assert(!detail.GetProperty("isError").GetBoolean() && blocks.GetArrayLength() == 2 &&
            blocks[0].GetProperty("text").GetString()!.StartsWith("Document page 2 region x=0.125, y=0.0625", StringComparison.Ordinal) &&
            blocks[1].GetProperty("mimeType").GetString() == "image/png", "the response identifies the requested page region");
        await File.WriteAllBytesAsync("detail.png", blocks[1].GetProperty("data").GetBytesFromBase64());
        foreach (object invalid in new object[] { new { }, new { page = 0 }, new { page = 3_000_000 }, new { page = "1" },
            new { page = 1, path = "elsewhere" }, new { page = 1, region = "left" },
            new { page = 1, region = new { x = 0, y = 0, width = 1 } },
            new { page = 1, region = new { x = 0, y = "0", width = 1, height = 1 } },
            new { page = 1, region = new { x = 0, y = 0, width = 1, height = 0 } },
            new { page = 1, region = new { x = 0.9, y = 0, width = 0.5, height = 1 } } })
        {
            var error = await call("read_page_image", invalid);
            Assert(error.GetProperty("isError").GetBoolean() && error.GetProperty("content").EnumerateArray()
                .All(block => block.GetProperty("type").GetString() == "text"), "rejected tool arguments return no image");
        }
        return PageImageReply;
    }

    private static object ClaudeImageEcho(string description, byte[] png)
    {
        object[] blocks = [new { type = "text", text = description },
            new { type = "image", source = new { type = "base64", media_type = "image/png", data = png } }];
        return new
        {
            type = "user", message = new { role = "user", content = new[] { new { type = "tool_result", content = blocks } } },
            tool_use_result = blocks,
        };
    }

    private static void CheckImageEventBudget(CancellationToken token)
    {
        static PageFrame Noise(int edge)
        {
            byte[] bgra = new byte[edge * edge * 4];
            new Random(8701).NextBytes(bgra);
            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
            return new(edge, edge, 0, 0, 1, bgra);
        }
        Assert(LocalAgentPageImage.EncodeIfFits(Noise(405), token) is null,
            "a dense PNG that would overflow the provider event is retried at a smaller size");
        var frame = Noise(336);
        byte[] png = LocalAgentPageImage.EncodeIfFits(frame, token) ?? throw new InvalidDataException("A near-limit PNG was rejected.");
        int length = JsonSerializer.SerializeToUtf8Bytes(ClaudeImageEcho($"Document page 1 ({frame.PixelWidth} × {frame.PixelHeight} pixels).", png)).Length;
        Assert(length > 850 * 1024 && length < 1024 * 1024,
            "a near-limit PNG fits both copies in the Claude stream-json event");
        AssertPagePixels(png, frame);
    }

    private static void AssertPagePixels(byte[] png, PageFrame expected)
    {
        Assert(png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == expected.PixelWidth &&
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == expected.PixelHeight &&
            png[24] == 8 && png[25] == 2, "PNG dimensions and RGB header match the requested Skia page");
        using var compressed = new MemoryStream();
        for (int i = 8; i < png.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(i));
            if (png.AsSpan(i + 4, 4).SequenceEqual("IDAT"u8)) compressed.Write(png, i + 8, length);
            i = checked(i + length + 12);
        }
        compressed.Position = 0;
        using var pixels = new ZLibStream(compressed, CompressionMode.Decompress);
        byte[] row = new byte[1 + 3 * expected.PixelWidth];
        int source = 0;
        for (int y = 0; y < expected.PixelHeight; y++)
        {
            pixels.ReadExactly(row);
            Assert(row[0] == 0, "unfiltered RGB scanline");
            for (int x = 1; x < row.Length; x += 3, source += 4)
                for (int c = 0; c < 3; c++)
                    if (row[x + c] != expected.Bgra[source + 2 - c] + 255 - expected.Bgra[source + 3])
                        throw new InvalidDataException("PNG pixel differs from the native page.");
        }
        Assert(pixels.ReadByte() == -1, "the PNG contains exactly one complete page");
    }
}
