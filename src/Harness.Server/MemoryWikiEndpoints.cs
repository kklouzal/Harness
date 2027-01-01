using Npgsql;
using NpgsqlTypes;
using System.Text;

internal static class MemoryWikiEndpoints
{
    internal const int DefaultLimit = 50;
    internal const int MaxLimit = 100;
    internal const int MaxQueryLength = MemoryWikiValidation.MaxQueryLength;

    internal static void MapMemoryWiki(this WebApplication app)
    {
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki", ListAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/directory", DirectoryAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/related", RelatedAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/pages/{pageId:guid}/links", LinksAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/maintenance", GetMaintenanceAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/pages/{pageId:guid}", GetByIdAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/page", GetByPathAsync);
        app.MapPost("/api/agents/{agentId:guid}/memory-wiki/curation/retry", RetryCurationAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/edits", ListEditsAsync);
        app.MapPost("/api/agents/{agentId:guid}/memory-wiki/edits", QueueEditAsync);
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/changes", ListChangesAsync);
        app.MapMemoryWikiHistory();
    }

    // The newest Dream nominations whose change review updated or removed Wiki knowledge (Memory status, Recent Wiki
    // changes); each page's earlier version is in its history. The curator's reason stays private.
    private static async Task<IResult> ListChangesAsync(
        Guid agentId,
        MemoryEditQueue editQueue,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var changes = await editQueue.ListWikiChangesAsync(currentIdentity.User.Id, agentId, cancellationToken);
        return changes is null ? Results.NotFound(new { error = "Memory wiki not found." }) : Results.Ok(new { changes });
    }

    internal sealed record EditRequest(string? Action, string? Content);

    // The owner's own memory request from the Wiki view: the same explicit queue, bounds and
    // curation as the agent's memory_edit tool. A 202 means queued, not curated.
    private static async Task<IResult> QueueEditAsync(
        Guid agentId,
        EditRequest request,
        MemoryEditQueue editQueue,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (!MemoryEditActionExtensions.TryParse(request.Action, out var action))
            return Results.BadRequest(new { error = "Action must be 'remember', 'revise' or 'forget'." });
        var content = request.Content?.Trim();
        if (string.IsNullOrEmpty(content) || !TextBounds.IsPersistable(content)
            || content.EnumerateRunes().Count() > MemoryTools.MaxContentLength)
            return Results.BadRequest(new
            {
                error = $"Content must contain 1 to {MemoryTools.MaxContentLength} valid Unicode characters after trimming."
            });
        if (!await editQueue.AgentExistsAsync(currentIdentity.User.Id, agentId, cancellationToken))
            return Results.NotFound(new { error = "Memory wiki not found." });
        // The queue refreshes the attention summary (an identical request active again supersedes its failed copy).
        var queued = await editQueue.EnqueueAsync(currentIdentity.User.Id, agentId, action, content, cancellationToken);
        return Results.Accepted(value: new
        {
            id = queued.Id,
            action = action.ToContractValue(),
            curationStatus = queued.CurationStatus,
            searchableNow = action == MemoryEditAction.Remember
        });
    }

    private static async Task<IResult> ListEditsAsync(
        Guid agentId,
        MemoryEditQueue editQueue,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var edits = await editQueue.ListExplicitRequestsAsync(currentIdentity.User.Id, agentId, cancellationToken);
        return edits is null ? Results.NotFound(new { error = "Memory wiki not found." }) : Results.Ok(new { edits });
    }

    // Explicit, bounded recovery of terminal curation failures. A 200 means the
    // selected requests were scheduled (pending with a fresh attempt budget),
    // not that curation completed; no provider work runs inline.
    private static async Task<IResult> RetryCurationAsync(
        Guid agentId,
        MemoryEditQueue editQueue,
        CurrentIdentity currentIdentity,
        UserNotificationBroadcaster notifications,
        CancellationToken cancellationToken)
    {
        var result = await editQueue.RequeueFailedAsync(currentIdentity.User.Id, agentId, cancellationToken);
        // Requeued requests leave the attention summary.
        if (result.Outcome == MemoryEditQueue.CurationRequeueOutcome.Requeued)
            notifications.NotifyAttentionChanged(currentIdentity.User.Id);
        return result.Outcome switch
        {
            MemoryEditQueue.CurationRequeueOutcome.NotFound =>
                Results.NotFound(new { error = "Memory wiki not found." }),
            MemoryEditQueue.CurationRequeueOutcome.Conflict => Results.Conflict(new
            {
                error = "No failed curation request is eligible for requeue. Superseded, recall-suppressed "
                    + "or concurrently changed requests remain unchanged; refresh status."
            }),
            _ => Results.Ok(new { requeued = result.Requeued, remainingFailed = result.RemainingFailed })
        };
    }

    private static async Task<IResult> GetMaintenanceAsync(
        Guid agentId,
        MemoryMaintenanceStore maintenanceStore,
        MemoryEditQueue editQueue,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var status = await maintenanceStore.GetStatusAsync(
            currentIdentity.User.Id, agentId, cancellationToken);
        if (!status.Exists)
            return Results.NotFound(new { error = "Memory wiki not found." });

        object? Routine(string kind)
        {
            var run = status.Runs.FirstOrDefault(item => item.Kind == kind);
            if (run is null) return null;
            // The scheduler's own gates (MemoryMaintenanceStore.EnsureDueRunsAsync): the next local
            // day start after the run's day (its cutoff for Dreaming, its creation for a
            // consolidation window), or after its failure.
            var nextDueAt = run.Status switch
            {
                "pending" => run.AvailableAt,
                "processing" => run.UpdatedAt + TimeSpan.FromMinutes(30),
                "failed" => maintenanceStore.NextDayStart(run.CompletedAt ?? run.UpdatedAt),
                _ when kind == "consolidate" => maintenanceStore.NextDayStart(run.CreatedAt),
                _ => maintenanceStore.NextDayStart(run.CutoffAt)
            };
            return new
            {
                run.Status,
                run.ConversationId,
                run.CutoffAt,
                run.ProviderCalls,
                callLimit = kind == "dream"
                    ? (int?)null
                    : run.ProviderCallLimit,
                run.ProcessedCount,
                run.SkippedCount,
                run.TargetRevision,
                run.TargetPageCount,
                run.DatabasePages,
                databasePageLimit = kind == "consolidate"
                    ? MemoryMaintenanceStore.MaxConsolidationDatabasePagesPerDay
                    : (int?)null,
                run.CandidateCount,
                run.AmbiguousCount,
                run.ChunkCount,
                run.ConsolidationComplete,
                run.EmbeddingUnavailable,
                run.Attempts,
                run.LastError,
                run.CreatedAt,
                run.UpdatedAt,
                run.CompletedAt,
                lastSucceededAt = kind == "dream"
                    ? status.LastDreamSuccessAt
                    : status.LastConsolidationSuccessAt,
                nextDueAt
            };
        }

        var consolidation = status.Consolidation;
        var estimatedCatchUpDays = consolidation is null ? 0L
            : (long)Math.Ceiling(consolidation.DirtyIndexPages
                / (double)MemoryMaintenanceStore.MaxConsolidationDatabasePagesPerDay)
              + (long)Math.Ceiling(consolidation.PendingReviewPages
                / (double)MemoryMaintenanceStore.MaxConsolidationProviderCallsPerDay);
        var throughputWarning = consolidation is not null
            && consolidation.PendingReviewPages > 0
            && (estimatedCatchUpDays > MemoryMaintenanceStore.ConsolidationAssuranceInterval.TotalDays
                || consolidation.WikiChangesLastSevenDays
                    > consolidation.PagesReviewedLastSevenDays);

        var curation = await editQueue.GetQueueStatusAsync(currentIdentity.User.Id, agentId, cancellationToken);
        return Results.Ok(new
        {
            curation,
            status.PageCount,
            status.DreamBacklog,
            status.PendingDreamPages,
            status.DelayedDreamPages,
            status.StageOnePages,
            status.StageTwoPages,
            status.ActiveDreamTranscripts,
            status.UnprocessableDreamMessages,
            // A conversation's unfinished tail is dreamed once it has been idle this long at midnight; full pages always.
            idleHours = (int)MemoryMaintenanceStore.DreamIdlePeriod.TotalHours,
            maintenanceTimeZone = maintenanceStore.TimeZoneName,
            // The next local midnight, when the next daily Dreaming and consolidation cycle starts.
            nextCycleAt = maintenanceStore.NextCycleAt,
            // Queued Dream runs wait while the agent has this many uncurated write candidates.
            status.DreamHeldForCuration,
            status.QuarantinedIndexSources,
            dreamCandidateHoldLimit = MemoryMaintenanceStore.DreamCandidateHoldLimit,
            consolidationAssuranceDays = (int)MemoryMaintenanceStore
                .ConsolidationAssuranceInterval.TotalDays,
            consolidationTargetCatchUpDays = MemoryMaintenanceStore
                .ConsolidationCatchUpTargetDays,
            consolidationHardCallLimit = MemoryMaintenanceStore
                .MaxConsolidationProviderCallsPerDay,
            consolidationProgress = consolidation is null ? null : new
            {
                consolidation.CurrentRevision,
                consolidation.LastConsolidatedRevision,
                consolidation.LastFullSweepAt,
                consolidation.DirtyIndexPages,
                consolidation.PendingReviewPages,
                consolidation.EmbeddedPages,
                consolidation.ActiveChunkPages,
                consolidation.OldestUnreviewedAt,
                consolidation.WikiChangesLastSevenDays,
                consolidation.PagesReviewedLastSevenDays,
                estimatedCatchUpDays,
                throughputWarning
            },
            transcripts = status.Transcripts.Select(transcript =>
            {
                var forecast = maintenanceStore.DreamForecast(transcript);
                return new
                {
                    transcript.ConversationId,
                    transcript.Title,
                    transcript.BacklogMessages,
                    transcript.OpenPages,
                    transcript.StageOnePages,
                    transcript.StageTwoPages,
                    transcript.NextEligibleAt,
                    transcript.LastDreamedAt,
                    transcript.ActiveStatus,
                    transcript.NewMessages,
                    transcript.NewMessagesEligibleAt,
                    transcript.LastRunStatus,
                    transcript.LastRunError,
                    transcript.LastRunAt,
                    // Why the conversation's next Dream run is when it is (MemoryDreamForecast).
                    nextRunState = forecast.State,
                    forecast.NextRunAt
                };
            }),
            status.TranscriptsTruncated,
            dream = Routine("dream"),
            consolidation = Routine("consolidate")
        });
    }

    private static IResult? InvalidQuery(string normalized) =>
        normalized.Length == 0 || !TextBounds.IsPersistable(normalized) || normalized.EnumerateRunes().Count() > MaxQueryLength
            ? Results.BadRequest(new { error = "Wiki query must contain 1–200 valid Unicode characters." }) : null;

    private static async Task<bool> OwnsAgentAsync(Guid agentId, IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        await using var exists = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);", ownerDb.Connection);
        exists.Parameters.AddWithValue("agent", agentId); exists.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        return await exists.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static object Listed(MemoryWikiStore.DirectoryEntry item) => new
    { item.Id, item.Path, item.Title, item.CreatedAt, item.UpdatedAt, item.Bytes, revision = item.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    // Beside a search the person sent (Enter or Search, never typing): the query goes to the embedding provider, which holds
    // the pages already, for at most the time memory_search gives it. Without a provider the same search goes by words.
    private static async Task<IResult> RelatedAsync(Guid agentId, string? query, MemoryWikiStore wikiStore, MemoryStore memory,
        IConfiguration configuration, CurrentIdentity currentIdentity, ILogger<MemoryWikiStore> logger, CancellationToken cancellationToken)
    {
        var normalized = query?.Trim() ?? "";
        if (InvalidQuery(normalized) is { } invalid) return invalid;
        if (!await OwnsAgentAsync(agentId, configuration, currentIdentity, cancellationToken))
            return Results.NotFound(new { error = "Memory wiki not found." });
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var embedding = await memory.TryEmbedSearchAsync(currentIdentity.User.Id, normalized, logger, cancellationToken);
        var pages = await wikiStore.RelatedPagesAsync(currentIdentity.User.Id, agentId, normalized, embedding, cancellationToken);
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Related Wiki pages: {Pages} shown, by meaning {ByMeaning}, {Milliseconds} ms",
                pages.Count, embedding is not null, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return Results.Ok(new { pages = pages.Select(Listed) });
    }

    private static async Task<IResult> DirectoryAsync(Guid agentId, string? query, string? after, int? limit,
        MemoryWikiStore wikiStore, IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var normalized = query?.Trim();
        if (normalized is not null && InvalidQuery(normalized) is { } invalid) return invalid;
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit) return Results.BadRequest(new { error = "Wiki page limit must be from 1 to 100." });
        // The agent check's scope ends before the store opens its own, so the request holds one connection at a time.
        if (!await OwnsAgentAsync(agentId, configuration, currentIdentity, cancellationToken))
            return Results.NotFound(new { error = "Memory wiki not found." });
        try
        {
            var page = await wikiStore.DirectoryAsync(currentIdentity.User.Id, agentId, normalized, after, size, cancellationToken);
            return Results.Ok(new
            {
                pages = page.Pages.Select(Listed),
                page.HasMore,
                page.NextCursor
            });
        }
        catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
    }

    private static async Task<IResult> LinksAsync(Guid agentId, Guid pageId, MemoryWikiStore wikiStore,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var result = await wikiStore.InspectLinksAsync(currentIdentity.User.Id, agentId, pageId, cancellationToken);
        return result is null ? Results.NotFound(new { error = "Memory wiki page not found." }) : Results.Ok(result);
    }

    private static async Task<IResult> ListAsync(
        Guid agentId,
        string? query,
        int? limit,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var normalizedQuery = query?.Trim();
        if (query is not null && (string.IsNullOrEmpty(normalizedQuery)
            || !TextBounds.IsPersistable(normalizedQuery)
            || normalizedQuery.EnumerateRunes().Count() > MaxQueryLength))
        {
            return Results.BadRequest(new
            {
                error = $"Query must contain 1 to {MaxQueryLength} valid Unicode characters without NUL after trimming."
            });
        }

        var boundedLimit = limit ?? DefaultLimit;
        if (boundedLimit is < 1 or > MaxLimit)
        {
            return Results.BadRequest(new { error = $"Limit must be an integer from 1 to {MaxLimit}." });
        }

        const string sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM agents
                WHERE id = @agent_id AND owner_user_id = @owner_user_id
            );

            SELECT id, path, title, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id
              AND agent_id = @agent_id
              AND {MemoryWikiStore.HasWordsSql}
            ORDER BY updated_at DESC, path, id
            LIMIT @limit;
            """;

        var pages = new List<MemoryWikiPageSummary>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("words", TypedWords.Of(normalizedQuery));
        command.Parameters.AddWithValue("limit", boundedLimit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return Results.NotFound(new { error = "Memory wiki not found." });

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            pages.Add(new MemoryWikiPageSummary(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetDateTime(3), reader.GetDateTime(4)));
        }
        return Results.Ok(pages);
    }

    private static Task<IResult> GetByIdAsync(
        Guid agentId,
        Guid pageId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken) =>
        GetAsync(agentId, pageId, null, configuration, currentIdentity, cancellationToken);

    private static async Task<IResult> GetByPathAsync(
        Guid agentId,
        string? path,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (!MemoryWikiValidation.TryNormalizePath(path, out var normalizedPath, out var error))
        {
            return Results.BadRequest(new { error });
        }
        return await GetAsync(
            agentId, null, normalizedPath, configuration, currentIdentity, cancellationToken);
    }

    private static async Task<IResult> GetAsync(
        Guid agentId,
        Guid? pageId,
        string? path,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, path, title, markdown, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id
              AND agent_id = @agent_id
              AND ((@page_id::uuid IS NOT NULL AND id = @page_id)
                   OR (@page_id::uuid IS NULL AND path = @path));
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("page_id", NpgsqlDbType.Uuid, (object?)pageId ?? DBNull.Value);
        command.Parameters.AddWithValue("path", NpgsqlDbType.Text, (object?)path ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound(new { error = "Memory wiki page not found." });
        return Results.Ok(new MemoryWikiPage(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetDateTime(4), reader.GetDateTime(5)));
    }

    private sealed record MemoryWikiPageSummary(
        Guid Id, string Path, string Title, DateTime CreatedAt, DateTime UpdatedAt);

    private sealed record MemoryWikiPage(
        Guid Id, string Path, string Title, string Markdown, DateTime CreatedAt, DateTime UpdatedAt);
}
