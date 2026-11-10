using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static string CaptureArguments() =>
        "{\"binding_id\":\"11111111-1111-4111-8111-111111111111\",\"user_id\":\"person\",\"publication_id\":\"screen\",\"mode\":\"image\"}";

    private sealed class WorkerCloakTools : ICloakToolService
    {
        internal bool Bound { get; set; }
        internal int ExecutionCalls { get; private set; }
        internal Func<CloakToolArguments, CancellationToken, Task<HarnessToolResult>>? Execute { get; set; }
        public Task<bool> IsBoundAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) => Task.FromResult(Bound);
        public Task<HarnessToolResult> ExecuteAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId,
            string workspace, string toolName, CloakToolArguments arguments, bool supportsImages, bool supportsVideos, bool supportsAudio,
            CancellationToken cancellationToken)
        {
            ExecutionCalls++;
            if (!Bound) throw new InvalidOperationException("The Cloak binding ended before capture.");
            return Execute?.Invoke(arguments, cancellationToken) ?? Task.FromResult(new HarnessToolResult("{\"users\":[]}", true));
        }
    }

    private sealed class CloakPromptMetrics : IProviderPromptMetricsCapability
    {
        internal List<IReadOnlyList<HarnessToolDefinition>> Catalogs { get; } = [];
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) => throw new InvalidOperationException("Selected tools required.");
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options,
            CancellationToken cancellationToken)
        {
            Catalogs.Add(tools);
            return Task.FromResult(100);
        }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 10_000),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new InvalidOperationException("No auxiliary completion in this fixture.");
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCloakToolsCases
    {
        [PostgreSqlFact]
        public async Task CompactionConfigurationSnapshotIncludesActualCloakEligibility()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var before = await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, claim.ProviderId, TestContext.Current.CancellationToken);
                Assert.False(before.CloakBound);
                var accountId = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand("""
                    INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state,enabled)
                    VALUES(@account,@owner,'Cloak guard','cloak','authenticated',TRUE);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,
                        display_name,conversation_kind,native_conversation_id)
                    VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Guard route','direct','remote-route');
                    """, connection))
                {
                    command.Parameters.AddWithValue("account", accountId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("agent", fixture.AgentId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }
                var observationFloor = await ChannelNativeAvailability.ReadObservedAtFloorAsync(fixture.ConnectionString,
                    accountId, TestContext.Current.CancellationToken);
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    await ChannelNativeAvailability.ApplyCompleteBindingObservationAsync(connection, transaction,
                        fixture.UserId, accountId, null, "remote-route", null, true, null,
                        observationFloor?.AddTicks(10) ?? DateTime.UtcNow, TestContext.Current.CancellationToken);
                    await transaction.CommitAsync();
                }
                var bound = await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, claim.ProviderId, TestContext.Current.CancellationToken);
                Assert.True(bound.CloakBound);
                Assert.NotEqual(before.Fingerprint, bound.Fingerprint);
                await using (var command = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=FALSE,revision=revision+1 WHERE id=@account", connection))
                {
                    command.Parameters.AddWithValue("account", accountId);
                    await command.ExecuteNonQueryAsync();
                }
                var unbound = await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, claim.ProviderId, TestContext.Current.CancellationToken);
                Assert.False(unbound.CloakBound);
                Assert.NotEqual(bound.Fingerprint, unbound.Fingerprint);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CloakCatalogRefreshesForCountingDispatchAndTransientImageDelivery()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var service = new WorkerCloakTools();
                var metrics = new CloakPromptMetrics();
                var workspace = Workspace(fixture);
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "cloak-test.png"),
                    GeneratedImageSanitizerTests.CreatePng(false));
                service.Execute = async (_, token) =>
                {
                    var visual = await MediaViewTool.ReadAsync("cloak-test.png", workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                        true, false, token);
                    service.Bound = false;
                    return visual;
                };
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    step++;
                    Assert.Same(request.Tools, metrics.Catalogs.Last());
                    if (step == 1)
                    {
                        Assert.Same(HarnessToolCatalog.All, request.Tools);
                        service.Bound = true;
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("files", FileTools.ListName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    }
                    if (step == 2)
                    {
                        Assert.Same(HarnessToolCatalog.ForConversation(false, true, false), request.Tools);
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("capture", CloakTools.CaptureName, CaptureArguments())], new(null, null, null), HarnessFinishReason.ToolCalls));
                    }
                    Assert.Same(HarnessToolCatalog.All, request.Tools);
                    if (step == 3)
                    {
                        Assert.Single(request.Messages, message => message.Image is not null);
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("stale", CloakTools.StreamsName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    }
                    Assert.Equal(4, step);
                    Assert.All(request.Messages, message => Assert.Null(message.Image));
                    Assert.Contains(request.Messages, message => message.ToolCallId == "stale"
                        && message.Content!.Contains("not currently bound", StringComparison.Ordinal));
                    return Task.FromResult(new HarnessTurnResult(null, null, "Captured visual observations; binding has ended.", null,
                        [], new(null, null, null), HarnessFinishReason.Completed));
                }, supportsImageToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), cloakTools: service);
                Assert.Equal(4, step);
                Assert.Equal(1, service.ExecutionCalls);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT tool.status, preview.media_type, tool.provider_result_content
                    FROM tool_executions tool LEFT JOIN tool_media_previews preview ON preview.tool_execution_id=tool.id
                    WHERE tool.run_id=@run AND tool.provider_tool_name='cloak_capture';
                    """, connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.Equal("image/png", reader.GetString(1));
                Assert.DoesNotContain("base64", reader.GetString(2));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task NativeCloakAdvertisementKeepsRuntimeReauthorizationAndMatchingFailedReceipt()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var service = new WorkerCloakTools { Bound = true };
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    Assert.Same(HarnessToolCatalog.ForConversation(false, true, false), request.Tools);
                    var lookup = await request.OrderedToolCallback!(new(new("lookup", CloakTools.UserName, "{\"query\":\"Alice\"}"), []), token);
                    Assert.True(lookup.Success);
                    service.Bound = false;
                    var stale = await request.OrderedToolCallback(new(new("stale-capture", CloakTools.CaptureName, CaptureArguments()), []), token);
                    Assert.False(stale.Success);
                    Assert.Contains("binding ended", stale.Content);
                    Assert.Null(stale.Image);
                    return new HarnessTurnResult("cloak-thread", "cloak-turn", "Cloak binding ended before capture.", null,
                        [], new(null, null, null), HarnessFinishReason.Completed);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    cloakTools: service);
                Assert.Equal(2, service.ExecutionCalls);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status, provider_result_content FROM tool_executions
                    WHERE run_id=@run AND provider_call_id='stale-capture';
                    """, connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("execution_failed", reader.GetString(0));
                Assert.Contains("binding ended", reader.GetString(1));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
