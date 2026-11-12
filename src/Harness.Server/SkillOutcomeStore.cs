using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>How a skill reached a run (docs/goals-and-skills.md "Delivery timing").</summary>
internal enum SkillTrigger { Task, JustInTime, Error, Attached, Lookup }

/// <summary>Deterministic triage of one use (design revision 4): clean → a success record; learnable → one batched
/// model review; ignored → counted for ranking and demotion.</summary>
internal enum SkillUseTriage { Clean, Learnable, Ignored }

/// <summary>Why a skill that fit a task in hindsight did not help it in time.</summary>
internal enum SkillMissCause { Vocabulary, Timing, Mode, Cap, NotSelected }

/// <summary>
/// The evidence a usage, miss or recurrence comes from: a stable key (one observation per skill, kind and key), its
/// conversation, the run when there is one, and when it happened. Learning windows use "job:{id}", hindsight "run:{id}".
/// </summary>
internal sealed record SkillWindow(string Key, Guid ConversationId, Guid? RunId, DateTimeOffset At)
{
    internal static SkillWindow ForRun(Guid run, Guid conversation, DateTimeOffset at) => new($"run:{run:D}", conversation, run, at);

    // A learning job's window (SkillLearningWorker's SkillWindowReference: job, conversation, sources); a window inside one
    // run is keyed by that run, so the evaluation and the post-run pass record one observation per (run, skill).
    internal static SkillWindow ForJob(Guid job, Guid conversation, Guid? run, DateTimeOffset at) => new($"job:{job:D}", conversation, run, at);
}

/// <summary>One delivery of a skill and what followed it. Outcome fields are null until the run is evaluated.</summary>
internal sealed record SkillUsage(Guid SkillId, int Revision, SkillTrigger Trigger, SkillWindow Window, int ToolIndex)
{
    internal SkillUseTriage? Triage { get; init; }
    internal bool? Followed { get; init; }
    internal bool? Corrected { get; init; }
    internal bool? PitfallHit { get; init; }
    internal int? ToolCalls { get; init; }
    internal int? Errors { get; init; }
    internal string? ReviewReason { get; init; }
}

/// <summary>One queued use of a skill a usage review reads (several per skill are reviewed together).</summary>
internal sealed record SkillUsageReviewItem(Guid UseId, Guid SkillId, int Revision, Guid? RunId, Guid ConversationId,
    DateTimeOffset DeliveredAt, int ToolIndex, string Reason);

