using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class GoalLedgerStore(IConfiguration configuration)
{
    internal const int MaxObservedEvents = 128;
    // A large event is still cursor-fragmented, but one event can fill the
    // default observer window. BeginAsync bounds the aggregate fetched text to
    // this window plus one character of the next event as a continuation sentinel.
    // Exact token fitting can subsequently shrink it without spending a generation.
    internal const int MaxObservedEventCharacters = GoalLedgerSettings.DefaultObserverInputBytes;
    // JSON escaping expands one input UTF-8 byte to at most six bytes. Each of
    // three proposals has a bounded reason and fixed metadata/usage overhead.
    internal const int MaxRejectedProposalStorageBytes = (GoalLedgerSettings.MaxProposalCorrections + 1) * (GoalLedgerSettings.MaxProviderResponseBytes * 6 + 1000 * 6 + 1024);
    internal static readonly string RejectedProposalConstraintSql = $"""
        ALTER TABLE conversation_goal_ledger_updates ADD COLUMN IF NOT EXISTS context_requests jsonb NOT NULL DEFAULT '[]'::jsonb;
        ALTER TABLE conversation_goal_ledger_updates ADD COLUMN IF NOT EXISTS summary_requests jsonb NOT NULL DEFAULT '[]'::jsonb;
        DO $migration$
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conname='goal_rejected_proposals_bound_v2_check'
                AND conrelid='conversation_goal_ledger_updates'::regclass) THEN
                ALTER TABLE conversation_goal_ledger_updates ADD CONSTRAINT goal_rejected_proposals_bound_v2_check
                    CHECK(jsonb_typeof(rejected_proposals)='array' AND jsonb_array_length(rejected_proposals)<={GoalLedgerSettings.MaxProposalCorrections + 1}
                        AND octet_length(rejected_proposals::text)<={MaxRejectedProposalStorageBytes});
            END IF;
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conname='goal_context_requests_bound_check'
                AND conrelid='conversation_goal_ledger_updates'::regclass) THEN
                ALTER TABLE conversation_goal_ledger_updates ADD CONSTRAINT goal_context_requests_bound_check
                    CHECK(jsonb_typeof(context_requests)='array' AND jsonb_array_length(context_requests)<=3
                        AND octet_length(context_requests::text)<=393216);
            END IF;

            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conname='goal_summary_requests_bound_check'
                AND conrelid='conversation_goal_ledger_updates'::regclass) THEN
                ALTER TABLE conversation_goal_ledger_updates ADD CONSTRAINT goal_summary_requests_bound_check
                    CHECK(jsonb_typeof(summary_requests)='array'
                        AND jsonb_array_length(summary_requests)<={GoalProgressSummary.MaximumRequests}
                        AND octet_length(summary_requests::text)<={GoalProgressSummary.MaximumAuditBytes});
            END IF;
        END $migration$;
        """;
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<GoalLedgerObservationSource> BeginAsync(
        Guid ownerUserId, Guid conversationId, Guid runId, bool isolated,
        ProviderConfig? provider, CancellationToken cancellationToken,
        int? maxInputBytes = null, Guid? executionScopeId = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (provider is not null)
        {
            // Deletion holds the owner's UPDATE gate while checking pending
            // work. Acquire this before the conversation lock to keep lock order.
            // No provider lock/check is needed for an already observed replay.
            await using var owner = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR KEY SHARE", connection, transaction);
            owner.Parameters.AddWithValue("owner", ownerUserId);
            if (await owner.ExecuteScalarAsync(cancellationToken) is not Guid)
                return new(Guid.Empty, 0, Guid.Empty, default, null, [], false) { HasNewEvents = false };
        }
        if (!await LockAsync(connection, transaction, ownerUserId, conversationId, cancellationToken, allowMissing: true))
            return new(Guid.Empty, 0, Guid.Empty, default, null, [], false) { HasNewEvents = false };
        await using (var admission = new NpgsqlCommand($$"""
            SELECT EXISTS (SELECT 1 FROM cron_jobs j
                WHERE j.conversation_id=@conversation AND j.owner_user_id=@owner
                    AND {{CronJobStore.FinishedOneShotSql}}),
                EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation
                    AND owner_user_id=@owner AND status IN ('queued','running'));
            """, connection, transaction))
        {
            Identity(admission, ownerUserId, conversationId);
            await using var reader = await admission.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetBoolean(0))
                return new(Guid.Empty, 0, Guid.Empty, default, null, [], false) { HasNewEvents = false };
            if (runId == Guid.Empty && executionScopeId is not null && reader.GetBoolean(1))
                throw new GoalLedgerAdmissionDeferredException();
        }
        Guid sourceId;
        DateTime sourceTime;
        byte[] sourceHash;
        string sourceContent;
        Guid scopeId;
        long evidenceEpoch;
        await using (var command = new NpgsqlCommand($"""
            SELECT m.id,m.created_at,sha256(convert_to(m.content,'UTF8')),s.id,s.evidence_epoch,s.kind,
                COALESCE(ledger.failed_generation>=ledger.dirty_generation
                    AND ledger.dirty_generation>ledger.observed_generation,FALSE),m.content
            FROM messages m LEFT JOIN runs r ON r.id=m.run_id AND r.owner_user_id=m.owner_user_id
              AND r.conversation_id=m.conversation_id
            JOIN execution_scopes s ON s.id=m.execution_scope_id
            LEFT JOIN goal_ledgers ledger ON ledger.scope_id=s.id
            WHERE ((@scope::uuid IS NOT NULL AND s.id=@scope) OR (@scope::uuid IS NULL AND r.id=@run))
              AND m.owner_user_id=@owner AND m.conversation_id=@conversation
              AND m.role='user'
              AND (s.context_reset_at IS NULL OR m.created_at>s.context_reset_at)
              AND {TranscriptVisibility.MessageSql("m")}
            ORDER BY m.created_at DESC,m.id DESC LIMIT 1;
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.Add("scope", NpgsqlDbType.Uuid).Value = (object?)executionScopeId ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Goal-ledger observation requires the run's canonical user message.");
            // Selection before a semaphore/row-lock wait is advisory. Failure and
            // this authoritative check serialize on the same conversation lock.
            if (reader.GetBoolean(6)) throw new GoalLedgerAdmissionHeldException();
            sourceContent = reader.GetString(7);
            sourceId = reader.GetGuid(0);
            sourceTime = reader.GetDateTime(1);
            sourceHash = reader.GetFieldValue<byte[]>(2);
            scopeId = reader.GetGuid(3);
            evidenceEpoch = reader.GetInt64(4);
            isolated = reader.GetString(5) == "isolated";
        }

        var legacy = await PersistentGoalStore.ReadLegacyAsync(connection, transaction,
            ownerUserId, conversationId, scopeId, evidenceEpoch, cancellationToken);
        var baseRevision = legacy.Revision;
        await PersistentGoalStore.InitializeAsync(connection, transaction, scopeId, legacy.Ledger,
            evidenceEpoch, cancellationToken, legacy.Cursor);
        var persisted = await PersistentGoalStore.LoadAsync(connection, transaction, scopeId, cancellationToken);
        var cursor = persisted.Cursor;
        var previousLedger = PersistentGoalProjection.Create(scopeId, persisted.State, !persisted.State.Complete);

        var candidates = new List<GoalLedgerObservedEvent>();
        await using (var command = new NpgsqlCommand($"""
            WITH evidence AS (
                SELECT m.id,COALESCE(m.goal_ledger_changed_at,m.created_at) AS at,0 AS kind,m.role,
                  m.content || COALESCE((SELECT E'\n[Attachment metadata]\n' || string_agg(
                    a.original_file_name || '; ' || a.kind || '; ' || COALESCE(a.media_type,'unknown')
                    || '; bytes=' || a.byte_length::text,E'\n' ORDER BY a.ordinal)
                    FROM message_attachments a WHERE a.message_id=m.id),'') AS content
                FROM messages m
                JOIN execution_scopes s ON s.id=m.execution_scope_id
                WHERE m.owner_user_id=@owner AND m.conversation_id=@conversation
                  AND m.execution_scope_id=@scope AND m.role IN ('user','assistant')
                  AND (s.context_reset_at IS NULL OR m.created_at>s.context_reset_at)
                  AND {TranscriptVisibility.MessageSql("m")}
                UNION ALL
                SELECT t.id,COALESCE(t.goal_ledger_changed_at,t.completed_at),1,'tool',
                  'Tool ' || COALESCE(t.provider_tool_name,'exec') || '; status=' || t.status
                  || E'\nArguments: ' || COALESCE(t.provider_arguments_json,t.command,'')
                  || E'\nResult: ' || COALESCE(t.provider_result_content,t.provider_pair_summary,
                     t.stdout || E'\n' || t.stderr)
                  || CASE WHEN t.error IS NULL THEN '' ELSE E'\nError: ' || t.error END
                FROM tool_executions t
                JOIN runs source_run ON source_run.id=t.run_id
                JOIN execution_scopes s ON s.id=source_run.execution_scope_id
                WHERE t.owner_user_id=@owner AND t.conversation_id=@conversation
                  AND source_run.execution_scope_id=@scope AND t.completed_at IS NOT NULL
                  AND (s.context_reset_at IS NULL OR t.completed_at>s.context_reset_at)
                  AND t.provider_tool_name IS DISTINCT FROM 'skill_lookup'
                  AND {TranscriptVisibility.ToolSql("t")}
            ), pending AS (
                SELECT *,CASE WHEN (at,kind,id)=(@at,@kind,@event)
                    AND (@hash::text IS NULL OR encode(sha256(convert_to(content,'UTF8')),'hex')=@hash)
                    THEN @offset ELSE 0 END AS skip
                FROM evidence WHERE @event::uuid IS NULL OR (at,kind,id)>(@at,@kind,@event)
                  OR ((at,kind,id)=(@at,@kind,@event) AND (char_length(content)>@offset
                    OR (@partial AND encode(sha256(convert_to(content,'UTF8')),'hex') IS DISTINCT FROM @hash)))
                ORDER BY at,kind,id LIMIT @count
            ), windowed AS (
                SELECT pending.*,
                  row_number() OVER (ORDER BY at,kind,id) AS ordinal,
                  COALESCE(sum(GREATEST(char_length(content)-skip,0)) OVER (
                    ORDER BY at,kind,id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING),0) AS preceding_characters
                FROM pending
            ), bounded AS (
                SELECT windowed.*,
                  CASE WHEN preceding_characters<@characters
                    THEN GREATEST(1,LEAST(@characters::bigint,@characters-preceding_characters))::integer
                    ELSE 1 END AS take
                FROM windowed
                WHERE preceding_characters<@characters OR ordinal=(
                  SELECT min(ordinal) FROM windowed WHERE preceding_characters>=@characters)
            )
            SELECT id,at,kind,role,substring(content FROM skip+1 FOR take),
              skip,char_length(content),encode(sha256(convert_to(content,'UTF8')),'hex'),
              CASE WHEN kind=0 THEN (SELECT jsonb_agg(jsonb_build_object('start',start_offset,'end',end_offset,'origin',origin))
                FROM (SELECT start_offset,end_offset,origin FROM conversation_input_appends
                  WHERE message_id=bounded.id AND start_offset<skip+take AND end_offset>skip
                  ORDER BY start_offset LIMIT 1025) spans) ELSE NULL END
            FROM bounded ORDER BY at,kind,id;
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("scope", scopeId);
            command.Parameters.AddWithValue("at", cursor?.At ?? DateTime.UnixEpoch);
            command.Parameters.AddWithValue("kind", cursor?.Kind ?? 0);
            command.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid) { Value = (object?)cursor?.Id ?? DBNull.Value });
            command.Parameters.AddWithValue("offset", cursor?.Offset ?? 0);
            command.Parameters.AddWithValue("partial", cursor is not null && cursor.Offset < cursor.TotalCharacters);
            command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Text) { Value = (object?)cursor?.ContentSha256 ?? DBNull.Value });
            command.Parameters.AddWithValue("count", MaxObservedEvents + 1);
            command.Parameters.AddWithValue("characters", MaxObservedEventCharacters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add(new(reader.GetGuid(0), reader.GetString(3), reader.GetString(4), reader.GetDateTime(1))
                {
                    Kind = reader.GetInt32(2),
                    Offset = reader.GetInt32(5),
                    TotalCharacters = reader.GetInt32(6),
                    ContentSha256 = reader.GetString(7),
                    Origins = reader.IsDBNull(8) ? [] : JsonSerializer.Deserialize<GoalLedgerInputSpan[]>(reader.GetString(8),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web))!
                });
        }

        if (candidates.Any(item => item.Origins.Count > 1024))
            throw new GoalLedgerUnavailableException("An evidence fragment has excessive append provenance; progress was preserved.");
        var selected = Select(candidates, previousLedger,
            maxInputBytes ?? DefaultInputBudget(previousLedger, persisted.State, []), persisted.State);
        if (selected.Count == 0 && persisted.Generation <= persisted.ObservedGeneration)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(Guid.Empty, baseRevision, sourceId, sourceTime, previousLedger, selected, false)
            {
                HasNewEvents = false,
                ScopeId = scopeId,
                Provider = provider,
                PersistentState = persisted.State,
                ProgressRevision = persisted.Progress,
                EvidenceEpoch = evidenceEpoch,
                DirtyGeneration = persisted.Generation,
                InputCursor = cursor
            };
        }
        if (selected.Count > 0)
        {
            await using var fence = new NpgsqlCommand("""
                UPDATE conversations SET goal_evidence_fence=GREATEST(goal_evidence_fence,@frontier)
                WHERE id=@conversation AND owner_user_id=@owner;
                """, connection, transaction);
            Identity(fence, ownerUserId, conversationId);
            fence.Parameters.AddWithValue("frontier", selected[^1].CreatedAt);
            await fence.ExecuteNonQueryAsync(cancellationToken);
        }
        long revision;
        await using (var command = new NpgsqlCommand("SELECT COALESCE(max(revision),0)+1 FROM conversation_goal_ledger_updates WHERE owner_user_id=@owner AND conversation_id=@conversation", connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            revision = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        var attemptId = Guid.NewGuid();
        if (provider is not null)
        {
            await using var dispatch = new NpgsqlCommand("""
                SELECT id FROM providers WHERE id=@provider AND (owner_user_id IS NULL OR owner_user_id=@owner) AND enabled FOR KEY SHARE;
                """, connection, transaction);
            dispatch.Parameters.AddWithValue("provider", provider.Id); dispatch.Parameters.AddWithValue("owner", ownerUserId);
            if (!provider.VisibleTo(ownerUserId) || !provider.Enabled
                || await dispatch.ExecuteScalarAsync(cancellationToken) is not Guid)
                throw new ProviderUnavailableException("Goal provider changed before dispatch; no generation was requested.");
        }
        await using (var command = new NpgsqlCommand("""
            INSERT INTO conversation_goal_ledger_updates (id,owner_user_id,conversation_id,run_id,
              revision,status,isolated,source_message_id,source_message_created_at,source_content_sha256,
              provider_id,provider_name,provider_type,provider_base_url,provider_model,
              provider_request_timeout_seconds,provider_configuration,prompt_version,schema_version,
              started_at,observation_cursor,evidence_version,execution_scope_id,base_progress_revision)
            VALUES (@id,@owner,@conversation,@run,@revision,'pending',@isolated,@source,@time,@hash,
              @provider_id,@provider_name,@provider_type,@provider_url,@provider_model,@provider_timeout,
              @provider_configuration::jsonb,@prompt,@schema,clock_timestamp(),@cursor::jsonb,
              @epoch,@scope,@progress);
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("scope", scopeId);
            command.Parameters.AddWithValue("epoch", evidenceEpoch);
            command.Parameters.AddWithValue("progress", persisted.Progress);
            command.Parameters.AddWithValue("id", attemptId);
            command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = runId == Guid.Empty ? DBNull.Value : runId;
            command.Parameters.AddWithValue("revision", revision);
            command.Parameters.AddWithValue("isolated", isolated);
            command.Parameters.AddWithValue("source", sourceId);
            command.Parameters.AddWithValue("time", sourceTime);
            command.Parameters.AddWithValue("hash", sourceHash);
            command.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(selected.Count > 0 ? Cursor(selected[^1]) : cursor));
            command.Parameters.AddWithValue("prompt", GoalLedgerObserver.PromptVersion);
            command.Parameters.AddWithValue("schema", GoalLedgerObserver.SchemaVersion);
            command.Parameters.Add(new NpgsqlParameter("provider_id", NpgsqlDbType.Uuid) { Value = (object?)provider?.Id ?? DBNull.Value });
            foreach (var (name, value) in new[] { ("provider_name", provider?.Name), ("provider_type", provider?.Type), ("provider_url", provider?.BaseUrl?.AbsoluteUri), ("provider_model", provider?.Model) })
                command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("provider_timeout", NpgsqlDbType.Integer) { Value = provider is null ? DBNull.Value : (int)provider.RequestTimeout.TotalSeconds });
            command.Parameters.AddWithValue("provider_configuration", provider?.ConfigurationJson ?? "{}");
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(attemptId, revision, sourceId, sourceTime, previousLedger, selected, false)
        {
            SourceUserContent = sourceContent,
            HasMoreEvents = HasMore(candidates, selected),
            ScopeId = scopeId,
            Provider = provider,
            PersistentState = persisted.State,
            ProgressRevision = persisted.Progress,
            EvidenceEpoch = evidenceEpoch,
            DirtyGeneration = persisted.Generation,
            InputCursor = selected.Count > 0 ? Cursor(selected[^1]) : cursor
        };
    }

    internal async Task<GoalLedgerMainRequest?> ReadMainRequestAsync(
        Guid owner, Guid conversation, Guid run, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT provider_id,provider_name,provider_type,provider_base_url,provider_model,
                provider_request_timeout_seconds,COALESCE(provider_configuration::text,'{}'),TRUE,provider_reasoning_effort
            FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation
            UNION ALL
            SELECT p.id,p.name,p.type,p.base_url,COALESCE(c.selected_model,p.model),
                p.request_timeout_seconds,p.configuration::text,p.enabled,c.reasoning_effort
            FROM conversations c JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE @run='00000000-0000-0000-0000-000000000000'::uuid
                AND c.id=@conversation AND c.owner_user_id=@owner;
            """, connection);
        Identity(command, owner, conversation);
        command.Parameters.AddWithValue("run", run);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || reader.IsDBNull(0)) return null;
        var provider = new ProviderConfig(reader.GetGuid(0), owner, reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : new Uri(reader.GetString(3)), reader.GetString(4),
            TimeSpan.FromSeconds(reader.GetInt32(5)), reader.GetBoolean(7), 0,
            ConfigurationJson: reader.GetString(6));
        return new(provider, new(reader.IsDBNull(8) ? null : reader.GetString(8)));
    }

    internal async Task<GoalLedgerObservationSource> ResizeAsync(GoalLedgerObservationSource source,
        Guid ownerUserId, Guid conversationId, int maxInputBytes, CancellationToken cancellationToken)
    {
        var events = Select(source.Events, source.PreviousLedger, maxInputBytes, source.PersistentState, source.ContextEvidence);
        var cursor = events.Count > 0 ? Cursor(events[^1]) : source.InputCursor;
        if (source.ContextEvidence.Any(item => !WithinFrontier(item, cursor)))
            throw new GoalLedgerUnavailableException("Requested evidence is beyond the resized chronological frontier.");
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goal_ledger_updates SET observation_cursor=@cursor::jsonb
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND status='pending';
            """, connection);
        Identity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", source.AttemptId);
        command.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(cursor));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Goal-ledger attempt changed while fitting input.");
        return source with { Events = events, HasMoreEvents = source.HasMoreEvents || HasMore(source.Events, events), InputCursor = cursor };
    }

    internal async Task<GoalLedgerObservationSource> ExpandAsync(GoalLedgerObservationSource source,
        Guid owner, Guid conversation, PersistentGoalContextRequestException request, CancellationToken token,
        bool preserveEvidenceWindow = false)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockAsync(connection, transaction, owner, conversation, token);
        var refs = source.PersistentState!.Goals.Select(goal => $"g{goal.Alias}").Concat(request.Refs).Distinct().ToArray();
        var persisted = await PersistentGoalStore.LoadAsync(connection, transaction, source.ScopeId, token, refs, request.Query);
        await using (var epoch = new NpgsqlCommand("SELECT evidence_epoch FROM execution_scopes WHERE id=@scope", connection, transaction))
        {
            epoch.Parameters.AddWithValue("scope", source.ScopeId);
            if (persisted.Progress != source.ProgressRevision || persisted.State.Revision != source.PersistentState.Revision
                || (long)(await epoch.ExecuteScalarAsync(token))! != source.EvidenceEpoch)
                throw new InvalidOperationException("Goal context changed during expansion.");
        }
        var evidence = source.ContextEvidence.ToList();
        // Aliases are the discoverable references in PromptView. Recover backing events
        // only for explicitly requested nodes, not every node loaded with the branch.
        var requested = request.Refs.ToHashSet(StringComparer.Ordinal);
        // Explicit lookups reveal retired progress and closed-goal details for this
        // observation only; already visible rows add nothing new.
        var carried = persisted.State with
        {
            RequestedHistoricalDetailAliases = source.PersistentState.RequestedHistoricalDetailAliases,
            RequestedGoalAliases = source.PersistentState.RequestedGoalAliases
        };
        var visible = carried.DetailVisibility();
        var historicalAliases = source.PersistentState.RequestedHistoricalDetailAliases
            .Concat(persisted.State.Goals.SelectMany(goal => goal.Details
                .Where(detail => requested.Contains($"d{detail.Alias}") && !visible(goal, detail))
                .Select(detail => detail.Alias))).Distinct().Order().ToArray();
        var closedGoalAliases = source.PersistentState.RequestedGoalAliases
            .Concat(persisted.State.Goals.Where(goal => PersistentGoalState.IsClosed(goal.State)
                    && requested.Contains($"g{goal.Alias}") && goal.Details.Any(detail => !visible(goal, detail)))
                .Select(goal => goal.Alias)).Distinct().Order().ToArray();
        // Two observer expansions may each explicitly request at most 32 details.
        if (historicalAliases.Length > 64)
            throw ContextUnavailable("Historical detail limit reached (64). Request fewer specific details or proceed with supplied evidence.");
        var expandedState = persisted.State with
        { RequestedHistoricalDetailAliases = historicalAliases, RequestedGoalAliases = closedGoalAliases };
        var supportingRefs = persisted.State.Goals.SelectMany(goal =>
            requested.Contains($"g{goal.Alias}")
                ? goal.EvidenceRefs.Concat(goal.IntentEvidenceRefs)
                    .Concat(goal.Details.Where(detail => !detail.Retracted || requested.Contains($"d{detail.Alias}"))
                        .SelectMany(detail => detail.EvidenceRefs))
                : goal.Details.Where(detail => requested.Contains($"d{detail.Alias}"))
                    .SelectMany(detail => detail.EvidenceRefs));
        // A continuation fragment does not supply the earlier prefix. Keep recalled
        // prefixes separate, with explicit offsets, rather than joining across gaps.
        var suppliedIds = source.Events.Where(item => item.Offset == 0).Concat(evidence)
            .Select(item => item.Id).ToHashSet();
        var ids = request.Refs.Concat(supportingRefs).Where(value => Guid.TryParse(value, out _))
            .Select(Guid.Parse).Distinct().Where(id => !suppliedIds.Contains(id)).ToArray();
        if (ids.Length > 0)
        {
            await using var read = new NpgsqlCommand($"""
                WITH evidence AS (
                    SELECT m.id,m.role,m.content || COALESCE((SELECT E'\n[Attachment metadata]\n' || string_agg(
                        a.original_file_name || '; ' || a.kind || '; ' || COALESCE(a.media_type,'unknown')
                        || '; bytes=' || a.byte_length::text,E'\n' ORDER BY a.ordinal)
                        FROM message_attachments a WHERE a.message_id=m.id),'') AS content,
                        COALESCE(m.goal_ledger_changed_at,m.created_at) AS at,0 AS kind
                    FROM messages m WHERE m.id=ANY(@ids) AND m.execution_scope_id=@scope AND m.role IN ('user','assistant')
                      AND {TranscriptVisibility.MessageSql("m")}
                    UNION ALL
                    SELECT tool.id,'tool',
                        'Tool ' || COALESCE(provider_tool_name,'exec') || '; status=' || tool.status
                        || E'\nArguments: ' || COALESCE(provider_arguments_json,command,'')
                        || E'\nResult: ' || COALESCE(provider_result_content,provider_pair_summary,stdout || E'\n' || stderr)
                        || CASE WHEN tool.error IS NULL THEN '' ELSE E'\nError: ' || tool.error END,
                        COALESCE(tool.goal_ledger_changed_at,tool.completed_at),1
                    FROM tool_executions tool JOIN runs run ON run.id=tool.run_id
                    WHERE tool.id=ANY(@ids) AND run.execution_scope_id=@scope AND tool.completed_at IS NOT NULL
                      AND tool.provider_tool_name IS DISTINCT FROM 'skill_lookup'
                      AND {TranscriptVisibility.ToolSql("tool")}
                )
                SELECT id,role,substring(content FROM 1 FOR CASE WHEN (at,kind,id)=(@frontier,@kind,@event)
                        THEN LEAST(@characters,@offset) ELSE @characters END),at,char_length(content),kind,
                    encode(sha256(convert_to(content,'UTF8')),'hex'),
                    CASE WHEN kind=0 THEN (SELECT jsonb_agg(jsonb_build_object('start',start_offset,'end',end_offset,'origin',origin))
                        FROM (SELECT start_offset,end_offset,origin FROM conversation_input_appends
                            WHERE message_id=evidence.id AND start_offset<@characters ORDER BY start_offset LIMIT 1025) spans) ELSE NULL END
                FROM evidence WHERE (at,kind,id)<=(@frontier,@kind,@event) ORDER BY at,kind,id LIMIT 33;
                """, connection, transaction);
            read.Parameters.AddWithValue("ids", ids);
            read.Parameters.AddWithValue("scope", source.ScopeId);
            read.Parameters.AddWithValue("frontier", source.InputCursor?.At ?? DateTime.UnixEpoch);
            read.Parameters.AddWithValue("kind", source.InputCursor?.Kind ?? 0);
            read.Parameters.AddWithValue("event", source.InputCursor?.Id ?? Guid.Empty);
            read.Parameters.AddWithValue("offset", source.InputCursor?.Offset ?? 0);
            read.Parameters.AddWithValue("characters", MaxObservedEventCharacters);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetGuid(0);
                var current = source.Events.FirstOrDefault(item => item.Id == id);
                if (current is not null && (current.ContentSha256 != reader.GetString(6)
                    || current.TotalCharacters != reader.GetInt32(4) || current.Kind != reader.GetInt32(5)
                    || current.CreatedAt != reader.GetDateTime(3)))
                    throw new GoalLedgerUnavailableException("Requested evidence changed during prefix expansion.");
                if (evidence.All(item => item.Id != id) && (current is null || current.Offset > 0))
                    evidence.Add(new(id, reader.GetString(1), current is null ? reader.GetString(2)
                        : string.Concat(reader.GetString(2).EnumerateRunes().Take(current.Offset).Select(rune => rune.ToString())),
                        reader.GetDateTime(3))
                    {
                        TotalCharacters = reader.GetInt32(4),
                        Kind = reader.GetInt32(5),
                        ContentSha256 = reader.GetString(6),
                        Origins = reader.IsDBNull(7) ? [] : JsonSerializer.Deserialize<GoalLedgerInputSpan[]>(reader.GetString(7),
                            new JsonSerializerOptions(JsonSerializerDefaults.Web))!
                    });
            }
        }
        if (evidence.Any(item => item.Origins.Count > 1024))
            throw new GoalLedgerUnavailableException("Requested evidence has excessive append provenance.");
        if (evidence.Count > 32) throw ContextUnavailable("Request would exceed 32 recalled evidence events. Request fewer specific detailRefs instead of a whole goal, or proceed with supplied evidence.");
        if (!preserveEvidenceWindow && persisted.State.Goals.Select(goal => goal.Id).ToHashSet().SetEquals(source.PersistentState.Goals.Select(goal => goal.Id))
            && evidence.Count == source.ContextEvidence.Count
            && historicalAliases.Length == source.PersistentState.RequestedHistoricalDetailAliases.Count
            && closedGoalAliases.Length == source.PersistentState.RequestedGoalAliases.Count)
            throw ContextUnavailable(NoAdditionalContextReason(source, request) + " Query searches saved goal outcomes only, not transcripts. Narrow the request or decide using supplied evidence; do not invent missing support.");
        await transaction.CommitAsync(token);
        var expanded = source with { PersistentState = expandedState, ContextEvidence = evidence };
        // A private summary is part of the same admitted observation. It must not
        // silently consume or shrink the chronological evidence window.
        if (preserveEvidenceWindow) return expanded;
        var resized = await ResizeAsync(expanded, owner, conversation,
            DefaultInputBudget(expanded.PreviousLedger, expanded.PersistentState, expanded.ContextEvidence), token);
        return resized;
    }

    internal async Task<(GoalLedgerObservationSource Source, GoalSummarySelection Selection)> PrepareSummaryAsync(
        GoalLedgerObservationSource source, Guid owner, Guid conversation,
        IReadOnlyList<string> detailRefs, CancellationToken token)
    {
        _ = GoalProgressSummary.Select(source.PersistentState
            ?? throw new InvalidOperationException("Missing canonical goal view."), detailRefs);
        // This reuses scope/revision checks and bounded source recall without
        // charging the goal model a context lookup or changing the input frontier.
        var expanded = await ExpandAsync(source, owner, conversation,
            new PersistentGoalContextRequestException(detailRefs, null), token, preserveEvidenceWindow: true);
        var selected = GoalProgressSummary.Select(expanded.PersistentState!, detailRefs);
        var supplied = expanded.Events.Concat(expanded.ContextEvidence).Select(item => item.Id).ToHashSet();
        if (selected.EvidenceRefs.Any(reference => !supplied.Contains(Guid.Parse(reference))))
            throw new GoalSummaryRequestException(
                "Some backing evidence is unavailable at this observation frontier. Keep the originals; do not invent support for a consolidated replacement.");
        // Avoid spending a summarizer call when its required backing evidence
        // already cannot fit the observer's fixed transport envelope. Exact
        // continuation admission still counts the actual returned result later.
        try
        {
            _ = GoalLedgerObserver.CreatePrompt(expanded.PreviousLedger, expanded.Events,
                expanded.EarlierEventsOmitted, expanded.PersistentState, expanded.ContextEvidence);
        }
        catch (GoalLedgerUnavailableException)
        {
            throw new GoalSummaryRequestException(
                "The required backing context cannot fit this observation. Select a smaller group or preserve the originals.");
        }
        return (expanded, selected);
    }

    // Summary audit is separate from rejected submissions and context lookups.
    // The goal model's usage is never attributed to the compaction model or vice versa.
    internal async Task RecordSummaryAsync(GoalLedgerObservationSource source, Guid owner,
        Guid conversation, int index, string auditJson, bool append, Guid? runningProviderId, CancellationToken token)
    {
        if (index is < 0 or >= GoalProgressSummary.MaximumRequests
            || Encoding.UTF8.GetByteCount(auditJson) > GoalProgressSummary.MaximumAuditBytes / GoalProgressSummary.MaximumRequests)
            throw new InvalidOperationException("Goal summary audit exceeded its bounded contract.");
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (runningProviderId is Guid providerId)
        {
            // Provider deletion serializes its check-and-delete under this owner
            // lock. Register before releasing it so deletion cannot inspect an
            // empty audit and then delete the provider across our registration.
            // No lock survives the remote generation call.
            await using (var ownerLock = new NpgsqlCommand(
                "SELECT id FROM users WHERE id=@owner FOR KEY SHARE", connection, transaction))
            {
                ownerLock.Parameters.AddWithValue("owner", owner);
                if (await ownerLock.ExecuteScalarAsync(token) is not Guid)
                    throw new InvalidOperationException("Goal observation owner is unavailable.");
            }
            await using var provider = new NpgsqlCommand(
                "SELECT id FROM providers WHERE id=@provider AND (owner_user_id IS NULL OR owner_user_id=@owner) AND enabled FOR KEY SHARE", connection, transaction);
            provider.Parameters.AddWithValue("provider", providerId);
            provider.Parameters.AddWithValue("owner", owner);
            if (await provider.ExecuteScalarAsync(token) is not Guid)
                throw new ProviderUnavailableException("The compaction provider changed before summary dispatch; no summary was requested.");
        }
        await LockAsync(connection, transaction, owner, conversation, token);
        var expression = append ? "summary_requests || jsonb_build_array(@audit::jsonb)"
            : "jsonb_set(summary_requests,ARRAY[@index::text],@audit::jsonb,FALSE)";
        await using var command = new NpgsqlCommand($"""
            UPDATE conversation_goal_ledger_updates attempt SET summary_requests={expression}
            WHERE attempt.id=@id AND attempt.owner_user_id=@owner AND attempt.conversation_id=@conversation
                AND attempt.status='pending' AND jsonb_array_length(attempt.summary_requests)=@expected
            RETURNING COALESCE(attempt.source_content_sha256=(SELECT sha256(convert_to(content,'UTF8'))
                    FROM messages WHERE id=attempt.source_message_id)
                AND EXISTS(SELECT 1 FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                    WHERE ledger.scope_id=@scope AND ledger.progress_revision=@progress
                        AND ledger.semantic_revision=@revision AND scope.evidence_epoch=@epoch), FALSE);
            """, connection, transaction);
        Identity(command, owner, conversation);
        command.Parameters.AddWithValue("id", source.AttemptId);
        command.Parameters.AddWithValue("audit", auditJson);
        command.Parameters.AddWithValue("index", index);
        command.Parameters.AddWithValue("expected", append ? index : index + 1);
        command.Parameters.AddWithValue("scope", source.ScopeId);
        command.Parameters.AddWithValue("progress", source.ProgressRevision);
        command.Parameters.AddWithValue("revision", source.PersistentState!.Revision);
        command.Parameters.AddWithValue("epoch", source.EvidenceEpoch);
        var current = await command.ExecuteScalarAsync(token);
        if (current is not bool)
            throw new InvalidOperationException("Goal observation changed before its summary could be recorded.");
        await transaction.CommitAsync(token);
        if (current is false)
            throw new GoalLedgerUnavailableException("Goal state or evidence changed during summarization; no goal update was applied.");
    }

    private static GoalLedgerUnavailableException ContextUnavailable(string message) => new(message) { ContextRequestRejected = true };

    internal static string NoAdditionalContextReason(GoalLedgerObservationSource source,
        PersistentGoalContextRequestException request)
    {
        // Only classify facts available at this scope/frontier. Never echo model-supplied
        // refs/query or distinguish absent evidence from another scope's private evidence.
        var visible = source.PersistentState!.DetailVisibility();
        var suppliedGoals = source.PersistentState.Goals.Select(goal => $"g{goal.Alias}")
            .Concat(source.PersistentState.Goals.SelectMany(goal => goal.Details
                .Where(detail => visible(goal, detail)).Select(detail => $"d{detail.Alias}")))
            .ToHashSet(StringComparer.Ordinal);
        var suppliedEvidence = source.Events.Concat(source.ContextEvidence).Select(item => item.Id).ToHashSet();
        var allSupplied = request.Refs.All(reference => suppliedGoals.Contains(reference)
            || Guid.TryParse(reference, out var id) && suppliedEvidence.Contains(id));
        var reason = !allSupplied ? "requested_references_unavailable_at_frontier"
            : request.Query is not null ? "query_returned_no_additional_context"
            : request.Refs.Count > 0 ? "requested_references_already_supplied"
            : "no_references_or_query";
        return $"Goal context request returned no additional available information: {reason}.";
    }

    internal async Task<GoalLedger> ApplyAsync(GoalLedgerObservationSource source, Guid ownerUserId,
        Guid conversationId, string operations, HarnessTextUsage? usage, CancellationToken cancellationToken,
        GoalLedgerTokenBudget? budget = null)
    {
        async Task<GoalLedger?> ReadCompletedAsync(NpgsqlConnection proofConnection, NpgsqlTransaction proofTransaction)
        {
            await using var proof = new NpgsqlCommand("""
                SELECT gl.status,gl.ledger::text FROM conversation_goal_ledger_updates gl
                WHERE gl.id=@id AND gl.owner_user_id=@owner AND gl.conversation_id=@conversation;
                """, proofConnection, proofTransaction);
            Identity(proof, ownerUserId, conversationId);
            proof.Parameters.AddWithValue("id", source.AttemptId);
            await using var reader = await proof.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Observation is unavailable.");
            if (reader.GetString(0) == "succeeded") return GoalLedgerContract.ParseStored(reader.GetString(1));
            if (reader.GetString(0) != "pending") throw new InvalidOperationException("Observation is no longer pending.");
            return null;
        }
        // A replay of an already committed attempt must not depend on tokenizer availability.
        await using (var preflight = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken))
            if (await ReadCompletedAsync(preflight.Connection, preflight.Transaction) is { } saved) return saved;
        var previous = source.PersistentState ?? throw new InvalidOperationException("Missing canonical goal view.");
        var state = PersistentGoalLedgerContract.Apply(operations, previous,
            source.Events.Concat(source.ContextEvidence).Select(item => item.Id.ToString()).ToHashSet(StringComparer.Ordinal));
        var projection = PersistentGoalProjection.Create(source.ScopeId, state, !state.Complete);
        // Provider tokenization is remote IO. Prepare and measure before taking the
        // ledger lock; the transaction below still checks the exact source/revision.
        if (budget is not null)
            await budget.ValidateAsync(projection, source.SourceUserContent, cancellationToken);
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        if (await ReadCompletedAsync(connection, transaction) is { } completed) return completed;
        await using (var advance = new NpgsqlCommand("""
            UPDATE goal_ledgers ledger SET semantic_revision=@revision,next_alias=@next,
                focus=@focus,focus_goal_id=@primary,progress_revision=progress_revision+1,
                observation_cursor=@cursor::jsonb,accepted_epoch=@epoch,
                observed_generation=CASE WHEN @caught_up THEN @generation ELSE observed_generation END
            WHERE scope_id=@scope AND progress_revision=@progress
              AND semantic_revision=@base AND EXISTS (
                SELECT 1 FROM execution_scopes scope WHERE scope.id=ledger.scope_id AND scope.evidence_epoch=@epoch);
            """, connection, transaction))
        {
            PersistentGoalStore.AddState(advance, source.ScopeId, state);
            advance.Parameters.AddWithValue("base", previous.Revision);
            advance.Parameters.AddWithValue("progress", source.ProgressRevision);
            advance.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(source.InputCursor));
            advance.Parameters.AddWithValue("epoch", source.EvidenceEpoch);
            advance.Parameters.AddWithValue("generation", source.DirtyGeneration);
            advance.Parameters.AddWithValue("caught_up", !source.HasMoreEvents);
            if (await advance.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Goal state or observation progress changed before completion.");
        }
        foreach (var added in state.Goals.Where(goal => previous.Goals.All(old => old.Id != goal.Id)))
        {
            await using var duplicate = new NpgsqlCommand("""
                SELECT alias FROM goal_nodes WHERE scope_id=@scope AND parent_id IS NOT DISTINCT FROM @parent
                    AND payload->>'outcome'=@outcome AND NOT(id=ANY(@included)) ORDER BY alias LIMIT 1;
                """, connection, transaction);
            duplicate.Parameters.AddWithValue("scope", source.ScopeId);
            duplicate.Parameters.Add("parent", NpgsqlDbType.Uuid).Value = (object?)added.ParentId ?? DBNull.Value;
            duplicate.Parameters.AddWithValue("outcome", added.Outcome);
            duplicate.Parameters.AddWithValue("included", previous.Goals.Select(goal => goal.Id).ToArray());
            if (await duplicate.ExecuteScalarAsync(cancellationToken) is long existingAlias)
                throw new PersistentGoalContextRequestException([$"g{existingAlias}"], null) { CoreRequested = true };
        }
        await PersistentGoalStore.SaveNodesAsync(connection, transaction, source.ScopeId,
            previous.Goals, state.Goals, source.AttemptId, cancellationToken);
        await using (var complete = new NpgsqlCommand("""
            UPDATE conversation_goal_ledger_updates gl SET status='succeeded',ledger=@ledger::jsonb,
                operations=@operations::jsonb,prompt_tokens=@prompt,completion_tokens=@completion,total_tokens=@total,
                completed_at=clock_timestamp(),error=NULL
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND status='pending'
              AND source_content_sha256=(SELECT sha256(convert_to(content,'UTF8'))
                FROM messages WHERE id=gl.source_message_id);
            """, connection, transaction))
        {
            Identity(complete, ownerUserId, conversationId);
            complete.Parameters.AddWithValue("id", source.AttemptId);
            complete.Parameters.AddWithValue("ledger", GoalLedgerContract.Serialize(projection));
            complete.Parameters.AddWithValue("operations", operations);
            complete.Parameters.Add("prompt", NpgsqlDbType.Integer).Value = (object?)usage?.PromptTokens ?? DBNull.Value;
            complete.Parameters.Add("completion", NpgsqlDbType.Integer).Value = (object?)usage?.CompletionTokens ?? DBNull.Value;
            complete.Parameters.Add("total", NpgsqlDbType.Integer).Value = (object?)usage?.TotalTokens ?? DBNull.Value;
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Observation source changed before completion.");
        }
        await transaction.CommitAsync(cancellationToken);
        return projection;
    }

    // Rejections are audit evidence, never applied operations. Persist before a
    // correction call; its success must not erase the first rejected proposal.
    internal Task RecordRejectedProposalAsync(GoalLedgerObservationSource source, Guid ownerUserId,
        Guid conversationId, string proposal, string reason, HarnessTextUsage? usage, CancellationToken token,
        GoalProposalRejectionAudit? audit = null) =>
        RecordFeedbackAsync(source, ownerUserId, conversationId, proposal, reason, usage, false, token, audit);

    internal Task RecordContextRequestAsync(GoalLedgerObservationSource source, Guid ownerUserId,
        Guid conversationId, PersistentGoalContextRequestException request, string outcome,
        HarnessTextUsage? usage, CancellationToken token) =>
        RecordFeedbackAsync(source, ownerUserId, conversationId,
            JsonSerializer.Serialize(new { refs = request.Refs, query = request.Query, origin = request.CoreRequested ? "core_duplicate_goal" : "model" }), outcome, usage, true, token, null);

    private async Task RecordFeedbackAsync(GoalLedgerObservationSource source, Guid ownerUserId,
        Guid conversationId, string proposal, string reason, HarnessTextUsage? usage, bool contextRequest,
        CancellationToken token, GoalProposalRejectionAudit? audit)
    {
        if (Encoding.UTF8.GetByteCount(proposal) > (contextRequest ? 100_000 : GoalLedgerSettings.MaxProviderResponseBytes))
            throw new GoalLedgerUnavailableException("Rejected goal proposal exceeded its audit storage bound.");
        var rejected = contextRequest
            ? JsonSerializer.Serialize(new { request = JsonSerializer.Deserialize<JsonElement>(proposal), outcome = TextBounds.Truncate(reason, 1000), usage })
            : JsonSerializer.Serialize(new
            {
                proposal,
                reason = TextBounds.Truncate(reason, 1000),
                usage,
                correction = audit is null ? null : new
                {
                    submission = audit.Submission,
                    canonicalRepeat = audit.CanonicalRepeat,
                    textLengthViolationCount = audit.TextLengthViolationCount,
                    repairStrategy = audit.RepairStrategy,
                    repairCandidateAvailable = audit.RepairCandidateAvailable
                }
            });
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockAsync(connection, transaction, ownerUserId, conversationId, token);
        var column = contextRequest ? "context_requests" : "rejected_proposals";
        await using var command = new NpgsqlCommand($"""
            UPDATE conversation_goal_ledger_updates attempt SET
                {column}={column} || jsonb_build_array(@rejected::jsonb)
            WHERE attempt.id=@id AND attempt.owner_user_id=@owner AND attempt.conversation_id=@conversation
                AND attempt.status='pending' AND jsonb_array_length(attempt.{column})<{(contextRequest ? 3 : GoalLedgerSettings.MaxProposalCorrections + 1)}
            RETURNING COALESCE(attempt.source_content_sha256=(SELECT sha256(convert_to(content,'UTF8'))
                    FROM messages WHERE id=attempt.source_message_id)
                AND EXISTS(SELECT 1 FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                    WHERE ledger.scope_id=@scope AND ledger.progress_revision=@progress
                        AND ledger.semantic_revision=@revision AND scope.evidence_epoch=@epoch), FALSE);
            """, connection, transaction);
        Identity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", source.AttemptId);
        command.Parameters.AddWithValue("rejected", rejected);
        command.Parameters.AddWithValue("scope", source.ScopeId);
        command.Parameters.AddWithValue("progress", source.ProgressRevision);
        command.Parameters.AddWithValue("revision", source.PersistentState!.Revision);
        command.Parameters.AddWithValue("epoch", source.EvidenceEpoch);
        var current = await command.ExecuteScalarAsync(token);
        if (current is not bool)
            throw new InvalidOperationException("Goal observation changed before its rejected proposal could be recorded.");
        await transaction.CommitAsync(token);
        if (current is false)
            throw new GoalLedgerUnavailableException("Goal state or evidence changed; the rejected proposal was retained without requesting a correction.");
    }

    internal async Task FailAsync(GoalLedgerObservationSource source, Guid ownerUserId, Guid conversationId,
        string error, CancellationToken cancellationToken, HarnessTextUsage? usage = null,
        bool holdGeneration = true)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        // Failure and the unchanged-work hold share one commit. Only this pending
        // attempt may settle its snapshot; late failure cannot overwrite success,
        // suppress a newer generation, or consume accepted evidence/progress.
        await using var command = new NpgsqlCommand("""
            WITH settled AS (
                UPDATE conversation_goal_ledger_updates SET status='failed',completed_at=clock_timestamp(),error=@error,
                  prompt_tokens=@prompt,completion_tokens=@completion,total_tokens=@total
                WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND status='pending'
                  AND execution_scope_id=@scope AND base_progress_revision=@progress
                RETURNING execution_scope_id
            )
            UPDATE goal_ledgers ledger SET failed_generation=@generation
            FROM settled,execution_scopes scope
            WHERE @hold AND ledger.scope_id=settled.execution_scope_id AND scope.id=ledger.scope_id
              AND scope.owner_user_id=@owner AND scope.conversation_id=@conversation AND scope.evidence_epoch=@epoch
              AND ledger.dirty_generation=@generation AND ledger.observed_generation<@generation
              AND ledger.progress_revision=@progress
              AND CASE WHEN @provider_id IS NULL
                -- With no instance goal provider, a failure stays held instead of
                -- re-dispatching the same unchanged evidence on every rotation.
                THEN NOT EXISTS (
                    SELECT 1 FROM provider_defaults defaults
                    WHERE defaults.owner_user_id IS NULL AND defaults.default_goal_ledger_provider_id IS NOT NULL)
                ELSE EXISTS (
                    SELECT 1 FROM provider_defaults defaults
                    JOIN providers provider ON provider.id=defaults.default_goal_ledger_provider_id
                    WHERE defaults.owner_user_id IS NULL AND defaults.default_goal_ledger_provider_id=@provider_id
                      AND provider.owner_user_id IS NULL
                      AND (provider.type,provider.base_url,provider.model,provider.request_timeout_seconds,
                           provider.enabled,provider.configuration)
                          IS NOT DISTINCT FROM (@provider_type,@provider_url,@provider_model,@provider_timeout,
                                                @provider_enabled,@provider_configuration::jsonb)) END;
            """, connection, transaction);
        Identity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", source.AttemptId);
        command.Parameters.AddWithValue("scope", source.ScopeId);
        command.Parameters.AddWithValue("progress", source.ProgressRevision);
        command.Parameters.AddWithValue("generation", source.DirtyGeneration);
        command.Parameters.AddWithValue("epoch", source.EvidenceEpoch);
        command.Parameters.AddWithValue("hold", holdGeneration);
        // Catch-up can retain its originally loaded provider across later batches.
        // Do not hold a new generation because an obsolete provider snapshot failed.
        var provider = source.Provider;
        command.Parameters.Add("provider_id", NpgsqlDbType.Uuid).Value = (object?)provider?.Id ?? DBNull.Value;
        command.Parameters.Add("provider_type", NpgsqlDbType.Text).Value = (object?)provider?.Type ?? DBNull.Value;
        command.Parameters.Add("provider_url", NpgsqlDbType.Text).Value = (object?)provider?.BaseUrl?.AbsoluteUri ?? DBNull.Value;
        command.Parameters.Add("provider_model", NpgsqlDbType.Text).Value = (object?)provider?.Model ?? DBNull.Value;
        command.Parameters.Add("provider_timeout", NpgsqlDbType.Integer).Value = provider is null ? DBNull.Value : (int)provider.RequestTimeout.TotalSeconds;
        command.Parameters.Add("provider_enabled", NpgsqlDbType.Boolean).Value = (object?)provider?.Enabled ?? DBNull.Value;
        command.Parameters.AddWithValue("provider_configuration", provider?.ConfigurationJson ?? "{}");
        command.Parameters.AddWithValue("error", TextBounds.Truncate(error, 1_000));
        command.Parameters.Add(new NpgsqlParameter("prompt", NpgsqlDbType.Integer) { Value = (object?)usage?.PromptTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("completion", NpgsqlDbType.Integer) { Value = (object?)usage?.CompletionTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("total", NpgsqlDbType.Integer) { Value = (object?)usage?.TotalTokens ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static int DefaultInputBudget(GoalLedger? previous, PersistentGoalState? state,
        IReadOnlyList<GoalLedgerObservedEvent> contextEvidence)
    {
        var fixedBytes = GoalLedgerTokenBudget.MaximumInstructionBytes + Encoding.UTF8.GetByteCount(GoalLedgerObserver.SystemPrompt)
            + Encoding.UTF8.GetByteCount(GoalLedgerObserver.CreatePayload(previous, [], false, state, contextEvidence));
        // Grow for required state, not an ever-larger batch of routine tool logs.
        return Math.Min(GoalLedgerSettings.MaxObserverInputBytes,
            Math.Max(GoalLedgerSettings.DefaultObserverInputBytes, fixedBytes + GoalLedgerSettings.DefaultObserverInputBytes / 2));
    }

    private static List<GoalLedgerObservedEvent> Select(IReadOnlyList<GoalLedgerObservedEvent> candidates,
        GoalLedger? previous, int budget, PersistentGoalState? state = null,
        IReadOnlyList<GoalLedgerObservedEvent>? contextEvidence = null)
    {
        if (budget <= 0 || budget > GoalLedgerSettings.MaxObserverInputBytes)
            throw new ArgumentOutOfRangeException(nameof(budget));
        var selected = new List<GoalLedgerObservedEvent>();
        // The prompt's size with the selected events, without reserializing the ledger view for each one: the payload
        // with no events, plus each event's element and the comma before every element after the first.
        var emptySize = GoalLedgerTokenBudget.MaximumInstructionBytes + Encoding.UTF8.GetByteCount(GoalLedgerObserver.SystemPrompt)
            + Encoding.UTF8.GetByteCount(GoalLedgerObserver.CreatePayload(previous, [], false, state, contextEvidence));
        if (emptySize > budget)
            throw new GoalLedgerUnavailableException("Goal context exceeds configured observer headroom; progress was preserved.");
        var selectedSize = emptySize;
        int SizeWith(GoalLedgerObservedEvent item) =>
            selectedSize + (selected.Count > 0 ? 1 : 0) + GoalLedgerObserver.EventPayloadBytes(item);
        foreach (var candidate in candidates.Take(MaxObservedEvents))
        {
            var size = SizeWith(candidate);
            if (size <= budget)
            {
                selected.Add(candidate);
                selectedSize = size;
            }
            else
            {
                if (selected.Count > 0) break;
                var runes = candidate.Content.EnumerateRunes().ToArray();
                var low = 0;
                var high = runes.Length;
                while (low < high)
                {
                    var count = low + (high - low + 1) / 2;
                    if (SizeWith(candidate with { Content = string.Concat(runes.Take(count).Select(r => r.ToString())) }) <= budget)
                        low = count;
                    else high = count - 1;
                }
                if (low == 0) throw new GoalLedgerUnavailableException("Goal-ledger budget cannot fit its previous ledger and one evidence character within configured headroom.");
                selected.Clear();
                selected.Add(candidate with { Content = string.Concat(runes.Take(low).Select(r => r.ToString())) });
                break;
            }
            if (Cursor(candidate).Offset < candidate.TotalCharacters) break;
        }
        return selected;
    }

    private static bool WithinFrontier(GoalLedgerObservedEvent item, GoalLedgerCursor? frontier)
    {
        if (frontier is null) return false;
        var order = item.CreatedAt.CompareTo(frontier.At);
        if (order == 0) order = item.Kind.CompareTo(frontier.Kind);
        // PostgreSQL UUID ordering is the hexadecimal/network ordering.
        if (order == 0) order = string.CompareOrdinal(item.Id.ToString("N"), frontier.Id.ToString("N"));
        return order < 0 || order == 0 && Cursor(item).Offset <= frontier.Offset;
    }

    private static bool HasMore(IReadOnlyList<GoalLedgerObservedEvent> candidates, IReadOnlyList<GoalLedgerObservedEvent> selected) =>
        selected.Count < candidates.Count || selected.Count > 0 && Cursor(selected[^1]).Offset < selected[^1].TotalCharacters;

    private static GoalLedgerCursor Cursor(GoalLedgerObservedEvent item) =>
        new(item.CreatedAt, item.Kind, item.Id, item.Offset + item.Content.EnumerateRunes().Count(),
            item.TotalCharacters, item.ContentSha256);

    private static async Task<bool> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken cancellationToken, bool allowMissing = false)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE", connection, transaction);
        Identity(command, owner, conversation);
        if (await command.ExecuteScalarAsync(cancellationToken) is not null) return true;
        if (allowMissing) return false;
        throw new InvalidOperationException("Goal-ledger conversation was unavailable.");
    }

    internal async Task HoldFailedAdmissionAsync(GoalLedgerPendingWork work, CancellationToken token)
    {
        // Persisted attempts settle their own failure atomically. This fallback
        // also bounds deterministic admission failures before an attempt exists.
        // Partial progress/new evidence stay eligible; already settled holds do no work.
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, work.Owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockAsync(connection, transaction, work.Owner, work.Conversation, token, allowMissing: true)) return;
        await using var command = new NpgsqlCommand("""
            UPDATE goal_ledgers ledger SET failed_generation=@generation
            FROM execution_scopes scope
            WHERE ledger.scope_id=@scope AND scope.id=ledger.scope_id
                AND scope.owner_user_id=@owner AND scope.conversation_id=@conversation
                AND ledger.dirty_generation=@generation AND ledger.observed_generation<@generation
                AND ledger.progress_revision=@progress AND ledger.failed_generation<@generation
                AND NOT EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id=scope.conversation_id
                    AND r.status IN ('queued','running'));
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", work.Scope);
        command.Parameters.AddWithValue("owner", work.Owner);
        command.Parameters.AddWithValue("conversation", work.Conversation);
        command.Parameters.AddWithValue("generation", work.Generation);
        command.Parameters.AddWithValue("progress", work.Progress);
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    private static void Identity(NpgsqlCommand command, Guid owner, Guid conversation)
    {
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
    }
}

