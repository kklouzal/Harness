using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private const string InstructionsBaseline = "[Harness project instructions]\n";
    private const string InstructionsUpdate = "[Harness project instructions updated]\n";

    // The child catalog differs from HarnessToolCatalog.All; counts are fixed.
    private sealed class ChildPromptMetrics : IProviderPromptMetricsCapability
    {
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools,
            HarnessPromptMeasurementOptions options, CancellationToken cancellationToken)
        {
            Assert.DoesNotContain(tools, tool => tool.Name == SubagentTools.SubagentName);
            return CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken);
        }

        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider,
            CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(
                new ProviderContextCapability(ProviderContextState.Available, 1_000),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) => Task.FromResult(100);

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static bool Contains(HarnessMessage message, string text) =>
        message.Content?.Contains(text, StringComparison.Ordinal) == true;

    private static async Task<List<(Guid RunId, string Window)>> ReadInstructionFramesAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT f.run_id, f.window_key FROM project_instruction_frames f
            JOIN runs r ON r.id=f.run_id WHERE r.conversation_id=@conversation ORDER BY f.created_at
            """, connection);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        var frames = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) frames.Add((reader.GetGuid(0), reader.GetString(1)));
        return frames;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerProjectInstructionCases
    {
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ProjectInstructionsAreDeliveredOnceAndChangesArriveAsUpdatesWithoutRewritingContext(bool systemRole)
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = StatusRunExecutor(observed);
                var metrics = new RuntimeStatusPromptMetrics();
                var capability = new RuntimeStatusCapability(systemRole);
                var status = new RuntimeContextStatusService();
                var workspaceSettings = Workspace(fixture);
                var agentsFile = Path.Combine(workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "AGENTS.md");
                await File.WriteAllTextAsync(agentsFile, "Rule one.\n");
                var runs = new List<Guid> { fixture.RunId };
                async Task RunAsync()
                {
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ProviderReasoningEffort = "high" };
                    Assert.Equal(runs[^1], claim.Id);
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics,
                        providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                        runtimeContextStatusService: status, providerRuntimeSystemMessage: capability);
                }

                await RunAsync();
                runs.Add(await InsertQueuedRunAsync(fixture, "Third user"));
                await RunAsync();
                await File.WriteAllTextAsync(agentsFile, "Rule two.\n");
                runs.Add(await InsertQueuedRunAsync(fixture, "Fourth user"));
                await RunAsync();

                Assert.Equal(6, observed.Count);
                // Every request extends the previous one: delivery never rewrites a sent prefix.
                for (var index = 1; index < observed.Count; index++)
                    AssertWirePrefix(observed[index - 1].Messages, observed[index].Messages);
                var last = observed[^1].Messages;
                var baseline = Assert.Single(last, message => Contains(message, InstructionsBaseline));
                var update = Assert.Single(last, message => Contains(message, InstructionsUpdate));
                Assert.All([baseline, update], message => Assert.Equal(HarnessMessageKind.User, message.Kind));
                Assert.EndsWith("Rule one.\n[/Harness project instructions]\n\nSecond user", baseline.Content, StringComparison.Ordinal);
                Assert.EndsWith("Rule two.\n[/Harness project instructions]\n\nFourth user", update.Content, StringComparison.Ordinal);
                Assert.DoesNotContain("Rule", Assert.Single(last, message => Contains(message, "Third user")).Content, StringComparison.Ordinal);
                // The frame renders inside the status carrier, like the live request.
                if (!systemRole) Assert.StartsWith(StatusMarker, baseline.Content, StringComparison.Ordinal);
                Assert.Equal(3, StatusCount(last));

                var frames = await ReadInstructionFramesAsync(fixture);
                Assert.Equal(new[] { runs[0], runs[2] }, frames.Select(frame => frame.RunId));
                Assert.Single(frames.Select(frame => frame.Window).Distinct());
                var state = await ReadState(fixture.ConnectionString, runs[^1], fixture.ConversationId);
                Assert.DoesNotContain(state.Messages, message => message.Contains("project instructions", StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ContextWindowChangeRedeliversProjectInstructionsAsANewBaseline()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = StatusRunExecutor(observed);
                var metrics = new RuntimeStatusPromptMetrics();
                var workspaceSettings = Workspace(fixture);
                await File.WriteAllTextAsync(Path.Combine(workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "AGENTS.md"), "Rule.\n");
                var firstClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, firstClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50));
                var firstWindow = Assert.Single(await ReadInstructionFramesAsync(fixture)).Window;
                var nextRun = await InsertQueuedRunAsync(fixture, "Third user");
                // Another model is a new context window, like an adopted compaction.
                var secondClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ProviderModel = "other-model" };
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, secondClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50));

                var carrier = Assert.Single(observed[2].Messages, message => Contains(message, "[Harness project instructions"));
                Assert.Equal("Third user", carrier.Content![^"Third user".Length..]);
                Assert.StartsWith(InstructionsBaseline, carrier.Content, StringComparison.Ordinal);
                var remaining = Assert.Single(await ReadInstructionFramesAsync(fixture));
                Assert.Equal(nextRun, remaining.RunId);
                Assert.NotEqual(firstWindow, remaining.Window);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Editing a message takes its turn back with what Harness added there, so the edited turn gets it again.
        [PostgreSqlFact]
        public async Task ATurnThatWasTakenBackIsNoDeliveryOfItsProjectInstructions()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = StatusRunExecutor(observed);
                var workspaceSettings = Workspace(fixture);
                await File.WriteAllTextAsync(Path.Combine(workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "AGENTS.md"), "Rule.\n");
                async Task RunAsync()
                {
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ProviderReasoningEffort = "high" };
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                        providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50));
                }
                await RunAsync();
                Assert.Single(observed[^1].Messages, message => Contains(message, InstructionsBaseline));

                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await TranscriptVisibility.ApplyAsync(connection, transaction, fixture.UserId, fixture.ConversationId,
                        new(Guid.NewGuid(), fixture.RunId, null, HidesTarget: true), CancellationToken.None);
                    await transaction.CommitAsync();
                }
                await InsertQueuedRunAsync(fixture, "Second user, edited");
                await RunAsync();
                var carrier = Assert.Single(observed[^1].Messages, message => Contains(message, "[Harness project instructions"));
                Assert.StartsWith(InstructionsBaseline, carrier.Content, StringComparison.Ordinal);
                Assert.EndsWith("Second user, edited", carrier.Content, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ChildRunsAndUnreadableFilesReceiveTheRootInstructionsOrADiagnostic()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var workspaceSettings = Workspace(fixture);
                var root = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var outside = Path.Combine(Path.GetTempPath(), "harness-instructions-outside-" + Guid.NewGuid().ToString("N"));
                await File.WriteAllTextAsync(outside, "outside text\n");
                File.CreateSymbolicLink(Path.Combine(root, "AGENTS.md"), outside);
                try
                {
                    // The child role shares the agent workspace and therefore its project.
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ParentConversationId = Guid.NewGuid() };
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, claim,
                        providerTurnExecutor: StatusRunExecutor(observed), providerPromptMetrics: new ChildPromptMetrics(),
                        providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50));
                }
                finally
                {
                    File.Delete(outside);
                }

                Assert.Contains(SubagentTools.SystemPrompt, observed[0].Messages[0].Content, StringComparison.Ordinal);
                var carrier = Assert.Single(observed[0].Messages, message => Contains(message, "[Harness project instructions"));
                Assert.StartsWith("[Harness project instructions unavailable]\nAGENTS.md at the workspace root was not delivered: " +
                    "it is a symbolic link", carrier.Content, StringComparison.Ordinal);
                Assert.EndsWith("\n\nSecond user", carrier.Content, StringComparison.Ordinal);
                Assert.DoesNotContain("outside text", carrier.Content, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A subagent member's run receives the project's SUBAGENTS.md in place of its AGENTS.md (docs/context.md#project-instructions).
        [PostgreSqlFact]
        public async Task MemberRunsReceiveSubagentsMdInPlaceOfAgentsMd()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var workspaceSettings = Workspace(fixture);
                var root = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "agents rules\n");
                await File.WriteAllTextAsync(Path.Combine(root, "SUBAGENTS.md"), "member rules\n");
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ParentConversationId = Guid.NewGuid() };
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, claim,
                    providerTurnExecutor: StatusRunExecutor(observed), providerPromptMetrics: new ChildPromptMetrics(),
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50));

                var carrier = Assert.Single(observed[0].Messages, message => Contains(message, "[Harness project instructions"));
                Assert.StartsWith("[Harness project instructions]\nSource: SUBAGENTS.md at the workspace root", carrier.Content, StringComparison.Ordinal);
                Assert.Contains("member rules", carrier.Content, StringComparison.Ordinal);
                Assert.DoesNotContain("agents rules", carrier.Content, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NestedInstructionsAreAppendedOncePerContextAndAgainOnlyWhenNoLongerVerbatim()
        {
            var fixture = await CreateFixture();
            try
            {
                var workspaceSettings = Workspace(fixture);
                var root = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Directory.CreateDirectory(Path.Combine(root, "pkg", "sub"));
                await File.WriteAllTextAsync(Path.Combine(root, "pkg", "AGENTS.md"), "Nested rule.\n");
                await File.WriteAllTextAsync(Path.Combine(root, "pkg", "sub", "file.txt"), "content\n");
                var results = new List<(string Call, JsonElement Result)>();
                var turn = 0;
                HarnessToolCall[][] script =
                [
                    [new("read-1", FileTools.ReadName, "{\"path\":\"pkg/sub/file.txt\"}"),
                     new("list-1", FileTools.ListName, "{\"path\":\"pkg/sub\"}")],
                    [new("read-own", FileTools.ReadName, "{\"path\":\"pkg/AGENTS.md\"}")]
                ];
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    foreach (var message in request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult)
                                 .Where(message => results.All(result => result.Call != message.ToolCallId)))
                        results.Add((message.ToolCallId!, JsonDocument.Parse(message.Content!).RootElement.Clone()));
                    var calls = turn < script.Length ? script[turn] : [];
                    turn++;
                    return Task.FromResult(calls.Length > 0
                        ? new HarnessTurnResult(null, null, null, null, calls, new(10, 1, null), HarnessFinishReason.ToolCalls)
                        : new HarnessTurnResult(null, null, $"Done {turn}", null, [], new(10, 1, null), HarnessFinishReason.Completed));
                }, ProviderTypes.LlamaCpp);
                async Task RunAsync(Guid expected, params HarnessToolCall[][] next)
                {
                    script = next;
                    turn = 0;
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    Assert.Equal(expected, claim.Id);
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                        providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50));
                }
                static bool Delivered(JsonElement result) => result.TryGetProperty(ProjectInstructions.ResultProperty, out _);

                await RunAsync(fixture.RunId, script);
                var first = results.Single(result => result.Call == "read-1").Result;
                var files = first.GetProperty(ProjectInstructions.ResultProperty).GetProperty("files");
                var file = Assert.Single(files.EnumerateArray());
                Assert.Equal("pkg/AGENTS.md", file.GetProperty("path").GetString());
                Assert.Equal("pkg/", file.GetProperty("applies_to").GetString());
                Assert.Equal("Nested rule.\n", file.GetProperty("content").GetString());
                Assert.False(file.TryGetProperty("changed", out _));
                Assert.Contains("user's project instructions",
                    first.GetProperty(ProjectInstructions.ResultProperty).GetProperty("note").GetString(), StringComparison.Ordinal);
                Assert.Equal("success", first.GetProperty("outcome").GetString());
                // The same batch and the instruction file's own read do not repeat it.
                Assert.False(Delivered(results.Single(result => result.Call == "list-1").Result));
                Assert.False(Delivered(results.Single(result => result.Call == "read-own").Result));

                // A later run replays the earlier result, so the file is already in context.
                var second = await InsertQueuedRunAsync(fixture, "Read again");
                await RunAsync(second, [new HarnessToolCall("read-2", FileTools.ReadName, "{\"path\":\"pkg/sub/file.txt\"}")]);
                Assert.False(Delivered(results.Single(result => result.Call == "read-2").Result));

                // A pair summary replaced the delivering result: deliver once more.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var summarize = new NpgsqlCommand("""
                        UPDATE tool_executions SET provider_pair_summary='Read pkg/sub/file.txt.',
                            provider_pair_summarized_at=now(), provider_pair_compacted_at=now()
                        WHERE conversation_id=@conversation AND provider_call_id='read-1'
                        """, connection);
                    summarize.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    Assert.Equal(1, await summarize.ExecuteNonQueryAsync());
                }
                var third = await InsertQueuedRunAsync(fixture, "Read after summary");
                await RunAsync(third, [new HarnessToolCall("read-3", FileTools.ReadName, "{\"path\":\"pkg/sub/file.txt\"}")]);
                Assert.True(Delivered(results.Single(result => result.Call == "read-3").Result));

                // A changed file is delivered again and marked changed.
                await File.WriteAllTextAsync(Path.Combine(root, "pkg", "AGENTS.md"), "Nested rule, revised.\n");
                var fourth = await InsertQueuedRunAsync(fixture, "Read after edit");
                await RunAsync(fourth, [new HarnessToolCall("read-4", FileTools.ListName, "{\"path\":\"pkg\"}")]);
                var changed = Assert.Single(results.Single(result => result.Call == "read-4").Result
                    .GetProperty(ProjectInstructions.ResultProperty).GetProperty("files").EnumerateArray());
                Assert.True(changed.GetProperty("changed").GetBoolean());
                Assert.Equal("Nested rule, revised.\n", changed.GetProperty("content").GetString());

                await using var verify = new NpgsqlConnection(fixture.ConnectionString);
                await verify.OpenAsync();
                await using var deliveries = new NpgsqlCommand("""
                    SELECT d.directory, te.provider_call_id FROM project_instruction_deliveries d
                    JOIN tool_executions te ON te.id=d.tool_execution_id WHERE te.conversation_id=@conversation
                    """, verify);
                deliveries.Parameters.AddWithValue("conversation", fixture.ConversationId);
                await using var reader = await deliveries.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(("pkg", "read-4"), (reader.GetString(0), reader.GetString(1)));
                Assert.False(await reader.ReadAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NativeContinuationCarriesProjectInstructionsWithoutChangingItsFingerprint()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspaceSettings = Workspace(fixture);
                var root = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "Native rule one.\n");
                Directory.CreateDirectory(Path.Combine(root, "pkg"));
                await File.WriteAllTextAsync(Path.Combine(root, "pkg", "AGENTS.md"), "Native nested rule.\n");
                await File.WriteAllTextAsync(Path.Combine(root, "pkg", "file.txt"), "content\n");
                var requests = new List<HarnessTurnRequest>();
                string? nestedResult = null;
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    requests.Add(request with { Messages = request.Messages.ToArray() });
                    if (requests.Count == 1)
                        nestedResult = (await request.OrderedToolCallback!(new(new HarnessToolCall("native-read", FileTools.ReadName,
                            "{\"path\":\"pkg/file.txt\"}"), []), cancellationToken)).Content;
                    return new HarnessTurnResult(request.ContinuationId ?? "thread-native-1", $"turn-{requests.Count}",
                        $"Answer {requests.Count}", null, [], new(5, 2, null), HarnessFinishReason.Completed);
                });
                async Task<string?> FingerprintAsync()
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT provider_continuation_fingerprint FROM execution_scopes
                        WHERE conversation_id=@conversation AND kind='ordinary'
                        """, connection);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    return (string?)await command.ExecuteScalarAsync();
                }
                async Task RunAsync()
                {
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspaceSettings, null, claim,
                        providerTurnExecutor: executor,
                        providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                }

                await RunAsync();
                var fingerprint = await FingerprintAsync();
                Assert.NotNull(fingerprint);
                await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "Native rule two.\n");
                await InsertQueuedRunAsync(fixture, "Follow up");
                await RunAsync();
                await InsertQueuedRunAsync(fixture, "Think longer");
                await ExecuteAsync(fixture.ConnectionString,
                    "UPDATE runs SET provider_reasoning_effort='high' WHERE conversation_id=@id AND status='queued'", fixture.ConversationId);
                await RunAsync();

                Assert.Equal(3, requests.Count);
                Assert.Null(requests[0].ContinuationId);
                var fresh = Assert.Single(requests[0].Messages, message => Contains(message, InstructionsBaseline));
                Assert.Equal(HarnessMessageKind.User, fresh.Kind);
                Assert.Same(requests[0].Messages[^1], fresh);
                Assert.EndsWith("Native rule one.\n[/Harness project instructions]\n\nSecond user", fresh.Content, StringComparison.Ordinal);
                using (var nested = JsonDocument.Parse(nestedResult!))
                    Assert.Equal("Native nested rule.\n", nested.RootElement.GetProperty(ProjectInstructions.ResultProperty)
                        .GetProperty("files")[0].GetProperty("content").GetString());
                // Changed instructions keep the native thread: only the new input carries the update.
                Assert.Equal("thread-native-1", requests[1].ContinuationId);
                var input = Assert.Single(requests[1].Messages);
                Assert.StartsWith(InstructionsUpdate, Said(input.Content), StringComparison.Ordinal);
                Assert.EndsWith("Native rule two.\n[/Harness project instructions]\n\nFollow up", input.Content, StringComparison.Ordinal);
                // Another reasoning effort keeps the thread too, which has read them already.
                Assert.Equal("thread-native-1", requests[2].ContinuationId);
                Assert.Equal("Think longer", Said(Assert.Single(requests[2].Messages).Content));
                Assert.Equal(fingerprint, await FingerprintAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