/// <summary>
/// Schema 29 and the store of skill outcomes: procedure signatures, learned aliases, uses with their triage, the
/// usage-review queue, observations (recurrences, missed opportunities, procedures performed), owner verdicts and the
/// curator's state and events. Writes from multi-user channel conversations are ignored unless their binding allows
/// memory lookups (the memory rule: no learning effects from other people's channels).
/// </summary>
internal sealed class SkillOutcomeStore(string connectionString, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    internal SkillOutcomeStore(IConfiguration configuration) : this(configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing."))
    { }

    internal const int MaximumAliases = 24;
    internal const int MaximumAliasCharacters = 40;
    // A recurrence is independent of the windows a skill was learned from (design section 3): another conversation than
    // any of its sources, at least this long after its first revision.
    internal static readonly TimeSpan RecurrenceGap = TimeSpan.FromHours(6);

    internal const string SchemaSql = """
        ALTER TABLE skills ADD COLUMN IF NOT EXISTS owner_verdict text;
        ALTER TABLE skills ADD COLUMN IF NOT EXISTS owner_verdict_at timestamptz;
        DO $skill_verdict$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skills'::regclass AND conname='skills_owner_verdict_check') THEN
                ALTER TABLE skills ADD CONSTRAINT skills_owner_verdict_check CHECK(
                    owner_verdict IN ('keep','not_helpful') AND owner_verdict_at IS NOT NULL
                    OR owner_verdict IS NULL AND owner_verdict_at IS NULL);
            END IF;
        END $skill_verdict$;
        CREATE TABLE IF NOT EXISTS skill_signatures (
            skill_id uuid NOT NULL, revision integer NOT NULL,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            version integer NOT NULL CHECK(version > 0),
            signature jsonb NOT NULL CHECK(octet_length(signature::text) <= 16384),
            derived_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(skill_id,revision),
            FOREIGN KEY(skill_id,revision) REFERENCES skill_revisions(skill_id,revision) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS skill_aliases (
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            term text NOT NULL CHECK(term ~ '^[a-z][a-z0-9]{2,39}$'),
            source text NOT NULL CHECK(source IN ('hindsight','evaluator')),
            added_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(skill_id,term)
        );
        CREATE TABLE IF NOT EXISTS skill_uses (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            revision integer NOT NULL CHECK(revision > 0),
            run_id uuid REFERENCES runs(id) ON DELETE SET NULL,
            conversation_id uuid REFERENCES conversations(id) ON DELETE SET NULL,
            window_key text NOT NULL CHECK(char_length(window_key) BETWEEN 1 AND 200),
            trigger text NOT NULL CHECK(trigger IN ('task','just_in_time','error','attached','lookup')),
            tool_index integer NOT NULL CHECK(tool_index >= 0),
            delivered_at timestamptz NOT NULL,
            triage text CHECK(triage IN ('clean','learnable','ignored')),
            followed boolean, corrected boolean, pitfall_hit boolean,
            tool_calls integer CHECK(tool_calls >= 0), errors integer CHECK(errors >= 0),
            evaluated_at timestamptz,
            CHECK((triage IS NULL) = (evaluated_at IS NULL)),
            UNIQUE(skill_id,window_key)
        );
        CREATE INDEX IF NOT EXISTS skill_uses_owner_idx ON skill_uses(owner_user_id,delivered_at);
        CREATE INDEX IF NOT EXISTS skill_uses_pending_idx ON skill_uses(owner_user_id,run_id) WHERE evaluated_at IS NULL;
        CREATE INDEX IF NOT EXISTS skill_uses_run_idx ON skill_uses(run_id) WHERE run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS skill_uses_conversation_idx ON skill_uses(conversation_id) WHERE conversation_id IS NOT NULL;
        CREATE TABLE IF NOT EXISTS skill_usage_reviews (
            use_id uuid PRIMARY KEY REFERENCES skill_uses(id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            reason text NOT NULL CHECK(char_length(reason) BETWEEN 1 AND 200),
            status text NOT NULL DEFAULT 'queued' CHECK(status IN ('queued','reviewed')),
            enqueued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            reviewed_at timestamptz,
            CHECK((status='reviewed') = (reviewed_at IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS skill_usage_reviews_queue_idx ON skill_usage_reviews(owner_user_id,skill_id,enqueued_at) WHERE status='queued';
        CREATE TABLE IF NOT EXISTS skill_observations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            revision integer NOT NULL CHECK(revision > 0),
            kind text NOT NULL CHECK(kind IN ('recurrence','missed','procedure')),
            source text NOT NULL CHECK(source IN ('hindsight','evaluator','mining')),
            window_key text NOT NULL CHECK(char_length(window_key) BETWEEN 1 AND 200),
            run_id uuid REFERENCES runs(id) ON DELETE SET NULL,
            conversation_id uuid REFERENCES conversations(id) ON DELETE SET NULL,
            observed_at timestamptz NOT NULL,
            score real CHECK(score BETWEEN 0 AND 1),
            cause text CHECK(cause IN ('vocabulary','timing','mode','cap','not_selected')),
            confirmation text NOT NULL CHECK(confirmation IN ('pending','deterministic','model')),
            delivered boolean, tool_calls integer CHECK(tool_calls >= 0), errors integer CHECK(errors >= 0),
            CHECK((kind='missed') = (cause IS NOT NULL)),
            UNIQUE(skill_id,kind,window_key)
        );
        CREATE INDEX IF NOT EXISTS skill_observations_owner_idx ON skill_observations(owner_user_id,kind,observed_at);
        CREATE INDEX IF NOT EXISTS skill_observations_run_idx ON skill_observations(run_id) WHERE run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS skill_observations_conversation_idx ON skill_observations(conversation_id) WHERE conversation_id IS NOT NULL;
        CREATE TABLE IF NOT EXISTS skill_curator_state (
            owner_user_id uuid PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            hindsight_cursor_at timestamptz,
            hindsight_cursor_run uuid,
            curated_at timestamptz,
            provider_calls_day date,
            provider_calls integer NOT NULL DEFAULT 0 CHECK(provider_calls >= 0)
        );
        CREATE TABLE IF NOT EXISTS skill_curator_events (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            skill_id uuid REFERENCES skills(id) ON DELETE SET NULL,
            action text NOT NULL CHECK(action IN ('promoted','demoted','duplicate','merged','distinct','aliases','verdict')),
            reason text NOT NULL CHECK(char_length(reason) BETWEEN 1 AND 300),
            at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX IF NOT EXISTS skill_curator_events_owner_idx ON skill_curator_events(owner_user_id,at);
        CREATE INDEX IF NOT EXISTS skill_curator_events_skill_idx ON skill_curator_events(skill_id) WHERE skill_id IS NOT NULL;
        -- A skill_save request marks its scope (skill learning reads it to freeze that scope's window at once, flag 'requested').
        ALTER TABLE skill_learning_scopes ADD COLUMN IF NOT EXISTS requested_at timestamptz;
        ALTER TABLE skill_learning_scopes ADD COLUMN IF NOT EXISTS request_note text;
        DO $skill_request$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skill_learning_scopes'::regclass
                AND conname='skill_learning_scopes_request_check') THEN
                ALTER TABLE skill_learning_scopes ADD CONSTRAINT skill_learning_scopes_request_check CHECK(
                    request_note IS NULL OR requested_at IS NOT NULL AND char_length(request_note) BETWEEN 1 AND 2000);
            END IF;
        END $skill_request$;
        -- No learning effects from a multi-user channel conversation unless its binding allows memory lookups
        -- (MultiUserMemoryLookups): a skill's uses, misses, recurrences and aliases come from the owner's own work.
        CREATE OR REPLACE FUNCTION harness_skill_learning_excluded(p_owner uuid, p_conversation uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $body$
            SELECT harness_multi_user_conversation(p_owner,p_conversation) AND NOT COALESCE(
                (SELECT b.allow_memory_lookups FROM channel_bindings b WHERE b.conversation_id=p_conversation AND b.owner_user_id=p_owner),
                (SELECT b.allow_memory_lookups FROM channel_binding_subconversations sc JOIN channel_bindings b
                    ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                 WHERE sc.conversation_id=p_conversation AND sc.owner_user_id=p_owner),
                FALSE)
        $body$;
        """;

    internal static string TriggerName(SkillTrigger trigger) => trigger switch
    {
        SkillTrigger.Task => "task",
        SkillTrigger.JustInTime => "just_in_time",
        SkillTrigger.Error => "error",
        SkillTrigger.Attached => "attached",
        SkillTrigger.Lookup => "lookup",
        _ => throw new ArgumentOutOfRangeException(nameof(trigger)),
    };

    internal static string TriageName(SkillUseTriage triage) => triage switch
    {
        SkillUseTriage.Clean => "clean",
        SkillUseTriage.Learnable => "learnable",
        SkillUseTriage.Ignored => "ignored",
        _ => throw new ArgumentOutOfRangeException(nameof(triage)),
    };

    /// <summary>A cause by its stored name (the evaluation reports causes as text); null for an unknown one.</summary>
    internal static SkillMissCause? ParseCause(string? cause) => cause switch
    {
        "vocabulary" => SkillMissCause.Vocabulary,
        "timing" => SkillMissCause.Timing,
        "mode" => SkillMissCause.Mode,
        "cap" => SkillMissCause.Cap,
        "not_selected" => SkillMissCause.NotSelected,
        _ => null,
    };

    internal static string CauseName(SkillMissCause cause) => cause switch
    {
        SkillMissCause.Vocabulary => "vocabulary",
        SkillMissCause.Timing => "timing",
        SkillMissCause.Mode => "mode",
        SkillMissCause.Cap => "cap",
        SkillMissCause.NotSelected => "not_selected",
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    private static void Window(NpgsqlCommand command, SkillWindow window)
    {
        if (string.IsNullOrWhiteSpace(window.Key) || window.Key.Length > 200) throw new ArgumentException("Invalid skill window key.", nameof(window));
        // One observation per (run, skill) whichever source records it: a window inside a run is keyed by the run.
        command.Parameters.AddWithValue("window", window.RunId is { } run ? $"run:{run:D}" : window.Key);
        command.Parameters.AddWithValue("conversation", window.ConversationId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Uuid, (object?)window.RunId ?? DBNull.Value);
        command.Parameters.AddWithValue("at", window.At);
    }

    // The skill is the owner's, and the window's conversation is the owner's and not an excluded channel.
    private const string EligibleSql = """
        EXISTS(SELECT 1 FROM skills s WHERE s.id=@skill AND s.owner_user_id=@owner)
        AND EXISTS(SELECT 1 FROM conversations c WHERE c.id=@conversation AND c.owner_user_id=@owner)
        AND NOT harness_skill_learning_excluded(@owner,@conversation)
        AND (@run::uuid IS NULL OR EXISTS(SELECT 1 FROM runs r WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation))
        """;

    /// <summary>
    /// Records one use (a delivery, with its triage when already known). A learnable triage also queues the use for
    /// review. Repeating the same skill and window changes nothing. Returns the use's id, or null when not recorded.
    /// </summary>
    internal async Task<Guid?> RecordUsageAsync(Guid owner, SkillUsage usage, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        var id = await RecordUsageAsync(ownerDb.Connection, ownerDb.Transaction, owner, usage, cancellationToken);
        await ownerDb.Transaction.CommitAsync(cancellationToken);
        return id;
    }

    internal static async Task<Guid?> RecordUsageAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        SkillUsage usage, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO skill_uses(id,owner_user_id,skill_id,revision,run_id,conversation_id,window_key,trigger,tool_index,delivered_at,
                triage,followed,corrected,pitfall_hit,tool_calls,errors,evaluated_at)
            SELECT @id,@owner,@skill,@revision,@run,@conversation,@window,@trigger,@tool_index,@at,
                @triage,@followed,@corrected,@pitfall,@tool_calls,@errors,CASE WHEN @triage::text IS NULL THEN NULL ELSE clock_timestamp() END
            WHERE {EligibleSql}
            ON CONFLICT(skill_id,window_key) DO NOTHING RETURNING id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("skill", usage.SkillId);
        command.Parameters.AddWithValue("revision", usage.Revision);
        Window(command, usage.Window);
        command.Parameters.AddWithValue("trigger", TriggerName(usage.Trigger));
        command.Parameters.AddWithValue("tool_index", Math.Max(0, usage.ToolIndex));
        command.Parameters.AddWithValue("triage", NpgsqlDbType.Text, usage.Triage is { } triage ? TriageName(triage) : DBNull.Value);
        command.Parameters.AddWithValue("followed", NpgsqlDbType.Boolean, (object?)usage.Followed ?? DBNull.Value);
        command.Parameters.AddWithValue("corrected", NpgsqlDbType.Boolean, (object?)usage.Corrected ?? DBNull.Value);
        command.Parameters.AddWithValue("pitfall", NpgsqlDbType.Boolean, (object?)usage.PitfallHit ?? DBNull.Value);
        command.Parameters.AddWithValue("tool_calls", NpgsqlDbType.Integer, (object?)usage.ToolCalls ?? DBNull.Value);
        command.Parameters.AddWithValue("errors", NpgsqlDbType.Integer, (object?)usage.Errors ?? DBNull.Value);
        if (await command.ExecuteScalarAsync(cancellationToken) is not Guid recorded) return null;
        if (usage.Triage == SkillUseTriage.Learnable)
            await EnqueueUsageReviewAsync(connection, transaction, owner, recorded, usage.ReviewReason ?? "learnable use", cancellationToken);
        return recorded;
    }

    /// <summary>Queues a use for the next batched usage review of its skill. False when already queued or unknown.</summary>
    internal async Task<bool> EnqueueUsageReviewAsync(Guid owner, Guid useId, string reason, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        return await EnqueueUsageReviewAsync(ownerDb.Connection, null, owner, useId, reason, cancellationToken);
    }

    private static async Task<bool> EnqueueUsageReviewAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid useId, string reason, CancellationToken cancellationToken)
    {
        reason = TextBounds.BoundDiagnostic(string.IsNullOrWhiteSpace(reason) ? "learnable use" : reason.Trim(), 200);
        await using var command = new NpgsqlCommand("""
            INSERT INTO skill_usage_reviews(use_id,owner_user_id,skill_id,reason)
            SELECT u.id,u.owner_user_id,u.skill_id,@reason FROM skill_uses u WHERE u.id=@use AND u.owner_user_id=@owner
            ON CONFLICT(use_id) DO NOTHING;
            """, connection, transaction);
        command.Parameters.AddWithValue("use", useId); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("reason", reason);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// A skill fit a window in hindsight but was not delivered in time. One record per skill and window; ignored for an
    /// excluded channel conversation. Returns whether it was recorded.
    /// </summary>
    internal Task<bool> RecordMissedOpportunityAsync(Guid owner, Guid skillId, int revision, SkillWindow window, SkillMissCause cause,
        string source = "evaluator", double? score = null, CancellationToken cancellationToken = default) =>
        ObserveAsync(owner, skillId, revision, "missed", source, window, score, CauseName(cause), "deterministic", null, null, null, cancellationToken);

    /// <summary>
    /// A Learning (shadow) skill's procedure was performed again in an independent window: another conversation than its
    /// sources, at least <see cref="RecurrenceGap"/> after its first revision. Model-confirmed borderline
    /// matches pass confirmation "model". Returns whether it was recorded (false when not independent, not a shadow
    /// learned skill, repeated or excluded).
    /// </summary>
    internal Task<bool> RecordRecurrenceAsync(Guid owner, Guid shadowSkillId, SkillWindow window, string source,
        double? score = null, bool modelConfirmed = false, CancellationToken cancellationToken = default, bool pending = false) =>
        ObserveAsync(owner, shadowSkillId, null, "recurrence", source, window, score, null,
            pending ? "pending" : modelConfirmed ? "model" : "deterministic", null, null, null, cancellationToken);

    /// <summary>
    /// Recurrence candidates the matcher could not confirm on its own (a match between SkillProcedure.Candidate and
    /// Confirmed, or a thin signature), one per Learning skill that has no confirmed recurrence yet, best first: the
    /// evaluation's library-first check confirms one by calling <see cref="RecordRecurrenceAsync"/> with modelConfirmed
    /// for the same window.
    /// </summary>
    internal async Task<IReadOnlyList<(Guid SkillId, SkillWindow Window, double Score)>> PendingRecurrencesAsync(Guid owner, int limit = 20,
        CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON (o.skill_id) o.skill_id,o.window_key,o.conversation_id,o.run_id,o.observed_at,COALESCE(o.score,0)
            FROM skill_observations o JOIN skills s ON s.id=o.skill_id AND s.status='shadow'
            WHERE o.owner_user_id=@owner AND o.kind='recurrence' AND o.confirmation='pending' AND o.conversation_id IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM skill_observations c WHERE c.skill_id=o.skill_id AND c.kind='recurrence'
                  AND c.confirmation<>'pending')
            ORDER BY o.skill_id,o.score DESC,o.observed_at LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 100));
        var result = new List<(Guid, SkillWindow, double)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add((reader.GetGuid(0), new(reader.GetString(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetFieldValue<DateTimeOffset>(4)), reader.GetFloat(5)));
        return result;
    }

    /// <summary>
    /// A recurrence candidate the confirmation found not to carry out the skill's procedure: it is no observation, so its
    /// pending record goes (the run was read once; the next best candidate of the skill is confirmed next).
    /// </summary>
    internal async Task<bool> DiscardRecurrenceCandidateAsync(Guid owner, Guid skillId, string windowKey, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            DELETE FROM skill_observations WHERE owner_user_id=@owner AND skill_id=@skill AND kind='recurrence' AND window_key=@window
              AND confirmation='pending';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("skill", skillId);
        command.Parameters.AddWithValue("window", windowKey);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Promotes the owner's Learning learned skill (or every one, for null) whose confirmed recurrence came after its
    /// last demotion, in Active mode; returns whether that skill (or any) was promoted.</summary>
    internal async Task<bool> PromoteRecurredAsync(Guid owner, Guid? skillId, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        var promoted = await PromoteRecurredAsync(ownerDb.Connection, ownerDb.Transaction, owner, skillId, cancellationToken);
        await ownerDb.Transaction.CommitAsync(cancellationToken);
        return promoted.Count > 0;
    }

    // The one promotion rule, for the post-run pass and the evaluation alike.
    internal static async Task<IReadOnlyList<Guid>> PromoteRecurredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid? skillId, CancellationToken cancellationToken)
    {
        await using var promote = new NpgsqlCommand("""
            UPDATE skills s SET status='active',activated_at=clock_timestamp()
            WHERE s.owner_user_id=@owner AND (@skill::uuid IS NULL OR s.id=@skill) AND s.status='shadow' AND s.origin='learned'
              AND s.retirement_reason IS NULL AND s.owner_verdict IS DISTINCT FROM 'not_helpful'
              AND EXISTS(SELECT 1 FROM user_skill_settings settings WHERE settings.owner_user_id=@owner AND settings.mode='active')
              AND EXISTS(SELECT 1 FROM skill_observations o WHERE o.skill_id=s.id AND o.kind='recurrence' AND o.confirmation<>'pending'
                  AND o.observed_at>=COALESCE((SELECT max(e.at) FROM skill_curator_events e WHERE e.skill_id=s.id AND e.action='demoted'),'-infinity'))
            RETURNING s.id;
            """, connection, transaction);
        promote.Parameters.AddWithValue("owner", owner);
        promote.Parameters.AddWithValue("skill", NpgsqlDbType.Uuid, (object?)skillId ?? DBNull.Value);
        var promoted = new List<Guid>();
        await using (var reader = await promote.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) promoted.Add(reader.GetGuid(0));
        foreach (var skill in promoted)
            await EventAsync(connection, transaction, owner, skill, "promoted", "Its procedure recurred in an independent run.", cancellationToken);
        return promoted;
    }

    /// <summary>A skill's learned aliases, oldest first.</summary>
    internal async Task<IReadOnlyList<string>> AliasesAsync(Guid owner, Guid skillId, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT term FROM skill_aliases WHERE owner_user_id=@owner AND skill_id=@skill ORDER BY added_at,term", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("skill", skillId);
        var terms = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) terms.Add(reader.GetString(0));
        return terms;
    }

    /// <summary>
    /// Near-duplicate pairs the post-run pass reported that no confirmation has decided yet, while both skills are still
    /// current learned skills: (newer, keeper) by first revision, at their current revisions.
    /// </summary>
    internal async Task<IReadOnlyList<(Guid Newer, int NewerRevision, Guid Keeper, int KeeperRevision)>> UnresolvedDuplicatesAsync(Guid owner,
        int limit = 20, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH pairs AS (
                SELECT DISTINCT e.skill_id AS first,(substring(e.reason FROM '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'))::uuid AS second
                FROM skill_curator_events e WHERE e.owner_user_id=@owner AND e.action='duplicate' AND e.skill_id IS NOT NULL),
            current AS (
                SELECT s.id,s.active_revision,(SELECT min(created_at) FROM skill_revisions r WHERE r.skill_id=s.id) AS born FROM skills s
                WHERE s.owner_user_id=@owner AND s.origin='learned' AND s.status IN ('active','shadow') AND s.active_revision IS NOT NULL)
            SELECT CASE WHEN a.born>b.born OR a.born=b.born AND a.id>b.id THEN a.id ELSE b.id END,
                   CASE WHEN a.born>b.born OR a.born=b.born AND a.id>b.id THEN a.active_revision ELSE b.active_revision END,
                   CASE WHEN a.born>b.born OR a.born=b.born AND a.id>b.id THEN b.id ELSE a.id END,
                   CASE WHEN a.born>b.born OR a.born=b.born AND a.id>b.id THEN b.active_revision ELSE a.active_revision END
            FROM pairs p JOIN current a ON a.id=p.first JOIN current b ON b.id=p.second
            WHERE NOT EXISTS(SELECT 1 FROM skill_curator_events d WHERE d.owner_user_id=@owner AND d.action IN ('merged','distinct')
                AND (d.skill_id=p.first AND d.reason LIKE '%' || p.second::text || '%' OR d.skill_id=p.second AND d.reason LIKE '%' || p.first::text || '%'))
            ORDER BY 1,3 LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 100));
        var result = new List<(Guid, int, Guid, int)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetInt32(3)));
        return result;
    }

    /// <summary>
    /// Records a duplicate confirmation. A duplicate newer skill is retired with reason 'duplicate' (Restore in the Library
    /// brings it back) and its distinctive words become aliases of the keeper; a distinct pair is recorded so it is not asked
    /// again. False when the newer skill could not be retired now (a running run still holds it, or it changed); the pair
    /// stays undecided.
    /// </summary>
    internal async Task<bool> ResolveDuplicateAsync(Guid owner, Guid newer, Guid keeper, bool duplicate, IReadOnlyList<string> aliases,
        CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        if (!duplicate)
        {
            await EventAsync(connection, transaction, owner, newer, "distinct", $"Distinct from {keeper:D}: not a duplicate.", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        await using (var retire = new NpgsqlCommand("""
            UPDATE skills s SET active_revision=NULL,status='retired',retirement_reason='duplicate'
            WHERE s.id=@newer AND s.owner_user_id=@owner AND s.origin='learned' AND s.status IN ('active','shadow')
              AND EXISTS(SELECT 1 FROM skills k WHERE k.id=@keeper AND k.owner_user_id=@owner AND k.status IN ('active','shadow'))
              AND NOT EXISTS(SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                  WHERE d.skill_id=s.id AND r.status='running' AND r.execution_scope_id=d.scope_id);
            """, connection, transaction))
        {
            retire.Parameters.AddWithValue("newer", newer); retire.Parameters.AddWithValue("keeper", keeper);
            retire.Parameters.AddWithValue("owner", owner);
            if (await retire.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await EventAsync(connection, transaction, owner, newer, "merged", $"Retired as a duplicate of {keeper:D}.", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (aliases.Count > 0) await AddAliasesAsync(owner, keeper, aliases, "evaluator", cancellationToken);
        return true;
    }

    internal Task<bool> RecordProcedureAsync(Guid owner, Guid skillId, int revision, SkillWindow window, double score, bool delivered,
        int toolCalls, int errors, CancellationToken cancellationToken = default) =>
        ObserveAsync(owner, skillId, revision, "procedure", "hindsight", window, score, null, "deterministic", delivered, toolCalls, errors, cancellationToken);

    private async Task<bool> ObserveAsync(Guid owner, Guid skillId, int? revision, string kind, string source, SkillWindow window,
        double? score, string? cause, string confirmation, bool? delivered, int? toolCalls, int? errors, CancellationToken cancellationToken)
    {
        if (source is not ("hindsight" or "evaluator" or "mining")) throw new ArgumentOutOfRangeException(nameof(source));
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO skill_observations(id,owner_user_id,skill_id,revision,kind,source,window_key,run_id,conversation_id,observed_at,
                score,cause,confirmation,delivered,tool_calls,errors)
            SELECT @id,@owner,s.id,COALESCE(@revision,s.active_revision,(SELECT max(revision) FROM skill_revisions WHERE skill_id=s.id)),
                @kind,@source,@window,@run,@conversation,@at,@score,@cause,@confirmation,@delivered,@tool_calls,@errors
            FROM skills s WHERE s.id=@skill AND s.owner_user_id=@owner AND {EligibleSql}
              AND (@kind<>'recurrence' OR s.status='shadow' AND s.origin='learned'
                AND @at >= (SELECT min(created_at) FROM skill_revisions WHERE skill_id=s.id) + @gap
                AND NOT EXISTS(
                  SELECT 1 FROM skill_revision_sources src JOIN tool_executions t ON t.id=src.source_id AND src.kind='tool'
                  WHERE src.skill_id=s.id AND t.conversation_id=@conversation)
                AND NOT EXISTS(
                  SELECT 1 FROM skill_revision_sources src JOIN messages m ON m.id=src.source_id AND src.kind='message'
                  WHERE src.skill_id=s.id AND m.conversation_id=@conversation)
                AND NOT EXISTS(
                  SELECT 1 FROM skill_revision_sources src JOIN exec_jobs j ON j.id=src.source_id AND src.kind='job'
                  JOIN runs jr ON jr.id=j.originating_run_id
                  WHERE src.skill_id=s.id AND jr.conversation_id=@conversation))
            ON CONFLICT(skill_id,kind,window_key) DO UPDATE SET confirmation=EXCLUDED.confirmation,
                score=GREATEST(skill_observations.score,EXCLUDED.score)
                WHERE skill_observations.confirmation='pending' AND EXCLUDED.confirmation<>'pending';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("skill", skillId);
        command.Parameters.AddWithValue("revision", NpgsqlDbType.Integer, (object?)revision ?? DBNull.Value);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("source", source);
        Window(command, window);
        command.Parameters.AddWithValue("score", NpgsqlDbType.Real, score is { } value ? (float)Math.Clamp(value, 0, 1) : DBNull.Value);
        command.Parameters.AddWithValue("cause", NpgsqlDbType.Text, (object?)cause ?? DBNull.Value);
        command.Parameters.AddWithValue("confirmation", confirmation);
        command.Parameters.AddWithValue("delivered", NpgsqlDbType.Boolean, (object?)delivered ?? DBNull.Value);
        command.Parameters.AddWithValue("tool_calls", NpgsqlDbType.Integer, (object?)toolCalls ?? DBNull.Value);
        command.Parameters.AddWithValue("errors", NpgsqlDbType.Integer, (object?)errors ?? DBNull.Value);
        command.Parameters.AddWithValue("gap", RecurrenceGap);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// Adds learned aliases to a skill: lower-case words of 3 to 40 letters and digits, deduplicated, at most
    /// <see cref="MaximumAliases"/> per skill (further words are dropped, never older ones). The owner's own skills take
    /// none. Returns how many were added.
    /// </summary>
    internal async Task<int> AddAliasesAsync(Guid owner, Guid skillId, IEnumerable<string> terms, string source = "evaluator",
        CancellationToken cancellationToken = default)
    {
        if (source is not ("hindsight" or "evaluator")) throw new ArgumentOutOfRangeException(nameof(source));
        var words = terms.Select(term => term.Trim().ToLowerInvariant())
            .Where(term => term.Length is >= 3 and <= MaximumAliasCharacters && char.IsAsciiLetter(term[0]) && term.All(char.IsAsciiLetterOrDigit))
            .Distinct(StringComparer.Ordinal).Take(MaximumAliases).ToArray();
        if (words.Length == 0) return 0;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await using (var lockSkill = new NpgsqlCommand("SELECT 1 FROM skills WHERE id=@skill AND owner_user_id=@owner AND origin='learned' FOR UPDATE",
            ownerDb.Connection, ownerDb.Transaction))
        {
            lockSkill.Parameters.AddWithValue("skill", skillId); lockSkill.Parameters.AddWithValue("owner", owner);
            if (await lockSkill.ExecuteScalarAsync(cancellationToken) is null) return 0;
        }
        await using var command = new NpgsqlCommand("""
            INSERT INTO skill_aliases(skill_id,owner_user_id,term,source)
            SELECT @skill,@owner,term,@source FROM unnest(@terms::text[]) WITH ORDINALITY AS t(term,position)
            WHERE NOT EXISTS(SELECT 1 FROM skill_aliases a WHERE a.skill_id=@skill AND a.term=t.term)
            ORDER BY position
            LIMIT GREATEST(0,@maximum-(SELECT count(*) FROM skill_aliases WHERE skill_id=@skill))
            ON CONFLICT DO NOTHING;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("skill", skillId); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("source", source); command.Parameters.AddWithValue("terms", words);
        command.Parameters.AddWithValue("maximum", MaximumAliases);
        var added = await command.ExecuteNonQueryAsync(cancellationToken);
        if (added > 0) await EventAsync(ownerDb.Connection, ownerDb.Transaction, owner, skillId, "aliases",
            $"{added} alias{(added == 1 ? "" : "es")} added from a {source} miss", cancellationToken);
        await ownerDb.Transaction.CommitAsync(cancellationToken);
        return added;
    }

    internal static async Task EventAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid? skillId,
        string action, string reason, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO skill_curator_events(id,owner_user_id,skill_id,action,reason) VALUES(@id,@owner,@skill,@action,@reason);
            """, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid()); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("skill", NpgsqlDbType.Uuid, (object?)skillId ?? DBNull.Value);
        command.Parameters.AddWithValue("action", action); command.Parameters.AddWithValue("reason", TextBounds.BoundDiagnostic(reason, 300));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The queued learnable uses of one skill, oldest first, for one batched review.</summary>
    internal async Task<IReadOnlyList<SkillUsageReviewItem>> QueuedReviewsAsync(Guid owner, Guid skillId, int limit = 8,
        CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT u.id,u.skill_id,u.revision,u.run_id,u.conversation_id,u.delivered_at,u.tool_index,q.reason
            FROM skill_usage_reviews q JOIN skill_uses u ON u.id=q.use_id
            WHERE q.owner_user_id=@owner AND q.skill_id=@skill AND q.status='queued' AND u.conversation_id IS NOT NULL
            ORDER BY q.enqueued_at,q.use_id LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("skill", skillId);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 32));
        var items = new List<SkillUsageReviewItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetInt32(6), reader.GetString(7)));
        return items;
    }

    /// <summary>Marks reviewed uses done after their skill's review ran.</summary>
    internal async Task CompleteReviewsAsync(Guid owner, IReadOnlyList<Guid> useIds, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE skill_usage_reviews SET status='reviewed',reviewed_at=clock_timestamp()
            WHERE owner_user_id=@owner AND use_id=ANY(@uses) AND status='queued';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("uses", useIds.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static string Serialize(SkillSignature signature) => JsonSerializer.Serialize(signature, SignatureJson);
    internal static SkillSignature? Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<SkillSignature>(json, SignatureJson); }
        catch (JsonException) { return null; }
    }
    private static readonly JsonSerializerOptions SignatureJson = new(JsonSerializerDefaults.Web);

    internal DateTimeOffset Now => _clock.GetUtcNow();
}
