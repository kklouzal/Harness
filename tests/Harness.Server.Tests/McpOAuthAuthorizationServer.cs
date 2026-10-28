using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Harness.Server.Tests;

/// <summary>
/// A minimal in-process OAuth 2.1 authorization server on loopback for MCP sign-in tests: RFC 8414
/// metadata (with RFC 9207 iss support), dynamic client registration, an authorize endpoint that
/// redirects with code, state and iss, and a token endpoint that verifies PKCE S256, the redirect
/// URI and the RFC 8707 resource, and rotates refresh tokens (reuse revokes the family). It also
/// protects an <see cref="McpReferenceServer"/>: protected resource metadata (RFC 9728), 401 with
/// resource_metadata, and 403 insufficient_scope for tools that need more scope.
/// </summary>
internal sealed class McpOAuthAuthorizationServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, Client> clients = new();
    private readonly ConcurrentDictionary<string, Code> codes = new();
    private readonly ConcurrentDictionary<string, AccessToken> accessTokens = new();
    private readonly ConcurrentDictionary<string, Refresh> refreshTokens = new();

    internal sealed record Client(string Id, string? Secret, string[] RedirectUris, string? ApplicationType);
    private sealed record Code(string ClientId, string RedirectUri, string Challenge, string? Resource, string? Scope, string Value);
    internal sealed record AccessToken(string Value, string? Scope, string? Resource, DateTimeOffset ExpiresAt);
    private sealed record Refresh(string Value, string ClientId, string? Scope, string? Resource, Guid Family, bool Active);

    private McpOAuthAuthorizationServer(WebApplication app, string issuer)
    {
        this.app = app;
        Issuer = issuer;
    }

    /// <summary>The issuer: the base address without a trailing slash (exactly as the resource lists it).</summary>
    internal string Issuer { get; }
    internal int AccessTokenLifetimeSeconds { get; set; } = 3600;
    internal bool AdvertiseIss { get; set; } = true;
    /// <summary>When set, the authorize redirect carries this iss instead of the real one (a mix-up attack).</summary>
    internal string? IssOverride { get; set; }
    internal bool DenyAuthorization { get; set; }
    internal TimeSpan RefreshDelay { get; set; }
    internal string[] ScopesSupported { get; set; } = ["mcp:read", "mcp:write"];
    internal ConcurrentQueue<JsonElement> Registrations { get; } = new();
    internal ConcurrentQueue<IReadOnlyDictionary<string, string?>> AuthorizeRequests { get; } = new();
    internal ConcurrentQueue<IReadOnlyDictionary<string, string>> TokenRequests { get; } = new();
    internal int RefreshReuses;
    internal int MetadataRequests;

    internal int RefreshRequests => TokenRequests.Count(request => request["grant_type"] == "refresh_token");
    internal int CodeExchanges => TokenRequests.Count(request => request["grant_type"] == "authorization_code");

    internal void AddClient(string id, string? secret, params string[] redirectUris) => clients[id] = new(id, secret, redirectUris, null);

    /// <summary>Forgets every refresh token issued so far: refreshing them is refused with invalid_grant (a revoked grant).</summary>
    internal void RevokeRefreshTokens() => refreshTokens.Clear();

    /// <param name="host">A host name for the issuer (resolved by the test's address policy); the server then
    /// listens on every address. Null: the issuer is the loopback address.</param>
    internal static async Task<McpOAuthAuthorizationServer> StartAsync(string? host = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(host is null ? IPAddress.Loopback : IPAddress.Any, 0));
        McpOAuthAuthorizationServer? server = null;
        var built = builder.Build();
        built.MapGet("/.well-known/oauth-authorization-server", () =>
        {
            Interlocked.Increment(ref server!.MetadataRequests);
            return Results.Json(new Dictionary<string, object?>
            {
                ["issuer"] = server.Issuer,
                ["authorization_endpoint"] = server.Issuer + "/authorize",
                ["token_endpoint"] = server.Issuer + "/token",
                ["registration_endpoint"] = server.Issuer + "/register",
                ["response_types_supported"] = new[] { "code" },
                ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
                ["code_challenge_methods_supported"] = new[] { "S256" },
                ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_post", "none" },
                ["scopes_supported"] = server.ScopesSupported,
                ["authorization_response_iss_parameter_supported"] = server.AdvertiseIss
            });
        });
        built.MapPost("/register", async (HttpContext context) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
            server!.Registrations.Enqueue(body.Clone());
            var id = "dcr-" + Guid.NewGuid().ToString("N")[..12];
            var secret = "secret-" + Guid.NewGuid().ToString("N");
            server.clients[id] = new(id, secret, body.GetProperty("redirect_uris").EnumerateArray().Select(uri => uri.GetString()!).ToArray(),
                body.TryGetProperty("application_type", out var type) ? type.GetString() : null);
            return Results.Json(new
            {
                client_id = id,
                client_secret = secret,
                token_endpoint_auth_method = "client_secret_post",
                redirect_uris = server.clients[id].RedirectUris
            }, statusCode: 201);
        });
        built.MapGet("/authorize", (HttpContext context) =>
        {
            var query = context.Request.Query.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
            server!.AuthorizeRequests.Enqueue(query);
            string? Get(string name) => query.TryGetValue(name, out var value) ? value : null;
            if (Get("client_id") is not { } clientId || !server.clients.TryGetValue(clientId, out var client)
                || Get("redirect_uri") is not { } redirect || !client.RedirectUris.Contains(redirect)
                || Get("response_type") != "code" || Get("code_challenge_method") != "S256" || Get("code_challenge") is not { Length: > 0 } challenge
                || Get("state") is not { Length: > 0 } state)
                return Results.BadRequest(new { error = "invalid_request" });
            var location = new StringBuilder(redirect).Append(redirect.Contains('?') ? '&' : '?');
            if (server.DenyAuthorization)
                location.Append("error=access_denied&error_description=").Append(Uri.EscapeDataString("The user refused."));
            else
            {
                var code = "code-" + Guid.NewGuid().ToString("N");
                server.codes[code] = new(clientId, redirect, challenge, Get("resource"), Get("scope"), code);
                location.Append("code=").Append(Uri.EscapeDataString(code));
            }
            location.Append("&state=").Append(Uri.EscapeDataString(state))
                .Append("&iss=").Append(Uri.EscapeDataString(server.IssOverride ?? server.Issuer));
            return Results.Redirect(location.ToString());
        });
        built.MapPost("/token", async (HttpContext context) =>
        {
            var form = (await context.Request.ReadFormAsync()).ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
            server!.TokenRequests.Enqueue(form);
            if (!form.TryGetValue("client_id", out var clientId) || !server.clients.TryGetValue(clientId, out var client)
                || client.Secret is not null && (!form.TryGetValue("client_secret", out var secret) || secret != client.Secret))
                return Results.Json(new { error = "invalid_client" }, statusCode: 401);
            form.TryGetValue("resource", out var resource);
            if (form["grant_type"] == "authorization_code")
            {
                if (!server.codes.TryRemove(form["code"], out var code) || code.ClientId != clientId || code.RedirectUri != form["redirect_uri"]
                    || code.Resource != resource
                    || Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))) != code.Challenge)
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                return Results.Json(server.Issue(clientId, code.Scope, resource, Guid.NewGuid()));
            }
            if (form["grant_type"] == "refresh_token")
            {
                if (server.RefreshDelay > TimeSpan.Zero) await Task.Delay(server.RefreshDelay);
                if (!server.refreshTokens.TryGetValue(form["refresh_token"], out var refresh) || refresh.ClientId != clientId
                    || refresh.Resource != resource)
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                if (!refresh.Active)
                {
                    // A rotated refresh token used again: revoke the whole family.
                    Interlocked.Increment(ref server.RefreshReuses);
                    foreach (var member in server.refreshTokens.Values.Where(value => value.Family == refresh.Family))
                        server.refreshTokens[member.Value] = member with { Active = false };
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                }
                server.refreshTokens[refresh.Value] = refresh with { Active = false };
                return Results.Json(server.Issue(clientId, refresh.Scope, resource, refresh.Family));
            }
            return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
        });
        await built.StartAsync();
        var bound = new Uri(built.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()
            .Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.Ordinal).Replace("://[::]:", "://127.0.0.1:", StringComparison.Ordinal));
        server = new McpOAuthAuthorizationServer(built, $"http://{host ?? bound.Host}:{bound.Port}");
        return server;
    }

    private object Issue(string clientId, string? scope, string? resource, Guid family)
    {
        var access = "at-" + Guid.NewGuid().ToString("N");
        var refresh = "rt-" + Guid.NewGuid().ToString("N");
        accessTokens[access] = new(access, scope, resource, DateTimeOffset.UtcNow.AddSeconds(AccessTokenLifetimeSeconds));
        refreshTokens[refresh] = new(refresh, clientId, scope, resource, family, true);
        return new { access_token = access, token_type = "Bearer", expires_in = AccessTokenLifetimeSeconds, refresh_token = refresh, scope };
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal AccessToken? Valid(string? token) =>
        token is not null && accessTokens.TryGetValue(token, out var access) && access.ExpiresAt > DateTimeOffset.UtcNow ? access : null;

    /// <summary>
    /// Protects <paramref name="app"/>'s <c>/mcp</c> endpoint with this server's tokens: a missing or
    /// invalid token gets 401 with resource_metadata, a tools/call of a tool listed in
    /// <paramref name="scopes"/> (or a prompts/get of a prompt listed as <c>prompts/get:name</c>)
    /// without its scope gets 403 insufficient_scope.
    /// </summary>
    internal void Protect(WebApplication app, Func<Uri> resource, IReadOnlyDictionary<string, string>? scopes = null)
    {
        string Metadata(HttpContext context) => $"{context.Request.Scheme}://{context.Request.Host}/.well-known/oauth-protected-resource/mcp";
        app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Json(new
        {
            resource = resource().AbsoluteUri,
            authorization_servers = new[] { Issuer },
            scopes_supported = new[] { "mcp:read" }
        }));
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/mcp"))
            {
                await next(context);
                return;
            }
            var header = context.Request.Headers.Authorization.ToString();
            var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? Valid(header["Bearer ".Length..]) : null;
            if (token is null || token.Resource != resource().AbsoluteUri)
            {
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Metadata(context)}\", scope=\"mcp:read\"";
                return;
            }
            if (scopes is not null && HttpMethods.IsPost(context.Request.Method))
            {
                context.Request.EnableBuffering();
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                context.Request.Body.Position = 0;
                if (body.RootElement.TryGetProperty("method", out var method) && method.GetString() is "tools/call" or "prompts/get"
                    && body.RootElement.GetProperty("params").GetProperty("name").GetString() is { } name
                    && scopes.TryGetValue(method.GetString() == "tools/call" ? name : $"prompts/get:{name}", out var needed)
                    && !(token.Scope ?? "").Split(' ').Contains(needed))
                {
                    context.Response.StatusCode = 403;
                    context.Response.Headers.WWWAuthenticate =
                        $"Bearer error=\"insufficient_scope\", scope=\"mcp:read {needed}\", resource_metadata=\"{Metadata(context)}\"";
                    return;
                }
            }
            await next(context);
        });
    }

    /// <summary>The owner's browser: opens the authorization URL and returns where the server redirected it.</summary>
    internal static async Task<Uri> BrowseAsync(Uri authorizationUrl, CancellationToken token)
    {
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await browser.GetAsync(authorizationUrl, token);
        if (response.StatusCode != HttpStatusCode.Redirect)
            throw new InvalidOperationException($"The authorize endpoint answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(token)}");
        return response.Headers.Location!;
    }

    internal static IReadOnlyDictionary<string, string?> Query(Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        return query.AllKeys.OfType<string>().ToDictionary(key => key, key => query[key]);
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
