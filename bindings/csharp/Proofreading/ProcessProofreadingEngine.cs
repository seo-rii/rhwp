using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Rhwp.Proofreading;

/// <summary>Calls a configured local executable using one UTF-8 JSON request and response.</summary>
public sealed class ProcessProofreadingEngine : IProofreadingEngine
{
    private const int MaxOutputBytes = 1024 * 1024;
    private const int MaxErrorBytes = 64 * 1024;
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly string executable;
    private readonly string[] arguments;
    private readonly TimeSpan timeout;

    public ProcessProofreadingEngine(string executable, IReadOnlyList<string>? arguments = null, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("맞춤법 검사 실행 파일에는 절대 경로가 필요합니다.", nameof(executable));

        this.executable = Path.GetFullPath(executable);
        this.arguments = arguments?.ToArray() ?? [];
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (this.timeout <= TimeSpan.Zero || this.timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public async Task<ProofreadingResponse> CheckAsync(ProofreadingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] input = JsonSerializer.SerializeToUtf8Bytes(request, ProofreadingProtocol.JsonOptions);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var overflow = new CancellationTokenSource();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, overflow.Token);
        deadline.CancelAfter(timeout);
        using Process process = Start(start);
        CancellationToken token = io.Token;

        // Drain both pipes while sending the request to avoid blocking a child that writes early.
        Task<byte[]> output = ReadBoundedAsync(process.StandardOutput.BaseStream, MaxOutputBytes, true, overflow, token);
        Task error = ReadBoundedAsync(process.StandardError.BaseStream, MaxErrorBytes, false, overflow, token);
        Task requestWritten = WriteRequestAsync(process.StandardInput.BaseStream, input, token);
        Task done = Task.WhenAll(output, error, requestWritten, process.WaitForExitAsync(token));
        try
        {
            await done.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"맞춤법 검사 프로그램이 종료 코드 {process.ExitCode}을(를) 반환했습니다.");

            byte[] response = await output.ConfigureAwait(false);
            _ = Utf8.GetCharCount(response);
            return JsonSerializer.Deserialize<ProofreadingResponse>(response, ProofreadingProtocol.JsonOptions)
                ?? throw new InvalidDataException("맞춤법 검사 프로그램이 빈 응답을 반환했습니다.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (overflow.IsCancellationRequested)
        {
            throw new InvalidDataException("맞춤법 검사 프로그램의 출력이 허용 크기를 초과했습니다.");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("맞춤법 검사 프로그램이 제한 시간 안에 응답하지 않았습니다.");
        }
        catch (IOException)
        {
            throw new IOException("맞춤법 검사 프로그램과 통신할 수 없습니다.");
        }
        catch (Exception errorResponse) when (errorResponse is JsonException or DecoderFallbackException)
        {
            // Parsing errors may contain data from the response. Keep them out of host diagnostics.
            throw new InvalidDataException("맞춤법 검사 프로그램의 응답이 유효한 UTF-8 JSON이 아닙니다.");
        }
        finally
        {
            if (!done.IsCompleted || !process.HasExited)
                await StopAsync(process, done, io).ConfigureAwait(false);
        }
    }

    private static Process Start(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("맞춤법 검사 프로그램을 시작할 수 없습니다.");
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("맞춤법 검사 프로그램을 시작할 수 없습니다.");
        }
    }

    private static async Task WriteRequestAsync(Stream input, byte[] request, CancellationToken token)
    {
        using (input)
            await input.WriteAsync(request, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, bool capture,
        CancellationTokenSource overflow, CancellationToken token)
    {
        using MemoryStream? bytes = capture ? new MemoryStream() : null;
        byte[] buffer = new byte[4096];
        int remaining = limit;
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (read > remaining)
            {
                overflow.Cancel();
                break;
            }
            remaining -= read;
            bytes?.Write(buffer, 0, read);
        }
        return bytes?.ToArray() ?? [];
    }

    private static async Task StopAsync(Process process, Task done, CancellationTokenSource io)
    {
        io.Cancel();
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or AggregateException)
        {
            // The child may exit between the status check and Kill.
        }
        Task cleanup = Task.WhenAll(done, process.WaitForExitAsync());
        await cleanup.WaitAsync(CleanupTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // Observe a later I/O failure even if the process did not close its pipes within the cleanup budget.
        if (!cleanup.IsCompleted)
            _ = cleanup.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
