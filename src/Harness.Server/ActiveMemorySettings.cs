using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Active memory settings (docs/memory.md#active-memory, design section 2). An agent sets on/off (default off), summarize
/// with the model (default on) and past conversations (default off). A Cloak binding overrides on/off for its conversations
/// (default off) and may override summarize; a binding whose memory_search tool is switched off can never have it on, and
/// a multi-user binding only while it allows memory lookups (MultiUserMemoryLookups). Web conversations follow the agent.
/// </summary>
internal static class ActiveMemorySettings
{
    internal sealed record Agent(bool Enabled, bool Summarize, bool PastConversations);

    internal sealed record Binding(bool Enabled, bool? Summarize, bool MultiUser, bool AllowMemoryLookups, IReadOnlyList<string> DisabledTools);

    internal sealed record Resolved(bool Enabled, bool Summarize, bool PastConversations);

    internal const string SummarizeAgent = "agent";
    internal const string SummarizeOn = "on";
    internal const string SummarizeOff = "off";

    /// <summary>Whether a binding can have active memory at all (the UI greys both controls otherwise).</summary>
    internal static bool Available(bool multiUser, bool allowMemoryLookups, IEnumerable<string> disabledTools) =>
        (!multiUser || allowMemoryLookups) && !disabledTools.Contains(MemoryTools.SearchName, StringComparer.Ordinal);

    internal static Resolved Effective(Agent agent, Binding? binding) => binding is null
        ? new(agent.Enabled, agent.Summarize, agent.PastConversations)
        : new(binding.Enabled && Available(binding.MultiUser, binding.AllowMemoryLookups, binding.DisabledTools), binding.Summarize ?? agent.Summarize,
            agent.PastConversations);

    /// <summary>The stored binding value (NULL, 'on', 'off') as a nullable override.</summary>
    internal static bool? ParseSummarize(string? stored) => stored switch
    {
        null => null,
        SummarizeOn => true,
        SummarizeOff => false,
        _ => throw new InvalidOperationException("Stored binding summarize setting is invalid.")
    };

    /// <summary>The API value ("agent", "on", "off") as the stored value; false for anything else.</summary>
    internal static bool TryParseApiSummarize(string? value, out string? stored)
    {
        stored = null;
        switch (value)
        {
            case null or SummarizeAgent: return true;
            case SummarizeOn or SummarizeOff: stored = value; return true;
            default: return false;
        }
    }

    internal static string ApiSummarize(string? stored) => stored ?? SummarizeAgent;
}

/// <summary>Stored gate thresholds per agent and profile, with their full version history (design section 10).</summary>
internal static class ActiveMemoryThresholdStore
{
    internal const int HistoryLimit = 20;

    internal sealed record Version(int Number, string Source, bool Pinned, ActiveMemoryThresholds Thresholds, Guid? CalibrationId, DateTime CreatedAt);

    /// <summary>The current stored version's thresholds, else the built-in calibration of the profile, else none.</summary>
    internal static async Task<ActiveMemoryThresholds?> CurrentAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, string profileKey, CancellationToken cancellationToken) =>
        (await LatestAsync(connection, transaction, owner, agent, profileKey, cancellationToken))?.Thresholds
        ?? ActiveMemoryProfile.Calibrated.GetValueOrDefault(profileKey);

    internal static async Task<Version?> LatestAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, string profileKey, CancellationToken cancellationToken) =>
        (await HistoryAsync(connection, transaction, owner, agent, profileKey, 1, cancellationToken)).FirstOrDefault();

    internal static async Task<IReadOnlyList<Version>> HistoryAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, string profileKey, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT version, source, pinned, thresholds::text, calibration_id, created_at FROM active_memory_thresholds
            WHERE owner_user_id=@owner AND agent_id=@agent AND profile_key=@profile
            ORDER BY version DESC LIMIT @limit;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("profile", profileKey);
        command.Parameters.AddWithValue("limit", limit);
        var versions = new List<Version>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            versions.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2),
                ActiveMemoryThresholds.Parse(reader.GetString(3)) ?? throw new InvalidOperationException("Stored active memory thresholds are invalid."),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetDateTime(5)));
        return versions;
    }

    /// <summary>
    /// Thresholds that were stored before <see cref="ActiveMemoryProfile.ModelName"/> knew a spelling move to the usual key, after
    /// what is there. Older rows than the usual key's stay behind, and nothing follows a pinned override. Every start of the
    /// migration runs it; it finds nothing when it has nothing to do.
    /// </summary>
    internal static async Task UseUsualNamesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var stored = new List<string>();
        await using (var keys = new NpgsqlCommand(
            "SELECT profile_key FROM active_memory_thresholds GROUP BY profile_key ORDER BY max(created_at),profile_key", connection, transaction))
        await using (var reader = await keys.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) stored.Add(reader.GetString(0));
        foreach (var key in stored)
        {
            var usual = ActiveMemoryProfile.UsualKey(key);
            if (usual == key) continue;
            await using var rename = new NpgsqlCommand("""
                UPDATE active_memory_thresholds t SET profile_key=@usual, version=t.version+COALESCE((
                    SELECT max(version) FROM active_memory_thresholds c
                    WHERE c.owner_user_id=t.owner_user_id AND c.agent_id=t.agent_id AND c.profile_key=@usual),0)
                WHERE t.profile_key=@stored AND NOT EXISTS (
                    SELECT 1 FROM (SELECT pinned,created_at FROM active_memory_thresholds c
                        WHERE c.owner_user_id=t.owner_user_id AND c.agent_id=t.agent_id AND c.profile_key=@usual
                        ORDER BY version DESC LIMIT 1) current
                    WHERE current.pinned OR current.created_at>=t.created_at);
                """, connection, transaction);
            rename.Parameters.AddWithValue("usual", usual);
            rename.Parameters.AddWithValue("stored", key);
            await rename.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Locks the agent row for the caller's transaction, before it reads the history it appends to: the reads that follow
    /// (each statement its own snapshot) then see every earlier append, so the next version number and a concurrent pinned
    /// override are never missed. False when the agent does not exist.
    /// </summary>
    internal static async Task<bool> LockAgentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid agent,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>Appends a version under the agent's row lock (<see cref="LockAgentAsync"/> first); the caller's transaction commits it.</summary>
    internal static async Task<int> AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid agent,
        string profileKey, string source, bool pinned, ActiveMemoryThresholds thresholds, Guid? calibration, CancellationToken cancellationToken)
    {
        if (!thresholds.IsValid) throw new ArgumentException("Active memory thresholds are out of range.", nameof(thresholds));
        await using var command = new NpgsqlCommand("""
            WITH locked AS (SELECT id FROM agents WHERE id=@agent AND owner_user_id=@owner FOR UPDATE)
            INSERT INTO active_memory_thresholds (owner_user_id, agent_id, profile_key, version, source, pinned, thresholds, calibration_id)
            SELECT @owner, @agent, @profile, COALESCE((SELECT max(version) FROM active_memory_thresholds
                WHERE owner_user_id=@owner AND agent_id=@agent AND profile_key=@profile), 0) + 1,
                @source, @pinned, @thresholds::jsonb, @calibration
            FROM locked
            RETURNING version;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("profile", profileKey);
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("pinned", pinned);
        command.Parameters.AddWithValue("thresholds", thresholds.ToJson());
        command.Parameters.Add("calibration", NpgsqlDbType.Uuid).Value = (object?)calibration ?? DBNull.Value;
        return await command.ExecuteScalarAsync(cancellationToken) is int version ? version
            : throw new KeyNotFoundException("Agent not found.");
    }
}

/// <summary>The agent settings API for active memory (docs/api.md#active-memory).</summary>
internal static class ActiveMemoryEndpoints
{
    internal sealed record SettingsRequest(
        [property: JsonRequired] bool Enabled, [property: JsonRequired] bool Summarize, [property: JsonRequired] bool PastConversations);

    internal sealed record OverrideRequest([property: JsonRequired] ActiveMemoryThresholds Thresholds);

    internal sealed record RevertRequest([property: JsonRequired] int Version);

    internal sealed record PreviewRequest(string? Message);

    internal static void MapActiveMemory(this WebApplication app)
    {
        app.MapGet("/api/agents/{agentId:guid}/active-memory", async (Guid agentId, IConfiguration configuration,
            IProviderRegistryReader registry, CurrentIdentity identity, CancellationToken token) =>
            await ReadAsync(configuration, registry, identity.User.Id, agentId, token) is { } view ? Results.Ok(view) : NotFound());
        app.MapPut("/api/agents/{agentId:guid}/active-memory", async (Guid agentId, SettingsRequest request, IConfiguration configuration,
            IProviderRegistryReader registry, CurrentIdentity identity, CancellationToken token) =>
        {
            await using (var ownerDb = await OwnerDb.BeginAsync(Connection(configuration), identity.User.Id, token))
            {
                // Frames are not part of a continuation fingerprint, so changing these settings resets no native thread.
                await using var command = new NpgsqlCommand("""
                    UPDATE agents SET active_memory=@enabled, active_memory_summarize=@summarize,
                        active_memory_past_conversations=@past
                    WHERE id=@agent AND owner_user_id=@owner;
                    """, ownerDb.Connection, ownerDb.Transaction);
                command.Parameters.AddWithValue("enabled", request.Enabled);
                command.Parameters.AddWithValue("summarize", request.Summarize);
                command.Parameters.AddWithValue("past", request.PastConversations);
                command.Parameters.AddWithValue("agent", agentId);
                command.Parameters.AddWithValue("owner", identity.User.Id);
                if (await command.ExecuteNonQueryAsync(token) != 1) return NotFound();
                await ownerDb.CommitAsync(token);
            }
            return await ReadAsync(configuration, registry, identity.User.Id, agentId, token) is { } view ? Results.Ok(view) : NotFound();
        });
        app.MapPut("/api/agents/{agentId:guid}/active-memory/override", async (Guid agentId, OverrideRequest request,
            IConfiguration configuration, IProviderRegistryReader registry, CurrentIdentity identity, CancellationToken token) =>
        {
            if (request.Thresholds is not { IsValid: true })
                return Results.BadRequest(new { error = "Thresholds must be finite: minScore from -1 to 1, minMargin from 0 to 2, semanticBypass from -1 to 1.01 (above 1: never bypass the shared-word check)." });
            return await AppendForCurrentProfileAsync(configuration, registry, identity.User.Id, agentId, "override", true,
                _ => request.Thresholds, token);
        });
        app.MapDelete("/api/agents/{agentId:guid}/active-memory/override", async (Guid agentId, IConfiguration configuration,
            IProviderRegistryReader registry, CurrentIdentity identity, CancellationToken token) =>
            await AppendForCurrentProfileAsync(configuration, registry, identity.User.Id, agentId, "reset", false,
                history => history.FirstOrDefault(version => version.Source == "calibration")?.Thresholds, token,
                builtIn: true));
        // "Calibrate now": marks the agent for the calibration worker, which runs it as soon as the compaction model is
        // idle, whether or not active memory is on yet. The result appears among the agent's calibrations.
        app.MapPost("/api/agents/{agentId:guid}/active-memory/calibrate", async (Guid agentId, IConfiguration configuration,
            IProviderRegistryReader registry, ActiveMemoryCalibrationWakeSignal wake, CurrentIdentity identity, CancellationToken token) =>
        {
            if (await CurrentProfileAsync(registry, identity.User.Id, token) is null)
                return Results.Conflict(new { error = "No embedding provider is configured, so there is nothing to calibrate." });
            await using (var ownerDb = await OwnerDb.ScopeAsync(Connection(configuration), identity.User.Id, token))
            {
                // One request at a time per agent: the row lock of the agent decides between two requests, and a request
                // that is already waiting, or a run in progress, is answered with what is happening instead of accepted again.
                await using var command = new NpgsqlCommand("""
                    WITH agent AS MATERIALIZED (
                        SELECT a.id, a.active_memory_calibration_requested_at IS NOT NULL AS waiting,
                            EXISTS (SELECT 1 FROM active_memory_calibrations c WHERE c.owner_user_id=@owner AND c.agent_id=a.id
                                AND c.status='running' AND c.lease_until>=clock_timestamp()) AS running
                        FROM agents a WHERE a.id=@agent AND a.owner_user_id=@owner FOR UPDATE),
                    marked AS (
                        UPDATE agents SET active_memory_calibration_requested_at=clock_timestamp()
                        FROM agent WHERE agents.id=agent.id AND NOT agent.waiting AND NOT agent.running)
                    SELECT waiting, running FROM agent;
                    """, ownerDb.Connection);
                command.Parameters.AddWithValue("agent", agentId);
                command.Parameters.AddWithValue("owner", identity.User.Id);
                await using var reader = await command.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) return NotFound();
                if (reader.GetBoolean(1)) return Results.Conflict(new { code = "calibration_running", error = "A calibration of this agent is already running. Its result appears among the calibrations when it finishes." });
                if (reader.GetBoolean(0))
                    return Results.Conflict(new { code = "calibration_requested", error = "A calibration of this agent is already requested. It starts as soon as the compaction model is idle; withdraw the request to cancel it." });
            }
            wake.Signal();
            return await ReadAsync(configuration, registry, identity.User.Id, agentId, token) is { } view ? Results.Accepted(value: view) : NotFound();
        });
        // Withdraws a request that has not started. A run in progress is not stopped here: it finishes by itself.
        app.MapDelete("/api/agents/{agentId:guid}/active-memory/calibrate", async (Guid agentId, IConfiguration configuration,
            IProviderRegistryReader registry, CurrentIdentity identity, CancellationToken token) =>
        {
            await using (var ownerDb = await OwnerDb.ScopeAsync(Connection(configuration), identity.User.Id, token))
            {
                await using var command = new NpgsqlCommand("""
                    WITH agent AS MATERIALIZED (
                        SELECT a.id, a.active_memory_calibration_requested_at IS NOT NULL AS waiting,
                            EXISTS (SELECT 1 FROM active_memory_calibrations c WHERE c.owner_user_id=@owner AND c.agent_id=a.id
                                AND c.status='running' AND c.lease_until>=clock_timestamp()) AS running
                        FROM agents a WHERE a.id=@agent AND a.owner_user_id=@owner FOR UPDATE),
                    withdrawn AS (
                        UPDATE agents SET active_memory_calibration_requested_at=NULL FROM agent WHERE agents.id=agent.id AND agent.waiting)
                    SELECT waiting, running FROM agent;
                    """, ownerDb.Connection);
                command.Parameters.AddWithValue("agent", agentId);
                command.Parameters.AddWithValue("owner", identity.User.Id);
                await using var reader = await command.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) return NotFound();
                if (!reader.GetBoolean(0))
                    return Results.Conflict(reader.GetBoolean(1)
                        ? new { code = "calibration_running", error = "The calibration has already started, so there is no request to withdraw. It finishes by itself." }
                        : new { code = "no_calibration_request", error = "No calibration request is waiting for this agent." });
            }
            return await ReadAsync(configuration, registry, identity.User.Id, agentId, token) is { } view ? Results.Ok(view) : NotFound();
        });
        // A dry run for one message with the agent's saved settings: nothing is recorded.
        app.MapPost("/api/agents/{agentId:guid}/active-memory/preview", async (Guid agentId, PreviewRequest request,
            IConfiguration configuration, IProviderRegistryReader registry, ActiveMemoryService activeMemory, CurrentIdentity identity,
            CancellationToken token) =>
        {
            var message = request.Message?.Trim();
            if (string.IsNullOrEmpty(message) || !TextBounds.IsPersistable(message)
                || message.Length > ActiveMemoryService.MaximumPreviewMessageLength)
                return Results.BadRequest(new { error = $"Message must contain 1 to {ActiveMemoryService.MaximumPreviewMessageLength} characters." });
            // Only the two settings the dry run needs, not the whole report.
            bool summarize, pastConversations;
            await using (var ownerDb = await OwnerDb.ScopeAsync(Connection(configuration), identity.User.Id, token))
            {
                await using var settings = new NpgsqlCommand(
                    "SELECT active_memory_summarize, active_memory_past_conversations FROM agents WHERE id=@agent AND owner_user_id=@owner",
                    ownerDb.Connection);
                settings.Parameters.AddWithValue("agent", agentId);
                settings.Parameters.AddWithValue("owner", identity.User.Id);
                await using var reader = await settings.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) return NotFound();
                (summarize, pastConversations) = (reader.GetBoolean(0), reader.GetBoolean(1));
            }
            return Results.Ok(await activeMemory.PreviewAsync(identity.User.Id, agentId, message, summarize, pastConversations, token));
        });
        app.MapPost("/api/agents/{agentId:guid}/active-memory/revert", async (Guid agentId, RevertRequest request,
            IConfiguration configuration, IProviderRegistryReader registry, CurrentIdentity identity, CancellationToken token) =>
            await AppendForCurrentProfileAsync(configuration, registry, identity.User.Id, agentId, "revert", null,
                history => history.FirstOrDefault(version => version.Number == request.Version)?.Thresholds, token,
                pinnedFrom: request.Version));
    }

    private static string Connection(IConfiguration configuration) => configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    private static IResult NotFound() => Results.NotFound(new { error = "Agent not found." });

    /// <summary>The current embedding/reranker profile key, or null without a usable embedding default.</summary>
    internal static async Task<string?> CurrentProfileAsync(IProviderRegistryReader registry, Guid owner, CancellationToken token)
    {
        var embedding = await registry.GetDefaultEmbeddingAsync(owner, token);
        if (embedding is null || !embedding.Enabled) return null;
        var reranker = await registry.GetDefaultRerankingAsync(owner, token);
        return ActiveMemoryProfile.Key(embedding, reranker is { Enabled: true } ? reranker : null);
    }

    private static async Task<IResult> AppendForCurrentProfileAsync(IConfiguration configuration, IProviderRegistryReader registry,
        Guid owner, Guid agent, string source, bool? pinned, Func<IReadOnlyList<ActiveMemoryThresholdStore.Version>, ActiveMemoryThresholds?> select,
        CancellationToken token, bool builtIn = false, int? pinnedFrom = null)
    {
        if (await CurrentProfileAsync(registry, owner, token) is not { } profile)
            return Results.Conflict(new { error = "No embedding provider is configured, so there are no thresholds to change." });
        await using (var ownerDb = await OwnerDb.BeginAsync(Connection(configuration), owner, token))
        {
            if (!await ActiveMemoryThresholdStore.LockAgentAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent, token)) return NotFound();
            var history = await ActiveMemoryThresholdStore.HistoryAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent, profile, int.MaxValue, token);
            var thresholds = select(history) ?? (builtIn ? ActiveMemoryProfile.Calibrated.GetValueOrDefault(profile) : null);
            if (thresholds is null)
                return source == "revert"
                    ? Results.NotFound(new { error = "That threshold version does not exist for the current profile." })
                    : Results.Conflict(new { error = "This profile has no calibrated thresholds to return to yet." });
            var keep = pinned ?? history.First(version => version.Number == pinnedFrom).Pinned;
            try
            {
                await ActiveMemoryThresholdStore.AppendAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent, profile, source, keep,
                    thresholds, null, token);
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            await ownerDb.CommitAsync(token);
        }
        return await ReadAsync(configuration, registry, owner, agent, token) is { } view ? Results.Ok(view) : NotFound();
    }

    internal sealed record ProfileView(string Key, bool Calibrated, string Source, int? Version, bool Pinned, ActiveMemoryThresholds? Thresholds,
        IReadOnlyList<HistoryView> History);

    internal sealed record HistoryView(int Version, string Source, bool Pinned, ActiveMemoryThresholds Thresholds, DateTime CreatedAt);

    internal sealed record UsageView(DateTime Since, long Evaluated, long Injected, IReadOnlyDictionary<string, long> Outcomes);

    internal sealed record CalibrationView(Guid Id, string Status, DateTime StartedAt, DateTime? CompletedAt, JsonElement Report);

    // BindingsEnabled: enabled channel bindings of the agent with active memory on (each also keeps calibration running,
    // as an enabled voice device with it on does; a disabled binding receives no message, so it counts for neither).
    // NextCalibrationAt: when the weekly job next becomes due (now when it has never run), or null while it is running
    // or while active memory is on nowhere for the agent.
    internal sealed record View(bool Enabled, bool Summarize, bool PastConversations, ProfileView? Profile, UsageView Usage,
        IReadOnlyList<CalibrationView> Calibrations, int BindingsEnabled, DateTime? NextCalibrationAt,
        // When the owner asked for a calibration that has not started yet ("Calibrate now"), else null.
        DateTime? CalibrationRequestedAt);

    internal static async Task<View?> ReadAsync(IConfiguration configuration, IProviderRegistryReader registry, Guid owner, Guid agent,
        CancellationToken token)
    {
        var profile = await CurrentProfileAsync(registry, owner, token);
        await using var ownerDb = await OwnerDb.BeginAsync(Connection(configuration), owner, token, System.Data.IsolationLevel.RepeatableRead);
        bool enabled, summarize, past;
        int bindingsEnabled;
        bool voiceEnabled;
        DateTime? calibrationRequestedAt, calibrationDue;
        await using (var settings = new NpgsqlCommand("""
            SELECT active_memory, active_memory_summarize, active_memory_past_conversations,
                (SELECT count(*)::integer FROM channel_bindings b WHERE b.owner_user_id=@owner AND b.agent_id=@agent AND b.active_memory AND b.enabled),
                active_memory_calibration_requested_at,
                EXISTS (SELECT 1 FROM esphome_voice_devices v WHERE v.owner_user_id=@owner AND v.agent_id=@agent AND v.active_memory AND v.enabled),
                (SELECT max(c.started_at + CASE WHEN c.status='failed' THEN @failed ELSE @interval END) FROM active_memory_calibrations c
                 WHERE c.owner_user_id=@owner AND c.agent_id=@agent AND c.profile_key=@profile)
            FROM agents WHERE id=@agent AND owner_user_id=@owner
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            settings.Parameters.AddWithValue("agent", agent);
            settings.Parameters.AddWithValue("owner", owner);
            settings.Parameters.AddWithValue("profile", profile ?? "");
            settings.Parameters.AddWithValue("failed", ActiveMemoryCalibrationWorker.FailedRetry);
            settings.Parameters.AddWithValue("interval", ActiveMemoryCalibrationWorker.Interval);
            await using var reader = await settings.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            (enabled, summarize, past, bindingsEnabled) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt32(3));
            calibrationRequestedAt = reader.IsDBNull(4) ? null : reader.GetDateTime(4);
            voiceEnabled = reader.GetBoolean(5);
            calibrationDue = reader.IsDBNull(6) ? null : reader.GetDateTime(6);
        }
        ProfileView? profileView = null;
        if (profile is not null)
        {
            var history = await ActiveMemoryThresholdStore.HistoryAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent, profile,
                ActiveMemoryThresholdStore.HistoryLimit, token);
            var current = history.FirstOrDefault();
            var builtIn = ActiveMemoryProfile.Calibrated.GetValueOrDefault(profile);
            profileView = new(profile, current is not null || builtIn is not null, current?.Source ?? (builtIn is null ? "none" : "built_in"),
                current?.Number, current?.Pinned ?? false, current?.Thresholds ?? builtIn,
                history.Select(version => new HistoryView(version.Number, version.Source, version.Pinned, version.Thresholds, version.CreatedAt)).ToArray());
        }
        var since = DateTime.UtcNow.AddDays(-7);
        var outcomes = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var usage = new NpgsqlCommand("""
            SELECT outcome, count(*) FROM active_memory_notes
            WHERE owner_user_id=@owner AND agent_id=@agent AND created_at>=@since GROUP BY outcome;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            usage.Parameters.AddWithValue("owner", owner);
            usage.Parameters.AddWithValue("agent", agent);
            usage.Parameters.AddWithValue("since", since);
            await using var reader = await usage.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) outcomes[reader.GetString(0)] = reader.GetInt64(1);
        }
        var calibrations = new List<CalibrationView>();
        await using (var runs = new NpgsqlCommand("""
            SELECT id, status, started_at, completed_at, report::text FROM active_memory_calibrations
            WHERE owner_user_id=@owner AND agent_id=@agent ORDER BY started_at DESC LIMIT 5;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            runs.Parameters.AddWithValue("owner", owner);
            runs.Parameters.AddWithValue("agent", agent);
            await using var reader = await runs.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                using var report = JsonDocument.Parse(reader.GetString(4));
                calibrations.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetDateTime(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3), report.RootElement.Clone()));
            }
        }
        await ownerDb.CommitAsync(token);
        // The weekly job's own due rule (ActiveMemoryCalibrationWorker.DueAgentsAsync).
        DateTime? nextCalibration = !enabled && bindingsEnabled == 0 && !voiceEnabled || calibrations.FirstOrDefault()?.Status == "running"
            ? null : calibrationDue ?? DateTime.UtcNow;
        return new(enabled, summarize, past, profileView,
            new(since, outcomes.Values.Sum(), outcomes.GetValueOrDefault(ActiveMemoryOutcomes.Injected), outcomes), calibrations,
            bindingsEnabled, nextCalibration, calibrationRequestedAt);
    }
}
