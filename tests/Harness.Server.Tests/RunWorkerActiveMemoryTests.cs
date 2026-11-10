using Npgsql;
using Xunit;
using static Harness.Server.Tests.ActiveMemoryTestSupport;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerActiveMemoryCases
    {
        // Design section 9: the note is recorded before the run's first request and every later request, in this run and the
        // next, replays it byte for byte, so each request extends the previous one; other frames wrap it; it is never message
        // content; a provider or effort switch keeps it.
        [PostgreSqlFact]
        public async Task ActiveMemoryNotesReplayByteForByteAcrossToolTurnsRunsAndEffortSwitches()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreatePrivateInstanceFixture(schema);
            var cs = fixture.ConnectionString;
            await ConfigureAsync(cs);
            var services = Create(cs);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE agents SET active_memory=TRUE, active_memory_summarize=FALSE WHERE id=@agent;
                    UPDATE messages SET content='When is the second user birthday party for Neo?' WHERE run_id=@run;
                    """, connection);
                command.Parameters.AddWithValue("agent", fixture.AgentId);
                command.Parameters.AddWithValue("run", fixture.RunId);
                await command.ExecuteNonQueryAsync();
            }
            await SetThresholdsAsync(services, cs, fixture.UserId, fixture.AgentId, Permissive);
            await new MemoryWikiStore(cs).UpsertAsync(fixture.UserId, fixture.AgentId, "pets", "Pets", "## Neo\nNeo's birthday party is on 2026-04-02.");
            await IndexPassagesAsync(services.Store);

            var observed = new List<HarnessTurnRequest>();
            var executor = StatusRunExecutor(observed);
            var workspace = Workspace(fixture);
            var first = (await RunWorker.ClaimAsync(cs))! with { ProviderReasoningEffort = "high" };
            await ExecuteClaimedRunAsync(cs, null, workspace, null, first, providerTurnExecutor: executor,
                providerPromptMetrics: new RuntimeStatusPromptMetrics(), providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50), activeMemory: services.ActiveMemory);
            var nextRun = await InsertQueuedRunAsync(fixture, "Thanks!");
            var second = (await RunWorker.ClaimAsync(cs))! with { ProviderReasoningEffort = "high" };
            await ExecuteClaimedRunAsync(cs, null, workspace, null, second, providerTurnExecutor: executor,
                providerPromptMetrics: new RuntimeStatusPromptMetrics(), providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50), activeMemory: services.ActiveMemory);

            Assert.Equal(4, observed.Count);
            const string note = "[Harness active memory]\nPets › Neo: Neo's birthday party is on 2026-04-02.\n[/Harness active memory]";
            var input = Assert.Single(observed[0].Messages, message => message.Content?.EndsWith("When is the second user birthday party for Neo?", StringComparison.Ordinal) == true);
            Assert.StartsWith(note + "\n\n", input.Content, StringComparison.Ordinal);
            for (var index = 1; index < observed.Count; index++) AssertWirePrefix(observed[index - 1].Messages, observed[index].Messages);
            // The trivial follow-up got none, and the transcript holds neither.
            Assert.Single(observed[3].Messages, message => message.Content?.Contains("[Harness active memory]", StringComparison.Ordinal) == true);
            var state = await ReadState(cs, nextRun, fixture.ConversationId);
            Assert.DoesNotContain(state.Messages, message => message.Contains("[Harness active memory]", StringComparison.Ordinal));

            // Another effort (a new frame window) still renders the note before its message.
            var third = await InsertQueuedRunAsync(fixture, "Bye now, see you.");
            var thirdClaim = (await RunWorker.ClaimAsync(cs))! with { ProviderReasoningEffort = null };
            Assert.Equal(third, thirdClaim.Id);
            await ExecuteClaimedRunAsync(cs, null, workspace, null, thirdClaim, providerTurnExecutor: executor,
                providerPromptMetrics: new RuntimeStatusPromptMetrics(), providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50), activeMemory: services.ActiveMemory);
            Assert.Contains(observed[4].Messages, message => message.Content?.StartsWith(note + "\n\n", StringComparison.Ordinal) == true);
        }
    }
}
