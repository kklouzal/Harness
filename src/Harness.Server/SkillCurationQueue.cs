using Npgsql;

/// <summary>
/// The model work the post-run pass leaves for skill learning (round 14 design, sections 3, 4 and 6), queued as skill-learning
/// jobs once per maintenance pass, right after <see cref="SkillMatchPass"/> in the storage sweep. The jobs run in
/// <see cref="SkillLearningWorker"/> behind the background load gate with the owner's skill-learning provider; queueing
/// makes no model call. Per owner and pass:
/// - one usage review per skill over its queued learnable uses and its unassisted occurrences with a failed step (the
///   only source of refinements), from one conversation scope at a time;
/// - one recurrence confirmation per Learning skill with a candidate (SkillOutcomeStore.PendingRecurrencesAsync);
/// - one duplicate confirmation per reported near-duplicate pair.
/// A scope holds one job in progress at a time, so work a busy scope cannot take now is queued on a later pass.
/// </summary>
internal sealed class SkillCurationQueue(string connectionString, SkillOutcomeStore outcomes, SkillLearningStore learning)
{
    internal SkillCurationQueue(IConfiguration configuration, SkillOutcomeStore outcomes, SkillLearningStore learning) : this(
        configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing."),
        outcomes, learning)
    { }

    // Runs one usage review reads (their sources share the evidence byte bound).
    internal const int RunsPerReview = 4;
    // Unassisted occurrences older than this are not reviewed (their evidence is usually past retention by then).
    internal const int OccurrenceDays = 30;

    private readonly OwnerRotation _rotation = new();

