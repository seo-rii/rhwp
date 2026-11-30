using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Rhwp.Proofreading;
using Rhwp.Proofreading.Http;

const string source = "🙂 할수 없읍니다.";
const string request = """{"schemaVersion":1,"language":"ko-KR","text":"🙂 할수 없읍니다."}""";
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
await using var app = builder.Build();
app.Urls.Add("http://127.0.0.1:0");
app.MapRhwpProofreading("/api/proofreading", new FixtureEngine(input =>
    input.Text switch
    {
        source when input.Language == "ko-KR" => new(1, [new(3, 3, "", [" "]), new(5, 9, "없읍니다", ["없습니다"])]),
        "timeout" => throw new TimeoutException(input.Text),
        _ => new(1, [new(0, 1, "mismatched", ["a"])]),
    }));
await app.StartAsync();
using var caller = new HttpClient
{
    BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
};

using var ok = await SendAsync(request);
using var json = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
JsonElement diagnostics = json.RootElement.GetProperty("diagnostics");
Require(ok.StatusCode == HttpStatusCode.OK
    && json.RootElement.GetProperty("schemaVersion").GetInt32() == 1
    && diagnostics[0].GetProperty("start").GetInt32() == 3
    && diagnostics[0].GetProperty("replacements")[0].GetString() == " "
    && diagnostics[1].GetProperty("original").GetString() == "없읍니다",
    "the endpoint preserves Korean text and Unicode scalar positions");

await CheckStatusAsync(request.Replace(":1", ":2"), HttpStatusCode.BadRequest);
await CheckStatusAsync(request.Replace(":1", ":\"1\""), HttpStatusCode.BadRequest);
await CheckStatusAsync(request.Replace(source, "\\ud800"), HttpStatusCode.BadRequest);
await CheckStatusAsync("not json", HttpStatusCode.BadRequest);
await CheckStatusAsync(request, HttpStatusCode.UnsupportedMediaType, "text/plain");
await CheckStatusAsync(new string('x', 256 * 1024 + 1), HttpStatusCode.RequestEntityTooLarge);
await CheckStatusAsync(request.Replace(source, "timeout"), HttpStatusCode.GatewayTimeout);
await CheckStatusAsync(request.Replace(source, "error"), HttpStatusCode.BadGateway);
Console.WriteLine("Proofreading HTTP contract passed.");

async Task<HttpResponseMessage> SendAsync(string body, string mediaType = "application/json")
{
    using var content = new StringContent(body, Encoding.UTF8, mediaType);
    return await caller.PostAsync("/api/proofreading", content);
}

async Task CheckStatusAsync(string body, HttpStatusCode expected, string mediaType = "application/json")
{
    using var response = await SendAsync(body, mediaType);
    Require(response.StatusCode == expected && await response.Content.ReadAsStringAsync() == "",
        $"expected an empty HTTP {(int)expected} response");
}

static void Require(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
}

file sealed class FixtureEngine(Func<ProofreadingRequest, ProofreadingResponse> check) : IProofreadingEngine
{
    public Task<ProofreadingResponse> CheckAsync(ProofreadingRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(check(request));
}
