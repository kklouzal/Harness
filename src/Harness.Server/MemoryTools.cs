using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal static class MemoryTools
{
    internal const string SearchName = "memory_search";
    internal const string GetName = "memory_get";
    internal const string EditName = "memory_edit";
    internal const string ListName = "memory_list";
    internal const int DefaultSearchLimit = 6;
    internal const int DefaultListLimit = 4;
    internal const int MaxLimit = 12;
    internal const int MaxQueryLength = 2_000;
    internal const int MaxContentLength = 32_768;
    internal const int MaxSnippetLength = 500;

    // Curation wakes at once but yields to foreground work on its model server.
    private const string CurationTiming = "Curation runs in the background and may wait until this run ends.";

    /// <summary>
    /// What memory_edit queued. remember is saved and searchable at once; revise and forget change nothing until
    /// curation applies them. The note says what memory_get with the id shows and when. canRead false: the
    /// conversation has no memory_get (a multi-user channel without memory lookups, or a binding that switched it off),
    /// so the receipt names no tool the call would be refused for.
    /// </summary>
    internal static string EditReceipt(MemoryEditAction edit, string curationStatus, Guid id, bool canRead = true)
    {
        var action = edit.ToContractValue();
        var remember = edit == MemoryEditAction.Remember;
        return ModelInputJson.SerializeStored(new
        {
            queued = true,
            action,
            saved = remember ? true : (bool?)null,
            applied = remember ? (bool?)null : false,
            searchable_now = remember,
            curation_status = curationStatus,
            id = StableId(id),
            note = remember
                ? canRead ? $"memory_get with this id shows this text now and, once curated, the page it went into. {CurationTiming}" : null
                : $"Nothing has changed yet: curation applies the {action} request. {CurationTiming} " + (canRead
                    ? "After that, memory_get with this id shows the result."
                    : "This conversation cannot read memory back, so it cannot be checked from here.")
        });
    }

    // A single page up to this size is returned whole with the request that changed it; a larger one is named by its ID.
    private const int MaxReceiptPageLength = 8_000;

    /// <summary>
    /// What became of a memory_edit request: the submitted text while it waits or when it failed, the resulting page (or the
    /// pages by ID, each with the text this request wrote there) once curated, and a note for what the fields leave open,
    /// after <paramref name="inputNote"/>, the call's own.
    /// </summary>
    internal static string RequestResult(MemoryEditQueue.MemoryWriteReceipt receipt, string? inputNote = null)
    {
        var remember = receipt.Action == MemoryEditAction.Remember.ToContractValue();
        var saved = remember && receipt.Content is not null;
        var whole = receipt.Pages is [{ Id: not null, Markdown.Length: <= MaxReceiptPageLength } only] ? only : null;
        var note = receipt.CurationStatus switch
        {
            "curated" when receipt.Outcome == "not_retained" => "Curation did not keep it; no page has it.",
            "curated" when receipt.Pages.Count == 0 => "Curation finished without naming a page; memory_search finds what is stored now.",
            "curated" when receipt.Pages.All(page => page.Id is null) => "The page no longer exists; memory_search finds what is stored now.",
            "curated" when whole is null => "Read a page with memory_get and its id. A snippet is what this request wrote there.",
            "curated" => null,
            "failed" when remember => (saved ? "Saved and searchable, but curation" : "Curation") + " failed, so no page has it.",
            "failed" => "Curation failed and nothing has changed; send the request again if it is still wanted.",
            _ when remember => (saved ? "Saved and searchable; not" : "Not") + $" merged into a page yet. {CurationTiming}",
            _ => $"Nothing has changed yet. {CurationTiming}"
        };
        return ModelInputJson.SerializeStored(new
        {
            found = true,
            memory = whole is not null
                ? new { id = StableId(whole.Id!.Value), title = whole.Title, path = (string?)whole.Path, content = whole.Markdown! }
                : saved
                ? new { id = StableId(receipt.Id), title = (string?)null, path = (string?)null, content = receipt.Content! }
                : null,
            receipt = new
            {
                id = StableId(receipt.Id),
                action = receipt.Action,
                curation_status = receipt.CurationStatus,
                outcome = receipt.Outcome,
                request = !remember && receipt.Content is not null ? Snippet(receipt.Content) : null,
                pages = whole is not null || receipt.Pages.Count == 0 ? null : receipt.Pages.Select(page => new
                {
                    id = page.Id is { } pageId ? StableId(pageId) : null,
                    title = page.Title,
                    path = page.Path,
                    exists = page.Id is null ? false : (bool?)null,
                    snippet = page.Written is null ? null : Snippet(page.Written)
                }),
                error = receipt.ErrorCategory,
                recall_suppressed = receipt.RecallSuppressed
            },
            note = ToolResultNote.Join(inputNote, note)
        });
    }

    /// <summary>memory_edit threw: the write may or may not have happened. The check it names exists in this conversation.</summary>
    internal static string EditFailure(bool canRead) =>
        "Memory operation failed. A failed response does not prove that a write made no changes. " + (canRead
            ? "Check the known memory/receipt with memory_get before retrying an edit; report uncertainty if it cannot be read."
            : "This conversation cannot read memory back to check; do not retry the edit, and report the uncertainty.");
    internal const int MaxProviderResponseBytes = 1_048_576;
    // memory_search waits this long for its query embedding: a hung embedding server then costs the call this much, not the
    // provider timeout, and the Wiki is searched lexically with a coverage note.
    internal static readonly TimeSpan SearchEmbeddingBudget = TimeSpan.FromSeconds(2);

    internal static readonly HarnessToolDefinition SearchToolDefinition = new(
        SearchName,
        "Recall saved facts, preferences, past decisions and earlier conversation about people or things: " +
        "call it whenever someone asks what you remember or know about them or about something said before " +
        "(\"what do you remember about me?\", \"what is Neo's dog called?\"); do not answer from the visible " +
        "conversation alone or guess. Finds this conversation's summarized messages too, not visible ones. " +
        "Procedures use skill_lookup. Ranked subset, not proof of absence. memory_get reads IDs.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxQueryLength,
                    description = "Natural-language memory query."
                },
                limit = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaxLimit,
                    description = "Default 6."
                }
            },
            required = new[] { "query" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition GetToolDefinition = new(
        GetName,
        "Read a memory's full content (a message with those around it), or what became of a memory_edit request: its state and the resulting page, if any.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                id = new
                {
                    type = "string",
                    description = "memory:<uuid> id from memory_search, memory_list or memory_edit."
                }
            },
            required = new[] { "id" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition EditToolDefinition = new(
        EditName,
        "Call this whenever someone says remember, forget or update something: remember saves verified " +
        "facts/preferences for future tasks; revise/forget correct or drop them. A reply like \"noted\" " +
        "saves or removes no memory now; only this call does. Searchable immediately, ranking not " +
        "guaranteed. Revise/forget asynchronously: identify obsolete fact/ID and correction; memory_get with the " +
        "returned id shows the result.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    @enum = new[] { "remember", "revise", "forget" }
                },
                content = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxContentLength,
                    description = "remember: the fact. revise/forget: the obsolete fact or its memory:<uuid>, plus the correction or reason."
                }
            },
            required = new[] { "action", "content" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition ListToolDefinition = new(
        ListName,
        "List the most recently saved memories, newest first, with IDs and curation state; no query needed " +
        "(\"what have you saved lately?\", \"your last 5 memories\"). No model call; memory_get reads full content.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                limit = new { type = "integer", minimum = 1, maximum = MaxLimit, description = "Default 4." }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static bool IsKnown(string name) => name is SearchName or GetName or EditName or ListName;

    internal static bool TryParseListArguments(
        string json, out MemoryListArguments? arguments, out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var limit = DefaultListLimit;
            var seenLimit = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name != "limit" || seenLimit
                    || property.Value.ValueKind != JsonValueKind.Number
                    || !property.Value.TryGetInt32(out limit)
                    || limit is < 1 or > MaxLimit)
                {
                    error = $"memory_list accepts only one optional integer 'limit' from 1 to {MaxLimit}.";
                    return false;
                }
                seenLimit = true;
            }
            arguments = new MemoryListArguments(limit);
            return true;
        }
    }

    internal static bool TryParseSearchArguments(
        string json,
        out MemorySearchArguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var root = document.RootElement;
            var seenQuery = false;
            var seenLimit = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == "query")
                {
                    if (seenQuery)
                    {
                        error = "memory_search arguments contain duplicate property 'query'.";
                        return false;
                    }
                    seenQuery = true;
                }
                else if (property.Name == "limit")
                {
                    if (seenLimit)
                    {
                        error = "memory_search arguments contain duplicate property 'limit'.";
                        return false;
                    }
                    seenLimit = true;
                }
                else
                {
                    error = $"memory_search arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }
            }

            if (!seenQuery
                || !root.TryGetProperty("query", out var queryValue)
                || queryValue.ValueKind != JsonValueKind.String)
            {
                error = "memory_search requires a string 'query'.";
                return false;
            }

            var query = queryValue.GetString()?.Trim();
            if (string.IsNullOrEmpty(query) || query.EnumerateRunes().Count() > MaxQueryLength)
            {
                error = $"memory_search query must contain 1 to {MaxQueryLength} characters after trimming.";
                return false;
            }

            var limit = DefaultSearchLimit;
            if (root.TryGetProperty("limit", out var limitValue)
                && (limitValue.ValueKind != JsonValueKind.Number
                    || !limitValue.TryGetInt32(out limit)
                    || limit is < 1 or > MaxLimit))
            {
                error = $"memory_search limit must be an integer from 1 to {MaxLimit}.";
                return false;
            }

            arguments = new MemorySearchArguments(query, limit);
            return true;
        }
    }

    internal static bool TryParseGetArguments(
        string json,
        out MemoryGetArguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var root = document.RootElement;
            var seenId = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name != "id")
                {
                    error = $"memory_get arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }
                if (seenId)
                {
                    error = "memory_get arguments contain duplicate property 'id'.";
                    return false;
                }
                seenId = true;
            }

            if (!seenId
                || !root.TryGetProperty("id", out var idValue)
                || idValue.ValueKind != JsonValueKind.String
                || !TryParseStableId(idValue.GetString(), out var source, out var id))
            {
                error = "memory_get requires 'id' as the memory:<uuid> value returned by memory_search, " +
                    "memory_list or memory_edit, for example {\"id\":\"memory:123e4567-e89b-42d3-a456-426614174000\"}.";
                return false;
            }

            // A bare UUID or surrounding whitespace names exactly one memory; every
            // namespace resolves through the neutral memory lookup, so this cannot
            // widen scope. Report the canonical form so the model learns it.
            var canonical = $"{source}:{id:D}";
            arguments = new MemoryGetArguments(source!, id,
                idValue.GetString() == canonical ? null : $"Interpreted id as {canonical}; pass ids in that form.");
            return true;
        }
    }

    internal static bool TryParseEditArguments(
        string json,
        out MemoryEditArguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var seenAction = false;
            var seenContent = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name == "action")
                {
                    if (seenAction)
                    {
                        error = "memory_edit arguments contain duplicate property 'action'.";
                        return false;
                    }
                    seenAction = true;
                }
                else if (property.Name == "content")
                {
                    if (seenContent)
                    {
                        error = "memory_edit arguments contain duplicate property 'content'.";
                        return false;
                    }
                    seenContent = true;
                }
                else
                {
                    error = property.Name == "id"
                        ? "memory_edit has no 'id' field. Use action 'revise' or 'forget'; quote the obsolete fact and include its ID inside 'content', with the correction/removal. Curation is asynchronous."
                        : $"memory_edit arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }
            }

            if (!seenAction
                || !document.RootElement.TryGetProperty("action", out var actionValue)
                || actionValue.ValueKind != JsonValueKind.String
                || !MemoryEditActionExtensions.TryParse(actionValue.GetString(), out var action))
            {
                error = "memory_edit requires 'action' to be exactly 'remember', 'revise', or 'forget'.";
                return false;
            }
            if (!seenContent
                || !document.RootElement.TryGetProperty("content", out var contentValue)
                || contentValue.ValueKind != JsonValueKind.String)
            {
                error = "memory_edit requires a string 'content'.";
                return false;
            }
            var content = contentValue.GetString()?.Trim();
            if (string.IsNullOrEmpty(content) || content.EnumerateRunes().Count() > MaxContentLength)
            {
                error = $"memory_edit content must contain 1 to {MaxContentLength} characters after trimming.";
                return false;
            }
            arguments = new MemoryEditArguments(action, content);
            return true;
        }
    }

    private static bool TryParseObject(
        string json,
        out JsonDocument document,
        out string? error)
    {
        error = null;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException)
        {
            document = null!;
            error = "Memory tool arguments must be valid JSON.";
            return false;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null!;
            error = "Memory tool arguments must be a JSON object.";
            return false;
        }

        // JsonDocument admits escaped unpaired surrogates until a name or string is
        // decoded. Validate the flat tool envelope here so malformed provider input
        // becomes a normal argument error, not an exception aborting the run. Decoded
        // NUL is also invalid in the PostgreSQL text fields used by these tools.
        try
        {
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!TextBounds.IsPersistable(property.Name)
                    || (property.Value.ValueKind == JsonValueKind.String
                        && !TextBounds.IsPersistable(property.Value.GetString())))
                {
                    document.Dispose();
                    document = null!;
                    error = "Memory tool arguments must contain valid Unicode without NUL.";
                    return false;
                }
            }
        }
        catch (InvalidOperationException)
        {
            document.Dispose();
            document = null!;
            error = "Memory tool arguments must contain valid Unicode without NUL.";
            return false;
        }

        return true;
    }

    private static string Bound(string value, int length) =>
        TextBounds.BoundDiagnostic(value, length);

    internal static string StableId(Guid id) => $"memory:{id:D}";

    internal static string Snippet(string content)
    {
        var utf16Length = 0;
        var runeCount = 0;
        foreach (var rune in content.EnumerateRunes())
        {
            if (runeCount == MaxSnippetLength) return content[..utf16Length];
            utf16Length += rune.Utf16SequenceLength;
            runeCount++;
        }
        return content;
    }

    private static bool TryParseStableId(string? value, out string? source, out Guid id)
    {
        source = null;
        id = default;
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) return false;
        var separator = value.IndexOf(':');
        // Every memory tool result uses the neutral memory namespace, so a bare UUID
        // has exactly one meaning.
        if (separator < 0)
        {
            if (!Guid.TryParseExact(value, "D", out id)) return false;
            source = "memory";
            return true;
        }
        if (separator == 0 || value.IndexOf(':', separator + 1) >= 0) return false;
        var candidateSource = value[..separator].Trim().ToLowerInvariant();
        var candidateId = value[(separator + 1)..].Trim();
        // Legacy typed identifiers remain readable so durable transcripts created before
        // the unified memory contract do not break. New tool definitions and results expose
        // only the neutral memory namespace.
        if (candidateSource is not ("memory" or "wiki" or "message" or "candidate")
            || !Guid.TryParseExact(candidateId, "D", out id)) return false;
        source = candidateSource;
        return true;
    }

    internal sealed record MemorySearchArguments(string Query, int Limit);
    internal sealed record MemoryListArguments(int Limit);
    internal sealed record MemoryGetArguments(string Source, Guid Id, string? Note = null);
    internal sealed record MemoryEditArguments(MemoryEditAction Action, string Content);
}

