using System.Text;
using System.Text.Json;

/// <summary>
/// MCP resources for the user (docs/mcp.md#resources): one page of a server's resources and resource
/// templates for the composer's picker, reading a resource (or a filled-in template) into staged
/// attachments of the next turn, and argument completion for prompts and templates. Each needs the server
/// to be on in the conversation's MCP selection; the model reaches resources through the resource tools
/// instead (<see cref="McpResourceTools"/>).
/// </summary>
internal sealed class McpResourceService(McpStore store, McpConnectionManager connections, AttachmentStaging staging)
{
    internal static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan CompleteTimeout = TimeSpan.FromSeconds(10);
    internal const int MaxPageItems = 500;
    internal const int MaxCursorLength = 8_192;
    internal const int MaxCompletionValues = 100;
    internal const int MaxCompletionValueLength = 1_000;
    internal const int MaxUriLength = 2_048;
    // A size beyond 2^53 - 1 has no exact JSON number in the browser; it is reported as unknown.
    internal const long MaxExactSize = (1L << 53) - 1;

    internal sealed record ResourceItem(string Uri, string Name, string? Title, string? Description, string? MimeType, long? Size);

    internal sealed record TemplateItem(string UriTemplate, string Name, string? Title, string? Description, string? MimeType,
        IReadOnlyList<string> Variables);

    internal sealed record Page(Guid ServerId, IReadOnlyList<ResourceItem> Resources, IReadOnlyList<TemplateItem> Templates,
        string? NextCursor);

    // The picker's cursor carries both listings' server cursors; a missing one is a finished listing.
    private sealed record Cursor(string? Resources, string? Templates, bool ResourcesDone, bool TemplatesDone);

    internal async Task<Page> ListAsync(Guid owner, Guid conversationId, Guid serverId, string? cursor, CancellationToken token)
    {
        var server = await ResourceServerAsync(owner, conversationId, serverId, token);
        var state = cursor is null ? new Cursor(null, null, false, false) : DecodeCursor(cursor);
        var resources = new List<ResourceItem>();
        var templates = new List<TemplateItem>();
        string? nextResources = null, nextTemplates = null;
        await RequestAsync(server, owner, async (session, linked) =>
        {
            if (!state.ResourcesDone)
            {
                var page = await session.ListResourcesAsync(state.Resources, linked);
                resources.AddRange(page.Items.Take(MaxPageItems).Select(Resource).OfType<ResourceItem>());
                nextResources = page.NextCursor;
            }
            if (!state.TemplatesDone)
            {
                var page = await session.ListResourceTemplatesAsync(state.Templates, linked);
                templates.AddRange(page.Items.Take(MaxPageItems).Select(Template).OfType<TemplateItem>());
                nextTemplates = page.NextCursor;
            }
            return true;
        }, ListTimeout, token);
        var resourcesDone = state.ResourcesDone || nextResources is null || nextResources == state.Resources;
        var templatesDone = state.TemplatesDone || nextTemplates is null || nextTemplates == state.Templates;
        var next = resourcesDone && templatesDone ? null
            : EncodeCursor(new(resourcesDone ? null : nextResources, templatesDone ? null : nextTemplates, resourcesDone, templatesDone));
        if (next is { Length: > MaxCursorLength })
            throw new McpException("list_failed",
                $"MCP server '{server.Config.Name}' returned a listing cursor too long to continue (over {MaxCursorLength} characters).");
        return new(serverId, resources, templates, next);
    }

    internal sealed record Attached(IReadOnlyList<AttachmentMetadata> Attachments);

