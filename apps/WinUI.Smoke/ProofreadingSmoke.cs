using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Rhwp.Proofreading;

internal static class ProofreadingSmoke
{
    private const string Source = "🙂 할수 없읍니다.";
    private const string LiteralArgument = "옵션 & | % ^";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    public static async Task RunAsync()
    {
        var spelling = new ProofreadingDiagnostic(5, 9, "없읍니다", ["없습니다"]);
        var inProcess = new Proofreader(new StubEngine(request =>
        {
            Require(request.SchemaVersion == 1 && request.Language == "ko" && request.Text == Source,
                "schema version, requested language, and snapshot reach an in-process engine");
            return new(1, [spelling]);
        }));
        var direct = await inProcess.CheckAsync(Source, language: "ko");
        Require(direct.Diagnostics.Count == 1 && direct.Diagnostics[0].Original == spelling.Original &&
            direct.Diagnostics[0].Replacements.SequenceEqual(spelling.Replacements),
            "the in-process engine returns a Korean replacement");
        var versioned = await inProcess.CheckAsync(new ProofreadingRequest(1, "ko", Source));
        Require(versioned.Diagnostics.Count == 1, "the same API accepts a versioned request");
        await RejectAsync<ArgumentException>(inProcess.CheckAsync(new ProofreadingRequest(2, "ko", Source)));

        var process = new Proofreader(LocalEngine("success"));
        ProofreadingResponse response = await process.CheckAsync(Source);
        Require(response.Diagnostics.Count == 2, "the same caller accepts a different engine");
        var insertion = response.Diagnostics[0];
        var replacement = response.Diagnostics[1];
        Require(insertion is { Start: 3, End: 3, Original: "" } && insertion.Replacements.SequenceEqual([" "]),
            "zero-width insertion after a supplementary code point uses scalar offsets");
        Require(replacement is { Start: 5, End: 9, Original: "없읍니다", RuleId: "word", Message: "교정" } &&
            replacement.Replacements.SequenceEqual(["없습니다", "없음"]),
            "UTF-8 range, original text, metadata, and ranked replacements survive the process boundary");

        foreach (ProofreadingResponse invalid in new ProofreadingResponse[]
        {
            new(2, [spelling]),
            new(1, [spelling with { Start = -1 }]),
            new(1, [spelling with { End = 4 }]),
            new(1, [spelling with { End = 11 }]),
            new(1, [spelling with { Start = 6, End = 10 }]),
            new(1, [spelling with { Original = "없습니다" }]),
        })
        {
            var reader = new Proofreader(new StubEngine(_ => invalid));
            await RejectAsync<InvalidDataException>(reader.CheckAsync(Source));
        }

        foreach (string mode in new[] { "malformed", "missing-field", "invalid-utf8", "stdout-overflow", "stderr-overflow" })
            await RejectAsync<InvalidDataException>(new Proofreader(LocalEngine(mode)).CheckAsync(Source));

        var failed = await RejectAsync<InvalidOperationException>(new Proofreader(LocalEngine("failed")).CheckAsync(Source));
        Require(!failed.ToString().Contains(Source, StringComparison.Ordinal),
            "a failing engine cannot expose the input through stderr in its exception");

        var timeout = new Proofreader(LocalEngine("wait", timeout: TimeSpan.FromMilliseconds(350)));
        await RejectAsync<TimeoutException>(timeout.CheckAsync(Source));

        var temp = Directory.CreateTempSubdirectory("rhwp-proofreading-");
        try
        {
            string marker = Path.Combine(temp.FullName, "ready");
            using var cancellation = new CancellationTokenSource();
            using var readiness = new CancellationTokenSource(TestTimeout);
            var waiting = new Proofreader(LocalEngine("wait", marker));
            Task<ProofreadingResponse> pending = waiting.CheckAsync(Source, cancellationToken: cancellation.Token);
            while (!File.Exists(marker))
                await Task.Delay(10, readiness.Token);
            int pid = int.Parse(await File.ReadAllTextAsync(marker, readiness.Token), CultureInfo.InvariantCulture);
            using Process child = Process.GetProcessById(pid);
            cancellation.Cancel();
            await RejectAsync<OperationCanceledException>(pending);
            Require(child.HasExited, "cancellation reaps the engine process");
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        Console.WriteLine("Proofreading engine contract passed.");
    }

    public static async Task RunFixtureAsync(string mode, string argument)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false, true);
        using JsonDocument request = JsonDocument.Parse(await Console.In.ReadToEndAsync());
        JsonElement root = request.RootElement;
        Require(root.GetProperty("schemaVersion").GetInt32() == 1 &&
            root.GetProperty("language").GetString() == "ko-KR" && root.GetProperty("text").GetString() == Source,
            "the child process receives a complete versioned request before EOF");

        switch (mode)
        {
            case "success":
                Require(argument == LiteralArgument, "process arguments stay literal");
                Console.Write("""
                    {"schemaVersion":1,"diagnostics":[
                        {"start":3,"end":3,"original":"","replacements":[" "]},
                        {"start":5,"end":9,"original":"없읍니다","replacements":["없습니다","없음"],"ruleId":"word","message":"교정"}
                    ]}
                    """);
                break;
            case "malformed":
                Console.Write("not JSON");
                break;
            case "missing-field":
                Console.Write("""{"schemaVersion":1,"diagnostics":[{"end":3,"original":"","replacements":[" "]}]}""");
                break;
            case "invalid-utf8":
                await Console.OpenStandardOutput().WriteAsync(new byte[] { 0xff });
                break;
            case "stdout-overflow":
            case "stderr-overflow":
                TextWriter output = mode == "stdout-overflow" ? Console.Out : Console.Error;
                string block = new('x', 8192);
                for (int i = 0; i < 512; i++)
                    await output.WriteAsync(block);
                break;
            case "failed":
                Console.Error.Write(Source);
                Environment.ExitCode = 2;
                break;
            case "wait":
                if (argument != LiteralArgument)
                {
                    string ready = argument + ".tmp";
                    await File.WriteAllTextAsync(ready, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                    File.Move(ready, argument);
                }
                await Task.Delay(TestTimeout + TestTimeout);
                break;
            default:
                throw new ArgumentException("Unknown proofreading fixture mode.");
        }
    }

    private static ProcessProofreadingEngine LocalEngine(string mode, string argument = LiteralArgument, TimeSpan? timeout = null)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing smoke executable path.");
        List<string> arguments = [];
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(typeof(ProofreadingSmoke).Assembly.Location);
        arguments.AddRange(["--proofreading-fixture", mode, argument]);
        return new ProcessProofreadingEngine(executable, arguments, timeout ?? TestTimeout);
    }

    private static async Task<T> RejectAsync<T>(Task pending) where T : Exception
    {
        try
        {
            await pending;
        }
        catch (T expected)
        {
            return expected;
        }

        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class StubEngine(Func<ProofreadingRequest, ProofreadingResponse> check) : IProofreadingEngine
    {
        public Task<ProofreadingResponse> CheckAsync(ProofreadingRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(check(request));
    }
}