internal enum MemoryEditAction
{
    Remember,
    Revise,
    Forget,
    // A Dream stage-1 item: the curator decides whether it is new, a change or a withdrawal. Never parsed from input.
    Nominate
}

internal static class MemoryEditActionExtensions
{
    internal static string ToContractValue(this MemoryEditAction action) => action switch
    {
        MemoryEditAction.Remember => "remember",
        MemoryEditAction.Revise => "revise",
        MemoryEditAction.Forget => "forget",
        MemoryEditAction.Nominate => "nominate",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    internal static bool TryParse(string? value, out MemoryEditAction action)
    {
        action = value switch
        {
            "remember" => MemoryEditAction.Remember,
            "revise" => MemoryEditAction.Revise,
            "forget" => MemoryEditAction.Forget,
            _ => default
        };
        return value is "remember" or "revise" or "forget";
    }
}

/// <summary>
/// memory_search could not embed the query because the owner's embedding provider is
/// missing, unreachable or returned an unusable response, so it goes by words. The
/// message is model-facing: it names what is missing without provider internals.
/// </summary>
internal sealed class ConversationRecallUnavailableException : Exception
{
    private ConversationRecallUnavailableException(string message, Exception inner) : base(message, inner) { }

    internal static ConversationRecallUnavailableException? TryCreate(Exception exception) => exception switch
    {
        EmbeddingConfigurationFailure or UnsupportedProviderCapabilityException => new(
            "Search by meaning is unavailable: no usable embedding provider is configured " +
            "(the owner can set one in Settings).", exception),
        EmbeddingProviderFailure { Transient: false } => new(
            "Search by meaning is unavailable: the embedding service rejected the request " +
            "(the owner may need to check the embedding provider in Settings).", exception),
        EmbeddingDimensionMismatchException => new(
            "Search by meaning is temporarily unavailable: the embedding model changed and " +
            "its index is being verified or rebuilt.", exception),
        ProviderProtocolException => new(
            "Search by meaning is unavailable: the embedding service returned an unusable response.",
            exception),
        ProviderUnavailableException or HttpRequestException or IOException or TimeoutException
            or OperationCanceledException => new(
            "Search by meaning is temporarily unavailable: the embedding service is unreachable or busy.",
            exception),
        _ => null
    };
}

internal sealed partial class MemoryStore
{
    // Rewound (hidden) transcript rows keep their index rows but are never recalled.
    internal static readonly string SearchSql = $"""
        WITH query_terms AS (
            SELECT DISTINCT term
            FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
            WHERE char_length(term) >= 2
            ORDER BY term
            LIMIT 32
        ),
        -- Every current-profile vector of the agent (a long message by its best window), nearest first, from the vectors
        -- alone; the transcript joins then run for the nearest rows only, in this order, until the candidates are found.
        -- Exact: the index writer copies the message's
        -- created_at into agent_memories, so the order equals the joined one.
        nearest AS MATERIALIZED (
            SELECT scored_window.memory_id, scored_window.source_message_id, scored_window.conversation_id,
                   scored_window.created_at, max(scored_window.cosine) AS semantic_score
            FROM (SELECT am.memory_id, am.source_message_id, am.conversation_id, am.created_at,
                         1 - (am.embedding OPERATOR(public.<=>) @embedding::public.vector) AS cosine
                  FROM agent_memories am
                  WHERE am.owner_user_id = @owner_user_id AND am.agent_id = @agent_id
                    AND am.embedding_provider = @embedding_provider AND am.embedding_model = @embedding_model
                    AND am.embedding_dimensions = @embedding_dimensions AND am.index_version = @index_version
                    AND am.embedding_provider_fingerprint = @provider_fingerprint
                  UNION ALL
                  SELECT am.memory_id, am.source_message_id, am.conversation_id, am.created_at,
                         1 - (chunk.embedding OPERATOR(public.<=>) @embedding::public.vector)
                  FROM agent_memory_embedding_chunks chunk
                  JOIN agent_memories am ON am.source_message_id = chunk.source_message_id
                  WHERE am.owner_user_id = @owner_user_id AND am.agent_id = @agent_id
                    AND am.embedding_provider = @embedding_provider AND am.embedding_model = @embedding_model
                    AND am.embedding_dimensions = @embedding_dimensions AND am.index_version = @index_version
                    AND am.embedding_provider_fingerprint = @provider_fingerprint) scored_window
            GROUP BY scored_window.memory_id, scored_window.source_message_id, scored_window.conversation_id, scored_window.created_at
            ORDER BY semantic_score DESC, scored_window.created_at DESC, scored_window.memory_id
        ),
        listed AS (
            SELECT n.memory_id, n.semantic_score FROM nearest n
            WHERE EXISTS (
                SELECT 1
                FROM messages m
                WHERE m.id = n.source_message_id
                  AND m.conversation_id = n.conversation_id
                  AND {RecallableSql("m")}
                  AND {NotInContextSql("m")})
              AND NOT EXISTS (
                  SELECT 1 FROM memory_index_jobs job
                  WHERE job.source_message_id = n.source_message_id)
            ORDER BY n.semantic_score DESC, n.created_at DESC, n.memory_id
            LIMIT @candidate_limit
        ),
        candidates AS (
            SELECT am.memory_id, m.conversation_id, m.role, {VisibleIndexedContentSql} AS content, m.created_at, am.source_message_id, listed.semantic_score
            FROM listed
            JOIN agent_memories am ON am.memory_id = listed.memory_id
            JOIN messages m ON m.id = am.source_message_id
        ),
        scored AS (
            SELECT c.*,
                   COALESCE((
                       SELECT count(*)::double precision
                              / NULLIF((SELECT count(*) FROM query_terms), 0)
                       FROM query_terms qt
                       WHERE lowered.content LIKE ('%' || qt.term || '%')
                   ), 0) AS lexical_score,
                   -- One time for all rows: equal hits stay equal and stand by the order below, whatever the plan (Nearest).
                   exp(-GREATEST(0, EXTRACT(EPOCH FROM (statement_timestamp() - c.created_at)))
                       / (365.0 * 86400.0)) AS recency_score,
                   COALESCE(ARRAY(
                       SELECT qt.term
                       FROM query_terms qt
                       WHERE lowered.content LIKE ('%' || qt.term || '%')
                       ORDER BY qt.term
                       LIMIT 8
                   ), ARRAY[]::text[]) AS matched_terms
            FROM candidates c
            -- Lowercased once per candidate, not twice per query term; OFFSET 0 keeps the planner from folding
            -- lower() back into each per-term comparison.
            CROSS JOIN LATERAL (SELECT lower(c.content) AS content OFFSET 0) lowered
        )
        SELECT memory_id, conversation_id, role, content, created_at,
               semantic_score, lexical_score, recency_score,
               semantic_score + (0.08 * lexical_score) + (0.02 * recency_score) AS score,
               matched_terms, source_message_id
        FROM scored
        ORDER BY score DESC, semantic_score DESC, created_at DESC, memory_id
        LIMIT @candidate_limit;
        """;