    /// <summary>
    /// Reads <paramref name="uri"/> (or <paramref name="template"/> expanded with <paramref name="arguments"/>)
    /// and stages each of its contents as an attachment of the next turn: text as a UTF-8 file, binary as
    /// is, with the upload path's limits and MIME classification. All or nothing: when one cannot be
    /// staged, those already staged are retired.
    /// </summary>
    internal async Task<Attached> AttachAsync(Guid owner, Guid conversationId, Guid serverId, string? uri, string? template,
        IReadOnlyDictionary<string, string>? arguments, CancellationToken token)
    {
        if ((uri is null) == (template is null))
            throw McpException.InvalidField("uri", "Send exactly one of uri or template (with arguments).");
        if (uri is not null && arguments is not null)
            throw McpException.InvalidField("arguments", "arguments apply only to a template.");
        var resolved = uri ?? ExpandTemplate(template!, arguments ?? new Dictionary<string, string>());
        ValidateUri(resolved, uri is null ? "template" : "uri");
        var server = await ResourceServerAsync(owner, conversationId, serverId, token);
        var contents = await RequestAsync(server, owner, (session, linked) => session.ReadResourceAsync(resolved, linked), ReadTimeout, token);
        if (contents.Count == 0)
            throw new McpException("resource_unusable", $"MCP server '{server.Config.Name}' returned no contents for {Bound(resolved)}.");
        if (contents.Count > AttachmentLimits.MaxFilesPerTurn)
            throw new McpException("attachment_limit",
                $"{Bound(resolved)} has {contents.Count} parts; a turn may stage at most {AttachmentLimits.TurnLimitDescription}.");
        var files = new List<(string Name, string? MediaType, byte[] Data)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in contents)
        {
            var data = item.Data ?? Encoding.UTF8.GetBytes(item.Text ?? string.Empty);
            if (!AttachmentLimits.FitsFileLimit(data))
                throw new McpException("resource_unusable",
                    string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{Bound(item.Uri ?? resolved)} is {data.LongLength:N0} bytes. {AttachmentLimits.FileLimitMessage}"));
            var mediaType = item.MimeType ?? (item.Data is null ? "text/plain" : null);
            files.Add((FileName(item.Uri ?? resolved, mediaType, item.Data is null, names), mediaType, data));
        }
        var staged = new List<AttachmentMetadata>();
        try
        {
            foreach (var (name, mediaType, data) in files)
            {
                var result = await staging.StageAsync(owner, conversationId, name, mediaType, data, token);
                switch (result.Status)
                {
                    case AttachmentStaging.StageStatus.Staged:
                        staged.Add(result.Attachment!);
                        break;
                    case AttachmentStaging.StageStatus.TurnLimit:
                        throw new McpException("attachment_limit",
                            $"A turn may stage at most {AttachmentLimits.TurnLimitDescription}; remove staged files before attaching {Bound(resolved)}.");
                    case AttachmentStaging.StageStatus.AgentChanged:
                        throw new McpException("conversation_busy",
                            "The conversation's agent or project changed before the resource was attached. Reload and attach it again.");
                    default:
                        throw new McpException("conversation_not_found", "The conversation was not found.");
                }
            }
        }
        catch (Exception failure) when (staged.Count > 0)
        {
            await staging.RetireAfterFailureAsync(owner, conversationId, staged.Select(item => item.Id), failure);
            throw;
        }
        return new(staged);
    }

    internal async Task<McpCompletion> CompleteAsync(Guid owner, Guid conversationId, Guid serverId, McpCompletionReference reference,
        string argument, string value, IReadOnlyDictionary<string, string>? context, CancellationToken token)
    {
        var server = await EnabledServerAsync(owner, conversationId, serverId, token);
        if (server.Capabilities?.Completions != true)
            throw new McpException("completions_unsupported", $"MCP server '{server.Config.Name}' does not offer argument completion.");
        var completion = await RequestAsync(server, owner, (session, linked) => session.CompleteAsync(reference, argument, value, context, linked),
            CompleteTimeout, token);
        var values = completion.Values.Where(item => TextBounds.IsPersistable(item) && item.Length <= MaxCompletionValueLength)
            .Distinct(StringComparer.Ordinal).Take(MaxCompletionValues).ToArray();
        return new(values, completion.Total is >= 0 ? completion.Total : null,
            completion.HasMore || values.Length < completion.Values.Count);
    }

    private async Task<McpServerRow> ResourceServerAsync(Guid owner, Guid conversationId, Guid serverId, CancellationToken token)
    {
        var server = await EnabledServerAsync(owner, conversationId, serverId, token);
        return server.Capabilities?.Resources == true ? server
            : throw new McpException("resources_unsupported", $"MCP server '{server.Config.Name}' does not offer resources.");
    }

    private async Task<McpServerRow> EnabledServerAsync(Guid owner, Guid conversationId, Guid serverId, CancellationToken token)
    {
        var (found, server) = await store.GetEnabledServerAsync(owner, conversationId, serverId, token);
        if (!found) throw new McpException("conversation_not_found", "The conversation was not found.");
        return server ?? throw new McpException("server_off", "The MCP server is off in this conversation or was removed.");
    }

