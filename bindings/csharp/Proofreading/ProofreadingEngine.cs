using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rhwp.Proofreading;

public sealed record ProofreadingRequest(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string Language,
    [property: JsonRequired] string Text);

public sealed record ProofreadingResponse(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] IReadOnlyList<ProofreadingDiagnostic> Diagnostics);

/// <summary>A half-open range of Unicode scalar values in the exact request text.</summary>
public sealed record ProofreadingDiagnostic(
    [property: JsonRequired] int Start,
    [property: JsonRequired] int End,
    [property: JsonRequired] string Original,
    [property: JsonRequired] IReadOnlyList<string> Replacements,
    string? RuleId = null,
    string? Message = null);

public interface IProofreadingEngine
{
    Task<ProofreadingResponse> CheckAsync(ProofreadingRequest request, CancellationToken cancellationToken);
}

/// <summary>Requests suggestions and validates their ranges without editing the document.</summary>
public sealed class Proofreader
{
    private readonly IProofreadingEngine engine;

    public Proofreader(IProofreadingEngine engine) =>
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));

    public Task<ProofreadingResponse> CheckAsync(
        string text, string language = "ko-KR", CancellationToken cancellationToken = default) =>
        CheckAsync(new ProofreadingRequest(ProofreadingProtocol.Version, language, text), cancellationToken);

    public async Task<ProofreadingResponse> CheckAsync(
        ProofreadingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SchemaVersion != ProofreadingProtocol.Version)
            throw new ArgumentException("Unsupported proofreading request version.", nameof(request));

        ArgumentNullException.ThrowIfNull(request.Text);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Language);
        cancellationToken.ThrowIfCancellationRequested();
        var offsets = GetScalarOffsets(request.Text);
        var reply = await engine.CheckAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (reply is null || reply.SchemaVersion != ProofreadingProtocol.Version || reply.Diagnostics is null)
            throw new InvalidDataException("Invalid proofreading response version or diagnostics.");

        return reply with { Diagnostics = Array.AsReadOnly(reply.Diagnostics
            .Select(diagnostic => ValidateDiagnostic(request.Text, offsets, diagnostic)).ToArray()) };
    }

    private static List<int> GetScalarOffsets(string text)
    {
        var offsets = new List<int> { 0 };
        for (int offset = 0; offset < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(offset), out _, out int consumed) != OperationStatus.Done)
                throw new ArgumentException("Proofreading text must contain valid Unicode.", nameof(text));
            offset += consumed;
            offsets.Add(offset);
        }
        return offsets;
    }

    private static ProofreadingDiagnostic ValidateDiagnostic(
        string text, List<int> offsets, ProofreadingDiagnostic diagnostic)
    {
        if (diagnostic is null || diagnostic.Start < 0 || diagnostic.End < diagnostic.Start ||
            diagnostic.End >= offsets.Count || diagnostic.Original is null || diagnostic.Replacements is null ||
            !text.AsSpan(offsets[diagnostic.Start], offsets[diagnostic.End] - offsets[diagnostic.Start])
                .SequenceEqual(diagnostic.Original.AsSpan()))
            throw new InvalidDataException("Proofreading diagnostic does not match the request text.");

        string[] replacements = diagnostic.Replacements.ToArray();
        if (replacements.Any(replacement => replacement is null || !IsValidUnicode(replacement)))
            throw new InvalidDataException("Proofreading replacement must contain valid Unicode.");
        return diagnostic with { Replacements = Array.AsReadOnly(replacements) };
    }

    private static bool IsValidUnicode(string text)
    {
        for (int offset = 0; offset < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(offset), out _, out int consumed) != OperationStatus.Done)
                return false;
            offset += consumed;
        }
        return true;
    }
}

internal static class ProofreadingProtocol
{
    internal const int Version = 1;
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
    };
}
