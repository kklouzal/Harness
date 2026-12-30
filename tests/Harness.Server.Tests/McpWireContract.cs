using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The MCP wire contract, checked
/// the way the web's strict decoders in web/src/mcp.ts and web/src/mcpRegistry.ts read it: enums, required fields, nullability
/// and bounds. A response that fails here is one the Settings page or conversation panel rejects.
/// </summary>
internal static partial class McpWireContract
{
    private static readonly string[] Transports = ["auto", "streamable_http", "sse"];
    private static readonly string[] AuthKinds = ["none", "headers", "bearer", "oauth"];
    private static readonly string[] Statuses = ["connected", "connecting", "failed", "sign_in_required", "disabled"];
    private static readonly string[] ToolKinds = ["tool", "resource_read", "resource_list"];

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")] private static partial Regex ServerName();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,50}$")] private static partial Regex HarnessName();
    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)] private static partial Regex Uuid();
    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.IgnoreCase)] private static partial Regex Sha256();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,32}$")] private static partial Regex Era();
    [GeneratedRegex("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")] private static partial Regex HeaderName();
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")] private static partial Regex CommandName();
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")] private static partial Regex ArgumentName();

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
        Flag(server, "enabled", path);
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
        Flag(server, "offerPrompts", path);
        Capabilities(server, path);
        Count(server, "promptCount", path);
        var resources = Field(server, "resources", path);
        if (resources.ValueKind != JsonValueKind.Null)
        {
            Count(resources, "count", path + ".resources");
            Count(resources, "templateCount", path + ".resources");
            Flag(resources, "complete", path + ".resources");
        }
        var oauth = Field(server, "oauth", path);
        if (authKind != "oauth") Assert.True(oauth.ValueKind == JsonValueKind.Null, $"{path}.oauth must be null unless authKind is oauth");
        else OAuth(oauth, path + ".oauth");
        // The count exists exactly for a per-account server (mcpRegistry.ts readMcpServer).
        var mode = Field(server, "credentialMode", path).GetString();
        Assert.Contains(mode, CredentialModes);
        var accounts = Field(server, "accountCredentials", path);
        Assert.True(mode == "per_account" == (accounts.ValueKind != JsonValueKind.Null), $"{path}.accountCredentials");
        if (accounts.ValueKind != JsonValueKind.Null)
        {
            Count(accounts, "count", path + ".accountCredentials");
            Flag(accounts, "own", path + ".accountCredentials");
            Assert.Equal(2, accounts.EnumerateObject().Count());
        }
    }

    private static readonly string[] CredentialModes = ["shared", "per_account"];

    /// <summary>`GET /api/account/mcp-credentials` (mcpRegistry.ts readMcpAccountServerList).</summary>
    internal static void AccountServers(JsonElement body)
    {
        var servers = Field(body, "servers", "body").EnumerateArray().ToArray();
        for (var index = 0; index < servers.Length; index++) AccountServer(servers[index], $"servers[{index}]");
        Assert.Equal(servers.Length, servers.Select(server => server.GetProperty("serverId").GetString()).Distinct().Count());
    }

    /// <summary>
    /// A per-account server as its account sees it (mcpRegistry.ts readMcpAccountServer): exactly these fields, so
    /// nothing of the configuration (the address above all) can join them unnoticed.
    /// </summary>
    internal static void AccountServer(JsonElement server, string path = "server")
    {
        Assert.Equal(new[] { "serverId", "name", "authKind", "enabled", "revision", "credential", "oauth", "status", "lastError" }.Order(),
            server.EnumerateObject().Select(property => property.Name).Order());
        Assert.True(Field(server, "revision", path).TryGetInt64(out var revision) && revision > 0, $"{path}.revision");
        Match(server, "serverId", path, Uuid());
        Match(server, "name", path, ServerName());
        var authKind = Field(server, "authKind", path).GetString();
        Assert.Contains(authKind, new[] { "headers", "bearer", "oauth" });
        Flag(server, "enabled", path);
        var credential = Field(server, "credential", path);
        Assert.Equal(new[] { "configured", "headerNames", "updatedAt" }.Order(), credential.EnumerateObject().Select(property => property.Name).Order());
        var configured = Flag(credential, "configured", path + ".credential");
        var names = Field(credential, "headerNames", path + ".credential");
        Assert.All(names.EnumerateArray(), name => Assert.True(name.ValueKind == JsonValueKind.String && HeaderName().IsMatch(name.GetString()!)));
        if (names.GetArrayLength() > 0) Assert.True(configured && authKind == "headers", $"{path}.credential.headerNames");
        Timestamp(credential, "updatedAt", path + ".credential", nullable: true);
        var oauth = Field(server, "oauth", path);
        if (authKind != "oauth") Assert.True(oauth.ValueKind == JsonValueKind.Null, $"{path}.oauth");
        else
        {
            Assert.Equal(new[] { "signedIn", "issuer", "scope", "expiresAt", "unavailableReason", "pendingFlow", "stepUpScope" }.Order(),
                oauth.EnumerateObject().Select(property => property.Name).Order());
            Assert.Equal(configured, Flag(oauth, "signedIn", path + ".oauth"));
            Text(oauth, "issuer", path + ".oauth", 2048, nullable: true);
            Text(oauth, "scope", path + ".oauth", 4096, nullable: true);
            Timestamp(oauth, "expiresAt", path + ".oauth", nullable: true);
            Text(oauth, "unavailableReason", path + ".oauth", 500, nullable: true);
            var pending = Field(oauth, "pendingFlow", path + ".oauth");
            if (pending.ValueKind != JsonValueKind.Null)
            {
                Match(pending, "flowId", path + ".oauth.pendingFlow", Uuid());
                Timestamp(pending, "expiresAt", path + ".oauth.pendingFlow");
            }
            Text(oauth, "stepUpScope", path + ".oauth", 4096, nullable: true);
        }
        Status(server, path);
        Text(server, "lastError", path, 4000, nullable: true);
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
            Assert.Equal(14, field.EnumerateObject().Count());
        }
    }

    private static void Capabilities(JsonElement value, string path)
    {
        var capabilities = Field(value, "capabilities", path);
        if (capabilities.ValueKind == JsonValueKind.Null) return;
        foreach (var name in new[] { "prompts", "resources", "completions" }) Flag(capabilities, name, path + ".capabilities");
    }

    private static void Kind(JsonElement tool, string path) =>
        Assert.Contains(Field(tool, "kind", path).GetString(), ToolKinds);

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
        Flag(tool, "awaitingApproval", path);
        Text(tool, "schemaError", path, 4000, nullable: true);
        Count(tool, "tokenEstimate", path);
        Timestamp(tool, "firstSeenAt", path);
        Timestamp(tool, "lastSeenAt", path);
        Timestamp(tool, "removedAt", path, nullable: true);
        Kind(tool, path);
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
        // Why the attempt failed, or null when it listed the server.
        Text(body, "error", "body", 4000, nullable: true);
    }

    internal static void Selection(JsonElement body)
    {
        Flag(body, "readOnly", "body");
        Assert.Contains(Field(body, "newToolsAt", "body").GetString(), new[] { "next_step", "next_turn" });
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
            Flag(server, "removed", path);
            // A boolean exactly for a per-account server; without the account's own credential nothing of it counts.
            var mode = Field(server, "credentialMode", path).GetString();
            Assert.Contains(mode, CredentialModes);
            var own = Field(server, "ownCredential", path);
            Assert.True(mode == "per_account" ? own.ValueKind is JsonValueKind.True or JsonValueKind.False : own.ValueKind == JsonValueKind.Null, $"{path}.ownCredential");
            var kind = Field(server, "ownCredentialKind", path);
            Assert.True(mode == "per_account" ? kind.ValueKind == JsonValueKind.String && kind.GetString() is "sign_in" or "credential"
                : kind.ValueKind == JsonValueKind.Null, $"{path}.ownCredentialKind");
            var offered = serverEnabled && (mode == "shared" || own.GetBoolean());
            Capabilities(server, path);
            Flag(server, "offerPrompts", path);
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
                Kind(tool, toolPath);
                if (offered && enabled && unavailable is null) { enabledTools++; tokens += estimate; }
            }
            Assert.Equal(tools.Length, tools.Select(tool => tool.GetProperty("name").GetString()).Distinct().Count());
        }
        Assert.Equal(servers.Length, servers.Select(server => server.GetProperty("serverId").GetString()).Distinct().Count());
        var totals = Field(body, "totals", "body");
        Assert.Equal((enabledTools, tokens), (Count(totals, "enabledTools", "totals"), Count(totals, "tokenEstimate", "totals")));
    }

    // A prompt that is not offered may declare names that cannot be typed as name=value.
    private static void PromptArguments(JsonElement owner, string path, bool offered)
    {
        var arguments = Field(owner, "arguments", path).EnumerateArray().ToArray();
        Assert.True(arguments.Length <= 32, $"{path}.arguments");
        for (var index = 0; index < arguments.Length; index++)
        {
            var argumentPath = $"{path}.arguments[{index}]";
            if (offered) Match(arguments[index], "name", argumentPath, ArgumentName());
            else Text(arguments[index], "name", argumentPath, 64, nullable: false);
            Text(arguments[index], "title", argumentPath, 200, nullable: true);
            Text(arguments[index], "description", argumentPath, 1000, nullable: true);
            Flag(arguments[index], "required", argumentPath);
        }
        Assert.Equal(arguments.Length, arguments.Select(argument => argument.GetProperty("name").GetString()).Distinct().Count());
    }

    internal static JsonElement[] Prompts(JsonElement body)
    {
        var prompts = Field(body, "prompts", "body").EnumerateArray().ToArray();
        for (var index = 0; index < prompts.Length; index++)
        {
            var path = $"prompts[{index}]";
            var prompt = prompts[index];
            Text(prompt, "name", path, 256, nullable: false);
            Text(prompt, "title", path, 200, nullable: true);
            Text(prompt, "description", path, 2000, nullable: true);
            PromptArguments(prompt, path, offered: false);
            if (Field(prompt, "commandName", path).ValueKind != JsonValueKind.Null) Match(prompt, "commandName", path, CommandName());
            Text(prompt, "commandError", path, 1000, nullable: true);
            Timestamp(prompt, "firstSeenAt", path);
            Timestamp(prompt, "lastSeenAt", path);
            Timestamp(prompt, "removedAt", path, nullable: true);
        }
        return prompts;
    }

    /// <summary>A command of <c>GET /api/commands</c>: <c>mcp</c> is set exactly for MCP prompts.</summary>
    internal static void CommandMcp(JsonElement command, string path = "command")
    {
        var mcp = Field(command, "mcp", path);
        Assert.Equal(Field(command, "source", path).GetString() == "mcp", mcp.ValueKind != JsonValueKind.Null);
        if (mcp.ValueKind == JsonValueKind.Null) return;
        Match(mcp, "serverId", path + ".mcp", Uuid());
        Match(mcp, "serverName", path + ".mcp", ServerName());
        Text(mcp, "prompt", path + ".mcp", 256, nullable: false);
        PromptArguments(mcp, path + ".mcp", offered: true);
        Flag(mcp, "completions", path + ".mcp");
        Assert.Equal("turn", command.GetProperty("kind").GetString());
        Assert.Equal(0, command.GetProperty("aliases").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, command.GetProperty("path").ValueKind);
    }

    internal static void ResourcePage(JsonElement body, Guid serverId)
    {
        Assert.Equal(serverId, Field(body, "serverId", "body").GetGuid());
        var resources = Field(body, "resources", "body").EnumerateArray().ToArray();
        for (var index = 0; index < resources.Length; index++)
        {
            var path = $"resources[{index}]";
            Text(resources[index], "uri", path, 2048, nullable: false);
            Text(resources[index], "name", path, 256, nullable: false);
            Text(resources[index], "title", path, 200, nullable: true);
            Text(resources[index], "description", path, 2000, nullable: true);
            Text(resources[index], "mimeType", path, 200, nullable: true);
            if (Field(resources[index], "size", path).ValueKind != JsonValueKind.Null) Count(resources[index], "size", path);
        }
        var templates = Field(body, "templates", "body").EnumerateArray().ToArray();
        for (var index = 0; index < templates.Length; index++)
        {
            var path = $"templates[{index}]";
            Text(templates[index], "uriTemplate", path, 2048, nullable: false);
            Text(templates[index], "name", path, 256, nullable: false);
            Text(templates[index], "title", path, 200, nullable: true);
            Text(templates[index], "description", path, 2000, nullable: true);
            Text(templates[index], "mimeType", path, 200, nullable: true);
            var variables = Field(templates[index], "variables", path).EnumerateArray().Select(item => item.GetString()!).ToArray();
            Assert.Equal(variables.Length, variables.Distinct().Count());
        }
        Text(body, "nextCursor", "body", 8192, nullable: true);
    }

    /// <summary>The attach answer: each item is the staged-upload attachment shape.</summary>
    internal static JsonElement[] Attached(JsonElement body)
    {
        var attachments = Field(body, "attachments", "body").EnumerateArray().ToArray();
        Assert.NotEmpty(attachments);
        for (var index = 0; index < attachments.Length; index++)
        {
            var path = $"attachments[{index}]";
            var attachment = attachments[index];
            Match(attachment, "id", path, Uuid());
            Text(attachment, "fileName", path, 255, nullable: false);
            Assert.Contains(Field(attachment, "kind", path).GetString(), new[] { "image", "video", "audio", "file" });
            Text(attachment, "mediaType", path, 200, nullable: true);
            Flag(attachment, "previewable", path);
            Count(attachment, "byteLength", path);
            Match(attachment, "sha256", path, Sha256());
            Text(attachment, "workspacePath", path, 4096, nullable: false);
            Timestamp(attachment, "createdAt", path);
        }
        return attachments;
    }

    internal static string[] Completion(JsonElement body)
    {
        var values = Field(body, "values", "body").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.True(values.Length <= 100 && values.All(value => value.Length <= 1000), "values");
        var total = Field(body, "total", "body");
        if (total.ValueKind != JsonValueKind.Null) Count(body, "total", "body");
        Flag(body, "hasMore", "body");
        return values;
    }

    internal static void BadRequest(JsonElement body, string? field)
    {
        Text(body, "error", "body", 4000, nullable: false);
        Code(body, null);
        var named = Field(body, "field", "body");
        Assert.Equal(field, named.ValueKind == JsonValueKind.Null ? null : named.GetString());
    }

    /// <summary>A refusal other than 400: <c>{error, code}</c>, the code being the stable reason the web branches on.</summary>
    internal static void Conflict(JsonElement body, string? code = null)
    {
        Text(body, "error", "body", 4000, nullable: false);
        Code(body, code);
        Assert.Equal(2, body.EnumerateObject().Count());
    }

    private static void Code(JsonElement body, string? expected)
    {
        var code = Text(body, "code", "body", 64, nullable: false)!;
        Assert.Matches("^[a-z][a-z_]*$", code);
        if (expected is not null) Assert.Equal(expected, code);
    }
}
