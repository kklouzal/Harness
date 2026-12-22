using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Skill outcomes (schema 29): the post-run match pass over stored runs (recurrence of a Learning skill and its promotion,
/// missed opportunities with aliases that retrieval then finds, use triage and the usage-review queue, helpfulness
/// demotion), the store API's independence, dedupe and multi-user rules, and the Library's outcome and verdict routes.
/// </summary>
public sealed class SkillOutcomePostgreSqlTests
{
    private static readonly SkillDocument Measure = new("Measure DOM element bounds via playwright_inspect",
        "Reads element sizes and computed styles on a page.", "You need an element's exact size, position or computed style.",
        [], ["Open the page with playwright_page open.", "Run getBoundingClientRect and getComputedStyle through playwright_inspect evaluate.",
            "Use querySelectorAll for groups and offsetWidth for layout width."], ["A missing selector returns null."], ["Compare the measured widths."], []);

    private const string ProcedureCode =
        "[...document.querySelectorAll('.bar')].map(b => [b.getBoundingClientRect().width, getComputedStyle(b).height, b.offsetWidth])";

    private sealed record Scene(string Cs, DatabaseApplicationFactory Factory, HttpClient Client, Guid Owner, Guid Agent) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { Client.Dispose(); await Factory.DisposeAsync(); }

        internal async Task<Guid> ConversationAsync()
        {
            var conversation = Guid.NewGuid();
            await ExecuteAsync(Cs, "INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@id,@owner,@agent,'Work')",
                ("id", conversation), ("owner", Owner), ("agent", Agent));
            return conversation;
        }

        // A finished run with its user message and calls: (tool, arguments, status).
        internal async Task<(Guid Run, Guid[] Tools)> RunAsync(Guid conversation, string task, DateTimeOffset completed, params (string Tool, string Arguments, string Status)[] calls)
        {
            var run = Guid.NewGuid();
            await ExecuteAsync(Cs, """
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at,completed_at)
                    VALUES(@run,@owner,@conversation,'succeeded',@created,@created,@completed);
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,role,content,run_sequence,created_at)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,'user',@task,0,@created);
                """, ("run", run), ("owner", Owner), ("conversation", conversation), ("task", task),
                ("created", completed.AddMinutes(-5)), ("completed", completed));
            var tools = new List<Guid>();
            for (var index = 0; index < calls.Length; index++)
            {
                var (tool, arguments, status) = calls[index];
                var id = Guid.NewGuid();
                tools.Add(id);
                await ExecuteAsync(Cs, """
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,
                        provider_turn_id,provider_tool_name,provider_arguments_json,command,status,error,exit_code,requested_at,completed_at,provider_result_content)
                    VALUES(@id,@owner,@agent,@conversation,@run,@sequence,@sequence,'call-' || @sequence,gen_random_uuid(),@tool,@arguments,@tool,@status,
                        CASE WHEN @status='execution_failed' THEN 'TypeError: null' END,CASE WHEN @status='succeeded' THEN 0 END,@at,@at,'{}');
                    """, ("id", id), ("owner", Owner), ("agent", Agent), ("conversation", conversation), ("run", run),
                    ("sequence", index + 1), ("tool", tool), ("arguments", arguments), ("status", status), ("at", completed.AddMinutes(-4)));
            }
            return (run, [.. tools]);
        }

        internal Task<long> CountAsync(string sql, params (string, object)[] parameters) => ScalarAsync<long>(Cs, sql, parameters);
    }

    private static (string, string, string)[] Procedure(string extra = "") =>
    [
        ("exec", """{"command":"ls"}""", "succeeded"),
        ("playwright_page", """{"action":"open","url":"http://localhost:8080/index.html"}""", "succeeded"),
        ("playwright_inspect", JsonSerializer.Serialize(new { action = "evaluate", code = ProcedureCode + extra }), "succeeded"),
    ];

    private static async Task<Scene> SceneAsync(string name)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{name}-{Guid.NewGuid():N}", "Skill Outcomes"));
        var factory = new DatabaseApplicationFactory(cs, owner, Path.Combine(Path.GetTempPath(), $"harness-skill-outcomes-{Guid.NewGuid():N}"));
        var client = factory.CreateClient();
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO user_skill_settings(owner_user_id,mode) VALUES(@owner,'active') ON CONFLICT(owner_user_id) DO UPDATE SET mode='active';
            -- The pass reads from the start of history rather than from its first visit.
            INSERT INTO skill_curator_state(owner_user_id) VALUES(@owner);
            """, ("agent", agent), ("owner", owner.Id));
        return new(cs, factory, client, owner.Id, agent);
    }

    // A learned skill whose revision 1 was learned from the given calls, created at the given time.
    private static async Task<Guid> LearnedAsync(Scene scene, string status, Guid[] sources, DateTimeOffset created)
    {
        var skill = Guid.NewGuid();
        var body = SkillContract.Render(Measure);
        await ExecuteAsync(scene.Cs, $"""
            INSERT INTO skills(id,owner_user_id,agent_id,active_revision,status,source_key,evidence_key,activated_at)
                VALUES(@skill,@owner,@agent,1,@status,@skill::text,@skill::text,@created);
            INSERT INTO skill_revisions(skill_id,revision,evidence_key,document,body,content_hash,validation,search_vector,created_at)
                VALUES(@skill,1,@skill::text,@document::jsonb,@body,@hash,'evidence_reviewed',
                    setweight(to_tsvector('simple',@title),'A') || setweight(to_tsvector('simple',@search),'B'),@created);
            INSERT INTO skill_revision_sources(skill_id,revision,kind,source_id,content_hash)
                SELECT @skill,1,'tool',id,repeat('0',64) FROM unnest(@sources::uuid[]) id;
            """, ("skill", skill), ("owner", scene.Owner), ("agent", scene.Agent), ("status", status), ("created", created),
            ("document", JsonSerializer.Serialize(Measure, SkillContract.Json)), ("body", body), ("hash", SkillContract.HashContent(body)),
            ("title", Measure.Title), ("search", Measure.UseWhen + " " + string.Join(' ', Measure.Procedure)), ("sources", sources));
        return skill;
    }

    private static SkillMatchPass Pass(Scene scene) => new(scene.Cs, new SkillOutcomeStore(scene.Cs));

    [PostgreSqlFact]
    public async Task ALearningSkillRecursInAnotherConversationAndIsPromotedButNotFromAChannelOrItsOwnConversation()
    {
        await using var scene = await SceneAsync("skill-recurrence");
        var now = DateTimeOffset.UtcNow;
        var learnedIn = await scene.ConversationAsync();
        var source = await scene.RunAsync(learnedIn, "Measure the spectrum bars.", now.AddHours(-30), Procedure());
        var skill = await LearnedAsync(scene, "shadow", source.Tools, now.AddHours(-29));
        // The same conversation later, and a multi-user channel conversation: neither is an independent recurrence.
        await scene.RunAsync(learnedIn, "Measure them again.", now.AddHours(-2), Procedure());
        var channel = await scene.ConversationAsync();
        var account = Guid.NewGuid();
        await ExecuteAsync(scene.Cs, """
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,
                native_conversation_id,multi_user) VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',TRUE);
            """, ("account", account), ("owner", scene.Owner), ("agent", scene.Agent), ("conversation", channel));
        await scene.RunAsync(channel, "Measure the bars for us.", now.AddHours(-1.5), Procedure());
        await Pass(scene).RunOwnerAsync(scene.Owner, CancellationToken.None);
        Assert.Equal(0L, await scene.CountAsync("SELECT count(*) FROM skill_observations WHERE skill_id=@skill", ("skill", skill)));
        Assert.Equal("shadow", await ScalarAsync<string>(scene.Cs, "SELECT status FROM skills WHERE id=@skill", ("skill", skill)));
        Assert.Equal(1L, await scene.CountAsync("SELECT count(*) FROM skill_signatures WHERE skill_id=@skill", ("skill", skill)));

        // Another conversation performs it: a confirmed recurrence, and the same pass promotes the skill.
        var elsewhere = await scene.ConversationAsync();
        var recurred = await scene.RunAsync(elsewhere, "Check why the bars are clipped.", now.AddHours(-1), Procedure());
        await Pass(scene).RunOwnerAsync(scene.Owner, CancellationToken.None);
        Assert.Equal("recurrence:deterministic:hindsight", await ScalarAsync<string>(scene.Cs,
            "SELECT kind || ':' || confirmation || ':' || source FROM skill_observations WHERE skill_id=@skill AND run_id=@run",
            ("skill", skill), ("run", recurred.Run)));
        Assert.Equal("active", await ScalarAsync<string>(scene.Cs, "SELECT status FROM skills WHERE id=@skill", ("skill", skill)));
        Assert.Equal(1L, await scene.CountAsync("SELECT count(*) FROM skill_curator_events WHERE skill_id=@skill AND action='promoted'", ("skill", skill)));

        // The store API: one observation per (run, skill) whichever source reports it; same-conversation windows refused.
        var outcomes = new SkillOutcomeStore(scene.Cs);
        await ExecuteAsync(scene.Cs, "UPDATE skills SET status='shadow' WHERE id=@skill", ("skill", skill));
        Assert.False(await outcomes.RecordRecurrenceAsync(scene.Owner, skill, new("job:x", elsewhere, recurred.Run, now), "evaluator", modelConfirmed: true));
        Assert.False(await outcomes.RecordRecurrenceAsync(scene.Owner, skill, new("job:y", learnedIn, null, now), "evaluator", modelConfirmed: true));
        var third = await scene.ConversationAsync();
        Assert.True(await outcomes.RecordRecurrenceAsync(scene.Owner, skill, new("job:z", third, null, now), "evaluator", 0.4, pending: true));
        // A skill that already recurred has no candidate left to confirm.
        Assert.Empty(await outcomes.PendingRecurrencesAsync(scene.Owner));
        Assert.True(await outcomes.RecordRecurrenceAsync(scene.Owner, skill, new("job:z", third, null, now), "evaluator", 0.4, modelConfirmed: true));
        Assert.Equal("model", await ScalarAsync<string>(scene.Cs, "SELECT confirmation FROM skill_observations WHERE window_key='job:z'"));
    }

    [PostgreSqlFact]
    public async Task UnassistedOccurrencesAreMissesWhoseVocabularyBecomesAliasesAndUsesAreTriaged()
    {
        await using var scene = await SceneAsync("skill-misses");
        var now = DateTimeOffset.UtcNow;
        var learnedIn = await scene.ConversationAsync();
        var source = await scene.RunAsync(learnedIn, "Measure the spectrum bars.", now.AddDays(-3), Procedure());
        var skill = await LearnedAsync(scene, "active", source.Tools, now.AddDays(-3));
        // Performed for a task worded unlike the skill: a vocabulary miss, whose words become aliases.
        var other = await scene.ConversationAsync();
        var missed = await scene.RunAsync(other, "Why does the oscilloscope gauge overflow its tile?", now.AddHours(-3), Procedure());
        // Delivered and followed, with a failure on the way: learnable; delivered and not followed: ignored.
        var followed = await scene.RunAsync(other, "Measure the bars.", now.AddHours(-2),
            [.. Procedure(), ("playwright_inspect", """{"action":"evaluate","code":"getBoundingClientRect"}""", "execution_failed")]);
        var ignored = await scene.RunAsync(other, "Rename the file.", now.AddHours(-1), ("exec", """{"command":"mv a b"}""", "succeeded"));
        var outcomes = new SkillOutcomeStore(scene.Cs);
        foreach (var run in new[] { followed.Run, ignored.Run })
            Assert.NotNull(await outcomes.RecordUsageAsync(scene.Owner, new SkillUsage(skill, 1, SkillTrigger.Task,
                SkillWindow.ForRun(run, other, now), 0)));
        await Pass(scene).RunOwnerAsync(scene.Owner, CancellationToken.None);

        Assert.Equal("vocabulary", await ScalarAsync<string>(scene.Cs,
            "SELECT cause FROM skill_observations WHERE skill_id=@skill AND kind='missed' AND run_id=@run", ("skill", skill), ("run", missed.Run)));
        var aliases = await ScalarAsync<string>(scene.Cs, "SELECT string_agg(term,',' ORDER BY term) FROM skill_aliases WHERE skill_id=@skill", ("skill", skill));
        Assert.Contains("oscilloscope", aliases, StringComparison.Ordinal);
        // Retrieval now finds the skill by those words.
        var found = await new SkillStore(scene.Cs).LookupAsync(scene.Owner, scene.Agent, "oscilloscope gauge overflow");
        Assert.Contains(found, item => item.Id == skill);
        Assert.Equal("learnable,ignored", await ScalarAsync<string>(scene.Cs, """
            SELECT string_agg(triage,',' ORDER BY delivered_at DESC, run_id=@ignored) FROM (SELECT triage,delivered_at,run_id FROM skill_uses WHERE skill_id=@skill) u
            """, ("skill", skill), ("ignored", ignored.Run)) is var triage && triage.Split(',').Order().SequenceEqual(["ignored", "learnable"]) ? "learnable,ignored" : triage);
        Assert.Equal(1L, await scene.CountAsync("SELECT count(*) FROM skill_usage_reviews WHERE skill_id=@skill AND status='queued'", ("skill", skill)));

        // A run read again (a restart before the cursor advanced) changes nothing: its delivered skill is still a use, not a miss.
        await ExecuteAsync(scene.Cs, "UPDATE skill_curator_state SET hindsight_cursor_at=NULL,hindsight_cursor_run=NULL WHERE owner_user_id=@owner", ("owner", scene.Owner));
        await Pass(scene).RunOwnerAsync(scene.Owner, CancellationToken.None);
        Assert.Equal(0L, await scene.CountAsync("SELECT count(*) FROM skill_observations WHERE kind='missed' AND run_id=ANY(@runs)",
            ("runs", new[] { followed.Run, ignored.Run })));
        Assert.Equal(1L, await scene.CountAsync("SELECT count(*) FROM skill_usage_reviews WHERE skill_id=@skill", ("skill", skill)));

        // The Library's numbers and report.
        var report = await scene.Client.GetFromJsonAsync<JsonElement>("/api/skills/outcomes");
        var row = report.GetProperty("skills").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == skill);
        Assert.Equal((2, 1, 1, 1), (row.GetProperty("uses").GetInt32(), row.GetProperty("learnable").GetInt32(),
            row.GetProperty("ignored").GetInt32(), row.GetProperty("missed").GetInt32()));
        Assert.Equal(1, report.GetProperty("report").GetProperty("missesByCause").GetProperty("vocabulary").GetInt32());
        Assert.Equal(0, report.GetProperty("report").GetProperty("providerCallsAdded").GetInt32());

        // Four more ignored uses: five evaluated, four of five ignored → back to Learning.
        for (var index = 0; index < 4; index++)
        {
            var run = await scene.RunAsync(other, "Rename another file.", now.AddMinutes(-50 + index), ("exec", """{"command":"mv c d"}""", "succeeded"));
            await outcomes.RecordUsageAsync(scene.Owner, new SkillUsage(skill, 1, SkillTrigger.Task, SkillWindow.ForRun(run.Run, other, now), 0));
        }
        await Pass(scene).RunOwnerAsync(scene.Owner, CancellationToken.None);
        Assert.Equal("shadow", await ScalarAsync<string>(scene.Cs, "SELECT status FROM skills WHERE id=@skill", ("skill", skill)));
        Assert.Equal(1L, await scene.CountAsync("SELECT count(*) FROM skill_curator_events WHERE skill_id=@skill AND action='demoted'", ("skill", skill)));
    }

    [PostgreSqlFact]
    public async Task NotHelpfulSendsAnActiveLearnedSkillBackToLearningAndAliasesAreBounded()
    {
        await using var scene = await SceneAsync("skill-verdict");
        var conversation = await scene.ConversationAsync();
        var source = await scene.RunAsync(conversation, "Measure.", DateTimeOffset.UtcNow.AddDays(-1), Procedure());
        var skill = await LearnedAsync(scene, "active", source.Tools, DateTimeOffset.UtcNow.AddDays(-1));
        using (var invalid = await scene.Client.PutAsJsonAsync($"/api/skills/{skill}/verdict", new { verdict = "meh" }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var response = await scene.Client.PutAsJsonAsync($"/api/skills/{skill}/verdict", new { verdict = "not_helpful" }))
            Assert.Equal("shadow", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        using (var missing = await scene.Client.PutAsJsonAsync($"/api/skills/{Guid.NewGuid()}/verdict", new { verdict = "keep" }))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        // Activating it again withdraws the verdict.
        Assert.Equal(SkillActivationOutcome.Activated, await new SkillStore(scene.Cs).ActivateAsync(scene.Owner, null, skill, 1));
        Assert.True(await ScalarAsync<bool>(scene.Cs, "SELECT owner_verdict IS NULL AND owner_verdict_at IS NULL AND status='active' FROM skills WHERE id=@skill", ("skill", skill)));
        var outcomes = new SkillOutcomeStore(scene.Cs);
        Assert.Equal(SkillOutcomeStore.MaximumAliases, await outcomes.AddAliasesAsync(scene.Owner, skill,
            Enumerable.Range(0, 40).Select(index => $"word{index}").Append("Not A Word").Append("ab")));
        Assert.Equal(0, await outcomes.AddAliasesAsync(scene.Owner, skill, ["another"]));
        Assert.Equal(SkillOutcomeStore.MaximumAliases, (int)await scene.CountAsync("SELECT count(*) FROM skill_aliases WHERE skill_id=@skill", ("skill", skill)));
    }

    // A lookup returns the whole procedure, so its stored result is longer than the projection the matcher reads of a call.
    // Only the user's own next message corrects a use: a turn Harness opened in between says nothing about the method.
    [PostgreSqlFact]
    public async Task ALookupOfALongSkillIsAUseAndOnlyTheUsersOwnMessageCorrectsIt()
    {
        await using var scene = await SceneAsync("skill-lookup-use");
        var now = DateTimeOffset.UtcNow;
        var source = await scene.RunAsync(await scene.ConversationAsync(), "Measure the spectrum bars.", now.AddDays(-3), Procedure());
        var skill = await LearnedAsync(scene, "active", source.Tools, now.AddDays(-3));
        var stored = new StoredSkill(skill, 1, new string('0', 64), Measure, SkillContract.Render(Measure) + new string('x', 4000), "evidence_reviewed");
        async Task<Guid> LookedUpAsync(Guid conversation, DateTimeOffset at)
        {
            var run = await scene.RunAsync(conversation, "Measure the bars.", at,
                [(SkillLookupTool.Name, """{"query":"element bounds"}""", "succeeded"), .. Procedure()]);
            await ExecuteAsync(scene.Cs, "UPDATE tool_executions SET provider_result_content=@result WHERE id=@id",
                ("result", SkillLookupTool.Result("matched", [stored])), ("id", run.Tools[0]));
            return run.Run;
        }
        var continued = await scene.ConversationAsync();
        var clean = await LookedUpAsync(continued, now.AddHours(-5));
        var wake = await scene.RunAsync(continued, "Do not start another job; always read its output instead.", now.AddHours(-4));
        await ExecuteAsync(scene.Cs, "UPDATE runs SET request_id='wake:cron-result:' || id WHERE id=@run", ("run", wake.Run));
        await scene.RunAsync(continued, "Thanks, that is all.", now.AddHours(-3));
        var answered = await scene.ConversationAsync();
        var corrected = await LookedUpAsync(answered, now.AddHours(-2));
        await scene.RunAsync(answered, "No, never use offsetWidth for that.", now.AddHours(-1));

        await Pass(scene).RunOwnerAsync(scene.Owner, CancellationToken.None);

        foreach (var (run, triage) in new[] { (clean, "clean"), (corrected, "learnable") })
            Assert.Equal("lookup:" + triage, await ScalarAsync<string>(scene.Cs,
                "SELECT trigger || ':' || triage FROM skill_uses WHERE skill_id=@skill AND run_id=@run", ("skill", skill), ("run", run)));
        Assert.Equal(0L, await scene.CountAsync("SELECT count(*) FROM skill_observations WHERE skill_id=@skill AND kind='missed'", ("skill", skill)));
    }

    [PostgreSqlFact]
    public async Task ADemotedSkillsNewCandidatesAreAskedAgainButNotThoseOfASkillTheOwnerFoundNotHelpful()
    {
        await using var scene = await SceneAsync("skill-demoted");
        var now = DateTimeOffset.UtcNow;
        var source = await scene.RunAsync(await scene.ConversationAsync(), "Measure the spectrum bars.", now.AddDays(-9), Procedure());
        var skill = await LearnedAsync(scene, "shadow", source.Tools, now.AddDays(-9));
        var outcomes = new SkillOutcomeStore(scene.Cs);
        async Task RecurAsync(string key, DateTimeOffset at, bool pending) => Assert.True(await outcomes.RecordRecurrenceAsync(scene.Owner, skill,
            new(key, await scene.ConversationAsync(), null, at), "hindsight", 0.4, pending: pending));
        // It recurred, was promoted, and was demoted since: what counted then, asked or not, does not count now.
        await RecurAsync("run:first", now.AddDays(-8), pending: false);
        await RecurAsync("run:unasked", now.AddDays(-7), pending: true);
        await ExecuteAsync(scene.Cs, """
            INSERT INTO skill_curator_events(id,owner_user_id,skill_id,action,reason,at) VALUES(gen_random_uuid(),@owner,@skill,'demoted','ignored',@at)
            """, ("owner", scene.Owner), ("skill", skill), ("at", now.AddDays(-5)));
        Assert.Empty(await outcomes.PendingRecurrencesAsync(scene.Owner));

        await RecurAsync("run:since", now.AddDays(-1), pending: true);
        Assert.Equal("run:since", Assert.Single(await outcomes.PendingRecurrencesAsync(scene.Owner)).Window.Key);

        await ExecuteAsync(scene.Cs, "UPDATE skills SET owner_verdict='not_helpful',owner_verdict_at=clock_timestamp() WHERE id=@skill", ("skill", skill));
        Assert.Empty(await outcomes.PendingRecurrencesAsync(scene.Owner));
    }

    // The retention sweep retires a Learning skill that did not recur within 30 days of its start there, so a verdict that
    // sends a long active one back starts those 30 days.
    [PostgreSqlFact]
    public async Task NotHelpfulStartsTheLearningPeriodOfALongActiveSkill()
    {
        await using var scene = await SceneAsync("skill-verdict-period");
        var longAgo = DateTimeOffset.UtcNow.AddDays(-60);
        var source = await scene.RunAsync(await scene.ConversationAsync(), "Measure.", longAgo, Procedure());
        var skill = await LearnedAsync(scene, "active", source.Tools, longAgo);
        await ExecuteAsync(scene.Cs, """
            UPDATE user_skill_settings SET updated_at=@at WHERE owner_user_id=@owner;
            UPDATE skills SET last_used_at=clock_timestamp()-interval '1 day' WHERE id=@skill;
            """, ("at", longAgo), ("owner", scene.Owner), ("skill", skill));
        using (var response = await scene.Client.PutAsJsonAsync($"/api/skills/{skill}/verdict", new { verdict = "not_helpful" }))
            Assert.Equal("shadow", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        await new SkillStore(scene.Cs).RetireInactiveAsync(CancellationToken.None);
        Assert.Equal("shadow", await ScalarAsync<string>(scene.Cs, "SELECT status FROM skills WHERE id=@skill", ("skill", skill)));

        await ExecuteAsync(scene.Cs, "UPDATE skills SET activated_at=@at WHERE id=@skill", ("at", longAgo), ("skill", skill));
        await new SkillStore(scene.Cs).RetireInactiveAsync(CancellationToken.None);
        Assert.Equal("retired", await ScalarAsync<string>(scene.Cs, "SELECT status FROM skills WHERE id=@skill", ("skill", skill)));
    }
}