    private const int IndexVersion = AttachmentIndexProjection.Version;
    private const int MaxIndexErrorLength = 1_000;
    private readonly string _connectionString;
    private readonly IProviderRegistryReader _providerRegistry;
    private readonly ProviderAdapterCatalog _providerAdapters;

    private readonly MemoryIndexWakeSignal? _indexWake;
    private readonly ProviderOutageTracker? _outages;

    [ActivatorUtilitiesConstructor]
    public MemoryStore(
        IConfiguration configuration,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        MemoryIndexWakeSignal? indexWake = null,
        ProviderOutageTracker? outages = null)
        : this(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty."),
            providerRegistry, providerAdapters, indexWake, outages)
    {
    }

    internal MemoryStore(
        string connectionString,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        MemoryIndexWakeSignal? indexWake = null,
        ProviderOutageTracker? outages = null)
    {
        _connectionString = connectionString;
        _providerRegistry = providerRegistry;
        _providerAdapters = providerAdapters;
        _indexWake = indexWake;
        _outages = outages;
        Reranking = new(providerRegistry, providerAdapters, outages);
    }

    /// <summary>The reranker recall may use beside the embedding provider.</summary>
    internal OptionalReranking Reranking { get; }

    // Set when an index attempt or a query observed a vector width other than the configured one;
    // MemoryIndexWorker consumes it to verify the served embedding space promptly.
    private int _embeddingSpaceVerificationRequested;

    /// <summary>Wakes the index worker after a committed change it should index (Wiki passages are queued by trigger).</summary>
    internal void SignalIndex() => _indexWake?.Signal();

    internal void RequestEmbeddingSpaceVerification()
    {
        Volatile.Write(ref _embeddingSpaceVerificationRequested, 1);
        _indexWake?.Signal();
    }

    internal bool TakeEmbeddingSpaceVerificationRequest() =>
        Interlocked.Exchange(ref _embeddingSpaceVerificationRequested, 0) != 0;

    private sealed record EmbeddingProviderSnapshot(
        ProviderConfig Provider,
        int Dimensions)
    {
        internal Guid ProviderId => Provider.Id;
        internal string Model => Provider.Model;
        internal string Identity => Provider.Id.ToString("D");
        internal byte[] Fingerprint => EmbeddingIndexProfile.Fingerprint(Provider);
    }

    /// <summary>A search's query vector with the profile it belongs to: only vectors of that fingerprint are compared.</summary>
    internal sealed record QueryEmbedding(float[] Vector, byte[] Fingerprint, int Dimensions, ProviderConfig Provider);

    /// <summary>
    /// The query embedded with the default embedding provider's query format. Unavailability is a
    /// <see cref="ConversationRecallUnavailableException"/>; an outage reported on the shared tracker is one without a call.
    /// </summary>
    internal async Task<QueryEmbedding> EmbedQueryAsync(Guid ownerUserId, string query, CancellationToken cancellationToken)
    {
        try
        {
            var provider = await ResolveProviderAsync(ownerUserId, cancellationToken);
            if (_outages?.Get(provider.ProviderId) is not null)
                throw new ProviderUnavailableException("The embedding provider is down.");
            return new(await EmbedAsync(provider, query, cancellationToken), provider.Fingerprint, provider.Dimensions, provider.Provider);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && ConversationRecallUnavailableException.TryCreate(exception) is { } unavailable)
        {
            // A served width other than the stored one is the same direct evidence the index worker uses to verify the
            // embedding space promptly; dimensions that are still unknown are found out the same way.
            if (exception is EmbeddingDimensionMismatchException or EmbeddingConfigurationFailure { Code: UnknownDimensions })
                RequestEmbeddingSpaceVerification();
            throw unavailable;
        }
    }

    /// <summary>
    /// <see cref="EmbedQueryAsync(Guid, string, CancellationToken)"/> waited for at most <paramref name="budget"/>, so a hung
    /// embedding server cannot hold up the lexical results that need no vector. Running out of it is unavailability
    /// ("unreachable or busy"), not cancellation: only <paramref name="cancellationToken"/> cancels.
    /// </summary>
    internal async Task<QueryEmbedding> EmbedQueryAsync(Guid ownerUserId, string query, TimeSpan budget, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget > TimeSpan.Zero ? budget : TimeSpan.Zero);
        try
        {
            return await EmbedQueryAsync(ownerUserId, query, deadline.Token);
        }
        // Whatever the transport made of the cancellation (usually OperationCanceledException).
        catch (Exception exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
            && exception is not ConversationRecallUnavailableException)
        {
            throw ConversationRecallUnavailableException.TryCreate(new TimeoutException(
                $"The query embedding did not finish within {budget.TotalMilliseconds:0} ms.", exception))!;
        }
    }

