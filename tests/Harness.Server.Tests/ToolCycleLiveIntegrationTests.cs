using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Explicit operator opt-in. All state belongs to a new harness_test owner; the
// only real external work is the unchanged Gemma and configured TTS HTTP path.
public sealed class ToolCycleLiveIntegrationTests(ITestOutputHelper output)
{
    private const string Sentence = "The speech integration check is ready.";
    private const string Confirmation = "Speech check complete.";
    private const string Template = "ae53464bf3be25802b3a5b37def7fd89667067d7577049b3b2d74c4d8de4c6d4";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        MaxDepth = 64
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData(" 600 ")]
    [InlineData("1.5")]
    [InlineData("4294968")]
    public void DiagnosticDeadlineRequiresAnExplicitSupportedInteger(string? value) =>
        Assert.Throws<InvalidOperationException>(() => ReadDeadline(value));

    [Fact]
    public async Task OperatorDeadlineAndCapturedSettingsPreserveProductionAdmission()
    {
        Assert.Equal(TimeSpan.FromSeconds(600), ReadDeadline("600"));
        var settings = new RuntimeSettings(26_214, 900, 3_600, 3, 10_240, 10_240, 16);
        var accessor = new CapturedSettings(settings);
        Assert.Same(settings, await accessor.GetAsync());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => { _ = accessor.GetAsync(cancelled.Token); });
    }

    [Fact]
    public async Task SnapshotRejectsActualExcessBytesBeforeParsingAndKeepsTheConsumedPrefix()
    {
        var directory = Directory.CreateTempSubdirectory("harness-tool-cycle-input-");
        Exception? primary = null;
        try
        {
            var input = Path.Combine(directory.FullName, "input.json");
            var consumed = Path.Combine(directory.FullName, "consumed.json");
            await File.WriteAllBytesAsync(input, new byte[70_000]);
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadSnapshotAsync(input, consumed));
            Assert.Equal(65_537, new FileInfo(consumed).Length);
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try { directory.Delete(true); }
            catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
        }
    }

    [Fact]
    public void CaptureRetirementKeepsThePrimaryErrorAndReportsEveryCloseFailure()
    {
        var failures = new List<Exception>();
        var recording = new RecordingStream(new FailingClose("transport"), new FailingClose("capture"),
            1, static () => { }, failures.Add);
        var primary = new InvalidDataException("Actual parser failure.");
        var observed = Assert.Throws<InvalidDataException>((Action)(() =>
        {
            try { throw primary; }
            finally { recording.Dispose(); }
        }));
        Assert.Same(primary, observed);
        Assert.Equal(new[] { "transport", "capture" }, failures.Select(failure => failure.Message));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostHeaderObservationFailureRetiresTheOwnedResponseAndPreservesCleanup(bool closeFails)
    {
        var directory = Directory.CreateTempSubdirectory("harness-tool-cycle-headers-");
        Exception? primary = null;
        try
        {
            var endpoint = new Endpoint(Guid.Empty, ProviderTypes.TensorFold,
                "http://192.168.1.50:8888/v1/", "CPU boundary only", 1, default);
            var snapshot = new Snapshot(1, DateTimeOffset.UnixEpoch, "CPU boundary only", "", "", "",
                Template, endpoint, endpoint, new RuntimeSettings(1, 1, 1, 1, 512, 512, 0));
            var evidence = new Evidence(directory.FullName, snapshot, "unused");
            var content = new TrackedContent(closeFails);
            using var invoker = new HttpMessageInvoker(new RecordingHandler(evidence,
                OpenAiCompatibleContextService.HttpClientName, new HeaderFailureHandler(() =>
                {
                    var trace = Path.Combine(directory.FullName, "trace.jsonl");
                    File.Delete(trace);
                    Directory.CreateDirectory(trace); // Deterministic post-header observation IO failure.
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                })));
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://192.168.1.50:8888/health");
            var failure = await Record.ExceptionAsync(() => invoker.SendAsync(request, CancellationToken.None));
            Assert.True(content.Retired);
            if (closeFails)
            {
                var aggregate = Assert.IsType<AggregateException>(failure);
                Assert.Equal(2, aggregate.InnerExceptions.Count);
                Assert.Equal("Synthetic response retirement failure.", aggregate.InnerExceptions[1].Message);
            }
            else Assert.True(failure is IOException or UnauthorizedAccessException);
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try { directory.Delete(true); }
            catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
        }
    }

    [PostgreSqlFact]
    public Task ConfiguredGemmaWaitsForRealSpeechAndNaturallyCompletesItsToolCycle() => ExecuteCycleAsync(false);

    [PostgreSqlFact]
    public Task ConfiguredGemmaPreservesProducedReasoningAcrossItsRealToolCycle() => ExecuteCycleAsync(true);

    private async Task ExecuteCycleAsync(bool requireProducedReasoning)
    {
        var snapshotPath = Environment.GetEnvironmentVariable("HARNESS_TEST_TOOL_CYCLE_SNAPSHOT");
        if (string.IsNullOrWhiteSpace(snapshotPath))
            Assert.Skip("Set HARNESS_TEST_TOOL_CYCLE_SNAPSHOT, HARNESS_TEST_TOOL_CYCLE_REPORT_DIR and HARNESS_TEST_TOOL_CYCLE_TIMEOUT_SECONDS for the isolated real tool cycle.");
        var directory = Environment.GetEnvironmentVariable("HARNESS_TEST_TOOL_CYCLE_REPORT_DIR");
        Assert.False(string.IsNullOrWhiteSpace(directory), "An explicit new evidence directory is required.");
        var duration = ReadDeadline(Environment.GetEnvironmentVariable("HARNESS_TEST_TOOL_CYCLE_TIMEOUT_SECONDS"));
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        Assert.Equal("harness_test", new NpgsqlConnectionStringBuilder(connectionString).Database);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The owned private workspace target requires Linux.");
        Assert.False(Directory.Exists(directory), "Existing evidence must not be overwritten.");
        Directory.CreateDirectory(directory!);
        File.SetUnixFileMode(directory!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var (snapshot, consumedSnapshot) = await ReadSnapshotAsync(snapshotPath!, Path.Combine(directory!, "consumed-snapshot.json"));
        ValidateSnapshot(snapshot);
        var evidence = new Evidence(Path.GetFullPath(directory!), snapshot, connectionString);
        await evidence.SaveAsync("snapshot.json", snapshot);
        await evidence.SaveAsync("intent.json", new
        {
            scope = "harness_test unique owner, real production RunWorker core, real Gemma and TTS HTTP; no Cloak or production Harness records",
            productionSource = snapshot.HarnessSource,
            testAssemblySha256 = Hash(await File.ReadAllBytesAsync(typeof(ToolCycleLiveIntegrationTests).Assembly.Location)),
            serverAssemblySha256 = Hash(await File.ReadAllBytesAsync(typeof(RunWorker).Assembly.Location)),
            consumedSnapshotSha256 = Hash(consumedSnapshot),
            totalDiagnosticDeadlineSeconds = duration.TotalSeconds,
            requireProducedReasoning,
            naturalLoop = true,
            modelOrSpeechDispatchCountCaps = false,
            sentence = Sentence,
            confirmation = Confirmation,
            status = "incomplete"
        });

        CurrentUser? owner = null;
        DatabaseApplicationFactory? factory = null;
        HttpClient? client = null;
        RunExecutionSettlement.Execution? lease = null;
        Task? execution = null;
        Task? events = null;
        Guid? agentId = null;
        Guid? conversationId = null;
        string? identityKey = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(duration);
        using var eventLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var failures = new List<Exception>();
        var naturalCompletion = false;
        var cancelledBeforeCleanup = false;
        try
        {
            await RequireIdleDatabaseAsync(connectionString, deadline.Token);
            var unique = Guid.NewGuid().ToString("N");
            identityKey = "tool-cycle-" + unique;
            var workspaceRoot = Path.Combine(Path.GetTempPath(), "harness-tool-cycle-" + unique);
            evidence.Workspace = workspaceRoot;
            Directory.CreateDirectory(workspaceRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await evidence.SaveAsync("setup-identities.json", new { identityKey, workspaceRoot });
            var configuration = PostgresTestSupport.Configuration(connectionString,
                identityKey, "Isolated tool-cycle diagnostic");
            owner = await TestDatabase.InitializeAsync(configuration, deadline.Token);
            evidence.Owner = owner.Id;
            factory = new DatabaseApplicationFactory(connectionString, owner, workspaceRoot, services =>
            {
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton<IRuntimeSettingsAccessor>(new CapturedSettings(snapshot.RuntimeSettings));
                foreach (var name in new[] { OpenAiChatTransport.HttpClientName,
                    OpenAiCompatibleContextService.HttpClientName, OpenAiSpeechTransport.HttpClientName })
                    services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler(evidence, name));
            });
            client = factory.CreateClient();
            var chatId = await CreateProviderAsync(client, snapshot.Chat, "Tool cycle Gemma", 0, deadline.Token);
            var speechId = await CreateProviderAsync(client, snapshot.TextToSpeech, "Tool cycle TTS", 1, deadline.Token);
            using (var response = await client.PutAsync($"/api/providers/default-chat/{chatId}", null, deadline.Token))
                await RequireAsync(response, HttpStatusCode.NoContent);
            using (var response = await client.PutAsync($"/api/providers/default-text-to-speech/{speechId}", null, deadline.Token))
                await RequireAsync(response, HttpStatusCode.NoContent);
            var registry = factory.Services.GetRequiredService<IProviderRegistryReader>();
            var chat = await registry.GetDefaultChatAsync(owner.Id, deadline.Token);
            Assert.NotNull(chat);
            Assert.Equal(chatId, chat.Id);
            Assert.Equal(speechId, (await registry.GetDefaultTextToSpeechAsync(owner.Id, deadline.Token))?.Id);
            var profile = await factory.Services.GetRequiredService<ThinkingControlDiscovery>().ResolveProfileAsync(chat, deadline.Token);
            await evidence.SaveAsync("resolved-profile.json", profile);
            Assert.Equal(Template, profile.TemplateSha256);
            Assert.Equal("reasoning_content", profile.ReasoningReplayField);
            Assert.Equal(ProviderReasoningReplayPolicy.CurrentUserTurn, profile.ReplayPolicy);
            Assert.True(profile.SupportsReasoningWithTools);

            using (var response = await client.PostAsJsonAsync("/api/agents", new
            {
                name = "Tool cycle " + unique,
                systemPrompt = "This is a bounded diagnostic. Follow the user's request. Call tts exactly once with the exact requested sentence. Wait for its successful result, then reply only: Speech check complete. Do not repeat the speech or call other tools."
                    + (requireProducedReasoning ? " Before calling tts, use your thought channel to briefly plan the tool call and how you will verify its result. Keep that planning separate from the final answer." : "")
            }, deadline.Token))
                agentId = await ReadIdAsync(response, HttpStatusCode.Created, deadline.Token);
            using (var response = await client.PostAsJsonAsync($"/api/agents/{agentId}/conversations", new { title = "Tool cycle " + unique }, deadline.Token))
            {
                await RequireAsync(response, HttpStatusCode.Created);
                using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
                conversationId = body.RootElement.GetProperty("id").GetGuid();
                Assert.Equal(chatId, body.RootElement.GetProperty("providerId").GetGuid());
                Assert.Equal(snapshot.Chat.Model, body.RootElement.GetProperty("selectedModel").GetString());
                Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("reasoningEffort").ValueKind);
            }
            evidence.Conversation = conversationId.Value;
            evidence.Broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
            // ResponseHeadersRead starts the real event subscription before turn admission.
            var eventResponse = await client.GetAsync($"/api/conversations/{conversationId}/events?includeOutput=true", HttpCompletionOption.ResponseHeadersRead, eventLifetime.Token);
            try { await RequireAsync(eventResponse, HttpStatusCode.OK); }
            catch (Exception primary)
            {
                try { eventResponse.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
            events = CaptureEventsAsync(eventResponse, evidence, eventLifetime.Token);
            using (var response = await client.PostAsJsonAsync($"/api/conversations/{conversationId}/turns", new
            {
                content = $"Say exactly this sentence aloud once: {Sentence} Use the tts tool exactly once with that exact text, wait for it to finish, then reply with exactly: {Confirmation}",
                requestId = "tool-cycle-" + unique,
                attachmentIds = Array.Empty<Guid>()
            }, deadline.Token))
            {
                await RequireAsync(response, HttpStatusCode.Accepted);
                var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
                await evidence.SaveBytesAsync("admitted-turn.json", bytes);
                using var body = JsonDocument.Parse(bytes);
                evidence.Run = body.RootElement.GetProperty("run").GetProperty("id").GetGuid();
            }
            await evidence.SaveAsync("owned-identities.json", new { ownerId = owner.Id, agentId, conversationId, runId = evidence.Run, chatId, speechId, workspaceRoot });
            var settlement = new RunExecutionSettlement();
            lease = await settlement.ClaimAsync(connectionString, static () => { }, deadline.Token);
            Assert.NotNull(lease);
            Assert.Equal(evidence.Run, lease.Claim.Id);
            Assert.Equal(owner.Id, lease.Claim.OwnerUserId);
            Assert.Equal(conversationId, lease.Claim.ConversationId);
            Assert.Null(lease.Claim.ProviderReasoningEffort);
            Assert.True(evidence.Broadcaster.Start(owner.Id, conversationId.Value, evidence.Run));
            var catalog = factory.Services.GetRequiredService<ProviderAdapterCatalog>();
            var plugin = catalog.ResolvePlugin(ProviderTypes.TensorFold);
            var executor = catalog.ResolveCapability<IProviderChatCapability>(ProviderTypes.TensorFold).TurnExecutor;
            execution = RunWorker.ExecuteClaimedRunAsync(connectionString,
                factory.Services.GetRequiredService<WorkspaceSettings>(), lease.Claim, executor,
                Assert.IsAssignableFrom<IProviderPromptMetricsCapability>(plugin),
                catalog.GetDescriptor(ProviderTypes.TensorFold).Capabilities,
                evidence.Broadcaster, deadline.Token,
                runtimeSettingsAccessor: new CapturedSettings(snapshot.RuntimeSettings),
                providerDisplayName: "TensorFold",
                execRuntime: ((TestOwnerRuntimes)factory.Services.GetRequiredService<IOwnerRuntimes>()).Runtime,
                providerRuntimeSystemMessage: plugin as IProviderRuntimeSystemMessageCapability,
                providerRegistry: registry,
                assistantAttachments: factory.Services.GetRequiredService<AssistantAttachmentService>(),
                timeProvider: TimeProvider.System);
            await execution;
            deadline.Token.ThrowIfCancellationRequested();
            evidence.Broadcaster.Complete(owner.Id, conversationId.Value, evidence.Run);
            await SavePublicStateAsync(client, evidence, deadline.Token);
            await VerifyCompletedAsync(client, evidence, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            naturalCompletion = true;
            if (requireProducedReasoning)
                Assert.True(evidence.ReasoningAudited, "The separate positive reasoning scenario did not produce reasoning; nonempty replay coverage was not exercised.");
        }
        catch (Exception failure) { failures.Add(failure); }
        finally
        {
            cancelledBeforeCleanup = deadline.IsCancellationRequested;
            // An explicit diagnostic timeout is a failure, never a manufactured
            // success. Retain all consumers until cancellation actually settles.
            try { await deadline.CancelAsync(); } catch (Exception failure) { failures.Add(failure); }
            if (execution is not null)
            {
                try { await execution; }
                catch (Exception failure) { if (!failures.Contains(failure)) failures.Add(failure); }
            }
            try { await eventLifetime.CancelAsync(); } catch (Exception failure) { failures.Add(failure); }
            if (events is not null)
            {
                try { await events; }
                catch (OperationCanceledException) when (eventLifetime.IsCancellationRequested) { }
                catch (Exception failure) { failures.Add(failure); }
            }
            failures.AddRange(evidence.RetirementFailures);
            if (evidence.Run != Guid.Empty && failures.Count > 0)
            {
                try { await RunWorker.MarkFailedAsync(connectionString, evidence.Owner, evidence.Run, "Isolated diagnostic failed; see retained evidence.", CancellationToken.None, evidence.Broadcaster); }
                catch (Exception failure) { failures.Add(failure); }
            }
            lease?.Dispose();
            if (client is not null && evidence.Run != Guid.Empty)
            {
                try { await SavePublicStateAsync(client, evidence, CancellationToken.None, "settled-"); }
                catch (Exception failure) { failures.Add(failure); }
            }
            // API deletion refuses live/unsettled work; never bypass its409 with
            // a direct owner cascade. Factory failure retains all owner rows.
            var apiCleanup = evidence.RetirementFailures.Length == 0;
            if (client is not null && apiCleanup)
            {
                foreach (var path in new[] { conversationId is null ? null : $"/api/conversations/{conversationId}", agentId is null ? null : $"/api/agents/{agentId}" })
                {
                    if (path is null) continue;
                    try
                    {
                        using var response = await client.DeleteAsync(path);
                        await RequireAsync(response, HttpStatusCode.NoContent);
                    }
                    catch (Exception failure) { apiCleanup = false; failures.Add(failure); break; }
                }
            }
            if (client is not null)
                try { client.Dispose(); } catch (Exception failure) { apiCleanup = false; failures.Add(failure); }
            var hostRetired = factory is null;
            if (factory is not null)
            {
                try { await factory.DisposeAsync(); hostRetired = true; }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (evidence.RetirementFailures.Length > 0) apiCleanup = false;
            var ownerDeleted = false;
            if (apiCleanup && hostRetired && owner is not null)
            {
                try { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); ownerDeleted = true; }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (ownerDeleted && hostRetired && evidence.Workspace is not null)
            {
                try { Directory.Delete(evidence.Workspace, true); }
                catch (Exception failure) { failures.Add(failure); }
            }
            foreach (var failure in evidence.RetirementFailures)
                if (!failures.Contains(failure)) failures.Add(failure);
            try
            {
                await evidence.SaveAsync("report.json", new
                {
                    status = naturalCompletion && failures.Count == 0 ? "passed" : "failed_or_incomplete",
                    naturalCompletion,
                    requireProducedReasoning,
                    cancelledBeforeCleanup,
                    ownerId = owner?.Id,
                    agentId,
                    conversationId,
                    runId = evidence.Run,
                    identityKey,
                    ownerDeleted,
                    hostRetired,
                    apiCleanup,
                    evidence.Workspace,
                    actualChatRequests = evidence.ChatRequests,
                    actualSpeechRequests = evidence.SpeechRequests,
                    evidence.ContinuationAudited,
                    evidence.ReasoningAudited,
                    failureTypes = failures.Select(failure => failure.GetType().FullName).ToArray(),
                    failures = failures.Select(failure => failure.ToString()).ToArray()
                });
            }
            catch (Exception failure) { failures.Add(failure); }
        }
        if (failures.Count > 0) throw new AggregateException(
            $"Real tool cycle or owned cleanup failed; evidence={directory}; identity={identityKey ?? "not allocated"}; owner={owner?.Id.ToString() ?? "not returned"}; agent={agentId?.ToString() ?? "not allocated"}; conversation={conversationId?.ToString() ?? "not allocated"}; run={evidence.Run}; workspace={evidence.Workspace ?? "not allocated"}.", failures);
        output.WriteLine("Natural real tool cycle passed; evidence={0}", directory);
    }

    private static TimeSpan ReadDeadline(string? raw)
    {
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds <= 0 || seconds > (uint.MaxValue - 1) / 1_000)
            throw new InvalidOperationException("An explicit positive HARNESS_TEST_TOOL_CYCLE_TIMEOUT_SECONDS within CancellationTokenSource timer range is required.");
        return TimeSpan.FromSeconds(seconds);
    }

    private static async Task<(Snapshot Snapshot, byte[] Consumed)> ReadSnapshotAsync(string path, string consumedPath)
    {
        await using var stream = File.OpenRead(path);
        var bytes = new byte[65_537];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length));
            if (read == 0) break;
            length += read;
        }
        var consumed = bytes.AsSpan(0, length).ToArray();
        await using (var capture = new FileStream(consumedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await capture.WriteAsync(consumed);
        if (length is 0 or > 65_536) throw new InvalidDataException("Tool-cycle snapshot must contain1..65536 actual bytes.");
        return (JsonSerializer.Deserialize<Snapshot>(consumed, Json)!, consumed);
    }

    private static void ValidateSnapshot(Snapshot snapshot)
    {
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.Schema);
        Assert.NotEqual(default, snapshot.CapturedAt);
        Assert.Equal(ProviderTypes.TensorFold, snapshot.Chat.Type);
        Assert.Equal("http://192.168.1.50:8888/v1/", snapshot.Chat.BaseUrl);
        Assert.Equal("gemma4-26b", snapshot.Chat.Model);
        Assert.Equal(900, snapshot.Chat.RequestTimeoutSeconds);
        Assert.Equal(ProviderTypes.OpenAiTextToSpeech, snapshot.TextToSpeech.Type);
        Assert.Equal("http://192.168.1.50:8005/", snapshot.TextToSpeech.BaseUrl);
        Assert.Equal("tts-1", snapshot.TextToSpeech.Model);
        Assert.Equal(120, snapshot.TextToSpeech.RequestTimeoutSeconds);
        Assert.Equal(Template, snapshot.TemplateSha256);
        Assert.NotNull(snapshot.RuntimeSettings);
        Assert.True(RuntimeSettingsDefaults.IsValidReservedCompletionTokens(snapshot.RuntimeSettings.ReservedCompletionTokens));
        Assert.Equal("claudia", snapshot.TextToSpeech.Configuration.GetProperty("defaultVoice").GetString());
        Assert.Equal(JsonValueKind.False, snapshot.Chat.Configuration.GetProperty("thinkingTopLevel").ValueKind);
        Assert.Equal(snapshot.Chat.BaseUrl, snapshot.Chat.Configuration.GetProperty("baseUrl").GetString());
    }

    private static async Task RequireIdleDatabaseAsync(string connectionString, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM runs WHERE status IN ('queued','running'))
              OR EXISTS(SELECT 1 FROM exec_jobs WHERE status IN ('queued','running') OR (started_at IS NOT NULL AND process_settled_at IS NULL))
              OR EXISTS(SELECT 1 FROM subagent_tasks WHERE settled_at IS NULL);
            """, connection);
        Assert.False((bool)(await command.ExecuteScalarAsync(token))!, "No other active/unsettled test DB work may overlap this real diagnostic.");
    }

    private static async Task<Guid> CreateProviderAsync(HttpClient client, Endpoint endpoint, string name, int order, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync("/api/providers", new
        {
            name,
            type = endpoint.Type,
            baseUrl = endpoint.BaseUrl,
            model = endpoint.Model,
            requestTimeoutSeconds = endpoint.RequestTimeoutSeconds,
            enabled = true,
            displayOrder = order,
            configuration = endpoint.Configuration
        }, token);
        return await ReadIdAsync(response, HttpStatusCode.Created, token);
    }

    private static async Task<Guid> ReadIdAsync(HttpResponseMessage response, HttpStatusCode expected, CancellationToken token)
    {
        await RequireAsync(response, expected);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return body.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task RequireAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
            throw new InvalidOperationException($"Fixture API expected{(int)expected}, got{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task CaptureEventsAsync(HttpResponseMessage response, Evidence evidence, CancellationToken token)
    {
        using (response)
        await using (var stream = await response.Content.ReadAsStreamAsync(token))
        await using (var destination = evidence.Create("conversation.sse"))
            await CopyBoundedAsync(stream, destination, HarnessProviderLimits.MaxProviderStreamBytes, token);
    }

    private static async Task SavePublicStateAsync(HttpClient client, Evidence evidence, CancellationToken token, string prefix = "")
    {
        foreach (var (name, path) in new[]
        {
            ("run", $"/api/runs/{evidence.Run}"),
            ("tools", $"/api/runs/{evidence.Run}/tool-executions"),
            ("messages", $"/api/conversations/{evidence.Conversation}/messages"),
            ("reasoning", $"/api/conversations/{evidence.Conversation}/reasoning-messages?includeContent=true"),
            ("jobs", $"/api/conversations/{evidence.Conversation}/exec-jobs")
        })
        {
            using var response = await client.GetAsync(path, token);
            await RequireAsync(response, HttpStatusCode.OK);
            await evidence.SaveBytesAsync(prefix + name + ".json", await response.Content.ReadAsByteArrayAsync(token));
        }
    }

    private static async Task VerifyCompletedAsync(HttpClient client, Evidence evidence, CancellationToken token)
    {
        using var run = JsonDocument.Parse(await File.ReadAllBytesAsync(evidence.PathFor("run.json"), token));
        Assert.Equal("succeeded", run.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, run.RootElement.GetProperty("completedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, run.RootElement.GetProperty("error").ValueKind);
        using var tools = JsonDocument.Parse(await File.ReadAllBytesAsync(evidence.PathFor("tools.json"), token));
        var tool = Assert.Single(tools.RootElement.EnumerateArray());
        Assert.Equal("tts", tool.GetProperty("providerToolName").GetString());
        Assert.Equal("succeeded", tool.GetProperty("status").GetString());
        Assert.Equal(0, tool.GetProperty("exitCode").GetInt32());
        using (var call = await client.GetAsync($"/api/tool-executions/{tool.GetProperty("id").GetGuid()}/call", token))
        {
            await RequireAsync(call, HttpStatusCode.OK);
            var bytes = await call.Content.ReadAsByteArrayAsync(token);
            await evidence.SaveBytesAsync("tool-call.json", bytes);
            using var body = JsonDocument.Parse(bytes);
            using var arguments = JsonDocument.Parse(body.RootElement.GetProperty("providerArgumentsJson").GetString()!);
            Assert.Equal(Sentence, arguments.RootElement.GetProperty("text").GetString());
        }
        Assert.True(evidence.ChatRequests >= 2);
        Assert.Equal(1, evidence.SpeechRequests);
        Assert.True(evidence.ContinuationAudited, "The real continuation must replay actual reasoning and the already committed speech receipt.");
        using var messages = JsonDocument.Parse(await File.ReadAllBytesAsync(evidence.PathFor("messages.json"), token));
        var final = messages.RootElement.EnumerateArray().Last(message => message.GetProperty("role").GetString() == "assistant");
        Assert.Equal(Confirmation, final.GetProperty("content").GetString()?.Trim());
        var attachment = Assert.Single(final.GetProperty("attachments").EnumerateArray());
        Assert.Equal("audio", attachment.GetProperty("kind").GetString());
        Assert.Equal("audio/wav", attachment.GetProperty("mediaType").GetString());
        using var download = await client.GetAsync($"/api/attachments/{attachment.GetProperty("id").GetGuid()}/content", HttpCompletionOption.ResponseHeadersRead, token);
        await RequireAsync(download, HttpStatusCode.OK);
        await using (var input = await download.Content.ReadAsStreamAsync(token))
        await using (var file = evidence.Create("speech.wav"))
            await CopyBoundedAsync(input, file, ProviderSpeechContract.MaxAudioBytes, token);
        var audio = await File.ReadAllBytesAsync(evidence.PathFor("speech.wav"), token);
        Assert.Equal(attachment.GetProperty("byteLength").GetInt64(), audio.LongLength);
        Assert.Equal(attachment.GetProperty("sha256").GetString(), Hash(audio));
        var wave = new WaveAudioValidation();
        wave.Consume(audio);
        wave.Complete();
        using var jobs = JsonDocument.Parse(await File.ReadAllBytesAsync(evidence.PathFor("jobs.json"), token));
        Assert.Empty(jobs.RootElement.EnumerateArray());
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, long limit, CancellationToken token)
    {
        var buffer = new byte[8_192];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if (read > limit - total) throw new IOException("Diagnostic transport evidence exceeds its existing project stream bound.");
            total += read;
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    // Thinking enablement permits an immediate tool choice. Preserve exactly
    // the thoughts that were actually produced; never invent missing thoughts.
    private static bool VerifyAvailableReasoning(JsonElement assistant, string produced)
    {
        var supplied = assistant.TryGetProperty("reasoning_content", out var replay);
        if (produced.Length == 0)
        {
            Assert.True(!supplied || string.IsNullOrEmpty(replay.GetString()), "No generated reasoning may be invented during replay.");
            return false;
        }
        Assert.True(supplied, "Registered ae534 current-user-turn reasoning must survive tool continuation serialization.");
        Assert.Equal(produced, replay.GetString());
        return true;
    }

    [Theory]
    [InlineData(null, "", false)]
    [InlineData("", "", false)]
    [InlineData("Produced thought", "Produced thought", true)]
    public void AvailableReasoningIsPreservedWithoutRequiringEmission(string? supplied, string produced, bool nonempty)
    {
        var message = new Dictionary<string, object>();
        if (supplied is not null) message["reasoning_content"] = supplied;
        Assert.Equal(nonempty, VerifyAvailableReasoning(JsonSerializer.SerializeToElement(message), produced));
    }

    [Theory]
    [InlineData(null, "Produced thought")]
    [InlineData("Changed thought", "Produced thought")]
    [InlineData("Invented thought", "")]
    public void MissingChangedOrInventedReasoningStillFails(string? supplied, string produced)
    {
        var message = new Dictionary<string, object>();
        if (supplied is not null) message["reasoning_content"] = supplied;
        Assert.ThrowsAny<Xunit.Sdk.XunitException>((Action)(() => VerifyAvailableReasoning(JsonSerializer.SerializeToElement(message), produced)));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private sealed record Snapshot(int Schema, DateTimeOffset CapturedAt, string HarnessSource,
        string TensorFoldImage, string TensorFoldSource, string TensorFoldContainerId,
        string TemplateSha256, Endpoint Chat, Endpoint TextToSpeech, RuntimeSettings RuntimeSettings);
    private sealed record Endpoint(Guid SourceProviderId, string Type, string BaseUrl, string Model,
        int RequestTimeoutSeconds, JsonElement Configuration);
    private sealed class CapturedSettings(RuntimeSettings settings) : IRuntimeSettingsAccessor
    {
        public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(settings);
        }
    }

    private sealed class FailingClose(string message) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException(message);
        }
    }

    private sealed class Evidence(string directory, Snapshot snapshot, string connectionString)
    {
        private readonly object gate = new();
        private int ordinal;
        private int chatRequests;
        private int speechRequests;
        private bool continuationAudited;
        private bool reasoningAudited;
        private readonly List<Exception> retirementFailures = [];
        internal Guid Owner { get; set; }
        internal Guid Conversation { get; set; }
        internal Guid Run { get; set; }
        internal string? Workspace { get; set; }
        internal AssistantDeltaBroadcaster? Broadcaster { get; set; }
        internal int ChatRequests => Volatile.Read(ref chatRequests);
        internal int SpeechRequests => Volatile.Read(ref speechRequests);
        internal bool ContinuationAudited => continuationAudited;
        internal bool ReasoningAudited => reasoningAudited;
        internal Exception[] RetirementFailures { get { lock (gate) return retirementFailures.ToArray(); } }
        internal void RetireFailed(Exception failure) { lock (gate) retirementFailures.Add(failure); }
        internal string PathFor(string name) => Path.Combine(directory, name);
        internal FileStream Create(string name) => new(PathFor(name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        internal Task SaveAsync(string name, object value) => SaveBytesAsync(name, JsonSerializer.SerializeToUtf8Bytes(value, Json));
        internal async Task SaveBytesAsync(string name, byte[] bytes)
        {
            await using var file = Create(name);
            await file.WriteAsync(bytes);
        }
        internal void Event(object value)
        {
            lock (gate) File.AppendAllText(PathFor("trace.jsonl"), JsonSerializer.Serialize(new { monotonicTicks = Stopwatch.GetTimestamp(), value }) + "\n");
        }

        internal async Task<int> BeforeAsync(string lane, HttpRequestMessage request, CancellationToken token)
        {
            var expected = new Uri(lane == OpenAiSpeechTransport.HttpClientName ? snapshot.TextToSpeech.BaseUrl : snapshot.Chat.BaseUrl);
            Assert.Equal(expected.GetLeftPart(UriPartial.Authority), request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var index = Interlocked.Increment(ref ordinal);
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(token);
            Assert.InRange(bytes.LongLength, 0, HarnessProviderLimits.MaxMediaRequestBytes);
            await SaveBytesAsync($"http-{index:D4}-request.bin", bytes);
            Event(new { phase = "prepared", index, lane, method = request.Method.Method, url = request.RequestUri.AbsoluteUri, requestBytes = bytes.Length });
            if (lane == OpenAiChatTransport.HttpClientName)
            {
                using var body = JsonDocument.Parse(bytes);
                Assert.Equal(snapshot.Chat.Model, body.RootElement.GetProperty("model").GetString());
                // RunWorker's provider default -1 sends no budget, so the launch value applies;
                // this does not disable thinking.
                Assert.False(body.RootElement.TryGetProperty("thinking_budget", out _));
                if (body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                    && kwargs.TryGetProperty("enable_thinking", out var enabled)) Assert.True(enabled.GetBoolean());
                if (!continuationAudited && body.RootElement.GetProperty("messages").EnumerateArray().Any(message => message.GetProperty("role").GetString() == "tool"))
                    await AuditFirstContinuationAsync(body.RootElement, index, token);
            }
            return index;
        }

        internal void Forwarding(string lane, int index)
        {
            Event(new { phase = "dispatch", index, lane });
            if (lane == OpenAiChatTransport.HttpClientName) Interlocked.Increment(ref chatRequests);
            else if (lane == OpenAiSpeechTransport.HttpClientName) Interlocked.Increment(ref speechRequests);
        }

        private async Task AuditFirstContinuationAsync(JsonElement request, int index, CancellationToken token)
        {
            var messages = request.GetProperty("messages").EnumerateArray().ToArray();
            var assistant = messages.Last(message => message.GetProperty("role").GetString() == "assistant" && message.TryGetProperty("tool_calls", out _));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using (var reasoning = new NpgsqlCommand("SELECT content FROM reasoning_messages WHERE owner_user_id=@owner AND run_id=@run ORDER BY run_sequence,created_at,id", connection))
            {
                reasoning.Parameters.AddWithValue("owner", Owner);
                reasoning.Parameters.AddWithValue("run", Run);
                var actual = new StringBuilder();
                await using var reader = await reasoning.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) actual.Append(reader.GetString(0));
                reasoningAudited = VerifyAvailableReasoning(assistant, actual.ToString());
            }
            var speechChecked = false;
            foreach (var tool in messages.Where(message => message.GetProperty("role").GetString() == "tool"))
            {
                var callId = tool.GetProperty("tool_call_id").GetString();
                var call = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray(), item => item.GetProperty("id").GetString() == callId);
                if (call.GetProperty("function").GetProperty("name").GetString() != "tts") continue;
                await using var receipt = new NpgsqlCommand("""
                    SELECT t.status,t.provider_result_content,a.byte_length,encode(a.sha256,'hex'),a.content,a.id,a.media_type,a.kind
                    FROM tool_executions t JOIN message_attachments a ON a.source_tool_execution_id=t.id AND a.owner_user_id=t.owner_user_id
                    WHERE t.owner_user_id=@owner AND t.run_id=@run AND t.provider_call_id=@call;
                    """, connection);
                receipt.Parameters.AddWithValue("owner", Owner);
                receipt.Parameters.AddWithValue("run", Run);
                receipt.Parameters.AddWithValue("call", callId!);
                await using var reader = await receipt.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token), "Continuation cannot precede durable full speech publication.");
                Assert.Equal("succeeded", reader.GetString(0));
                using var stored = JsonDocument.Parse(reader.GetString(1));
                using var sent = JsonDocument.Parse(tool.GetProperty("content").GetString()!);
                Assert.True(JsonElement.DeepEquals(stored.RootElement, sent.RootElement));
                Assert.Equal("attached", sent.RootElement.GetProperty("status").GetString());
                Assert.Equal("next_assistant_message", sent.RootElement.GetProperty("delivery").GetString());
                var audio = reader.GetFieldValue<byte[]>(4);
                Assert.InRange(audio.LongLength, 1, ProviderSpeechContract.MaxAudioBytes);
                Assert.Equal(reader.GetInt64(2), audio.LongLength);
                Assert.Equal(reader.GetString(3), Hash(audio));
                Assert.Equal(reader.GetGuid(5), sent.RootElement.GetProperty("attachment_id").GetGuid());
                Assert.Equal(reader.GetString(6), sent.RootElement.GetProperty("media_type").GetString());
                Assert.Equal("audio/wav", reader.GetString(6));
                Assert.Equal("audio", reader.GetString(7));
                Assert.Equal(audio.LongLength, sent.RootElement.GetProperty("byte_length").GetInt64());
                Assert.Equal(Hash(audio), sent.RootElement.GetProperty("sha256").GetString());
                Assert.False(await reader.ReadAsync(token), "One tool publication owns one linked audio attachment.");
                speechChecked = true;
                Event(new { phase = "full_speech_committed_before_continuation", index, callId, bytes = audio.LongLength, sha256 = Hash(audio) });
            }
            continuationAudited = speechChecked;
            Event(new { phase = "available_reasoning_replay_verified_before_dispatch", index, nonemptyReasoning = reasoningAudited });
        }
    }

    private sealed class HeaderFailureHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response());
    }

    private sealed class TrackedContent(bool closeFails) : ByteArrayContent([])
    {
        internal bool Retired { get; private set; }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Retired = true;
            if (disposing && closeFails) throw new IOException("Synthetic response retirement failure.");
        }
    }

    private sealed class RecordingHandler : DelegatingHandler
    {
        private readonly Evidence evidence;
        private readonly string lane;
        internal RecordingHandler(Evidence evidence, string lane) : this(evidence, lane, new HttpClientHandler()) { }
        // Injection is only for the non-live response-ownership negative control.
        internal RecordingHandler(Evidence evidence, string lane, HttpMessageHandler transport) : base(transport)
        {
            this.evidence = evidence;
            this.lane = lane;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = await evidence.BeforeAsync(lane, request, cancellationToken);
            evidence.Forwarding(lane, index);
            var response = await base.SendAsync(request, cancellationToken);
            try
            {
                evidence.Event(new { phase = "headers", index, status = (int)response.StatusCode });
                response.Content = new RecordingContent(response.Content, evidence, index,
                    lane == OpenAiSpeechTransport.HttpClientName ? ProviderSpeechContract.MaxAudioBytes : HarnessProviderLimits.MaxProviderStreamBytes);
                return response; // Ownership transfers only after observation/wrapping succeeds.
            }
            catch (Exception primary)
            {
                try { response.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
    }

    // Tee only bytes actually consumed by the real transport; receiving HTTP
    // headers is deliberately not treated as completed speech or generation.
    private sealed class RecordingContent : HttpContent
    {
        private readonly HttpContent inner;
        private readonly Evidence evidence;
        private readonly int index;
        private readonly long limit;
        private Task<Stream>? stream;
        internal RecordingContent(HttpContent inner, Evidence evidence, int index, long limit)
        {
            this.inner = inner; this.evidence = evidence; this.index = index; this.limit = limit;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override bool TryComputeLength(out long length)
        {
            length = inner.Headers.ContentLength ?? 0;
            return inner.Headers.ContentLength is not null;
        }
        protected override Task<Stream> CreateContentReadStreamAsync() => OpenAsync(CancellationToken.None);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => OpenAsync(cancellationToken);
        private Task<Stream> OpenAsync(CancellationToken token) => stream ??= OpenCoreAsync(token);
        private async Task<Stream> OpenCoreAsync(CancellationToken token) => new RecordingStream(
            await inner.ReadAsStreamAsync(token), evidence.Create($"http-{index:D4}-response.bin"), limit,
            () => evidence.Event(new { phase = "body_eof", index }), evidence.RetireFailed);
        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            await (await OpenAsync(CancellationToken.None)).CopyToAsync(target);
        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken) =>
            await (await OpenAsync(cancellationToken)).CopyToAsync(target, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            List<Exception> failures = [];
            if (disposing)
            {
                try { if (stream is { IsCompletedSuccessfully: true }) stream.Result.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
                try { inner.Dispose(); } catch (Exception failure) { failures.Add(failure); }
            }
            try { base.Dispose(disposing); } catch (Exception failure) { failures.Add(failure); }
            foreach (var failure in failures) evidence.RetireFailed(failure);
        }
    }

    private sealed class RecordingStream(Stream inner, Stream capture, long limit, Action eof, Action<Exception> retireFailed) : Stream
    {
        private long total;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Record(read);
            capture.Write(buffer, offset, read);
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Record(read);
            await capture.WriteAsync(buffer[..read], cancellationToken);
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        private void Record(int read)
        {
            if (read > limit - total) throw new IOException("Real response exceeds its project transport evidence limit.");
            total += read;
            if (read == 0) eof();
        }
        protected override void Dispose(bool disposing)
        {
            List<Exception> failures = [];
            if (disposing)
            {
                try { inner.Dispose(); } catch (Exception failure) { failures.Add(failure); }
                try { capture.Dispose(); } catch (Exception failure) { failures.Add(failure); }
            }
            base.Dispose(disposing);
            // Observation cleanup must not replace a real parser/provider error.
            // The owning test aggregates these failures before its final result.
            foreach (var failure in failures) retireFailed(failure);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
