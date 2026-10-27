using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The MCP wire contract (review/mcp-20261026/MCP-DESIGN.md, "Wire contract amendment"), checked
/// the way the web's strict decoders in web/src/mcp.ts read it: enums, required fields, nullability
/// and bounds. A response that fails here is one the Settings page or conversation panel rejects.
/// </summary>
internal static partial class McpWireContract
{
    private static readonly string[] Transports = ["auto", "streamable_http", "sse"];
    private static readonly string[] AuthKinds = ["none", "headers", "bearer", "oauth"];
    private static readonly string[] Statuses = ["connected", "connecting", "failed", "sign_in_required", "disabled"];

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")] private static partial Regex ServerName();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,50}$")] private static partial Regex HarnessName();
    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)] private static partial Regex Uuid();
    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.IgnoreCase)] private static partial Regex Sha256();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,32}$")] private static partial Regex Era();
    [GeneratedRegex("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")] private static partial Regex HeaderName();

    private static JsonElement Field(JsonElement value, string name, string path)
    {
        Assert.True(value.ValueKind == JsonValueKind.Object, $"{path} must be an object");
        Assert.True(value.TryGetProperty(name, out var field), $"{path}.{name} is missing");
        return field;
    }

    private static bool Flag(JsonElement value, string name, string path)
    {
        var field = Field(value, name, path);
        Assert.True(field.ValueKind is JsonValueKind.True or JsonValueKind.False, $"{path}.{name} must be boolean");
        return field.GetBoolean();
    }

    private static long Count(JsonElement value, string name, string path, bool positive = false)
    {
        var field = Field(value, name, path);
        Assert.True(field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) && number >= (positive ? 1 : 0),
            $"{path}.{name} must be a {(positive ? "positive" : "non-negative")} integer");
        return field.GetInt64();
    }

    private static void Timestamp(JsonElement value, string name, string path, bool nullable = false)
    {
        var field = Field(value, name, path);
        if (nullable && field.ValueKind == JsonValueKind.Null) return;
        Assert.True(field.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(field.GetString(), out _), $"{path}.{name} must be a timestamp");
    }

    private static string? Text(JsonElement value, string name, string path, int maximum, bool nullable, bool nonEmpty = true)
    {
        var field = Field(value, name, path);
        if (nullable && field.ValueKind == JsonValueKind.Null) return null;
        Assert.True(field.ValueKind == JsonValueKind.String, $"{path}.{name} must be a string");
        var text = field.GetString()!;
        Assert.True(text.Length <= maximum && (!nonEmpty || nullable || text.Length > 0), $"{path}.{name} is out of bounds");
        return text;
    }

    private static string Match(JsonElement value, string name, string path, Regex pattern)
    {
        var field = Field(value, name, path);
        Assert.True(field.ValueKind == JsonValueKind.String && pattern.IsMatch(field.GetString()!), $"{path}.{name} does not match {pattern}");
        return field.GetString()!;
    }

    private static void Record(JsonElement value, string name, string path, bool nullable)
    {
        var field = Field(value, name, path);
        Assert.True(field.ValueKind == JsonValueKind.Object || nullable && field.ValueKind == JsonValueKind.Null, $"{path}.{name} must be an object");
    }

    private static void Status(JsonElement value, string path)
    {
        var field = Field(value, "status", path);
        Assert.True(field.ValueKind == JsonValueKind.Null || field.ValueKind == JsonValueKind.String && Statuses.Contains(field.GetString()),
            $"{path}.status is not a contract status");
    }

    internal static void Server(JsonElement server, string path = "server")
    {
        var authKind = Field(server, "authKind", path).GetString();
        Assert.Contains(authKind, AuthKinds);
        var credential = Field(server, "credential", path);
        var configured = Flag(credential, "configured", path + ".credential");
        var names = Field(credential, "headerNames", path + ".credential");
        Assert.Equal(JsonValueKind.Array, names.ValueKind);
        Assert.All(names.EnumerateArray(), name => Assert.True(name.ValueKind == JsonValueKind.String
            && name.GetString()!.Length <= 256 && HeaderName().IsMatch(name.GetString()!)));
        if (names.GetArrayLength() > 0) Assert.True(configured && authKind == "headers", $"{path}.credential.headerNames");
        Assert.Equal(2, credential.EnumerateObject().Count());
        var instructions = Text(server, "instructions", path, 2048, nullable: true);
        if (instructions is not null) Assert.True(Encoding.UTF8.GetByteCount(instructions) <= 2048);
        Assert.InRange(Count(server, "callTimeoutSeconds", path, positive: true), 1, 900);
        Match(server, "id", path, Uuid());
        Match(server, "name", path, ServerName());
        var url = Text(server, "url", path, 2048, nullable: false)!;
        Assert.True(Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https", $"{path}.url");
        Assert.Contains(Field(server, "transport", path).GetString(), Transports);
        Flag(server, "allowPrivateNetwork", path);
        Flag(server, "trustAnnotations", path);
        Flag(server, "defaultEnabled", path);
        Count(server, "connectTimeoutSeconds", path, positive: true);
        Count(server, "resultModelBytes", path, positive: true);
        Status(server, path);
        Text(server, "lastError", path, 4000, nullable: true);
        Timestamp(server, "lastCheckedAt", path, nullable: true);
        if (Field(server, "protocolEra", path).ValueKind != JsonValueKind.Null) Match(server, "protocolEra", path, Era());
        var info = Field(server, "serverInfo", path);
        if (info.ValueKind != JsonValueKind.Null)
        {
            Text(info, "name", path + ".serverInfo", 256, nullable: false);
            Text(info, "version", path + ".serverInfo", 256, nullable: false);
            if (info.TryGetProperty("title", out _)) Text(info, "title", path + ".serverInfo", 256, nullable: true);
        }
        Count(server, "revision", path);
        Timestamp(server, "createdAt", path);
        Timestamp(server, "updatedAt", path);
        var oauth = Field(server, "oauth", path);
        if (authKind != "oauth") Assert.True(oauth.ValueKind == JsonValueKind.Null, $"{path}.oauth must be null unless authKind is oauth");
        else OAuth(oauth, path + ".oauth");
    }

    // McpServer.oauth (docs/api.md#mcp-servers): sign-in state; no secret is ever returned.
    private static void OAuth(JsonElement oauth, string path)
    {
        Assert.Equal(new[] { "signedIn", "issuer", "scope", "expiresAt", "redirectUri", "unavailableReason", "pendingFlow", "stepUpScope" }.Order(),
            oauth.EnumerateObject().Select(property => property.Name).Order());
        var signedIn = Flag(oauth, "signedIn", path);
        var issuer = Text(oauth, "issuer", path, 2048, nullable: true);
        Text(oauth, "scope", path, 4096, nullable: true);
        Timestamp(oauth, "expiresAt", path, nullable: true);
        if (!signedIn) Assert.Null(issuer);
        var redirect = Text(oauth, "redirectUri", path, 2048, nullable: true);
        var unavailable = Text(oauth, "unavailableReason", path, 500, nullable: true);
        Assert.True(redirect is null != (unavailable is null), $"{path}: exactly one of redirectUri and unavailableReason");
        if (redirect is not null) Assert.True(Uri.TryCreate(redirect, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https");
        var pending = Field(oauth, "pendingFlow", path);
        if (pending.ValueKind != JsonValueKind.Null)
        {
            Match(pending, "flowId", path + ".pendingFlow", Uuid());
            Timestamp(pending, "expiresAt", path + ".pendingFlow");
        }
        Text(oauth, "stepUpScope", path, 4096, nullable: true);
    }

    /// <summary>The result of <c>POST /api/mcp/servers/{id}/oauth/start</c>.</summary>
    internal static void SignInStart(JsonElement body, Guid serverId)
    {
        var url = Text(body, "authorizationUrl", "body", 8192, nullable: true);
        if (url is not null)
        {
            Assert.True(Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                && (parsed.Scheme == "https" || parsed.Scheme == "http" && parsed.IsLoopback), "authorizationUrl must be https or loopback http");
            Match(body, "flowId", "body", Uuid());
            Timestamp(body, "expiresAt", "body");
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, Field(body, "flowId", "body").ValueKind);
            Assert.Equal(JsonValueKind.Null, Field(body, "expiresAt", "body").ValueKind);
        }
        Server(Field(body, "server", "body"));
        Assert.Equal(serverId, body.GetProperty("server").GetProperty("id").GetGuid());
    }

    private static readonly string[] FieldTypes = ["string", "number", "integer", "boolean", "enum", "multi_enum"];
    private static readonly string[] Formats = ["email", "uri", "date", "date-time"];

    /// <summary>One entry of the conversation snapshot's <c>mcpElicitations</c>.</summary>
    internal static void Elicitation(JsonElement value, string path = "elicitation")
    {
        foreach (var name in new[] { "id", "serverId", "runId", "toolExecutionId" }) Match(value, name, path, Uuid());
        Match(value, "serverName", path, ServerName());
        Text(value, "toolName", path, 128, nullable: false);
        var mode = Field(value, "mode", path).GetString();
        Assert.Contains(mode, new[] { "form", "url" });
        Text(value, "message", path, 4000, nullable: false);
        Timestamp(value, "createdAt", path);
        Timestamp(value, "expiresAt", path);
        var url = Text(value, "url", path, 2048, nullable: true);
        var fields = Field(value, "fields", path);
        if (mode == "url")
        {
            Assert.True(url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                && (parsed.Scheme == "https" || parsed.Scheme == "http" && parsed.IsLoopback), $"{path}.url");
            Assert.Equal(JsonValueKind.Null, fields.ValueKind);
            return;
        }
        Assert.Null(url);
        var entries = fields.EnumerateArray().ToArray();
        Assert.InRange(entries.Length, 1, 32);
        for (var index = 0; index < entries.Length; index++)
        {
            var field = entries[index];
            var fieldPath = $"{path}.fields[{index}]";
            Text(field, "name", fieldPath, 64, nullable: false);
            var type = Field(field, "type", fieldPath).GetString();
            Assert.Contains(type, FieldTypes);
            Text(field, "title", fieldPath, 200, nullable: true);
            Text(field, "description", fieldPath, 1000, nullable: true);
            Flag(field, "required", fieldPath);
            var format = Field(field, "format", fieldPath);
            Assert.True(format.ValueKind == JsonValueKind.Null || type == "string" && Formats.Contains(format.GetString()), $"{fieldPath}.format");
            var options = Field(field, "options", fieldPath);
            Assert.Equal(type is "enum" or "multi_enum", options.ValueKind == JsonValueKind.Array);
            if (options.ValueKind == JsonValueKind.Array)
            {
                Assert.InRange(options.GetArrayLength(), 1, 100);
                foreach (var option in options.EnumerateArray())
                {
                    Text(option, "value", fieldPath + ".options", 200, nullable: false);
                    Text(option, "title", fieldPath + ".options", 200, nullable: false);
                }
            }
            foreach (var bound in new[] { "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems" })
                Assert.True(Field(field, bound, fieldPath).ValueKind is JsonValueKind.Null or JsonValueKind.Number, $"{fieldPath}.{bound}");
            Field(field, "default", fieldPath);
            Assert.Equal(15, field.EnumerateObject().Count());
        }
    }

    internal static void ServerList(JsonElement body)
    {
        var servers = Field(body, "servers", "body").EnumerateArray().ToArray();
        for (var index = 0; index < servers.Length; index++) Server(servers[index], $"servers[{index}]");
        Assert.Equal(servers.Length, servers.Select(server => server.GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(servers.Length, servers.Select(server => server.GetProperty("name").GetString()).Distinct().Count());
    }

    private static void Definition(JsonElement definition, string path)
    {
        Text(definition, "title", path, 1000, nullable: true);
        Text(definition, "description", path, 10_000, nullable: true);
        Record(definition, "inputSchema", path, nullable: false);
        Record(definition, "outputSchema", path, nullable: true);
        Record(definition, "annotations", path, nullable: true);
    }

    internal static void Tool(JsonElement tool, string path = "tool")
    {
        var pending = Field(tool, "pendingDefinition", path);
        if (pending.ValueKind != JsonValueKind.Null) Definition(pending, path + ".pendingDefinition");
        var pendingSha = Field(tool, "pendingSha256", path);
        Assert.Equal(pending.ValueKind == JsonValueKind.Null, pendingSha.ValueKind == JsonValueKind.Null);
        var sha = Match(tool, "definitionSha256", path, Sha256());
        if (pendingSha.ValueKind != JsonValueKind.Null)
            Assert.NotEqual(sha, Match(tool, "pendingSha256", path, Sha256()), StringComparer.OrdinalIgnoreCase);
        Text(tool, "name", path, 256, nullable: false);
        if (Field(tool, "harnessName", path).ValueKind != JsonValueKind.Null) Match(tool, "harnessName", path, HarnessName());
        Definition(tool, path);
        Flag(tool, "defaultEnabled", path);
        Flag(tool, "readOnly", path);
        Text(tool, "schemaError", path, 4000, nullable: true);
        Count(tool, "tokenEstimate", path);
        Timestamp(tool, "firstSeenAt", path);
        Timestamp(tool, "lastSeenAt", path);
        Timestamp(tool, "removedAt", path, nullable: true);
    }

    internal static JsonElement[] ToolList(JsonElement body, string path = "tools")
    {
        var tools = Field(body, path, "body").EnumerateArray().ToArray();
        for (var index = 0; index < tools.Length; index++) Tool(tools[index], $"{path}[{index}]");
        Assert.Equal(tools.Length, tools.Select(tool => tool.GetProperty("name").GetString()).Distinct().Count());
        return tools;
    }

    internal static void ConnectionResult(JsonElement body, Guid serverId)
    {
        Server(Field(body, "server", "body"));
        Assert.Equal(serverId, body.GetProperty("server").GetProperty("id").GetGuid());
        ToolList(body);
    }

    internal static void Selection(JsonElement body)
    {
        Flag(body, "readOnly", "body");
        var servers = Field(body, "servers", "body").EnumerateArray().ToArray();
        long enabledTools = 0, tokens = 0;
        for (var index = 0; index < servers.Length; index++)
        {
            var path = $"servers[{index}]";
            var server = servers[index];
            Match(server, "serverId", path, Uuid());
            Match(server, "name", path, ServerName());
            Status(server, path);
            Text(server, "lastError", path, 4000, nullable: true);
            var serverEnabled = Flag(server, "enabled", path);
            var tools = Field(server, "tools", path).EnumerateArray().ToArray();
            for (var position = 0; position < tools.Length; position++)
            {
                var toolPath = $"{path}.tools[{position}]";
                var tool = tools[position];
                Text(tool, "name", toolPath, 256, nullable: false);
                if (Field(tool, "harnessName", toolPath).ValueKind != JsonValueKind.Null) Match(tool, "harnessName", toolPath, HarnessName());
                Text(tool, "title", toolPath, 1000, nullable: true);
                Text(tool, "description", toolPath, 10_000, nullable: true);
                var enabled = Flag(tool, "enabled", toolPath);
                Flag(tool, "readOnly", toolPath);
                var estimate = Count(tool, "tokenEstimate", toolPath);
                Flag(tool, "pending", toolPath);
                var unavailable = Text(tool, "unavailableReason", toolPath, 4000, nullable: true);
                if (serverEnabled && enabled && unavailable is null) { enabledTools++; tokens += estimate; }
            }
            Assert.Equal(tools.Length, tools.Select(tool => tool.GetProperty("name").GetString()).Distinct().Count());
        }
        Assert.Equal(servers.Length, servers.Select(server => server.GetProperty("serverId").GetString()).Distinct().Count());
        var totals = Field(body, "totals", "body");
        Assert.Equal((enabledTools, tokens), (Count(totals, "enabledTools", "totals"), Count(totals, "tokenEstimate", "totals")));
    }

    internal static void BadRequest(JsonElement body, string? field)
    {
        Text(body, "error", "body", 4000, nullable: false);
        var named = Field(body, "field", "body");
        Assert.Equal(field, named.ValueKind == JsonValueKind.Null ? null : named.GetString());
    }

    internal static void Conflict(JsonElement body)
    {
        Text(body, "error", "body", 4000, nullable: false);
        Assert.Single(body.EnumerateObject());
    }
}
