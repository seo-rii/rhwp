using System.Runtime.ExceptionServices;
using System.Text;

// The runtime discovers this class, namespace and signature via DOTNET_STARTUP_HOOKS.
public static class StartupHook
{
    private static readonly object gate = new();
    [ThreadStatic] private static bool writing;
    private static string? output;
    private static int count;

    public static void Initialize()
    {
        var expected = Environment.GetEnvironmentVariable("RHWP_STARTUP_DIAGNOSTIC_IMAGE");
        if (string.IsNullOrEmpty(expected) || !string.Equals(Path.GetFullPath(expected),
                Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return;
        output = Environment.GetEnvironmentVariable("RHWP_STARTUP_DIAGNOSTIC_FILE");
        if (string.IsNullOrWhiteSpace(output)) return;
        Write("hook", "managed runtime initialized");
        AppDomain.CurrentDomain.FirstChanceException += FirstChance;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Write("unhandled", args.ExceptionObject.ToString() ?? "(empty)");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write("exit", "managed process exit");
    }

    private static void FirstChance(object? sender, FirstChanceExceptionEventArgs args)
    {
        if (writing || Volatile.Read(ref count) >= 96) return;
        Exception error = args.Exception;
        // A missing preferences file is an expected first launch. Include other failures with the throw site.
        if (error is FileNotFoundException || error is OperationCanceledException) return;
        Write("exception", $"{error.GetType().FullName} (0x{error.HResult:X8}): {error.Message}\n" +
            (error.StackTrace ?? Environment.StackTrace));
    }

    private static void Write(string phase, string message)
    {
        if (writing || output is null) return;
        writing = true;
        try
        {
            lock (gate)
            {
                if (phase == "exception" && ++count > 96) return;
                string bounded = message.Length > 6000 ? message[..6000] : message;
                File.AppendAllText(output, $"[{DateTimeOffset.UtcNow:O}] {phase} PID {Environment.ProcessId}\n{bounded}\n", new UTF8Encoding(false));
            }
        }
        catch (Exception) { } // Diagnostic logging must leave exception handling and process exit unchanged.
        finally { writing = false; }
    }
}
