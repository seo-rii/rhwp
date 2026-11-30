using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Rhwp.Proofreading.Http;

public static class ProofreadingEndpoint
{
    private const int MaxRequestBytes = 256 * 1024;

    /// <summary>Maps a JSON endpoint using the explicitly supplied checker on this host.</summary>
    public static RouteHandlerBuilder MapRhwpProofreading(
        this IEndpointRouteBuilder endpoints, string pattern, IProofreadingEngine engine)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var checker = new Proofreader(engine);
        Func<HttpContext, Task<IResult>> handler = context => CheckAsync(checker, context.Request);
        return endpoints.MapPost(pattern, handler);
    }

    private static async Task<IResult> CheckAsync(Proofreader checker, HttpRequest http)
    {
        if (!http.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (http.ContentLength is > MaxRequestBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        CancellationToken token = http.HttpContext.RequestAborted;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxRequestBytes + 1);
        ProofreadingRequest? request;
        try
        {
            int count = await http.Body.ReadAtLeastAsync(
                buffer.AsMemory(0, MaxRequestBytes + 1), MaxRequestBytes + 1,
                throwOnEndOfStream: false, cancellationToken: token);
            if (count > MaxRequestBytes)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            request = JsonSerializer.Deserialize<ProofreadingRequest>(buffer.AsSpan(0, count), ProofreadingProtocol.JsonOptions);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        if (request is null)
            return Results.BadRequest();
        try
        {
            var result = await checker.CheckAsync(request, token);
            return Results.Json(result, ProofreadingProtocol.JsonOptions);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest();
        }
        catch (TimeoutException)
        {
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }
    }
}
