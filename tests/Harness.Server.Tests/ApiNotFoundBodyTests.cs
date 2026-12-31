using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

// docs/api.md "Scope and errors": a 404 carries an `error`. The catch-all body ("The requested API resource was not
// found.") satisfies that for a handler that returns a bare 404, but tells the person nothing; a handler names what
// was not found (ApiErrors.NotFound and the like). This walks the mapped routes, so a new route with a bare 404 fails
// here.
public sealed partial class ApiNotFoundBodyTests
{
    private const string CatchAll = "The requested API resource was not found.";

    // Areas with their own sweep (their owners keep the same promise there): matched on the handler's source type.
    // MCP and rules: the mcp and rules slices. The rest is the coding area: projects, git, terminals, upstream,
    // remote storage, language packs.
    private static readonly string[] OtherAreas =
    [
        "Mcp", "ChannelMcpElicitations", "DenyRule", "Coding", "ProjectDiagnostics", "Upstream", "RemoteRoot", "LanguagePack",
        "InteractiveTerminal",
    ];

    // Routes whose consumer is not JSON: a file download, an image, audio or video element, an event stream. Their bare
    // 404 stays (the catch-all body).
    private static readonly string[] NotJsonConsumers =
    [
        "GET /api/attachments/{attachmentId}/content",
        "GET /api/attachments/{attachmentId}/preview",
        "GET /api/conversations/{conversationId}/events",
        "GET /api/tool-executions/{toolExecutionId}/audio",
        "GET /api/tool-executions/{toolExecutionId}/image",
        "GET /api/tool-executions/{toolExecutionId}/media/content",
        "GET /api/tool-executions/{toolExecutionId}/video",
    ];

    [PostgreSqlFact]
    public async Task EveryNotFoundOfARouteWithAnIdSaysWhatWasNotFound()
    {
        var token = TestContext.Current.CancellationToken;
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"not-found-{Guid.NewGuid():N}", "Not found"), token);
        try
        {
            Assert.Equal(AccountRoles.Administrator, owner.Role);
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var failures = new List<string>();
            var named = 0;
            var exempt = new List<string>();
            foreach (var endpoint in factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
                         .OrderBy(endpoint => endpoint.RoutePattern.RawText, StringComparer.Ordinal))
            {
                var pattern = endpoint.RoutePattern.RawText!;
                if (!pattern.Contains(":guid}", StringComparison.Ordinal) || IsOtherArea(endpoint)) continue;
                foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                {
                    if (method is not ("GET" or "PUT" or "DELETE")) continue;
                    var route = $"{method} {Parameter().Replace(pattern, "{$1}")}";
                    using var request = new HttpRequestMessage(new HttpMethod(method), Parameter().Replace(pattern, match =>
                        match.Groups[2].Value switch
                        {
                            ":guid" => Guid.NewGuid().ToString(),
                            ":int" or ":long" => "1",
                            _ => "x"
                        }));
                    if (method == "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                    // Another answer means the route wants something first (a body field, a query value, a running
                    // service): its 404 is then reached only with that, and its own tests cover it.
                    if (response.StatusCode != HttpStatusCode.NotFound) continue;
                    var text = await response.Content.ReadAsStringAsync(limit.Token);
                    string? error = null;
                    try
                    {
                        using var body = JsonDocument.Parse(text);
                        if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var value)
                            && value.ValueKind == JsonValueKind.String) error = value.GetString();
                    }
                    catch (JsonException) { }
                    if (NotJsonConsumers.Contains(route))
                    {
                        exempt.Add(route);
                        if (error != CatchAll) failures.Add($"{route}: listed as a non-JSON consumer, but it names its 404 ({error}); remove it from the list.");
                    }
                    else if (string.IsNullOrWhiteSpace(error)) failures.Add($"{route}: 404 without an error ({text})");
                    else if (error == CatchAll) failures.Add($"{route}: bare 404 (the catch-all text)");
                    else named++;
                }
            }
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
            // The walk reached the handlers: most routes with an id answer a random one with 404.
            Assert.True(named >= 60, $"Only {named} routes answered 404.");
            Assert.Equal(NotJsonConsumers.Order(StringComparer.Ordinal), exempt.Order(StringComparer.Ordinal));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    private static bool IsOtherArea(RouteEndpoint endpoint)
    {
        var type = endpoint.Metadata.GetMetadata<System.Reflection.MethodInfo>()?.DeclaringType;
        while (type?.DeclaringType is { } outer) type = outer;
        return type is null || OtherAreas.Any(prefix => type.Name.StartsWith(prefix, StringComparison.Ordinal));
    }

    [GeneratedRegex(@"\{\*{0,2}([^}:?=]+)(:[^}?=]+)?[^}]*\}")]
    private static partial Regex Parameter();
}