    /// <summary>The agent's messages nearest to the query, best first, at most <paramref name="limit"/>.</summary>
    internal async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken,
        QueryEmbedding? embedding = null,
        MessagesInContext? inContext = null) =>
        Diverse(await CandidatesAsync(ownerUserId, agentId, query, limit, cancellationToken, embedding, inContext), limit, inContext);

    /// <summary>
    /// What <see cref="SearchAsync"/> chooses from, in the same order: every message it reads for <paramref name="limit"/>
    /// results (<see cref="ReadFor"/>), also repeated texts and more than two of one conversation.
    /// </summary>
    internal async Task<List<MemorySearchResult>> CandidatesAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken,
        QueryEmbedding? embedding = null,
        MessagesInContext? inContext = null)
    {
        embedding ??= await EmbedQueryAsync(ownerUserId, query, cancellationToken);

        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(SearchSql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("embedding_provider", embedding.Provider.Id.ToString("D"));
        command.Parameters.AddWithValue("embedding_model", embedding.Provider.Model);
        command.Parameters.AddWithValue("embedding_dimensions", embedding.Dimensions);
        command.Parameters.AddWithValue("provider_fingerprint", NpgsqlDbType.Bytea, embedding.Fingerprint);
        command.Parameters.AddWithValue("index_version", IndexVersion);
        command.Parameters.AddWithValue("embedding", ToVectorLiteral(embedding.Vector));
        command.Parameters.AddWithValue("candidate_limit", ReadFor(limit));
        AddInContext(command, inContext);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var candidates = new List<MemorySearchResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var semanticScore = reader.GetDouble(5);
            MemorySemanticScore.RequireFinite(semanticScore, reader.GetGuid(10), "message");
            candidates.Add(new MemorySearchResult(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetDateTime(4),
                semanticScore,
                reader.GetDouble(6),
                reader.GetDouble(7),
                reader.GetDouble(8),
                reader.GetFieldValue<string[]>(9),
                reader.GetGuid(10)));
        }
        return candidates;
    }

    private static int ReadFor(int limit) => Math.Max(40, limit * 8);

    /// <summary>
    /// Of <see cref="CandidatesAsync"/> for a greater limit those that it reads for <paramref name="limit"/>: the nearest by
    /// meaning alone, as <see cref="SearchSql"/> lists them. The order is kept.
    /// </summary>
    internal static IEnumerable<MemorySearchResult> Nearest(IReadOnlyList<MemorySearchResult> candidates, int limit)
    {
        var nearest = candidates.OrderByDescending(message => message.SemanticScore).ThenByDescending(message => message.CreatedAt)
            .ThenBy(message => message.Id).Take(ReadFor(limit)).Select(message => message.Id).ToHashSet();
        return candidates.Where(message => nearest.Contains(message.Id));
    }

    internal const int MaxReportedPendingIndexMessages = 1_000;

    /// <summary>
    /// Counts, up to <see cref="MaxReportedPendingIndexMessages"/>, this agent's eligible
    /// messages that semantic recall cannot return yet because indexing is queued or
    /// retrying. Messages of <paramref name="excludeRunId"/> are excluded: they belong to
    /// the requesting run's own context. Quarantined sources are an operator concern.
    /// </summary>
    internal async Task<int> CountPendingIndexMessagesAsync(
        Guid ownerUserId,
        Guid agentId,
        Guid excludeRunId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT count(*)::integer FROM (
                SELECT 1
                FROM memory_index_jobs job
                JOIN messages m ON m.id = job.source_message_id AND m.owner_user_id = @owner_user_id
                JOIN conversations c
                  ON c.id = m.conversation_id AND c.owner_user_id = @owner_user_id AND c.agent_id = @agent_id
                WHERE job.quarantined_at IS NULL
                  AND m.role IN ('user', 'assistant')
                  AND m.run_id IS DISTINCT FROM @exclude_run_id
                  AND {TranscriptVisibility.MessageSql("m")} AND NOT {AgentHeartbeat.ConversationSql("m.conversation_id")}
                LIMIT @cap
            ) pending;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("exclude_run_id", excludeRunId);
        command.Parameters.AddWithValue("cap", MaxReportedPendingIndexMessages);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<MemoryRecord?> GetAsync(
        Guid ownerUserId,
        Guid agentId,
        Guid memoryId,
        CancellationToken cancellationToken)
    {
        // The one message the id names, by the unique indexes: the outer joins alone would visit every message of the agent.
        // A message found by its words is named by its own id: without embeddings it has no index entry. One that waits to be
        // indexed again without an entry keeps the id it had, in its job.
        const string SourceMessageSql = """
            SELECT source_message_id FROM agent_memories WHERE memory_id = @memory_id
            UNION ALL
            SELECT source_message_id FROM memory_index_jobs WHERE memory_id = @memory_id
            UNION ALL
            SELECT @memory_id
            """;
        var sql = $"""
            SELECT COALESCE(am.memory_id, waiting.memory_id, m.id), m.conversation_id,
                   m.id, m.role, CASE WHEN am.memory_id IS NULL THEN {DeliveredInput.VisibleContentSql} ELSE {VisibleIndexedContentSql} END, m.created_at,
                   am.memory_id IS NULL
            FROM messages m
            LEFT JOIN agent_memories am
              ON am.source_message_id = m.id
             AND am.owner_user_id = @owner_user_id
             AND am.agent_id = @agent_id
             AND am.memory_id = @memory_id
            LEFT JOIN memory_index_jobs waiting
              ON waiting.source_message_id = m.id
             AND waiting.memory_id = @memory_id
             AND am.memory_id IS NULL
            WHERE m.id IN ({SourceMessageSql})
              AND {RecallableSql("m")}
              AND (am.memory_id IS NOT NULL OR waiting.memory_id IS NOT NULL OR m.id = @memory_id)
              AND (am.memory_id IS NULL OR NOT EXISTS (
                  SELECT 1 FROM memory_index_jobs job
                  WHERE job.source_message_id = m.id));

            SELECT a.original_file_name, a.kind, a.media_type,
                   a.byte_length, encode(a.sha256, 'hex'),
                   CASE WHEN btrim(lower(split_part(COALESCE(a.media_type, ''), ';', 1))) LIKE 'text/%'
                              OR btrim(lower(split_part(COALESCE(a.media_type, ''), ';', 1))) IN (
                                  'application/json', 'application/ld+json',
                                  'application/xml', 'application/yaml', 'application/x-yaml',
                                  'application/javascript', 'application/x-javascript')
                              OR btrim(lower(split_part(COALESCE(a.media_type, ''), ';', 1))) LIKE 'application/%+json'
                              OR btrim(lower(split_part(COALESCE(a.media_type, ''), ';', 1))) LIKE 'application/%+xml'
                        THEN substring({AttachmentSql.Content} from 1 for @text_prefix_bytes)
                        ELSE NULL END,
                   a.byte_length > @text_prefix_bytes
            FROM message_attachments a
            JOIN messages message ON message.id=a.message_id
            JOIN conversations conversation
              ON conversation.id=message.conversation_id
             AND conversation.owner_user_id=@owner_user_id
             AND conversation.agent_id=@agent_id
            LEFT JOIN agent_memories memory
              ON memory.source_message_id=message.id
             AND memory.owner_user_id=@owner_user_id
             AND memory.agent_id=@agent_id
             AND memory.memory_id=@memory_id
            LEFT JOIN memory_index_jobs waiting
              ON waiting.source_message_id=message.id
             AND waiting.memory_id=@memory_id
            WHERE message.id IN ({SourceMessageSql})
              AND message.owner_user_id=@owner_user_id
              AND {TranscriptVisibility.MessageSql("message")}
              AND (memory.memory_id IS NOT NULL OR waiting.memory_id IS NOT NULL OR message.id=@memory_id)
            ORDER BY a.ordinal, a.id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("memory_id", memoryId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("text_prefix_bytes",
            AttachmentIndexProjection.MaxTextBytesPerAttachment);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var id = reader.GetGuid(0);
        var conversationId = reader.GetGuid(1);
        var sourceMessageId = reader.GetGuid(2);
        var role = reader.GetString(3);
        var content = reader.GetString(4);
        var createdAt = reader.GetDateTime(5);
        var fromMessage = reader.GetBoolean(6);
        if (!fromMessage)
            return new MemoryRecord(id, conversationId, sourceMessageId, role, content, createdAt);

        await reader.NextResultAsync(cancellationToken);
        var attachments = new List<AttachmentIndexSource>();
        while (await reader.ReadAsync(cancellationToken))
        {
            attachments.Add(AttachmentIndexSource.Read(reader, 0));
        }
        return new MemoryRecord(id, conversationId, sourceMessageId, role,
            AttachmentIndexProjection.Build(content, attachments), createdAt);
    }

    internal async Task<IReadOnlyList<MemoryRecallSource>> SearchLexicalAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH query_terms AS (
                SELECT DISTINCT term
                FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
                WHERE char_length(term) >= 2
                ORDER BY term
                LIMIT 32
            ), scored AS (
                SELECT m.id AS suppression_id, m.conversation_id,
                       m.role, m.content, m.created_at,
                       COALESCE((
                           SELECT count(*)::double precision
                                  / NULLIF((SELECT count(*) FROM query_terms), 0)
                           FROM query_terms term
                           WHERE lowered.content LIKE ('%' || term.term || '%')
                       ), 0) AS lexical_score
                FROM messages m
                JOIN conversations c
                  ON c.id = m.conversation_id
                 AND c.owner_user_id = @owner_user_id
                 AND c.agent_id = @agent_id
                -- Lowercased once per message, not once per query term (OFFSET 0: see SearchSql).
                CROSS JOIN LATERAL (SELECT lower(m.content) AS content OFFSET 0) lowered
                LEFT JOIN agent_memories am
                  ON am.source_message_id = m.id
                 AND am.owner_user_id = m.owner_user_id
                 AND am.agent_id = c.agent_id
                 AND am.conversation_id = m.conversation_id
                WHERE m.owner_user_id = @owner_user_id
                  AND m.role IN ('user', 'assistant') AND m.copied_from_id IS NULL
                  AND {TranscriptVisibility.MessageSql("m")}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM agent_memory_recall_suppressions suppression
                      WHERE suppression.owner_user_id = m.owner_user_id
                        AND suppression.agent_id = c.agent_id
                        AND suppression.memory_id IN (m.id, am.memory_id,
                            (SELECT waiting.memory_id FROM memory_index_jobs waiting WHERE waiting.source_message_id = m.id)))
            )
            SELECT suppression_id, conversation_id, role, content, created_at
            FROM scored
            WHERE lexical_score > 0
            ORDER BY lexical_score DESC, created_at DESC, suppression_id
            LIMIT @limit;
            """;
        var results = new List<MemoryRecallSource>();
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new MemoryRecallSource(
                reader.GetGuid(0), reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetDateTime(4)));
        return results;
    }

    internal const int BackfillBatchSize = 1000;
    internal const int MaxBackfillBatchesPerPass = 16;

    // Reconciliation sweep state, owned by the single MemoryIndexWorker loop (tests drive their own
    // instances). New and edited messages are enqueued by the messages trigger; the sweep exists for
    // what the trigger cannot see: a changed default embedding profile (provider, model, width, served
    // space) or index version, and rows indexed before such a change. The embedding default is instance
    // configuration, so each pass reads one generation (the digest of the instance profile and the index
    // version) for every owner. Each active owner has a sweep; a generation it has not yet swept restarts
    // it, and it visits that owner's messages once in id order. A pass runs at most
    // MaxBackfillBatchesPerPass batches shared between owners, starting after the last owner it reached;
    // once every sweep is complete an unchanged generation costs one read of the profile per pass. A
    // restart sweeps once more (deployments may change the index version).
    private sealed class BackfillSweep
    {
        internal byte[]? Generation;
        internal byte[]? Attempts;
        internal Guid? Cursor;
        internal bool Complete;
    }

    private readonly Dictionary<Guid, BackfillSweep> _backfill = [];
    private readonly OwnerRotation _backfillRotation = new();
    private readonly OwnerRotation _indexClaimRotation = new();

    private static readonly string EmbeddingProfilesSql = $$"""
        embedding_profiles AS MATERIALIZED (
            -- Named columns: the row also holds the provider's credential ciphertext, which never belongs here.
            SELECT p.id,{{ProviderUsage.ModelSql("p", ProviderPurpose.Embedding)}} AS model,p.embedding_dimensions,@owner::uuid AS profile_owner,harness_embedding_profile_fingerprint(p) AS profile_fingerprint,
                harness_embedding_attempt_fingerprint(p) AS attempt_fingerprint
            FROM provider_defaults d JOIN providers p ON p.id=d.default_embedding_provider_id
                AND p.owner_user_id IS NULL AND p.enabled AND p.embedding_dimensions IS NOT NULL
            WHERE d.owner_user_id IS NULL
        )
        """;

    // Returns the number of messages the pass visited (0 when every sweep is complete).
    internal async Task<int> EnqueueBackfillAsync(CancellationToken cancellationToken)
    {
        var owners = await AccountDirectory.ActiveOwnersAsync(_connectionString, cancellationToken);
        foreach (var departed in _backfill.Keys.Except(owners).ToArray()) _backfill.Remove(departed);
        if (owners.Count == 0) return 0;
        var (generation, attempts) = await ReadBackfillGenerationAsync(cancellationToken);
        var pending = new Queue<(Guid Owner, BackfillSweep Sweep)>();
        foreach (var owner in _backfillRotation.Order(owners))
        {
            if (!_backfill.TryGetValue(owner, out var sweep)) _backfill.Add(owner, sweep = new());
            await RefreshBackfillAsync(owner, sweep, generation, attempts, cancellationToken);
            if (!sweep.Complete) pending.Enqueue((owner, sweep));
        }
        var visited = 0;
        for (var batches = 0; batches < MaxBackfillBatchesPerPass && pending.TryDequeue(out var next); batches++)
        {
            _backfillRotation.Served(next.Owner);
            visited += await EnqueueBackfillBatchAsync(next.Owner, next.Sweep, cancellationToken);
            if (!next.Sweep.Complete) pending.Enqueue(next);
        }
        return visited;
    }

    // The instance profile's vector and attempt digests. Shared configuration rows are readable without an owner.
    private async Task<(byte[] Generation, byte[] Attempts)> ReadBackfillGenerationAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var generation = new NpgsqlCommand($"""
            WITH {EmbeddingProfilesSql}
            SELECT sha256(convert_to(@index_version::text || COALESCE(string_agg(
                       encode(profile_fingerprint,'hex'), ','), ''), 'UTF8')),
                   sha256(convert_to(COALESCE(string_agg(
                       encode(attempt_fingerprint,'hex'), ','), ''), 'UTF8'))
            FROM embedding_profiles;
            """, connection);
        generation.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, DBNull.Value);
        generation.Parameters.AddWithValue("index_version", IndexVersion);
        await using var reader = await generation.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1));
    }

    private async Task RefreshBackfillAsync(Guid owner, BackfillSweep sweep, byte[] generation, byte[] attempts,
        CancellationToken cancellationToken)
    {
        if (sweep.Generation is null || !generation.AsSpan().SequenceEqual(sweep.Generation))
        {
            (sweep.Generation, sweep.Cursor, sweep.Complete) = (generation, null, false);
            // The Wiki passages follow the same profile: pages without a current vector set are queued again.
            await EnqueueStalePassagesAsync(owner, cancellationToken);
        }
        // A changed attempt identity alone (for example the request timeout, which is not part of
        // the vector identity) rebuilds nothing, so it starts no sweep; it only re-arms the jobs that
        // exist (queued or quarantined) under the new identity, once, as the sweep's conflict rule does.
        if (sweep.Attempts is null || !attempts.AsSpan().SequenceEqual(sweep.Attempts))
        {
            if (sweep.Attempts is not null)
            {
                await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
                await using var rearm = new NpgsqlCommand($"""
                    WITH {EmbeddingProfilesSql}
                    UPDATE memory_index_jobs job SET
                        provider_fingerprint=p.attempt_fingerprint,available_at=clock_timestamp(),
                        locked_at=NULL,lease_id=NULL,failure_attempts=0,failure_kind=NULL,failure_code=NULL,quarantined_at=NULL,
                        last_error=CASE WHEN job.provider_fingerprint IS NULL AND job.quarantined_at IS NULL
                            THEN job.last_error ELSE NULL END,updated_at=clock_timestamp()
                    FROM messages m JOIN embedding_profiles p ON p.profile_owner=m.owner_user_id
                    WHERE m.id=job.source_message_id AND m.owner_user_id=@owner
                      AND job.provider_fingerprint IS DISTINCT FROM p.attempt_fingerprint;
                    """, ownerDb.Connection);
                rearm.Parameters.AddWithValue("owner", owner);
                await rearm.ExecuteNonQueryAsync(cancellationToken);
            }
            sweep.Attempts = attempts;
        }
    }

    // One batch, committed by itself so its job rows stay locked no longer than the batch.
    private async Task<int> EnqueueBackfillBatchAsync(Guid owner, BackfillSweep sweep, CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH {EmbeddingProfilesSql},
            batch AS MATERIALIZED (
                SELECT m.id FROM messages m
                WHERE m.owner_user_id=@owner AND (@after::uuid IS NULL OR m.id > @after)
                ORDER BY m.id LIMIT @batch
            ), enqueued AS (
                INSERT INTO memory_index_jobs (source_message_id,provider_fingerprint)
                SELECT m.id,p.attempt_fingerprint
                FROM batch
                JOIN messages m ON m.id = batch.id
                JOIN conversations c
                  ON c.id = m.conversation_id
                 AND c.owner_user_id = m.owner_user_id
                JOIN embedding_profiles p ON p.profile_owner=m.owner_user_id
                LEFT JOIN agent_memories am ON am.source_message_id = m.id
                WHERE m.role IN ('user', 'assistant')
                  -- Rewound messages are never recalled, so they are never embedded; nor are an agent's heartbeats, nor a
                  -- branch's copies.
                  AND m.copied_from_id IS NULL
                  AND {TranscriptVisibility.MessageSql("m")}
                  AND NOT {AgentHeartbeat.ConversationSql("m.conversation_id")}
                  AND (am.source_message_id IS NULL
                       OR am.owner_user_id <> m.owner_user_id
                       OR am.agent_id <> c.agent_id
                       OR am.conversation_id <> m.conversation_id
                       OR am.role <> m.role
                       OR am.content_hash IS NULL
                       OR am.embedding_provider <> p.id::text
                       OR am.embedding_model <> p.model
                       OR am.embedding_dimensions <> p.embedding_dimensions
                       OR am.embedding_provider_fingerprint IS DISTINCT FROM p.profile_fingerprint
                       OR am.index_version <> @index_version)
                ON CONFLICT (source_message_id) DO UPDATE SET
                    provider_fingerprint=EXCLUDED.provider_fingerprint,available_at=clock_timestamp(),
                    locked_at=NULL,lease_id=NULL,failure_attempts=0,failure_kind=NULL,failure_code=NULL,quarantined_at=NULL,
                    last_error=CASE WHEN memory_index_jobs.provider_fingerprint IS NULL AND memory_index_jobs.quarantined_at IS NULL
                        THEN memory_index_jobs.last_error ELSE NULL END,updated_at=clock_timestamp()
                WHERE memory_index_jobs.provider_fingerprint IS DISTINCT FROM EXCLUDED.provider_fingerprint
            )
            SELECT count(*)::integer, (SELECT id FROM batch ORDER BY id DESC LIMIT 1) FROM batch;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("index_version", IndexVersion);
        command.Parameters.AddWithValue("batch", BackfillBatchSize);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)sweep.Cursor ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var count = reader.GetInt32(0);
        if (count > 0) sweep.Cursor = reader.GetGuid(1);
        sweep.Complete = count < BackfillBatchSize;
        return count;
    }

    // After a ProcessNextIndexJobAsync that returned false: how long until the earliest job in retry backoff becomes
    // available (null when none waits), or until the embedding provider's pause ends. Single consumer: MemoryIndexWorker's loop.
    internal TimeSpan? NextIndexJobDue { get; private set; }

    internal async Task<bool> ProcessNextIndexJobAsync(CancellationToken cancellationToken)
    {
        // As OwnerRotation.ClaimFirstAsync, also collecting each owner's next due job.
        IndexJob? job = null;
        TimeSpan? due = null;
        foreach (var owner in _indexClaimRotation.Order(await AccountDirectory.OwnersWithMemoryIndexJobsAsync(_connectionString, cancellationToken)))
        {
            _indexClaimRotation.Served(owner);
            var claim = await ClaimNextIndexJobAsync(owner, cancellationToken);
            if ((job = claim.Job) is not null) break;
            if (claim.NextDue is { } next && (due is null || next < due)) due = next;
        }
        NextIndexJobDue = due;
        if (job is null) return false;

        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        work.CancelAfter(TimeSpan.FromMinutes(9));
        var workToken = work.Token;
        ProviderConfig? embeddingProvider = null;

        try
        {
            var source = await LoadSourceAsync(job, workToken);
            // A rewound (hidden) message and an agent's heartbeat are never recalled, so they are not embedded either; an
            // index row such a message already has stays, unrecalled (docs/context.md "Rewind").
            if (source is null || !source.Visible)
            {
                await CompleteIndexJobAsync(job, workToken);
                return true;
            }

            var provider = await ResolveProviderAsync(source.OwnerUserId, workToken);

            var contentHash = SHA256.HashData(Encoding.UTF8.GetBytes(source.Content));
            if (source.Memory is not null
                && source.Memory.ContentHash is not null
                && CryptographicOperations.FixedTimeEquals(source.Memory.ContentHash, contentHash)
                && source.Memory.Provider == provider.Identity
                && source.Memory.Model == provider.Model
                && source.Memory.Dimensions == provider.Dimensions
                && source.Memory.IndexVersion == IndexVersion
                && source.Memory.ProviderFingerprint is { } fingerprint
                && CryptographicOperations.FixedTimeEquals(fingerprint, provider.Fingerprint)
                && source.Memory.Content == source.Content)
            {
                await CompleteIndexJobAsync(job, workToken);
                return true;
            }

            embeddingProvider = provider.Provider;
            // The embedding provider is down or refuses its embedding work: the job waits without spending an attempt.
            if (EmbeddingPause(provider.ProviderId) is { } paused)
            {
                await DeferIndexJobAsync(job, paused, workToken);
                return EndPassUntil(paused);
            }
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(workToken);
            operation.CancelAfter(provider.Provider.RequestTimeout);
            var vectors = await _providerAdapters.ResolveCapability<IProviderEmbeddingCapability>(provider.Provider.Type)
                .EmbedChunksAsync(provider.Provider, source.Content, EmbeddingTaskFormats.DocumentFormat(provider.Provider, null), provider.Dimensions, operation.Token);
            if (vectors.Count is < 1 or > HarnessProviderLimits.MaxEmbeddingChunks)
                throw new ProviderProtocolException("Embedding chunk count was invalid.");
            foreach (var vectorValue in vectors) ProviderResultContract.ValidateEmbedding(vectorValue, provider.Dimensions);
            // A profile that changed meanwhile keeps the job for the current one: the sweep a change starts would queue the
            // message again, but none starts when the change was taken back before the next pass.
            if (await UpsertMemoryAsync(source, job, provider, contentHash, vectors, workToken))
                await CompleteIndexJobAsync(job, workToken);
            else
                await DeferIndexJobAsync(job, DateTime.UtcNow, workToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseIndexJobAsync(job, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            if (exception is EmbeddingDimensionMismatchException)
                Volatile.Write(ref _embeddingSpaceVerificationRequested, 1);
            // The embedding provider went down during this job: it waits for the next attempt instead of spending its
            // bounded retries (and being quarantined) on an outage.
            if (await PauseEmbeddingAsync(embeddingProvider, job.OwnerUserId, exception, cancellationToken) is { } paused)
            {
                await DeferIndexJobAsync(job, paused, cancellationToken);
                return EndPassUntil(paused);
            }
            await RetryIndexJobAsync(job, MemoryIndexFailurePolicy.Classify(exception), cancellationToken);
            return true;
        }
    }

    // One provider embeds for every account, so its pause holds for all waiting messages: the pass ends instead of claiming
    // and putting back each of them for as long as the server is away.
    private bool EndPassUntil(DateTime paused)
    {
        var pause = paused - DateTime.UtcNow;
        NextIndexJobDue = pause > BackgroundProviderLoadGate.RecheckDelay ? pause : BackgroundProviderLoadGate.RecheckDelay;
        return false;
    }

    // How long the embedding work of a provider that also chats waits after its embedding route failed.
    internal static readonly TimeSpan EmbeddingHold = TimeSpan.FromMinutes(1);
    // Single consumer: MemoryIndexWorker's loop.
    private (Guid Provider, DateTime Until)? _embeddingHold;

    private DateTime? EmbeddingPause(Guid provider) => _outages?.Get(provider)?.NextAttemptAt
        ?? (_embeddingHold is { } hold && hold.Provider == provider && hold.Until > DateTime.UtcNow ? hold.Until : null);

    /// <summary>
    /// Until when the embedding work waits after <paramref name="exception"/>, or null when it is no outage. A provider
    /// that cannot be reached is down for everybody, so the shared tracker records it. An answer of the embedding route
    /// itself (HTTP 5xx, 429) says nothing about the conversations of a provider that also chats, so it pauses none of
    /// them: only the embedding work waits (docs/providers.md#one-provider-for-several-purposes).
    /// </summary>
    private async Task<DateTime?> PauseEmbeddingAsync(ProviderConfig? provider, Guid owner, Exception exception, CancellationToken cancellationToken)
    {
        if (provider is null || _outages is null || !ProviderOutageSchedule.Participates(provider.Type)
            || cancellationToken.IsCancellationRequested || EmbeddingOutage(exception) is not { } failure) return null;
        if (failure.Kind == ProviderTransientRetry.FailureKind.Connection || !ProviderUsage.ServesConversations(provider.UseFor))
            return (await _outages.ReportAsync(provider, owner, failure, cancellationToken)).NextAttemptAt;
        var until = DateTime.UtcNow + EmbeddingHold;
        _embeddingHold = (provider.Id, until);
        return until;
    }

    // A connection failure, HTTP 5xx or 429 from the embedding provider (not a request-size rejection or a timeout).
    private static ProviderTransientRetry.Failure? EmbeddingOutage(Exception exception) => exception switch
    {
        EmbeddingProviderFailure { Transient: true, Status: System.Net.HttpStatusCode.TooManyRequests } =>
            new(ProviderTransientRetry.FailureKind.RateLimited, 429, null),
        EmbeddingProviderFailure { Transient: true } failure when (int)failure.Status >= 500 =>
            new(ProviderTransientRetry.FailureKind.ServerError, (int)failure.Status, null),
        EmbeddingProviderFailure => null,
        _ => BackgroundProviderLoadGate.BackgroundOutage(exception)
    };

    private async Task DeferIndexJobAsync(IndexJob job, DateTime until, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE memory_index_jobs SET locked_at=NULL, lease_id=NULL, available_at=GREATEST(@until, clock_timestamp() + @recheck),
                updated_at=clock_timestamp()
            WHERE source_message_id=@source_message_id AND lease_id=@lease_id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("source_message_id", job.SourceMessageId);
        command.Parameters.AddWithValue("lease_id", job.LeaseId);
        command.Parameters.AddWithValue("until", until);
        // Never at once: a probe can still be running when its attempt time has passed.
        command.Parameters.AddWithValue("recheck", BackgroundProviderLoadGate.RecheckDelay);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // A job's owner is its source message's (memory_index_jobs_owner), and its index leads with that owner.
    // Without a claimable job, NextDue is how long until the owner's earliest job in retry backoff becomes available:
    // its range of the owner/available_at index starts at now, so quarantined history is not scanned.
    private async Task<(IndexJob? Job, TimeSpan? NextDue)> ClaimNextIndexJobAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH exhausted AS (
                UPDATE memory_index_jobs SET quarantined_at=clock_timestamp(),locked_at=NULL,lease_id=NULL,
                    failure_kind='permanent',failure_code='attempts_exhausted',
                    last_error='Lifetime embedding failure accounting is exhausted; recovery is unavailable.',updated_at=clock_timestamp()
                WHERE source_message_id IN (
                    SELECT queued.source_message_id FROM memory_index_jobs queued
                    WHERE queued.owner_user_id=@owner AND queued.attempts=@history_limit AND queued.quarantined_at IS NULL
                        AND queued.available_at<=clock_timestamp() AND (queued.locked_at IS NULL OR queued.locked_at<clock_timestamp()-interval '10 minutes')
                    ORDER BY queued.available_at,queued.created_at,queued.source_message_id FOR UPDATE OF queued SKIP LOCKED LIMIT 1)
            ), candidate AS (
                SELECT queued.source_message_id
                FROM memory_index_jobs queued
                WHERE queued.owner_user_id=@owner AND queued.available_at <= clock_timestamp()
                  AND queued.quarantined_at IS NULL
                  AND queued.attempts<@history_limit
                  AND (queued.locked_at IS NULL OR queued.locked_at < clock_timestamp() - interval '10 minutes')
                ORDER BY queued.available_at, queued.created_at, queued.source_message_id
                FOR UPDATE OF queued SKIP LOCKED
                LIMIT 1
            ), claimed AS (
                UPDATE memory_index_jobs j
                SET locked_at = clock_timestamp(), lease_id=lease.id, updated_at = clock_timestamp()
                FROM candidate, (SELECT gen_random_uuid() AS id) lease
                WHERE j.source_message_id = candidate.source_message_id
                RETURNING j.source_message_id, j.lease_id
            )
            SELECT claimed.source_message_id, claimed.lease_id,
                CASE WHEN claimed.source_message_id IS NULL THEN (
                    SELECT later.available_at - clock_timestamp() FROM memory_index_jobs later
                    WHERE later.owner_user_id=@owner AND later.available_at > clock_timestamp()
                      AND later.quarantined_at IS NULL AND later.attempts<@history_limit
                    ORDER BY later.available_at LIMIT 1) END
            FROM (SELECT 1) one LEFT JOIN claimed ON TRUE;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("history_limit", ProviderTelemetryContract.MaxJsonSafeInteger);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.IsDBNull(0)
            ? (null, reader.IsDBNull(2) ? null : reader.GetTimeSpan(2))
            : (new IndexJob(reader.GetGuid(0), reader.GetGuid(1), ownerUserId), null);
    }

    private async Task<IndexSource?> LoadSourceAsync(IndexJob job, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        return (await LoadSourcesAsync([job.SourceMessageId], cancellationToken, ownerDb.Connection, ownerDb.Transaction))
            .GetValueOrDefault(job.SourceMessageId);
    }

    // One coherent, batched source projection for indexing and deliberate recovery.
    // The recovery caller holds the sorted owned source/attachment locks already.
    private async Task<IReadOnlyDictionary<Guid, IndexSource>> LoadSourcesAsync(
        IReadOnlyList<Guid> sourceMessageIds, CancellationToken cancellationToken,
        NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        if (sourceMessageIds.Count is < 1 or > 100)
            throw new ArgumentException("Memory source projection selection exceeds its bound.", nameof(sourceMessageIds));
        var sql = $"""
            SELECT m.id, m.owner_user_id, c.agent_id, m.conversation_id, m.role, m.content, m.created_at,
                   am.content_hash, am.embedding_provider, am.embedding_model,
                   am.embedding_dimensions, am.index_version, am.content,am.embedding_provider_fingerprint,
                   {TranscriptVisibility.MessageSql("m")} AND NOT {AgentHeartbeat.ConversationSql("m.conversation_id")}
            FROM messages m
            JOIN conversations c
              ON c.id = m.conversation_id
             AND c.owner_user_id = m.owner_user_id
            LEFT JOIN agent_memories am ON am.source_message_id = m.id
            WHERE m.id = ANY(@source_message_ids)
              AND m.role IN ('user', 'assistant');

            SELECT message_id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'),
                   {AttachmentSql.TextPrefix},
                   byte_length > @text_prefix_bytes
            FROM message_attachments a
            WHERE message_id = ANY(@source_message_ids)
            ORDER BY message_id, ordinal, id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("source_message_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sourceMessageIds.ToArray());
        command.Parameters.AddWithValue("text_prefix_bytes",
            AttachmentIndexProjection.MaxTextBytesPerAttachment);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sources = new Dictionary<Guid, IndexSource>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            var ownerUserId = reader.GetGuid(1);
            var agentId = reader.GetGuid(2);
            var conversationId = reader.GetGuid(3);
            var role = reader.GetString(4);
            var messageContent = reader.GetString(5);
            var createdAt = reader.GetDateTime(6);
            ExistingMemory? memory = null;
            if (!reader.IsDBNull(8))
            {
                memory = new ExistingMemory(
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7),
                    reader.GetString(8), reader.GetString(9), reader.GetInt32(10),
                    reader.GetInt32(11), reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetFieldValue<byte[]>(13));
            }
            sources.Add(id, new IndexSource(id, ownerUserId, agentId, conversationId, role,
                messageContent, createdAt, memory, reader.GetBoolean(14)));
        }
        await reader.NextResultAsync(cancellationToken);
        var attachments = new Dictionary<Guid, List<AttachmentIndexSource>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var messageId = reader.GetGuid(0);
            if (!attachments.TryGetValue(messageId, out var attached))
                attachments.Add(messageId, attached = []);
            attached.Add(AttachmentIndexSource.Read(reader, 1));
        }
        return sources.ToDictionary(item => item.Key, item => item.Value with
        { Content = AttachmentIndexProjection.Build(item.Value.Content, attachments.GetValueOrDefault(item.Key) ?? []) });
    }

    // False when the vectors belong to a profile that is no longer current, or the job's lease was lost.
    private async Task<bool> UpsertMemoryAsync(
        IndexSource source,
        IndexJob job,
        EmbeddingProviderSnapshot provider,
        byte[] contentHash,
        IReadOnlyList<float[]> embeddings,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO agent_memories (
                memory_id, owner_user_id, agent_id, conversation_id, source_message_id,
                role, content, content_hash, embedding, embedding_provider, embedding_model,
                embedding_dimensions, index_version, created_at, embedded_at, updated_at,embedding_provider_fingerprint)
            SELECT
                COALESCE((SELECT memory_id FROM memory_index_jobs
                          WHERE source_message_id=@source_message_id AND lease_id=@lease_id),
                         @memory_id),
                @owner_user_id, @agent_id, @conversation_id, @source_message_id,
                @role, @content, @content_hash, @embedding::public.vector, @embedding_provider,
                @embedding_model, @embedding_dimensions, @index_version, @created_at,
                clock_timestamp(), clock_timestamp(),@provider_fingerprint
            WHERE EXISTS (
                SELECT 1 FROM memory_index_jobs
                WHERE source_message_id=@source_message_id AND lease_id=@lease_id)
            ON CONFLICT (source_message_id) DO UPDATE
            SET owner_user_id = EXCLUDED.owner_user_id,
                agent_id = EXCLUDED.agent_id,
                conversation_id = EXCLUDED.conversation_id,
                role = EXCLUDED.role,
                content = EXCLUDED.content,
                content_hash = EXCLUDED.content_hash,
                embedding = EXCLUDED.embedding,
                embedding_provider = EXCLUDED.embedding_provider,
                embedding_model = EXCLUDED.embedding_model,
                embedding_dimensions = EXCLUDED.embedding_dimensions,
                embedding_provider_fingerprint = EXCLUDED.embedding_provider_fingerprint,
                index_version = EXCLUDED.index_version,
                created_at = EXCLUDED.created_at,
                embedded_at = clock_timestamp(),
                updated_at = clock_timestamp();
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, source.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var lease = new NpgsqlCommand("""
            SELECT source_message_id FROM memory_index_jobs
            WHERE source_message_id=@source_message_id AND lease_id=@lease_id
            FOR UPDATE;
            """, connection, transaction))
        {
            lease.Parameters.AddWithValue("source_message_id", job.SourceMessageId);
            lease.Parameters.AddWithValue("lease_id", job.LeaseId);
            if (await lease.ExecuteScalarAsync(cancellationToken) is not Guid) return false;
        }
        if (!await EmbeddingIndexProfile.LockCurrentAsync(connection, transaction, provider.Fingerprint, cancellationToken)) return false;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("memory_id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", source.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", source.AgentId);
        command.Parameters.AddWithValue("conversation_id", source.ConversationId);
        command.Parameters.AddWithValue("source_message_id", source.Id);
        command.Parameters.AddWithValue("lease_id", job.LeaseId);
        command.Parameters.AddWithValue("role", source.Role);
        command.Parameters.AddWithValue("content", source.Content);
        command.Parameters.AddWithValue("content_hash", NpgsqlDbType.Bytea, contentHash);
        command.Parameters.AddWithValue("embedding", ToVectorLiteral(embeddings[0]));
        command.Parameters.AddWithValue("provider_fingerprint", NpgsqlDbType.Bytea, provider.Fingerprint);
        command.Parameters.AddWithValue("embedding_provider", provider.Identity);
        command.Parameters.AddWithValue("embedding_model", provider.Model);
        command.Parameters.AddWithValue("embedding_dimensions", provider.Dimensions);
        command.Parameters.AddWithValue("index_version", IndexVersion);
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, source.CreatedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using (var clear = new NpgsqlCommand("DELETE FROM agent_memory_embedding_chunks WHERE source_message_id=@source", connection, transaction))
        { clear.Parameters.AddWithValue("source", source.Id); await clear.ExecuteNonQueryAsync(cancellationToken); }
        for (var index = 1; index < embeddings.Count; index++)
        {
            await using var chunk = new NpgsqlCommand("""
                INSERT INTO agent_memory_embedding_chunks(source_message_id,owner_user_id,agent_id,provider_fingerprint,dimensions,ordinal,embedding)
                VALUES(@source,@owner,@agent,@fingerprint,@dimensions,@ordinal,@embedding::public.vector)
                """, connection, transaction);
            chunk.Parameters.AddWithValue("source", source.Id); chunk.Parameters.AddWithValue("owner", source.OwnerUserId);
            chunk.Parameters.AddWithValue("agent", source.AgentId); chunk.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, provider.Fingerprint);
            chunk.Parameters.AddWithValue("dimensions", provider.Dimensions); chunk.Parameters.AddWithValue("ordinal", index);
            chunk.Parameters.AddWithValue("embedding", ToVectorLiteral(embeddings[index])); await chunk.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task CompleteIndexJobAsync(IndexJob job, CancellationToken cancellationToken)
    {
        await ExecuteJobCommandAsync(
            "DELETE FROM memory_index_jobs WHERE source_message_id = @source_message_id AND lease_id=@lease_id",
            job,
            cancellationToken);
    }

    private async Task ReleaseIndexJobAsync(IndexJob job, CancellationToken cancellationToken)
    {
        await ExecuteJobCommandAsync(
            "UPDATE memory_index_jobs SET locked_at = NULL, lease_id=NULL, updated_at = clock_timestamp() WHERE source_message_id = @source_message_id AND lease_id=@lease_id",
            job,
            cancellationToken);
    }

    private async Task RetryIndexJobAsync(
        IndexJob job,
        MemoryIndexFailure failure,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE memory_index_jobs
            SET attempts = attempts + 1,
                failure_attempts=failure_attempts+1,
                failure_kind=CASE WHEN attempts+1>=@history_limit THEN 'permanent' ELSE @kind END,
                failure_code=CASE WHEN attempts+1>=@history_limit THEN 'attempts_exhausted' ELSE @code END,
                quarantined_at=CASE WHEN NOT @retryable OR failure_attempts+1>={MemoryIndexFailurePolicy.MaxAttempts} OR attempts+1>=@history_limit THEN clock_timestamp() ELSE NULL END,
                available_at = clock_timestamp()
                    + make_interval(secs => LEAST(300, power(2, LEAST(failure_attempts, 8))::integer)),
                locked_at = NULL,
                lease_id = NULL,
                last_error = CASE WHEN attempts+1>=@history_limit THEN 'Lifetime embedding failure accounting is exhausted; recovery is unavailable.' ELSE @error END,
                updated_at = clock_timestamp()
            WHERE source_message_id = @source_message_id AND lease_id=@lease_id AND attempts<@history_limit AND failure_attempts<{MemoryIndexFailurePolicy.MaxAttempts};
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("source_message_id", job.SourceMessageId);
        command.Parameters.AddWithValue("lease_id", job.LeaseId);
        command.Parameters.AddWithValue("error", TextBounds.BoundDiagnostic(failure.Error, MaxIndexErrorLength));
        command.Parameters.AddWithValue("kind", failure.Kind); command.Parameters.AddWithValue("code", failure.Code);
        command.Parameters.AddWithValue("retryable", failure.Retryable);
        command.Parameters.AddWithValue("history_limit", ProviderTelemetryContract.MaxJsonSafeInteger);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ExecuteJobCommandAsync(
        string sql,
        IndexJob job,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("source_message_id", job.SourceMessageId);
        command.Parameters.AddWithValue("lease_id", job.LeaseId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string UnknownDimensions = "unknown_dimensions";

    private async Task<EmbeddingProviderSnapshot> ResolveProviderAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var provider = await _providerRegistry.GetDefaultEmbeddingAsync(ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled)
            throw new EmbeddingConfigurationFailure("missing_provider");
        if (!_providerAdapters.TryResolveCapability<IProviderEmbeddingCapability>(
                provider.Type, out var embedding))
            throw new EmbeddingConfigurationFailure("unsupported_provider");
        // Until its server could be asked (EmbeddingSpaceGuard).
        if (provider.EmbeddingDimensions is null) throw new EmbeddingConfigurationFailure(UnknownDimensions);
        return new EmbeddingProviderSnapshot(
            provider,
            ProviderResultContract.ValidateEmbeddingDimensions(
                embedding!.GetDimensions(provider)));
    }

    private async Task<float[]> EmbedAsync(
        EmbeddingProviderSnapshot provider,
        string input,
        CancellationToken cancellationToken)
    {
        return ProviderResultContract.ValidateEmbedding(await _providerAdapters
            .ResolveCapability<IProviderEmbeddingCapability>(provider.Provider.Type)
            .EmbedAsync(provider.Provider, EmbeddingTaskFormats.Query(provider.Provider, input), provider.Dimensions, cancellationToken),
            provider.Dimensions);
    }

    internal static string ToVectorLiteral(IReadOnlyList<float> values)
    {
        var builder = new StringBuilder(values.Count * 12 + 2);
        builder.Append('[');
        for (var index = 0; index < values.Count; index++)
        {
            if (index != 0) builder.Append(',');
            builder.Append(values[index].ToString("R", CultureInfo.InvariantCulture));
        }
        builder.Append(']');
        return builder.ToString();
    }

    internal sealed record MemorySearchResult(
        Guid Id,
        Guid ConversationId,
        string Role,
        string Content,
        DateTime CreatedAt,
        double SemanticScore,
        double LexicalScore,
        double RecencyScore,
        double Score,
        IReadOnlyList<string> MatchedTerms,
        Guid SourceMessageId);

    internal sealed record MemoryRecord(
        Guid Id,
        Guid ConversationId,
        Guid SourceMessageId,
        string Role,
        string Content,
        DateTime CreatedAt);

    internal sealed record MemoryRecallSource(
        Guid SuppressionId,
        Guid ConversationId,
        string Role,
        string Content,
        DateTime CreatedAt);

    private sealed record ExistingMemory(
        byte[]? ContentHash,
        string Provider,
        string Model,
        int Dimensions,
        int IndexVersion,
        string Content,
        byte[]? ProviderFingerprint);

    private sealed record IndexJob(Guid SourceMessageId, Guid LeaseId, Guid OwnerUserId);

    private sealed record IndexSource(
        Guid Id,
        Guid OwnerUserId,
        Guid AgentId,
        Guid ConversationId,
        string Role,
        string Content,
        DateTime CreatedAt,
        ExistingMemory? Memory,
        bool Visible);
}

// Advisory and coalesced: memory_index_jobs rows remain authoritative. Producers signal after their commit.
internal sealed class MemoryIndexWakeSignal : CoalescingWakeSignal;

/// <summary>
/// Embeds queued index jobs and runs the backfill sweep. Jobs are trigger-written by message and attachment changes,
/// which wake this worker through AssistantDeltaBroadcaster.NotifyDurableStateChanged; the retry and recovery endpoint, embedding-default
/// changes and a recall's width mismatch (a verification request) signal it directly. Without work it waits for a
/// signal, at most until the earliest job in retry backoff or the next embedding-space verification is due, and at most
/// <see cref="IdleFallback"/>, which bounds the unsignalled rest: jobs re-queued when Dream retracts a page a rewind
/// invalidated, leases that expire after a crash, and changes made outside this process. While a backfill sweep is
/// incomplete it repeats every <see cref="ActiveInterval"/>.
/// </summary>
internal sealed class MemoryIndexWorker(
    MemoryStore memoryStore,
    EmbeddingSpaceGuard embeddingSpaceGuard,
    DatabaseInitializationReadiness readiness,
    ILogger<MemoryIndexWorker> logger,
    MemoryIndexWakeSignal wake) : BackgroundService
{
    internal static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(5);
    internal TimeSpan IdleFallback { get; set; } = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Verify before backfill so an adopted space generation is enqueued in this pass.
                if (memoryStore.TakeEmbeddingSpaceVerificationRequest()) embeddingSpaceGuard.Request();
                if (embeddingSpaceGuard.IsDue) await embeddingSpaceGuard.VerifyAsync(stoppingToken);
                var swept = await memoryStore.EnqueueBackfillAsync(stoppingToken) > 0;
                var processed = false;
                // Wiki passages first: a page edit is what recall reads next, and each job is one small batch.
                for (var index = 0; index < 20; index++)
                {
                    if (!await memoryStore.ProcessNextWikiPassageJobAsync(stoppingToken)) break;
                    processed = true;
                }
                for (var index = 0; index < 20; index++)
                {
                    if (!await memoryStore.ProcessNextIndexJobAsync(stoppingToken)) break;
                    processed = true;
                }
                if (processed) continue;
                var wait = swept ? ActiveInterval : IdleFallback;
                if (memoryStore.NextIndexJobDue is { } due && due < wait) wait = due;
                if (memoryStore.NextPassageJobDue is { } passageDue && passageDue < wait) wait = passageDue;
                if (embeddingSpaceGuard.UntilDue < wait) wait = embeddingSpaceGuard.UntilDue;
                await wake.WaitIdleAsync(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, ActiveInterval, TimeProvider.System, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Memory indexing pass failed; it will be retried");
                await Task.Delay(ErrorDelay, stoppingToken);
            }
        }
    }
}