    // Reads have no effects, so a timeout or broken connection is a plain failure.
    private async Task<T> RequestAsync<T>(McpServerRow server, Guid owner, Func<IMcpSession, CancellationToken, Task<T>> operation, TimeSpan timeout,
        CancellationToken token)
    {
        try { return await connections.RequestAsync(server.Config, owner, operation, timeout, token); }
        catch (McpCallRefusedException refused)
        {
            throw new McpException(refused.Code, refused.Message);
        }
        catch (McpCallTimeoutException failure)
        {
            throw new McpException("request_failed", $"MCP server '{server.Config.Name}' did not answer ({failure.Message}).");
        }
        catch (McpCallInterruptedException failure)
        {
            throw new McpException(failure.ProtocolError ? "server_error" : "request_failed", failure.ProtocolError
                ? $"MCP server '{server.Config.Name}' answered with an error: {failure.Message}"
                : $"The connection to MCP server '{server.Config.Name}' failed ({failure.Message}).");
        }
    }

    internal static string ExpandTemplate(string template, IReadOnlyDictionary<string, string> arguments)
    {
        IReadOnlyList<string> variables;
        try { variables = McpUriTemplate.Variables(template); }
        catch (McpUriTemplate.InvalidTemplateException failure) { throw McpException.InvalidField("template", failure.Message); }
        if (arguments.Keys.FirstOrDefault(name => !variables.Contains(name, StringComparer.Ordinal)) is { } unknown)
            throw McpException.InvalidField("arguments",
                $"'{TextBounds.BoundDiagnostic(unknown, 64)}' is not a variable of the template. Variables: {string.Join(", ", variables)}.");
        if (arguments.Values.Any(value => !TextBounds.IsPersistable(value) || value.Length > MaxUriLength))
            throw McpException.InvalidField("arguments", $"Template values must be text of at most {MaxUriLength} characters.");
        return McpUriTemplate.Expand(template, arguments);
    }

    private static void ValidateUri(string uri, string field)
    {
        if (uri.Length is 0 or > MaxUriLength || !TextBounds.IsPersistable(uri) || uri.Any(char.IsControl)
            || !Uri.TryCreate(uri, UriKind.Absolute, out _))
            throw McpException.InvalidField(field, $"The resource URI must be an absolute URI of at most {MaxUriLength} characters.");
    }

    internal static ResourceItem? Resource(McpResource resource) =>
        McpText.IsName(resource.Uri, MaxUriLength) && McpText.IsName(resource.Name, 256)
            ? new(resource.Uri, resource.Name, Optional(resource.Title, 200), Optional(resource.Description, 2_000),
                Optional(resource.MimeType, 200), resource.Size is >= 0 and <= MaxExactSize ? resource.Size : null)
            : null;

    internal static TemplateItem? Template(McpResourceTemplate template)
    {
        if (!McpText.IsName(template.UriTemplate, MaxUriLength) || !McpText.IsName(template.Name, 256)) return null;
        try
        {
            return new(template.UriTemplate, template.Name, Optional(template.Title, 200), Optional(template.Description, 2_000),
                Optional(template.MimeType, 200), McpUriTemplate.Variables(template.UriTemplate));
        }
        catch (McpUriTemplate.InvalidTemplateException) { return null; }
    }

    private static string? Optional(string? value, int maximum) =>
        string.IsNullOrWhiteSpace(value) ? null : TextBounds.Ellipsize(TextBounds.Repair(value.Trim()), maximum);

    private static string Bound(string uri) => TextBounds.BoundDiagnostic(uri, 300);

    // The URI's last path segment (or host) as a file name, with an extension from its MIME type when it has none.
    internal static string FileName(string uri, string? mediaType, bool text, HashSet<string> taken)
    {
        string? candidate = null;
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
        {
            var segment = Uri.UnescapeDataString(parsed.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
            candidate = segment.Length > 0 ? segment : parsed.Host;
        }
        if (string.IsNullOrWhiteSpace(candidate) || !AttachmentEndpoints.TryFileName(candidate, out var name)) name = "resource";
        name = TextBounds.Truncate(name, 120);
        if (Path.GetExtension(name).Length == 0)
        {
            var extension = McpToolExecutor.Extension(mediaType, "resource");
            name += text && extension == ".bin" ? ".txt" : extension;
        }
        var unique = name;
        for (var index = 2; !taken.Add(unique); index++)
            unique = Path.GetFileNameWithoutExtension(name) + "-" + index + Path.GetExtension(name);
        return unique;
    }

    private static string EncodeCursor(Cursor cursor) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Cursor DecodeCursor(string text)
    {
        try
        {
            if (text.Length > MaxCursorLength) throw new FormatException();
            var base64 = text.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            return JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(base64)) ?? throw new FormatException();
        }
        catch (Exception failure) when (failure is FormatException or JsonException)
        {
            throw McpException.InvalidField("cursor", "cursor must be a nextCursor value from a previous page.");
        }
    }
}
