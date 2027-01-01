using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// AC13, AC14, AC21, AC22, AC24, AC25, AC87: the fixed provider scope through the routes and the database, with two
// Users and two Administrators. Application code runs as the restricted serving role.
public sealed class ProviderScopePostgreSqlTests
{
    private static string Cs => InstanceScope.ConnectionString!;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<CurrentUser> AccountAsync(string key, string role)
    {
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, key, key));
        return new CurrentUser(user.Id, key, role);
    }

    // A deployment's chat service, as the import leaves it, so every account starts from a usable shared default.
    private static async Task<(CurrentUser Admin, CurrentUser OtherAdmin, CurrentUser User, CurrentUser OtherUser)> AccountsAsync() => (
        await AccountAsync($"scope-admin-{Guid.NewGuid():N}", AccountRoles.Administrator),
        await AccountAsync($"scope-admin2-{Guid.NewGuid():N}", AccountRoles.Administrator),
        await AccountAsync($"scope-user-{Guid.NewGuid():N}", AccountRoles.User),
        await AccountAsync($"scope-user2-{Guid.NewGuid():N}", AccountRoles.User));

    private static async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var result = await command.ExecuteScalarAsync(Token);
        return result is null or DBNull ? default : (T)result;
    }

    private static async Task<Guid> ProviderOfAsync(Guid conversation) =>
        await ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", conversation));

    private static object ProviderBody(string name, string type, string? baseUrl = null, string model = "model", object? configuration = null) => new
    {
        name,
        type,
        baseUrl,
        model,
        requestTimeoutSeconds = 60,
        enabled = true,
        displayOrder = 0,
        configuration
    };

    private static async Task<Guid> CreateProviderAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/api/providers", body, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
    }

    private static HttpClient ClientFor(DatabaseApplicationFactory factory) => factory.CreateClient();

    private static async Task<Guid> InstanceChatAsync() =>
        await ScalarAsync<Guid>("SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL");

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, Token);
        return response.StatusCode;
    }

    [PostgreSqlFact]
    public async Task TheSchemaFixesScopeByKindAndRejectsAForeignReferenceAsItRejectsAnAbsentOne()
    {
        var (admin, _, user, otherUser) = await AccountsAsync();
        var shared = await InstanceChatAsync();
        var foreignNative = Guid.NewGuid();
        var ownNative = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT INTO providers (id, owner_user_id, name, type, model, request_timeout_seconds, enabled, display_order) VALUES
                (@foreign, @other, 'Their Codex', 'codex', 'm', 60, TRUE, 0), (@own, @user, 'My Codex', 'codex', 'm', 60, TRUE, 0);
            """, ("foreign", foreignNative), ("own", ownNative), ("other", otherUser.Id), ("user", user.Id));

        // Kind and scope together, for everyone including the schema owner.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO providers (id, owner_user_id, name, type, model, request_timeout_seconds, enabled, display_order) VALUES (gen_random_uuid(), @owner, 'Owned llama', 'llama.cpp', 'm', 60, TRUE, 0)", ("owner", user.Id)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO providers (id, owner_user_id, name, type, model, request_timeout_seconds, enabled, display_order) VALUES (gen_random_uuid(), NULL, 'Ownerless Codex', 'codex', 'm', 60, TRUE, 0)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("UPDATE providers SET owner_user_id=@other WHERE id=@id", ("other", otherUser.Id), ("id", ownNative)));
        // An instance default can never name a private provider.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("UPDATE provider_defaults SET default_compaction_provider_id=@id WHERE owner_user_id IS NULL", ("id", ownNative)));
        // A private row holds a Chat preference and nothing else.
        await ExecuteAsync("INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@user, @id)", ("user", user.Id), ("id", ownNative));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("UPDATE provider_defaults SET default_compaction_provider_id=@shared WHERE owner_user_id=@user", ("shared", shared), ("user", user.Id)));

        // AC14: through the serving role, inside the owner's transaction.
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @user, 'Agent', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES (@conversation, @user, @agent, 'Mine', @shared, 'm');
            """, ("agent", agent), ("user", user.Id), ("conversation", conversation), ("shared", shared));
        async Task<PostgresException> AssignAsync(Guid provider)
        {
            await using var scope = await OwnerDb.BeginAsync(Cs, user.Id, Token);
            await using var command = new NpgsqlCommand("UPDATE conversations SET provider_id=@provider WHERE id=@id", scope.Connection, scope.Transaction);
            command.Parameters.AddWithValue("provider", provider);
            command.Parameters.AddWithValue("id", conversation);
            return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Token));
        }
        var foreign = await AssignAsync(foreignNative);
        var absent = await AssignAsync(Guid.NewGuid());
        Assert.Equal(absent.SqlState, foreign.SqlState);
        Assert.Equal(absent.ConstraintName, foreign.ConstraintName);
        Assert.Equal(absent.MessageText, foreign.MessageText);
        Assert.DoesNotContain("Their Codex", foreign.Message);
        await using (var scope = await OwnerDb.BeginAsync(Cs, user.Id, Token))
        {
            await using var own = new NpgsqlCommand("UPDATE conversations SET provider_id=@provider WHERE id=@id", scope.Connection, scope.Transaction);
            own.Parameters.AddWithValue("provider", ownNative);
            own.Parameters.AddWithValue("id", conversation);
            Assert.Equal(1, await own.ExecuteNonQueryAsync(Token));
            await scope.CommitAsync(Token);
        }
        // Row-level security shows the union only, without an administrator exception.
        await using (var other = await OwnerDb.ScopeAsync(Cs, admin.Id, Token))
        {
            await using var count = new NpgsqlCommand("SELECT count(*) FROM providers WHERE id=ANY(@ids)", other.Connection);
            count.Parameters.AddWithValue("ids", new[] { foreignNative, ownNative, shared });
            Assert.Equal(1L, await count.ExecuteScalarAsync(Token));
        }
    }

    [PostgreSqlFact]
    public async Task AUserIsDeniedSharedManagementButManagesOwnNativeWithinItsBoundsAndForeignIdsReadAsAbsent()
    {
        var (admin, otherAdmin, user, otherUser) = await AccountsAsync();
        var shared = await InstanceChatAsync();
        await using var userFactory = new DatabaseApplicationFactory(Cs, user);
        using var userClient = ClientFor(userFactory);
        await using var adminFactory = new DatabaseApplicationFactory(Cs, admin);
        using var adminClient = ClientFor(adminFactory);
        await using var otherAdminFactory = new DatabaseApplicationFactory(Cs, otherAdmin);
        using var otherAdminClient = ClientFor(otherAdminFactory);

        // AC22: every shared-management route refuses a User, whatever the body says.
        var sharedBefore = await ScalarAsync<long>("SELECT count(*) FROM providers WHERE owner_user_id IS NULL");
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Post, "/api/providers", ProviderBody("Mine", "llama.cpp", "http://evil.invalid/")));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Post, "/api/providers/model-catalog", ProviderBody("Probe", "llama.cpp", "http://internal.invalid/")));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Put, $"/api/providers/{shared}", ProviderBody("Renamed", "llama.cpp", "http://evil.invalid/")));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Delete, $"/api/providers/{shared}"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Get, $"/api/providers/{shared}/deletion-preview"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Put, "/api/providers/reorder", new { providerIds = new[] { shared } }));
        foreach (var path in new[] { "/api/admin/providers", "/api/settings", "/api/command-templates", "/api/web-search/settings", "/api/ebay/settings", "/api/language-packs", "/api/language-packs/runtime", "/api/https", "/api/runtime", "/api/channel-plugins" })
            Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Get, path));
        foreach (var role in new[] { "compaction", "embedding", "skill-learning", "memory-curator", "speech-to-text", "text-to-speech", "image-generation" })
            Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Put, $"/api/providers/default-{role}/{shared}"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(userClient, HttpMethod.Put, $"/api/admin/providers/default-chat/{shared}"));
        Assert.Equal(sharedBefore, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE owner_user_id IS NULL"));

        // Own native: the kind fixes the scope; an owner, scope or endpoint field cannot widen it.
        var native = await CreateProviderAsync(userClient, new { name = "My Codex", type = "codex", model = "gpt", requestTimeoutSeconds = 60, enabled = true, displayOrder = 0, ownerUserId = otherUser.Id, scope = "instance" });
        Assert.Equal(user.Id, await ScalarAsync<Guid>("SELECT owner_user_id FROM providers WHERE id=@id", ("id", native)));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(userClient, HttpMethod.Post, "/api/providers", ProviderBody("Launch", "codex", configuration: new { executable = "/bin/sh" })));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(userClient, HttpMethod.Post, "/api/providers", ProviderBody("Endpoint", "codex", "http://evil.invalid/")));
        // An Administrator's own native provider is just as private (spec 7.1).
        var adminNative = await CreateProviderAsync(adminClient, new { name = "Admin Codex", type = "codex", model = "gpt", requestTimeoutSeconds = 60, enabled = true, displayOrder = 0 });

        // AC13: foreign private ids answer as absent ones, for a User and for another Administrator.
        foreach (var (client, foreign) in new[] { (userClient, adminNative), (otherAdminClient, native), (adminClient, native) })
        {
            var absent = Guid.NewGuid();
            foreach (var (method, suffix, body) in new (HttpMethod, string, object?)[]
                {
                    (HttpMethod.Put, "", new { name = "Taken", type = "codex", model = "m", requestTimeoutSeconds = 60, enabled = true, displayOrder = 0 }),
                    (HttpMethod.Delete, "", null),
                    (HttpMethod.Get, "/deletion-preview", null),
                    (HttpMethod.Get, "/status", null),
                    (HttpMethod.Get, "/models", null),
                    (HttpMethod.Get, "/capabilities", null),
                    (HttpMethod.Get, "/authentication", null),
                })
            {
                var foreignStatus = await StatusAsync(client, method, $"/api/providers/{foreign}{suffix}", body);
                Assert.Equal(await StatusAsync(client, method, $"/api/providers/{absent}{suffix}", body), foreignStatus);
                Assert.Equal(HttpStatusCode.NotFound, foreignStatus);
            }
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, HttpMethod.Put, $"/api/providers/default-chat/{foreign}"));
        }
        // A foreign native provider cannot be selected for a conversation either, nor an instance default.
        var conversation = await PostgresTestSupport.CreateConversation(userClient);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(userClient, HttpMethod.Put, $"/api/conversations/{conversation.Id}/provider/{adminNative}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(adminClient, HttpMethod.Put, $"/api/providers/default-compaction/{adminNative}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(adminClient, HttpMethod.Put, $"/api/admin/providers/default-chat/{adminNative}"));

        // A native sign-in id belongs to nobody else, and a shared kind has no personal sign-in.
        foreach (var kind in new[] { "codex", "claude-code" })
        {
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(userClient, HttpMethod.Get, $"/api/provider-plugins/{kind}/authentication/login/someone-elses-login"));
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(userClient, HttpMethod.Delete, $"/api/provider-plugins/{kind}/authentication/login/someone-elses-login"));
        }
        Assert.NotEqual(HttpStatusCode.Created, await StatusAsync(userClient, HttpMethod.Post, "/api/provider-plugins/llama.cpp/authentication/login"));
    }

    [PostgreSqlFact]
    public async Task ProjectionsCarryNoSharedEndpointConfigurationOrForeignRows()
    {
        var (admin, _, user, otherUser) = await AccountsAsync();
        var shared = await InstanceChatAsync();
        await ExecuteAsync("""
            UPDATE providers SET configuration=configuration || '{"apiKey":"SHARED-SECRET-VALUE"}'::jsonb, base_url='http://internal.invalid/secret-path/' WHERE id=@id;
            INSERT INTO providers (id, owner_user_id, name, type, model, request_timeout_seconds, enabled, display_order, configuration) VALUES
                (gen_random_uuid(), @user, 'My Codex', 'codex', 'm', 60, TRUE, 0, '{}'::jsonb),
                (gen_random_uuid(), @other, 'Their private Codex', 'codex', 'm', 60, TRUE, 0, '{}'::jsonb),
                (gen_random_uuid(), NULL, 'Switched off', 'llama.cpp', 'm', 60, FALSE, 1, '{}'::jsonb);
            """, ("id", shared), ("user", user.Id), ("other", otherUser.Id));
        await using var userFactory = new DatabaseApplicationFactory(Cs, user);
        using var userClient = ClientFor(userFactory);
        var text = await userClient.GetStringAsync("/api/providers", Token);
        Assert.DoesNotContain("SHARED-SECRET-VALUE", text);
        Assert.DoesNotContain("internal.invalid", text);
        Assert.DoesNotContain("Their private Codex", text);
        Assert.DoesNotContain("Switched off", text);
        Assert.DoesNotContain("ownerUserId", text);
        var visible = JsonSerializer.Deserialize<JsonElement>(text);
        var names = visible.EnumerateArray().Select(row => row.GetProperty("name").GetString()).ToArray();
        Assert.Contains("My Codex", names);
        Assert.All(visible.EnumerateArray(), row => Assert.Equal(row.GetProperty("name").GetString() == "My Codex" ? "personal" : "instance", row.GetProperty("scope").GetString()));
        var sharedRow = visible.EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == shared);
        Assert.Equal("instance", sharedRow.GetProperty("scope").GetString());
        Assert.False(sharedRow.TryGetProperty("baseUrl", out _));
        Assert.Equal(JsonValueKind.Null, sharedRow.GetProperty("configuration").ValueKind);
        // The chat bootstrap says what can start, with no endpoint either.
        var bootstrap = await userClient.GetStringAsync("/api/client/bootstrap", Token);
        Assert.DoesNotContain("internal.invalid", bootstrap);

        // An Administrator gets the shared catalog in full, and still not a private row.
        await using var adminFactory = new DatabaseApplicationFactory(Cs, admin);
        using var adminClient = ClientFor(adminFactory);
        var full = await adminClient.GetStringAsync("/api/admin/providers", Token);
        Assert.Contains("internal.invalid", full);
        Assert.Contains("Switched off", full);
        Assert.DoesNotContain("My Codex", full);
        Assert.DoesNotContain("Their private Codex", full);
    }

    [PostgreSqlFact]
    public async Task AFreshAccountChatsThroughTheSharedDefaultAndWithoutOneIsOfferedOnlyItsOwnSignIns()
    {
        var (admin, _, user, _) = await AccountsAsync();
        var shared = await InstanceChatAsync();
        await using var factory = new DatabaseApplicationFactory(Cs, user);
        using var client = ClientFor(factory);
        var conversation = await PostgresTestSupport.CreateConversation(client);
        Assert.Equal(shared, await ProviderOfAsync(conversation.Id));

        var ready = await client.GetFromJsonAsync<JsonElement>("/api/account/providers", Token);
        Assert.Equal(new[] { "codex", "claude-code" }, ready.GetProperty("kinds").EnumerateArray().Select(kind => kind.GetProperty("kind").GetString()));
        Assert.All(ready.GetProperty("kinds").EnumerateArray(), kind => Assert.Equal("unknown", kind.GetProperty("status").GetProperty("state").GetString()));
        Assert.Equal(shared, ready.GetProperty("defaultChat").GetProperty("instanceDefault").GetProperty("id").GetGuid());

        // No shared default: accurate availability, the two sign-in routes, and no silent choice.
        await ExecuteAsync("UPDATE conversations SET provider_id=@shared WHERE provider_id=@shared", ("shared", shared));
        await ExecuteAsync("UPDATE provider_defaults SET default_chat_provider_id=NULL, default_compaction_provider_id=NULL WHERE owner_user_id IS NULL");
        var none = await client.GetFromJsonAsync<JsonElement>("/api/account/providers", Token);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("defaultChat").GetProperty("instanceDefault").ValueKind);
        Assert.Equal(2, none.GetProperty("kinds").GetArrayLength());
        var bootstrap = await client.GetFromJsonAsync<JsonElement>("/api/client/bootstrap", Token);
        Assert.False(bootstrap.GetProperty("providers").GetProperty("sharedChatAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, bootstrap.GetProperty("providers").GetProperty("defaultChatProviderId").ValueKind);
        using (var agents = await client.PostAsJsonAsync("/api/agents", new { name = "Second", systemPrompt = "Prompt" }, Token))
        {
            var agent = (await agents.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
            using var refused = await client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title = "No provider" }, Token);
            Assert.False(refused.IsSuccessStatusCode);
        }

        // Own native sign-in then gives this one account a preference, and nobody else anything.
        var native = await CreateProviderAsync(client, new { name = "Mine", type = "codex", model = "gpt", requestTimeoutSeconds = 60, enabled = true, displayOrder = 0 });
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(client, HttpMethod.Put, $"/api/providers/default-chat/{native}"));
        Assert.Equal(native, await new ProviderRegistryStore(PostgresTestSupport.Configuration(Cs, "unused", "unused")).GetDefaultChatAsync(user.Id, Token) is { } chosen ? chosen.Id : Guid.Empty);
        Assert.Null(await new ProviderRegistryStore(PostgresTestSupport.Configuration(Cs, "unused", "unused")).GetDefaultChatAsync(admin.Id, Token));
    }

    [PostgreSqlFact]
    public async Task PersonalDefaultsAndDeletionStayWithinTheirOwnerAndCapabilityChecksHold()
    {
        var (admin, _, user, otherUser) = await AccountsAsync();
        var shared = await InstanceChatAsync();
        await using var factory = new DatabaseApplicationFactory(Cs, user);
        using var client = ClientFor(factory);
        await using var adminFactory = new DatabaseApplicationFactory(Cs, admin);
        using var adminClient = ClientFor(adminFactory);
        var native = await CreateProviderAsync(client, new { name = "Mine", type = "codex", model = "gpt", requestTimeoutSeconds = 60, enabled = true, displayOrder = 0 });
        var second = await CreateProviderAsync(client, new { name = "Mine too", type = "claude-code", model = "claude", requestTimeoutSeconds = 60, enabled = true, displayOrder = 1 });

        // Chat preference reaches only this owner; the instance default and other accounts are untouched.
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(client, HttpMethod.Put, $"/api/providers/default-chat/{native}"));
        var registry = new ProviderRegistryStore(PostgresTestSupport.Configuration(Cs, "unused", "unused"));
        Assert.Equal(native, (await registry.GetDefaultChatAsync(user.Id, Token))!.Id);
        Assert.Equal(shared, (await registry.GetDefaultChatAsync(otherUser.Id, Token))!.Id);
        Assert.Equal(shared, (await registry.GetInstanceDefaultChatAsync(Token))!.Id);
        // Native sign-in implies no auxiliary capability: those stay the instance's, never this preference.
        Assert.NotEqual(native, (await registry.GetDefaultCompactionAsync(user.Id, Token))?.Id);
        Assert.NotEqual(native, (await registry.GetDefaultMemoryCuratorAsync(user.Id, Token))?.Id);
        // A purpose the shared service's kind cannot serve is refused without changing the row.
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(adminClient, HttpMethod.Put, $"/api/providers/default-speech-to-text/{shared}"));
        // Explicitly unavailable stays unavailable, with no fallback, until an Administrator chooses.
        await ExecuteAsync("UPDATE provider_defaults SET unavailable_default_roles=ARRAY['compaction'] WHERE owner_user_id IS NULL");
        Assert.Null(await registry.GetDefaultCompactionAsync(user.Id, Token));
        Assert.Null(await registry.GetDefaultMemoryCuratorAsync(user.Id, Token));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(adminClient, HttpMethod.Put, $"/api/providers/default-compaction/{shared}"));
        Assert.Equal(shared, (await registry.GetDefaultCompactionAsync(user.Id, Token))!.Id);

        // Deleting the preferred native provider needs a choice first, and only ever touches this owner.
        var conversation = await PostgresTestSupport.CreateConversation(client);
        Assert.Equal(native, await ProviderOfAsync(conversation.Id));
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(client, HttpMethod.Delete, $"/api/providers/{native}"));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(client, HttpMethod.Put, $"/api/providers/default-chat/{second}"));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(client, HttpMethod.Delete, $"/api/providers/{native}"));
        // The owner's own explicit replacement, not a silent switch to a shared API.
        Assert.Equal(second, await ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", conversation.Id)));
        Assert.Equal(shared, (await registry.GetDefaultChatAsync(otherUser.Id, Token))!.Id);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM provider_defaults WHERE owner_user_id=@user AND default_chat_provider_id=@second", ("user", user.Id), ("second", second)));
    }

    private sealed record RetirementFixture(Guid Provider, Guid Replacement, Guid ActiveConversation, Guid IdleConversation, Guid IdleCron, Guid Project, Guid HistoricalRun);

    // Three accounts depend on a shared provider: one with a running turn, one idle with a cron job, a project pin and
    // a personal preference, and a disabled one. A fourth has only its own native provider and must be left alone.
    private static async Task<RetirementFixture> RetirementScenarioAsync(CurrentUser active, CurrentUser idle, CurrentUser disabled, CurrentUser unrelated, Guid replacement)
    {
        var provider = Guid.NewGuid();
        var (activeAgent, idleAgent, disabledAgent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (activeConversation, idleConversation, disabledConversation) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (cron, project, historical, running) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync("""
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
            VALUES (@provider, NULL, 'Retiring service', 'llama.cpp', 'http://retiring.invalid/', 'old-model', 60, TRUE, 5, '{"baseUrl":"http://retiring.invalid/"}');
            INSERT INTO providers (id, owner_user_id, name, type, model, request_timeout_seconds, enabled, display_order)
            VALUES (gen_random_uuid(), @unrelated, 'Unrelated Codex', 'codex', 'm', 60, TRUE, 0);
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES
                (@activeAgent, @active, 'A', 'P'), (@idleAgent, @idle, 'B', 'P'), (@disabledAgent, @disabled, 'C', 'P');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES
                (@activeConversation, @active, @activeAgent, 'Busy', @provider, 'old-model'),
                (@idleConversation, @idle, @idleAgent, 'PRIVATE-TITLE', @provider, 'old-model'),
                (@disabledConversation, @disabled, @disabledAgent, 'Disabled', @provider, 'old-model');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at) VALUES (@historical, @idle, @idleConversation, 'succeeded', clock_timestamp());
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at) VALUES (@running, @active, @activeConversation, 'running', clock_timestamp());
            INSERT INTO projects (id, owner_user_id, name, default_branch, default_provider_id, default_model, state)
            VALUES (@project, @idle, 'Pinned', 'main', @provider, 'old-model', 'creating');
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@idle, @provider);
            UPDATE users SET state='disabled' WHERE id=@disabled;
            """,
            ("provider", provider), ("unrelated", unrelated.Id), ("activeAgent", activeAgent), ("idleAgent", idleAgent), ("disabledAgent", disabledAgent),
            ("active", active.Id), ("idle", idle.Id), ("disabled", disabled.Id),
            ("activeConversation", activeConversation), ("idleConversation", idleConversation), ("disabledConversation", disabledConversation),
            ("historical", historical), ("running", running), ("project", project));
        return new(provider, replacement, activeConversation, idleConversation, cron, project, historical);
    }

    [PostgreSqlFact]
    public async Task ASharedRemovalFencesFirstVisitsEveryOwnerInBoundedTransactionsAndFinishesWhenWorkSettles()
    {
        var (admin, otherAdmin, activeUser, idleUser) = await AccountsAsync();
        var disabled = await AccountAsync($"scope-disabled-{Guid.NewGuid():N}", AccountRoles.User);
        var replacement = await InstanceChatAsync();
        var fixture = await RetirementScenarioAsync(activeUser, idleUser, disabled, otherAdmin, replacement);
        var snapshotName = await ScalarAsync<string>("SELECT provider_name FROM runs WHERE id=@id", ("id", fixture.HistoricalRun));
        await using var factory = new DatabaseApplicationFactory(Cs, admin);
        using var client = ClientFor(factory);

        // A safe aggregate: counts only, with no private title, account or conversation identifier.
        var previewText = await client.GetStringAsync($"/api/providers/{fixture.Provider}/deletion-preview", Token);
        Assert.DoesNotContain("PRIVATE-TITLE", previewText);
        Assert.DoesNotContain(idleUser.Id.ToString(), previewText);
        Assert.DoesNotContain(fixture.IdleConversation.ToString(), previewText);
        var preview = JsonSerializer.Deserialize<JsonElement>(previewText);
        Assert.Equal(3, preview.GetProperty("conversationCount").GetInt64());
        Assert.Equal(3, preview.GetProperty("affectedOwners").GetInt64());
        Assert.Equal(1, preview.GetProperty("projectCount").GetInt64());
        Assert.Equal(1, preview.GetProperty("personalPreferenceCount").GetInt64());
        Assert.True(preview.GetProperty("activeWork").GetBoolean());
        Assert.Equal(replacement, preview.GetProperty("replacementProviderId").GetGuid());

        // Stale expectations change nothing.
        using (var stale = await client.DeleteAsync($"/api/providers/{fixture.Provider}?expectedConversationCount=2&expectedReplacementProviderId={replacement}&expectedReplacementModel=x", Token))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id AND retiring_at IS NULL AND enabled", ("id", fixture.Provider)));

        // A running turn delays the removal without blocking the fence or anyone else's migration.
        using (var started = await client.DeleteAsync($"/api/providers/{fixture.Provider}", Token))
        {
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            var progress = await started.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal("retiring", progress.GetProperty("status").GetString());
            Assert.Equal(1, progress.GetProperty("ownersPending").GetInt32());
        }
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id AND retiring_at IS NOT NULL AND NOT enabled", ("id", fixture.Provider)));

        // The fence: no new reference, through the database or a route, for anyone.
        await using (var idleFactory = new DatabaseApplicationFactory(Cs, idleUser))
        {
            using var idleClient = ClientFor(idleFactory);
            var own = await PostgresTestSupport.CreateConversation(idleClient);
            Assert.Equal(replacement, await ProviderOfAsync(own.Id));
            Assert.NotEqual(HttpStatusCode.OK, await StatusAsync(idleClient, HttpMethod.Put, $"/api/conversations/{own.Id}/provider/{fixture.Provider}"));
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(idleClient, HttpMethod.Put, $"/api/providers/default-chat/{fixture.Provider}"));
        }
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("UPDATE conversations SET provider_id=@p WHERE id=@c", ("p", fixture.Provider), ("c", fixture.IdleConversation)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("UPDATE provider_defaults SET default_skill_learning_provider_id=@p WHERE owner_user_id IS NULL", ("p", fixture.Provider)));
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(client, HttpMethod.Put, $"/api/providers/{fixture.Provider}", ProviderBody("Back", "llama.cpp", "http://retiring.invalid/")));

        // The idle owner moved to the approved shared replacement; the disabled one too, without being reactivated.
        Assert.Equal(replacement, await ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", fixture.IdleConversation)));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM provider_defaults WHERE owner_user_id=@idle", ("idle", idleUser.Id)));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM projects WHERE id=@id AND default_provider_id IS NULL AND default_model IS NULL AND revision>1", ("id", fixture.Project)));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM conversations WHERE owner_user_id=@disabled AND provider_id=@p", ("disabled", disabled.Id), ("p", fixture.Provider)));
        Assert.Equal("disabled", await ScalarAsync<string>("SELECT state FROM users WHERE id=@id", ("id", disabled.Id)));
        // The busy owner's conversation has not moved under its running turn, and its work is not replayed.
        Assert.Equal(fixture.Provider, await ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", fixture.ActiveConversation)));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM runs WHERE conversation_id=@id AND status='running'", ("id", fixture.ActiveConversation)));
        Assert.Equal(snapshotName, await ScalarAsync<string>("SELECT provider_name FROM runs WHERE id=@id", ("id", fixture.HistoricalRun)));

        // The durable row lets a worker finish it after the request, or a restart, is gone.
        var retirements = factory.Services.GetRequiredService<ProviderRetirementProcessor>();
        Assert.False((await retirements.ProcessAsync(fixture.Provider, Token)).Completed);
        await ExecuteAsync("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE conversation_id=@id", ("id", fixture.ActiveConversation));
        // An approved replacement that no longer serves conversations takes nothing: the selection waits, with the fix named.
        await ExecuteAsync("UPDATE providers SET configuration=configuration || jsonb_build_object('useFor', jsonb_build_array('embeddings')) WHERE id=@id", ("id", replacement));
        var withoutReplacement = await retirements.ProcessAsync(fixture.Provider, Token);
        Assert.False(withoutReplacement.Completed);
        Assert.Contains("Choose an enabled default chat provider", withoutReplacement.Blocker, StringComparison.Ordinal);
        Assert.Equal(fixture.Provider, await ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", fixture.ActiveConversation)));
        await ExecuteAsync("UPDATE providers SET configuration=configuration || jsonb_build_object('useFor', jsonb_build_array('conversations')) WHERE id=@id", ("id", replacement));
        Assert.True((await retirements.ProcessAsync(fixture.Provider, Token)).Completed);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id", ("id", fixture.Provider)));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM provider_retirements WHERE provider_id=@id", ("id", fixture.Provider)));
        Assert.Equal(replacement, await ScalarAsync<Guid>("SELECT provider_id FROM conversations WHERE id=@id", ("id", fixture.ActiveConversation)));
        // History keeps naming what ran.
        Assert.Equal(snapshotName, await ScalarAsync<string>("SELECT provider_name FROM runs WHERE id=@id", ("id", fixture.HistoricalRun)));
        // The replacement was shared, and the unrelated owner's private row is exactly as it was.
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE owner_user_id=@owner", ("owner", otherAdmin.Id)));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id AND owner_user_id IS NULL", ("id", replacement)));
    }

    [PostgreSqlFact]
    public async Task ASharedDefaultOrMissingReplacementBlocksRemovalAndAPurgedOwnerIsHarmless()
    {
        var (admin, _, user, otherUser) = await AccountsAsync();
        var chat = await InstanceChatAsync();
        await using var factory = new DatabaseApplicationFactory(Cs, admin);
        using var client = ClientFor(factory);
        // The instance default itself cannot be removed.
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(client, HttpMethod.Delete, $"/api/providers/{chat}"));
        var extra = await CreateProviderAsync(client, ProviderBody("Extra", "llama.cpp", "http://extra.invalid/"));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @user, 'A', 'P');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES (@conversation, @user, @agent, 'T', @extra, 'model');
            UPDATE provider_defaults SET default_chat_provider_id=NULL, default_compaction_provider_id=NULL WHERE owner_user_id IS NULL;
            """, ("agent", agent), ("user", user.Id), ("conversation", conversation), ("extra", extra));
        // With no approved shared replacement it refuses, and never reaches for a private provider.
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(client, HttpMethod.Delete, $"/api/providers/{extra}"));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id AND enabled AND retiring_at IS NULL", ("id", extra)));
        // A deleted owner on the way through leaves nothing to migrate.
        await ExecuteAsync("DELETE FROM users WHERE id=@user", ("user", user.Id));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(client, HttpMethod.Delete, $"/api/providers/{extra}"));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM providers WHERE id=@id", ("id", extra)));
        Assert.NotEqual(otherUser.Id, Guid.Empty);
    }

    [PostgreSqlFact]
    public async Task ASharedRemovalWhoseProviderVanishesBeforeItsFenceAnswersNotFound()
    {
        var (admin, _, _, _) = await AccountsAsync();
        await using var factory = new DatabaseApplicationFactory(Cs, admin);
        using var client = ClientFor(factory);
        var extra = await CreateProviderAsync(client, ProviderBody("Raced", "llama.cpp", "http://raced.invalid/"));

        // The barrier is the instance lock the fence takes: the request has read the row and its preview, and waits.
        await using var winner = new NpgsqlConnection(Cs);
        await winner.OpenAsync(Token);
        await using var transaction = await winner.BeginTransactionAsync(Token);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", winner, transaction))
            await hold.ExecuteScalarAsync(Token);
        var losing = client.DeleteAsync($"/api/providers/{extra}", Token);
        await using (var blocked = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", winner, transaction))
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (await blocked.ExecuteScalarAsync(Token) is not true)
            {
                Assert.True(DateTime.UtcNow < deadline, "The removal never waited on the instance lock.");
                Assert.False(losing.IsCompleted);
                await Task.Delay(20, Token);
            }
        }
        // The other removal finishes first, as ProviderRetirementProcessor.TryFinishAsync does under the same lock.
        await using (var finish = new NpgsqlCommand("DELETE FROM providers WHERE id=@id", winner, transaction))
        {
            finish.Parameters.AddWithValue("id", extra);
            Assert.Equal(1, await finish.ExecuteNonQueryAsync(Token));
        }
        await transaction.CommitAsync(Token);

        using var response = await losing;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM provider_retirements WHERE provider_id=@id", ("id", extra)));
    }

    // The same race one step earlier: the provider goes between the request's scope read and its preview. The request
    // carries the expectations of a preview that showed conversations; "details changed" would send the Administrator
    // to a preview of a provider that does not exist.
    [PostgreSqlFact]
    public async Task ASharedRemovalWhoseProviderVanishedAnswersNotFoundWhateverItExpected()
    {
        var (admin, _, _, _) = await AccountsAsync();
        var chat = await InstanceChatAsync();
        await using var factory = new DatabaseApplicationFactory(Cs, admin);
        using var client = ClientFor(factory);
        var extra = await CreateProviderAsync(client, ProviderBody("Raced", "llama.cpp", "http://raced.invalid/"));

        // The barrier is the retirements table, which the removal's shared preview and fence read and its scope read does
        // not: a session waits on it while the other removal deletes the provider. What this proves: the 404 and its
        // text for a removal that carries expectations, and that no retirement row is left. What it does not prove is
        // which read found the provider gone: by code order the first statement of the request to touch the table is
        // the preview (ProviderDeletion.DeleteAsync), but the one waiter reads as "COMMIT" in pg_stat_activity, so it
        // cannot be told from outside that it is the request in its preview and not the request before its scope read
        // (tried 2026-11-11 by matching the waiting statement's text).
        await using var winner = new NpgsqlConnection(Cs);
        await winner.OpenAsync(Token);
        await using var transaction = await winner.BeginTransactionAsync(Token);
        await using (var hold = new NpgsqlCommand("LOCK TABLE provider_retirements IN ACCESS EXCLUSIVE MODE", winner, transaction))
            await hold.ExecuteNonQueryAsync(Token);
        var losing = client.DeleteAsync(
            $"/api/providers/{extra}?expectedConversationCount=3&expectedReplacementProviderId={chat}&expectedReplacementModel=m", Token);
        await using (var blocked = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))
            """, winner, transaction))
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (await blocked.ExecuteScalarAsync(Token) is not true)
            {
                Assert.True(DateTime.UtcNow < deadline, "The removal never waited on the barrier.");
                Assert.False(losing.IsCompleted);
                await Task.Delay(20, Token);
            }
        }
        await using (var finish = new NpgsqlCommand("DELETE FROM providers WHERE id=@id", winner, transaction))
        {
            finish.Parameters.AddWithValue("id", extra);
            Assert.Equal(1, await finish.ExecuteNonQueryAsync(Token));
        }
        await transaction.CommitAsync(Token);

        using var response = await losing;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("This provider no longer exists: it was removed elsewhere, or it is not yours. Reload Settings to see the current providers.",
            (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("error").GetString());
        // Its preview answers the same, not a made-up preview of nothing.
        using var preview = await client.GetAsync($"/api/providers/{extra}/deletion-preview", Token);
        Assert.Equal(HttpStatusCode.NotFound, preview.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM provider_retirements WHERE provider_id=@id", ("id", extra)));
    }

    [PostgreSqlFact]
    public async Task GlobalRulesAndTemplatesBindEveryAccountAndOutliveTheirCreatorAndNarrowerRulesCannotRelaxThem()
    {
        var (admin, otherAdmin, user, _) = await AccountsAsync();
        var configuration = PostgresTestSupport.Configuration(Cs, "unused", "unused");
        var rules = new DenyRuleStore(configuration);
        var definition = new DenyRuleDefinition(DenyRuleKind.Tool, DenyRuleEffect.Deny, null, "web_fetch", "");
        var created = await rules.CreateAsync(admin.Id, administrator: true, new(DenyRuleScope.Global, null, null, definition, true, null), Token);
        Assert.Equal(DenyRuleMutationStatus.Succeeded, created.Status);
        Assert.Null(await ScalarAsync<Guid?>("SELECT owner_user_id FROM deny_rules WHERE id=@id", ("id", created.Rule!.Id)));

        // A User's run sees it, and another Administrator may manage it; it is nobody's private rule.
        Assert.Contains(await rules.LoadApplicableAsync(user.Id, null, null, Token), rule => rule.Id == created.Rule.Id);
        Assert.Contains(await rules.ListAsync(otherAdmin.Id, Token), rule => rule.Id == created.Rule.Id);

        // A narrower allow cannot lift it: the rule set denies despite the agent's allow.
        var agent = Guid.NewGuid();
        await ExecuteAsync("INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @user, 'A', 'P')", ("agent", agent), ("user", user.Id));
        var allow = await rules.CreateAsync(user.Id, administrator: false, new(DenyRuleScope.Agent, null, agent,
            new DenyRuleDefinition(DenyRuleKind.Tool, DenyRuleEffect.Allow, null, "web_fetch", ""), true, null), Token);
        Assert.Equal(user.Id, await ScalarAsync<Guid>("SELECT owner_user_id FROM deny_rules WHERE id=@id", ("id", allow.Rule!.Id)));
        // That private rule is its owner's: another Administrator neither lists nor reaches it.
        Assert.DoesNotContain(await rules.ListAsync(admin.Id, Token), rule => rule.Id == allow.Rule.Id);
        Assert.Equal(DenyRuleMutationStatus.NotFound, await rules.DeleteAsync(admin.Id, administrator: true, allow.Rule.Id, null, Token));
        var set = DenyRuleSet.Create(await rules.LoadApplicableAsync(user.Id, agent, null, Token), null, null);
        var evaluation = DenyRuleEvaluator.Evaluate(set, new("web_fetch", null, []), () => throw new InvalidOperationException("No shell text here."), null);
        Assert.Equal(DenyRuleScope.Global, Assert.Single(evaluation.Denials).Scope);

        var templates = new CommandTemplateStore(configuration);
        var (status, template) = await templates.CreateAsync(admin.Id, $"t{Guid.NewGuid():N}"[..20], "Body", Token);
        Assert.Equal(CommandTemplateStore.WriteStatus.Written, status);
        Assert.Contains(await templates.ListAsync(Token), item => item.Id == template!.Id);

        // Creator deletion takes neither with it.
        await ExecuteAsync("DELETE FROM users WHERE id=@id", ("id", admin.Id));
        Assert.Contains(await rules.LoadApplicableAsync(user.Id, null, null, Token), rule => rule.Id == created.Rule.Id);
        Assert.Contains(await templates.ListAsync(Token), item => item.Id == template!.Id);
    }

    // A caller who gives up while another change holds the lock must not cost the pool a connection.
    [PostgreSqlFact]
    public async Task AProviderChangeCancelledWhileItWaitsForTheLockReturnsItsConnection()
    {
        var (admin, _, _, _) = await AccountsAsync();
        var application = $"provider-lock-{Guid.NewGuid():N}";
        await using var factory = new DatabaseApplicationFactory(
            new NpgsqlConnectionStringBuilder(Cs) { MaxPoolSize = 3, Timeout = 3, ApplicationName = application }.ConnectionString, admin);
        using var client = ClientFor(factory);
        await using (var holder = new NpgsqlConnection(Cs))
        {
            await holder.OpenAsync(Token);
            await using var hold = await holder.BeginTransactionAsync(Token);
            await using (var row = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", holder, hold))
                await row.ExecuteScalarAsync(Token);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                using var gaveUp = CancellationTokenSource.CreateLinkedTokenSource(Token);
                var change = client.PostAsJsonAsync("/api/providers", ProviderBody($"Shared {attempt}", "vllm", "http://127.0.0.1:9/"), gaveUp.Token);
                while (await ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE application_name=@name AND wait_event_type='Lock'", ("name", application)) == 0)
                    await Task.Delay(20, Token);
                await gaveUp.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change);
                while (await ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE application_name=@name AND wait_event_type='Lock'", ("name", application)) != 0)
                    await Task.Delay(20, Token);
            }
        }
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, HttpMethod.Get, "/api/providers"));
    }

    [PostgreSqlFact]
    public async Task TheUpgradeEntryIsPublicNetworkFetchedAndClearsCachesAndStorageOnly()
    {
        var (admin, _, _, _) = await AccountsAsync();
        await using var factory = new DatabaseApplicationFactory(Cs, admin);
        using var client = ClientFor(factory);
        using var response = await client.GetAsync("/api/client/upgrade", Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"cache\", \"storage\"", string.Join(", ", response.Headers.GetValues("Clear-Site-Data")));
        Assert.True(response.Headers.CacheControl!.NoStore);
    }
}
