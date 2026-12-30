using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CronJobEndpointPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task InvalidTextIsRejectedBeforeProviderLookupOrScheduleMutation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-text-{Guid.NewGuid():N}", "Cron Text Boundary User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            foreach (var field in new[] { "prompt", "model", "reasoningEffort" })
            {
                var body = new Dictionary<string, object?>
                {
                    ["prompt"] = "Inspect workspace",
                    ["intervalSeconds"] = 60,
                    ["maxRunDurationSeconds"] = 60,
                    ["isolated"] = true,
                    ["oneShot"] = false,
                    ["providerId"] = Guid.NewGuid(),
                    ["model"] = "test-model",
                    ["reasoningEffort"] = null,
                    [field] = "invalid\0text"
                };
                using var response = await client.PostAsJsonAsync(
                    $"/api/agents/{Guid.NewGuid()}/cron-jobs", body);
                // Unknown resource/provider would be 404 if validation let the
                // malformed durable text reach the read/mutation boundary.
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // A job is bound to its node, and only this route changes it: cron_edit has no node field.
    [PostgreSqlFact]
    public async Task AJobsNodeDefaultsToHarnessPreservesWhenOmittedAndRefusesARemovedDevice()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-node-{Guid.NewGuid():N}", "Cron Node User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var token = TestContext.Current.CancellationToken;
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, configureServices: services =>
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Scheduled agent", systemPrompt = "Work carefully." }, token);
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>(token))!;
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var device = Guid.NewGuid();
            var revoked = Guid.NewGuid();
            await using (var connection = new Npgsql.NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var insert = new Npgsql.NpgsqlCommand("""
                    INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at, revoked_at) VALUES
                      (@device, @owner, 'active', 'dev-01', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), NULL),
                      (@revoked, @owner, 'revoked', 'old-pc', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), clock_timestamp());
                    """, connection);
                insert.Parameters.AddWithValue("device", device);
                insert.Parameters.AddWithValue("revoked", revoked);
                insert.Parameters.AddWithValue("owner", owner.Id);
                await insert.ExecuteNonQueryAsync(token);
            }
            Dictionary<string, object?> Body(long? revision = null)
            {
                var body = new Dictionary<string, object?>
                {
                    ["prompt"] = "Inspect the workspace.",
                    ["intervalSeconds"] = 3_600,
                    ["maxRunDurationSeconds"] = 600,
                    ["isolated"] = false,
                    ["oneShot"] = false,
                    ["providerId"] = provider.Id,
                    ["model"] = provider.Model,
                    ["reasoningEffort"] = null
                };
                if (revision is { } value) body["expectedRevision"] = value;
                return body;
            }
            using var create = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs", Body(), token);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var job = await create.Content.ReadFromJsonAsync<JsonElement>(token);
            var jobId = job.GetProperty("id").GetGuid();
            Assert.Equal(JsonValueKind.Null, job.GetProperty("nodeId").ValueKind);
            Assert.Equal("harness", job.GetProperty("node").GetProperty("kind").GetString());
            Assert.Equal("Inspect the workspace.", job.GetProperty("prompt").GetString());

            var set = Body(job.GetProperty("revision").GetInt64());
            set["nodeId"] = device;
            using var update = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", set, token);
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            job = await update.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(device, job.GetProperty("nodeId").GetGuid());
            Assert.Equal("dev-01", job.GetProperty("node").GetProperty("label").GetString());

            // Omitted keeps it, and that is all cron_edit can do: its input has no node at all.
            using var keep = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", Body(job.GetProperty("revision").GetInt64()), token);
            job = await keep.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(device, job.GetProperty("nodeId").GetGuid());
            Assert.Null(typeof(CronTools.EditArguments).GetProperty("NodeId"));

            var removed = Body(job.GetProperty("revision").GetInt64());
            removed["nodeId"] = revoked;
            using var refused = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", removed, token);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("node_removed", (await refused.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());

            var listed = (await client.GetFromJsonAsync<JsonElement[]>($"/api/agents/{agent.Id}/cron-jobs", token))!.Single();
            Assert.Equal(device, listed.GetProperty("nodeId").GetGuid());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ACalendarScheduleIsValidatedAndPauseResumeAndTheRunListAreOwnerScoped()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-calendar-{Guid.NewGuid():N}", "Cron Calendar User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"cron-calendar-other-{Guid.NewGuid():N}", "Other Calendar User"));
        try
        {
            var token = TestContext.Current.CancellationToken;
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, configureServices: services =>
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Scheduled agent", systemPrompt = "Work carefully." }, token);
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>(token))!;
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            Dictionary<string, object?> Body(params (string Name, object? Value)[] fields)
            {
                var body = new Dictionary<string, object?>
                {
                    ["prompt"] = "Post the stand-up notes.",
                    ["intervalSeconds"] = 86_400,
                    ["maxRunDurationSeconds"] = 600,
                    ["isolated"] = false,
                    ["oneShot"] = false,
                    ["providerId"] = provider.Id,
                    ["model"] = provider.Model,
                    ["reasoningEffort"] = null
                };
                foreach (var (name, value) in fields) body[name] = value;
                return body;
            }

            foreach (var invalid in new[]
            {
                Body(("schedule", "calendar")),
                Body(("schedule", "calendar"), ("localTime", "09:00"), ("weekdays", 0)),
                Body(("schedule", "calendar"), ("localTime", "9am"), ("weekdays", 31)),
                Body(("schedule", "calendar"), ("localTime", "09:00"), ("weekdays", 31), ("nextRunAt", DateTime.UtcNow.AddHours(3))),
                Body(("localTime", "09:00"), ("weekdays", 31)),
                Body(("schedule", "weekly"))
            })
            {
                using var refused = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs", invalid, token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }

            using var create = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs",
                Body(("schedule", "calendar"), ("localTime", "09:00"), ("weekdays", 31), ("deliverToOrigin", true)), token);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var job = await create.Content.ReadFromJsonAsync<JsonElement>(token);
            var jobId = job.GetProperty("id").GetGuid();
            Assert.Equal(("09:00", 31), (job.GetProperty("localTime").GetString(), job.GetProperty("weekdays").GetInt32()));
            Assert.Equal(JsonValueKind.Null, job.GetProperty("pausedAt").ValueKind);
            // A job added through the API has no origin, so it cannot deliver whatever the request says.
            Assert.False(job.GetProperty("deliverToOrigin").GetBoolean());
            Assert.Equal(JsonValueKind.Null, job.GetProperty("origin").ValueKind);
            // The next run is a weekday at 09:00 in the instance's zone.
            var next = TimeZoneInfo.ConvertTimeFromUtc(job.GetProperty("nextRunAt").GetDateTime().ToUniversalTime(), InstanceTimeZone.Current.Zone);
            Assert.Equal((9, 0), (next.Hour, next.Minute));
            Assert.NotEqual(DayOfWeek.Saturday, next.DayOfWeek);
            Assert.NotEqual(DayOfWeek.Sunday, next.DayOfWeek);

            // An update that names no schedule keeps the calendar; "interval" drops it.
            var revision = job.GetProperty("revision").GetInt64();
            using var keep = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", Body(("expectedRevision", revision), ("prompt", "Post the notes.")), token);
            job = await keep.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("09:00", job.GetProperty("localTime").GetString());

            await using (var otherFactory = new DatabaseApplicationFactory(connectionString, other))
            using (var foreign = otherFactory.CreateClient())
            {
                foreach (var path in new[] { "pause", "resume" })
                {
                    using var hidden = await foreign.PostAsync($"/api/cron-jobs/{jobId}/{path}", null, token);
                    Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                }
                using var hiddenRuns = await foreign.GetAsync($"/api/cron-jobs/{jobId}/runs", token);
                Assert.Equal(HttpStatusCode.NotFound, hiddenRuns.StatusCode);
            }

            using (var notPaused = await client.PostAsync($"/api/cron-jobs/{jobId}/resume", null, token))
                Assert.Equal(HttpStatusCode.Conflict, notPaused.StatusCode);
            using (var pause = await client.PostAsync($"/api/cron-jobs/{jobId}/pause", null, token))
                Assert.Equal(HttpStatusCode.NoContent, pause.StatusCode);
            using (var again = await client.PostAsync($"/api/cron-jobs/{jobId}/pause", null, token))
                Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            using (var run = await client.PostAsync($"/api/cron-jobs/{jobId}/run", null, token))
            {
                Assert.Equal(HttpStatusCode.Conflict, run.StatusCode);
                Assert.Contains("paused", (await run.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            var listed = (await client.GetFromJsonAsync<JsonElement[]>($"/api/agents/{agent.Id}/cron-jobs", token))!.Single();
            Assert.Equal(JsonValueKind.String, listed.GetProperty("pausedAt").ValueKind);
            Assert.Equal(job.GetProperty("revision").GetInt64(), listed.GetProperty("revision").GetInt64());
            using (var resume = await client.PostAsync($"/api/cron-jobs/{jobId}/resume", null, token))
                Assert.Equal(HttpStatusCode.NoContent, resume.StatusCode);

            var runs = await client.GetFromJsonAsync<JsonElement>($"/api/cron-jobs/{jobId}/runs", token);
            Assert.Equal(0, runs.GetProperty("items").GetArrayLength());

            using var interval = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}",
                Body(("expectedRevision", listed.GetProperty("revision").GetInt64()), ("schedule", "interval")), token);
            job = await interval.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(JsonValueKind.Null, job.GetProperty("localTime").ValueKind);
            Assert.Equal(JsonValueKind.Null, job.GetProperty("weekdays").ValueKind);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    // The agent and its heartbeat are saved apart: neither write touches the other, and only the agent's resets native threads.
    [PostgreSqlFact]
    public async Task AHeartbeatIsSavedApartFromItsAgentAndIsReadOnlyAsACronJob()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"heartbeat-api-{Guid.NewGuid():N}", "Heartbeat API User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"heartbeat-api-other-{Guid.NewGuid():N}", "Other Heartbeat User"));
        try
        {
            var token = TestContext.Current.CancellationToken;
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, configureServices: services =>
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Watcher", systemPrompt = "Work carefully." }, token);
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>(token))!;
            var path = $"/api/agents/{agent.Id}/heartbeat";
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            Dictionary<string, object?> Body(params (string Name, object? Value)[] fields)
            {
                var body = new Dictionary<string, object?>
                {
                    ["enabled"] = true,
                    ["prompt"] = "Look at the build server.",
                    ["intervalSeconds"] = 1_800,
                    ["providerId"] = provider.Id,
                    ["model"] = provider.Model,
                    ["reasoningEffort"] = null,
                    ["expectedRevision"] = null
                };
                foreach (var (name, value) in fields) body[name] = value;
                return body;
            }

            var empty = await client.GetFromJsonAsync<JsonElement>(path, token);
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("heartbeat").ValueKind);
            using (var none = await client.PostAsync($"{path}/run", null, token)) Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
            foreach (var invalid in new[]
            {
                Body(("prompt", " ")), Body(("prompt", "bad\0text")), Body(("prompt", new string('x', CronTools.MaxPromptLength + 1))),
                Body(("intervalSeconds", 299)), Body(("intervalSeconds", 604_801)), Body(("activeFrom", "09:00")), Body(("activeFrom", "09:00"), ("activeUntil", "09:00")),
                Body(("activeFrom", "9am"), ("activeUntil", "17:00")), Body(("activeDays", 0)), Body(("activeDays", 128)), Body(("model", "unknown-model")),
                Body(("conversationId", Guid.NewGuid()), ("deliveryBindingId", Guid.NewGuid())), Body(("conversationId", Guid.NewGuid())),
                Body(("deliveryBindingId", Guid.NewGuid()))
            })
            {
                using var refused = await client.PutAsJsonAsync(path, invalid, token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }

            // A conversation of this agent with a native provider thread.
            var conversation = Guid.NewGuid();
            await using var connection = new Npgsql.NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using (var seed = new Npgsql.NpgsqlCommand("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@id,@owner,@agent,'Thread');
                UPDATE execution_scopes SET provider_continuation_id='thread-1',provider_continuation_fingerprint=repeat('a',64) WHERE conversation_id=@id;
                """, connection))
            {
                seed.Parameters.AddWithValue("id", conversation);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent.Id);
                await seed.ExecuteNonQueryAsync(token);
            }
            async Task<string?> ThreadAsync()
            {
                await using var read = new Npgsql.NpgsqlCommand("SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id=@id", connection);
                read.Parameters.AddWithValue("id", conversation);
                return await read.ExecuteScalarAsync(token) as string;
            }

            using var created = await client.PutAsJsonAsync(path, Body(("activeFrom", "08:00"), ("activeUntil", "22:00"), ("activeDays", 127), ("conversationId", conversation)), token);
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var saved = (await created.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("heartbeat");
            Assert.Equal(("08:00", "22:00", JsonValueKind.Null), (saved.GetProperty("activeFrom").GetString(), saved.GetProperty("activeUntil").GetString(), saved.GetProperty("activeDays").ValueKind));
            Assert.Equal((true, "Thread"), (saved.GetProperty("enabled").GetBoolean(), saved.GetProperty("conversationTitle").GetString()));
            Assert.Equal("thread-1", await ThreadAsync());

            // The agent's own save ends its native threads only with another prompt: they were given the old one.
            using (var agentSave = await client.PutAsJsonAsync($"/api/agents/{agent.Id}", new { name = "Watch", systemPrompt = "Work carefully.", stepLimit = 4, backgroundAfterSeconds = 60 }, token))
                Assert.Equal(HttpStatusCode.OK, agentSave.StatusCode);
            Assert.Equal("thread-1", await ThreadAsync());
            using (var agentSave = await client.PutAsJsonAsync($"/api/agents/{agent.Id}", new { name = "Watcher", systemPrompt = "Work very carefully.", stepLimit = 5 }, token))
                Assert.Equal(HttpStatusCode.OK, agentSave.StatusCode);
            Assert.Null(await ThreadAsync());
            Assert.Equal(saved.GetRawText(), (await client.GetFromJsonAsync<JsonElement>(path, token)).GetProperty("heartbeat").GetRawText());

            // Saving the same provider and model again asks no provider, so it also works while the provider is away.
            var asked = handler.Paths.Count;
            using (var again = await client.PutAsJsonAsync(path, Body(("enabled", false), ("expectedRevision", saved.GetProperty("revision").GetInt64())), token))
                saved = (await again.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("heartbeat");
            Assert.Equal(asked, handler.Paths.Count);
            Assert.Equal((false, JsonValueKind.Null), (saved.GetProperty("enabled").GetBoolean(), saved.GetProperty("nextRunAt").ValueKind));
            using (var stale = await client.PutAsJsonAsync(path, Body(), token)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            // In the Cron list it is marked, and that route changes nothing about it.
            var job = saved.GetProperty("jobId").GetGuid();
            var listed = (await client.GetFromJsonAsync<JsonElement[]>($"/api/agents/{agent.Id}/cron-jobs", token))!.Single();
            Assert.Equal((job, "heartbeat"), (listed.GetProperty("id").GetGuid(), listed.GetProperty("kind").GetString()));
            var refusals = new List<HttpResponseMessage>
            {
                await client.DeleteAsync($"/api/cron-jobs/{job}", token),
                await client.PutAsJsonAsync($"/api/cron-jobs/{job}", new { prompt = "Other.", intervalSeconds = 60, maxRunDurationSeconds = 60, isolated = true, oneShot = false,
                    providerId = provider.Id, model = provider.Model, expectedRevision = saved.GetProperty("revision").GetInt64() }, token)
            };
            foreach (var action in new[] { "pause", "resume", "run" }) refusals.Add(await client.PostAsync($"/api/cron-jobs/{job}/{action}", null, token));
            foreach (var refusal in refusals)
                using (refusal)
                {
                    Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
                    Assert.Equal("heartbeat", (await refusal.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
                }

            await using (var otherFactory = new DatabaseApplicationFactory(connectionString, other))
            using (var foreign = otherFactory.CreateClient())
            {
                using var hidden = await foreign.GetAsync(path, token);
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                using var hiddenRun = await foreign.PostAsync($"{path}/run", null, token);
                Assert.Equal(HttpStatusCode.NotFound, hiddenRun.StatusCode);
            }

            // Off, it still runs by hand, once at a time.
            using (var run = await client.PostAsync($"{path}/run", null, token)) Assert.Equal(HttpStatusCode.NoContent, run.StatusCode);
            using (var twice = await client.PostAsync($"{path}/run", null, token)) Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CrudIsOwnerScopedValidatedAndDoesNotExposeHiddenSchedulePhase()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-api-{Guid.NewGuid():N}", "Cron API User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var otherConfiguration = PostgresTestSupport.Configuration(
            connectionString, $"cron-api-other-{Guid.NewGuid():N}", "Other Cron API User");
        var other = await TestDatabase.InitializeAsync(otherConfiguration);
        try
        {
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner, configureServices: services =>
                {
                    services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => handler);
                });
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new
            {
                name = "Scheduled agent",
                systemPrompt = "Work carefully."
            });
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>())!;
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);

            using var create = await client.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/cron-jobs", new
                {
                    prompt = "Inspect the workspace.",
                    intervalSeconds = 3_600,
                    maxRunDurationSeconds = 600,
                    isolated = true,
                    oneShot = true,
                    providerId = provider.Id,
                    model = provider.Model,
                    reasoningEffort = (string?)null
                });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
            var jobId = created.RootElement.GetProperty("id").GetGuid();
            Assert.False(created.RootElement.TryGetProperty("scheduleOffsetSeconds", out _));
            Assert.Equal("Inspect the workspace.",
                created.RootElement.GetProperty("prompt").GetString());
            Assert.True(created.RootElement.GetProperty("isolated").GetBoolean());
            Assert.True(created.RootElement.GetProperty("oneShot").GetBoolean());

            await using (var otherFactory = new DatabaseApplicationFactory(
                connectionString, other))
            using (var otherClient = otherFactory.CreateClient())
            {
                using var hiddenList = await otherClient.GetAsync(
                    $"/api/agents/{agent.Id}/cron-jobs");
                Assert.Equal(HttpStatusCode.NotFound, hiddenList.StatusCode);
                using var hiddenDelete = await otherClient.DeleteAsync(
                    $"/api/cron-jobs/{jobId}");
                Assert.Equal(HttpStatusCode.NotFound, hiddenDelete.StatusCode);
            }

            using var update = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", new
            {
                prompt = "Inspect and report.",
                intervalSeconds = 7_200,
                maxRunDurationSeconds = 1_200,
                isolated = false,
                oneShot = false,
                providerId = provider.Id,
                model = provider.Model,
                reasoningEffort = (string?)null,
                expectedRevision = 0
            });
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            using var updated = JsonDocument.Parse(await update.Content.ReadAsStringAsync());
            Assert.Equal(1, updated.RootElement.GetProperty("revision").GetInt64());
            Assert.False(updated.RootElement.GetProperty("isolated").GetBoolean());
            Assert.False(updated.RootElement.GetProperty("oneShot").GetBoolean());

            using var list = await client.GetAsync($"/api/agents/{agent.Id}/cron-jobs");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var listed = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            Assert.Single(listed.RootElement.EnumerateArray());
            Assert.Equal("Inspect and report.", listed.RootElement[0]
                .GetProperty("prompt").GetString());

            using var delete = await client.DeleteAsync($"/api/cron-jobs/{jobId}");
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            using var afterDelete = await client.GetAsync(
                $"/api/agents/{agent.Id}/cron-jobs");
            using var empty = JsonDocument.Parse(await afterDelete.Content.ReadAsStringAsync());
            Assert.Empty(empty.RootElement.EnumerateArray());
            Assert.Contains("/v1/models", handler.Paths);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    // The Cron view's additions: a chosen next run, a run on request, and the job's conversation for its run history.
    [PostgreSqlFact]
    public async Task AJobTakesAChosenNextRunRunsOnRequestAndNamesItsConversation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-run-api-{Guid.NewGuid():N}", "Cron Run API User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var otherConfiguration = PostgresTestSupport.Configuration(connectionString, $"cron-run-api-other-{Guid.NewGuid():N}", "Other Cron Run API User");
        var other = await TestDatabase.InitializeAsync(otherConfiguration);
        try
        {
            var token = TestContext.Current.CancellationToken;
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, configureServices: services =>
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Scheduled agent", systemPrompt = "Work carefully." }, token);
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>(token))!;
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            Dictionary<string, object?> Body(object? nextRunAt, long? revision = null)
            {
                var body = new Dictionary<string, object?>
                {
                    ["prompt"] = "Report the nightly build.",
                    ["intervalSeconds"] = 86_400,
                    ["maxRunDurationSeconds"] = 600,
                    ["isolated"] = false,
                    ["oneShot"] = false,
                    ["providerId"] = provider.Id,
                    ["model"] = provider.Model,
                    ["reasoningEffort"] = null
                };
                if (nextRunAt is not null) body["nextRunAt"] = nextRunAt;
                if (revision is { } value) body["expectedRevision"] = value;
                return body;
            }
            // A next run names one future instant within the longest cadence; nothing is created otherwise.
            foreach (var (refused, message) in new (object, string)[]
            {
                (DateTime.UtcNow.AddMinutes(-1), "Next run must be in the future."),
                (DateTime.UtcNow.AddDays(366), "Next run must be within 365 days."),
                ("2099-01-01T09:00:00", "Next run must name its time zone offset, for example 2026-01-31T14:30:00Z.")
            })
            {
                using var invalid = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs", Body(refused), token);
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.Equal(message, (await invalid.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("error").GetString());
            }
            Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>($"/api/agents/{agent.Id}/cron-jobs", token))!);

            // An offset names the same instant as its UTC form.
            var chosen = DateTimeOffset.UtcNow.AddHours(6);
            chosen = chosen.AddTicks(-(chosen.Ticks % TimeSpan.TicksPerSecond));
            using var create = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs",
                Body(chosen.ToOffset(TimeSpan.FromHours(-7)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)), token);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var job = await create.Content.ReadFromJsonAsync<JsonElement>(token);
            var jobId = job.GetProperty("id").GetGuid();
            Assert.Equal(chosen, job.GetProperty("nextRunAt").GetDateTimeOffset());
            var conversationId = job.GetProperty("conversationId").GetGuid();
            Assert.Equal(JsonValueKind.Null, job.GetProperty("held").ValueKind);
            Assert.False(job.GetProperty("oneShotAdmitted").GetBoolean());
            // The run history reads that conversation through the ordinary conversation routes, which the Chat list leaves out.
            using var transcript = await client.GetAsync($"/api/conversations/{conversationId}/messages", token);
            Assert.Equal(HttpStatusCode.OK, transcript.StatusCode);
            Assert.DoesNotContain((await client.GetFromJsonAsync<ConversationPage<JsonElement>>("/api/conversations", token))!.Conversations,
                item => item.GetProperty("id").GetGuid() == conversationId);
            // A read by ID says whose run history it is, so a link to it opens there.
            Assert.Equal(jobId, Assert.Single((await client.GetFromJsonAsync<ConversationPage<JsonElement>>(
                $"/api/conversations?ids={conversationId}", token))!.Conversations).GetProperty("cronJobId").GetGuid());

            using var keep = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", Body(null, 0), token);
            Assert.Equal(chosen, (await keep.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("nextRunAt").GetDateTimeOffset());
            using var past = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", Body(DateTime.UtcNow.AddMinutes(-1), 1), token);
            Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);

            await using (var otherFactory = new DatabaseApplicationFactory(connectionString, other))
            using (var otherClient = otherFactory.CreateClient())
            {
                using var hidden = await otherClient.PostAsync($"/api/cron-jobs/{jobId}/run", null, token);
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            }
            using var run = await client.PostAsync($"/api/cron-jobs/{jobId}/run", null, token);
            Assert.Equal(HttpStatusCode.NoContent, run.StatusCode);
            var listed = (await client.GetFromJsonAsync<JsonElement[]>($"/api/agents/{agent.Id}/cron-jobs", token))!.Single();
            Assert.True(listed.GetProperty("pending").GetBoolean());
            Assert.Equal(chosen, listed.GetProperty("nextRunAt").GetDateTimeOffset());
            using var missing = await client.PostAsync($"/api/cron-jobs/{Guid.NewGuid()}/run", null, token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    // "Deliver results to" in the Cron editor: the choices are the agent's enabled text channels, by name; a voice, foreign
    // or other agent's binding is refused with a code, and one destination is chosen at a time.
    [PostgreSqlFact]
    public async Task AChosenChannelBindingIsOfferedValidatedAndShownByName()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-binding-{Guid.NewGuid():N}", "Cron Binding User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"cron-binding-other-{Guid.NewGuid():N}", "Other Binding User"));
        try
        {
            var token = TestContext.Current.CancellationToken;
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, configureServices: services =>
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Byte", systemPrompt = "Work carefully." }, token);
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>(token))!;
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var (account, text, voice, sibling, siblingAgent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var (forum, direct) = (Guid.NewGuid(), Guid.NewGuid());
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(connectionString, """
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@sibling_agent,@owner,'Virrel','Virrel');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES
                    (@text,@owner,@agent,'Ops'),(@voice,@owner,@agent,'Lounge'),(@sibling,@owner,@sibling_agent,'Other');
                INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                        native_scope_id,native_conversation_id,channel_mode,multi_user,native_conversation_name,native_conversation_name_observed_at)
                    VALUES(@text,@owner,@account,@agent,@text,'Ops room','group','server','ops','text',TRUE,'ops',clock_timestamp()),
                          (@voice,@owner,@account,@agent,@voice,'Lounge','group','server','lounge','voice',FALSE,NULL,NULL),
                          (@sibling,@owner,@account,@sibling_agent,@sibling,'Other room','group','server','other','text',FALSE,NULL,NULL);
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@forum,@owner,@agent,'Ideas'),(@direct,@owner,@agent,'Kim');
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                        native_scope_id,native_conversation_id,channel_mode,routing_mode)
                    VALUES(@forum,@owner,@account,@agent,@forum,'Ideas','group','server','ideas','text','subconversation'),
                          (@direct,@owner,@account,@agent,@direct,'Kim','direct',NULL,'kim','text','single');
                """, ("owner", owner.Id), ("agent", agent.Id), ("sibling_agent", siblingAgent), ("account", account),
                ("text", text), ("voice", voice), ("sibling", sibling), ("forum", forum), ("direct", direct));
            Dictionary<string, object?> Body(params (string Name, object? Value)[] fields)
            {
                var body = new Dictionary<string, object?>
                {
                    ["prompt"] = "Post the stand-up notes.",
                    ["intervalSeconds"] = 86_400,
                    ["maxRunDurationSeconds"] = 600,
                    ["isolated"] = false,
                    ["oneShot"] = false,
                    ["providerId"] = provider.Id,
                    ["model"] = provider.Model,
                    ["reasoningEffort"] = null
                };
                foreach (var (name, value) in fields) body[name] = value;
                return body;
            }

            // Only the agent's enabled text channel is offered, with its names and whether its runs lose memory lookups; its
            // other bindings follow by name, each with why it is not (the other agent's is not listed).
            var channels = (await client.GetFromJsonAsync<JsonElement>($"/api/agents/{agent.Id}/cron-delivery-channels", token)).GetProperty("items")
                .EnumerateArray().ToArray();
            var offered = channels[0];
            Assert.Equal((text, "Ops room", "ops", false, true, JsonValueKind.Null), (offered.GetProperty("id").GetGuid(), offered.GetProperty("displayName").GetString(),
                offered.GetProperty("channelName").GetString(), offered.GetProperty("thread").GetBoolean(), offered.GetProperty("memoryLookupsBlocked").GetBoolean(),
                offered.GetProperty("unavailable").ValueKind));
            Assert.Equal([(forum, "This is a forum, where every message needs a post of its own; results go only to a text channel or thread."),
                    (direct, "This is a direct message; results go only to a server channel or thread."),
                    (voice, "This is a voice channel; results are never spoken.")],
                channels[1..].Select(item => (item.GetProperty("id").GetGuid(), item.GetProperty("unavailable").GetString())));
            await using (var otherFactory = new DatabaseApplicationFactory(connectionString, other))
            using (var foreign = otherFactory.CreateClient())
            {
                using var hidden = await foreign.GetAsync($"/api/agents/{agent.Id}/cron-delivery-channels", token);
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            }

            foreach (var (refusedBody, code) in new[]
            {
                (Body(("deliveryBindingId", voice)), "voice_binding"),
                (Body(("deliveryBindingId", sibling)), "binding_agent"),
                (Body(("deliveryBindingId", Guid.NewGuid())), "binding_not_found"),
                (Body(("deliveryBindingId", forum)), "binding_unavailable"),
                (Body(("deliveryBindingId", direct)), "binding_unavailable"),
                (Body(("deliveryBindingId", text), ("deliverToOrigin", true)), null),
            })
            {
                using var refused = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs", refusedBody, token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                var error = await refused.Content.ReadFromJsonAsync<JsonElement>(token);
                if (code is not null) Assert.Equal(code, error.GetProperty("code").GetString());
            }
            Assert.Equal(0L, await SchemaVersionFivePostgreSqlTests.ScalarAsync<long>(connectionString, "SELECT count(*) FROM cron_jobs WHERE owner_user_id=@owner", ("owner", owner.Id)));

            using var create = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/cron-jobs", Body(("deliveryBindingId", text)), token);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var job = await create.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.False(job.GetProperty("deliverToOrigin").GetBoolean());
            var chosen = job.GetProperty("deliveryBinding");
            Assert.Equal((text, "Ops room", "ops", JsonValueKind.Null), (chosen.GetProperty("id").GetGuid(), chosen.GetProperty("displayName").GetString(),
                chosen.GetProperty("channelName").GetString(), chosen.GetProperty("unavailable").ValueKind));

            // Disabled later: an edit that keeps the choice still saves and says why it cannot be reached; choosing it anew is refused.
            await SchemaVersionFivePostgreSqlTests.ExecuteAsync(connectionString, "UPDATE channel_bindings SET enabled=FALSE WHERE id=@text", ("text", text));
            using var keep = await client.PutAsJsonAsync($"/api/cron-jobs/{job.GetProperty("id").GetGuid()}",
                Body(("expectedRevision", job.GetProperty("revision").GetInt64()), ("prompt", "Post the notes.")), token);
            Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
            job = await keep.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("This channel binding is disabled.", job.GetProperty("deliveryBinding").GetProperty("unavailable").GetString());
            // Nowhere: both fields name the destination together.
            using var nowhere = await client.PutAsJsonAsync($"/api/cron-jobs/{job.GetProperty("id").GetGuid()}",
                Body(("expectedRevision", job.GetProperty("revision").GetInt64()), ("deliverToOrigin", false), ("deliveryBindingId", null)), token);
            job = await nowhere.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(JsonValueKind.Null, job.GetProperty("deliveryBinding").ValueKind);
            using var disabled = await client.PutAsJsonAsync($"/api/cron-jobs/{job.GetProperty("id").GetGuid()}",
                Body(("expectedRevision", job.GetProperty("revision").GetInt64()), ("deliveryBindingId", text)), token);
            Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
            Assert.Equal("binding_unavailable", (await disabled.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private sealed class ModelCatalogHandler : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var json = path.EndsWith("/v1/models", StringComparison.Ordinal)
                ? "{\"data\":[{\"id\":\"test-model\",\"n_ctx\":8192}]}"
                : "{\"n_ctx\":8192}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