    internal async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var queued = 0;
        foreach (var owner in _rotation.Order(await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken)))
        {
            _rotation.Served(owner);
            queued += await RunOwnerAsync(owner, cancellationToken);
        }
        return queued;
    }

    internal async Task<int> RunOwnerAsync(Guid owner, CancellationToken cancellationToken)
    {
        if (await ModeAsync(owner, cancellationToken) == SkillMode.Disabled) return 0;
        var queued = 0;
        foreach (var group in (await LearnableAsync(owner, cancellationToken)).GroupBy(item => item.Skill))
            if (await QueueUsageReviewAsync(owner, group.Key, group.ToArray(), cancellationToken)) queued++;
        foreach (var (skill, window, score) in await outcomes.PendingRecurrencesAsync(owner, cancellationToken: cancellationToken))
        {
            if (await CurrentRevisionAsync(owner, skill, cancellationToken) is not { } revision) continue;
            // A skill's candidates are asked best first, one at a time, so a candidate that cannot be decided is dropped
            // rather than left to hold back the next: its run is gone, its question already ended without a decision (a
            // failed or stale job), or none of its run's messages and calls can be read any more.
            var scope = window.RunId is { } run ? await learning.RunScopeAsync(owner, run, cancellationToken) : null;
            if (scope is null)
            {
                await outcomes.DiscardRecurrenceCandidateAsync(owner, skill, window.Key, cancellationToken);
                continue;
            }
            var confirm = new SkillConfirmation(SkillConfirmation.Recurrence, skill, revision, window.Key, window.RunId, window.ConversationId, window.At, score);
            var (asked, inProgress) = await learning.ConfirmationAskedAsync(owner, confirm, cancellationToken);
            if (inProgress) continue;
            var sources = asked ? [] : await learning.RunSourcesAsync(owner, scope.Value, [window.RunId!.Value], [], cancellationToken);
            if (sources.Count == 0)
            {
                await outcomes.DiscardRecurrenceCandidateAsync(owner, skill, window.Key, cancellationToken);
                continue;
            }
            if (await learning.CreateConfirmationJobAsync(owner, scope.Value, sources.Select(item => item.Source).ToArray(), confirm, cancellationToken) is not null) queued++;
        }
        foreach (var (newer, newerRevision, keeper, keeperRevision) in await outcomes.UnresolvedDuplicatesAsync(owner, cancellationToken: cancellationToken))
        {
            if ((await learning.SkillScopeAsync(owner, newer, newerRevision, cancellationToken)
                ?? await learning.SkillScopeAsync(owner, keeper, keeperRevision, cancellationToken)) is not { } scope) continue;
            var confirm = new SkillConfirmation(SkillConfirmation.Duplicate, newer, newerRevision, OtherSkillId: keeper, OtherRevision: keeperRevision);
            if (await learning.CreateConfirmationJobAsync(owner, scope, [], confirm, cancellationToken) is not null) queued++;
        }
        return queued;
    }

    // A learnable item: a queued use (UseId) or an unassisted occurrence with a failed step (UseId null), with its run's
    // scope, the reason the triage gave, and the user message after its run (a correction's evidence).
    internal sealed record Learnable(Guid Skill, int Revision, Guid? UseId, Guid Run, Guid Scope, string Reason, DateTimeOffset At, Guid? NextUserMessage);

    // A triage reason as a usage-review kind (SkillMatchPass names them; SkillUsageReview.UseKinds).
    internal static string Kind(string reason) => reason switch
    {
        "correction after use" => "correction",
        "pitfall hit after delivery" => "pitfall_hit",
        "failed step while following" or "failed step without the skill" => "failed_step",
        _ => "deviation",
    };

    // One review per skill: the scope of its oldest item, at most RunsPerReview of that scope's runs; every use whose run
    // reached the review's sources is marked reviewed (the rest stay queued).
    private async Task<bool> QueueUsageReviewAsync(Guid owner, Guid skill, IReadOnlyList<Learnable> items, CancellationToken cancellationToken)
    {
        var scope = items.MinBy(item => item.At)!.Scope;
        var chosen = items.Where(item => item.Scope == scope).OrderBy(item => item.At).ToArray();
        var runs = chosen.Select(item => item.Run).Distinct().Take(RunsPerReview).ToArray();
        chosen = chosen.Where(item => runs.Contains(item.Run)).ToArray();
        var extra = chosen.Where(item => Kind(item.Reason) == "correction" && item.NextUserMessage is not null).Select(item => item.NextUserMessage!.Value).Distinct().ToArray();
        var sources = await learning.RunSourcesAsync(owner, scope, runs, extra, cancellationToken);
        var uses = new List<SkillUse>();
        var included = new List<Learnable>();
        foreach (var item in chosen)
        {
            var refs = sources.Where(source => source.Run == item.Run || source.Source.Id == item.NextUserMessage && Kind(item.Reason) == "correction")
                .Select(source => source.Source.Id.ToString("D")).Distinct().Take(SkillLearningContract.MaxEvidenceRefs).ToArray();
            if (refs.Length == 0) continue;
            uses.Add(new SkillUse(Kind(item.Reason), refs));
            included.Add(item);
        }
        if (uses.Count == 0) return false;
        var batch = new SkillUsageBatch(skill, items[0].Revision, uses.ToArray(), included.Select(item => item.Run).Distinct().ToArray());
        if (await learning.CreateUsageReviewJobAsync(owner, scope, sources.Select(item => item.Source).ToArray(), batch, cancellationToken) is null) return false;
        var reviewed = included.Where(item => item.UseId is not null).Select(item => item.UseId!.Value).ToArray();
        if (reviewed.Length > 0) await outcomes.CompleteReviewsAsync(owner, reviewed, cancellationToken);
        return true;
    }

    // Queued learnable uses and unassisted occurrences with failures not yet in a review, of current learned skills, at
    // their current revision, oldest first. A run with nothing left to read (rewound, or its evidence retired) is passed
    // over: as the oldest item it would choose a scope with no evidence and hold back every later one of its skill.
    private async Task<IReadOnlyList<Learnable>> LearnableAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            WITH items AS (
                SELECT u.skill_id,u.id AS use_id,u.run_id,q.reason,q.enqueued_at AS at FROM skill_usage_reviews q JOIN skill_uses u ON u.id=q.use_id
                WHERE q.owner_user_id=@owner AND q.status='queued' AND u.run_id IS NOT NULL
                UNION ALL
                SELECT o.skill_id,NULL,o.run_id,'failed step without the skill',o.observed_at FROM skill_observations o
                WHERE o.owner_user_id=@owner AND o.kind='procedure' AND o.delivered IS FALSE AND o.errors>0 AND o.run_id IS NOT NULL
                  AND o.observed_at>=clock_timestamp()-make_interval(days=>@days)
                  AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs j JOIN runs jr ON jr.execution_scope_id=j.scope_id AND jr.id=o.run_id
                      WHERE j.state->'Usage'->>'SkillId'=o.skill_id::text AND j.state->'Usage'->'Runs' @> jsonb_build_array(o.run_id::text)))
            SELECT i.skill_id,s.active_revision,i.use_id,i.run_id,r.execution_scope_id,i.reason,i.at,
                {SkillMatchPass.NextUserMessageSql("message.id")}
            FROM items i JOIN skills s ON s.id=i.skill_id AND s.owner_user_id=@owner AND s.origin='learned' AND s.status IN ('active','shadow')
                AND s.active_revision IS NOT NULL
            JOIN runs r ON r.id=i.run_id AND r.owner_user_id=@owner
            WHERE {SkillLearningStore.RunReadableSql("r")}
            ORDER BY i.at,i.run_id LIMIT 400;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("days", OccurrenceDays);
        var result = new List<Learnable>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4),
                reader.GetString(5), reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetGuid(7)));
        return result;
    }

    private async Task<int?> CurrentRevisionAsync(Guid owner, Guid skill, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT active_revision FROM skills WHERE id=@skill AND owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("skill", skill); command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) as int?;
    }

    private async Task<SkillMode> ModeAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        return SkillStore.ParseMode(await command.ExecuteScalarAsync(cancellationToken) as string);
    }
}