internal sealed class GoalLedgerAdmissionHeldException()
    : Exception("Goal analysis is held after a failure on unchanged evidence. New evidence or a goal-provider configuration change is required before retrying.");

internal sealed class GoalLedgerAdmissionDeferredException : Exception;

internal sealed record GoalLedgerCursor(DateTime At, int Kind, Guid Id, int Offset,
    int TotalCharacters = 0, string? ContentSha256 = null);

internal sealed record GoalLedgerObservationSource(Guid AttemptId, long Revision, Guid SourceMessageId,
    DateTime SourceMessageCreatedAt, GoalLedger? PreviousLedger,
    IReadOnlyList<GoalLedgerObservedEvent> Events, bool EarlierEventsOmitted)
{
    internal string SourceUserContent { get; init; } = "";
    internal GoalLedgerCursor? InputCursor { get; init; }
    internal IReadOnlyList<GoalLedgerObservedEvent> ContextEvidence { get; init; } = [];
    internal Guid ScopeId { get; init; }
    internal ProviderConfig? Provider { get; init; }
    internal PersistentGoalState? PersistentState { get; init; }
    internal long ProgressRevision { get; init; }
    internal long EvidenceEpoch { get; init; }
    internal long DirtyGeneration { get; init; }
    internal bool HasNewEvents { get; init; } = true;
    internal bool HasMoreEvents { get; init; }
}

internal sealed record GoalLedgerObservedEvent(Guid Id, string Role, string Content, DateTime CreatedAt)
{
    internal int Kind { get; init; }
    internal int Offset { get; init; }
    internal int TotalCharacters { get; init; }
    internal string? ContentSha256 { get; init; }
    internal IReadOnlyList<GoalLedgerInputSpan> Origins { get; init; } = [];
}

internal sealed record GoalLedgerInputSpan(int Start, int End, string Origin);
