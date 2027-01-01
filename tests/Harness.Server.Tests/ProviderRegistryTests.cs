using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderRegistryTests
{
    [PostgreSqlFact]
    public async Task MissingEnabledIsRejectedForCreateAndUpdateWithoutChangingRegistry()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "provider-required-enabled");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var provider = await CreateProviderAsync(client, "Non-default", "https://required.invalid", "model", true, 1);
            var before = await client.GetStringAsync("/api/providers");
            var mutation = new
            {
                name = "Missing enabled",
                type = provider.Type,
                baseUrl = provider.BaseUrl,
                model = provider.Model,
                requestTimeoutSeconds = provider.RequestTimeoutSeconds,
                displayOrder = provider.DisplayOrder
            };
            using var create = await client.PostAsJsonAsync("/api/providers", mutation);
            Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
            Assert.Equal(before, await client.GetStringAsync("/api/providers"));
            using var update = await client.PutAsJsonAsync($"/api/providers/{provider.Id}", mutation);
            Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
            Assert.Equal(before, await client.GetStringAsync("/api/providers"));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [Fact]
    public void ProviderConfig_NormalizesTransportByProviderType()
    {
        Assert.True(ProviderConfig.TryNormalize(
            " Codex subscription ", "codex", null, " gpt-5.6-codex ", 120,
            true, 0, null, CodexProviderAdapter.PluginDescriptor,
            out var codex, out var codexError), codexError);
        Assert.Equal("Codex subscription", codex!.Name);
        Assert.Equal("gpt-5.6-codex", codex.Model);
        Assert.Null(codex.BaseUrl);

        Assert.False(ProviderConfig.TryNormalize(
            "Codex", "codex", "https://sentinel.invalid", "model", 120,
            true, 0, null, CodexProviderAdapter.PluginDescriptor, out _, out _));
        Assert.False(ProviderConfig.TryNormalize(
            "Codex", "codex", null, "model", 120,
            true, 0, 1, CodexProviderAdapter.PluginDescriptor, out _, out _));

        Assert.True(ProviderConfig.TryNormalize(
            "HTTP", "llama.cpp", "https://example.invalid/root", "model", 120,
            true, 0, null, LlamaCppProviderAdapter.PluginDescriptor,
            out var http, out var httpError), httpError);
        Assert.Equal("https://example.invalid/root/", http!.BaseUrl);
        Assert.False(ProviderConfig.TryNormalize(
            "HTTP", "vllm", null, "model", 120,
            true, 0, null, VllmProviderAdapter.PluginDescriptor, out _, out _));
        Assert.False(ProviderConfig.TryNormalize(
            "HTTP", "vllm", "https://example.invalid/" + new string('x', 2_000), "model", 120,
            true, 0, null, VllmProviderAdapter.PluginDescriptor, out _, out _));
    }

    [Theory]
    [InlineData("http://192.168.1.50:8888", "http://192.168.1.50:8888/")]
    [InlineData("http://192.168.1.50:8888/v1", "http://192.168.1.50:8888/v1/")]
    [InlineData(" http://192.168.1.50:8888/v1/ ", "http://192.168.1.50:8888/v1/")]
    [InlineData("https://tensorfold.invalid/prefix/v1", "https://tensorfold.invalid/prefix/v1/")]
    public void TensorFoldConfigurationPreservesRootAndVersionedBaseUrls(
        string endpoint, string expected)
    {
        Assert.True(ProviderConfig.TryNormalize(
            " TensorFold ", ProviderTypes.TensorFold, endpoint, " served-model ", 120,
            true, 0, null, TensorFoldProviderAdapter.PluginDescriptor,
            out var input, out var error), error);

        Assert.Equal("TensorFold", input!.Name);
        Assert.Equal(ProviderTypes.TensorFold, input.Type);
        Assert.Equal("served-model", input.Model);
        Assert.Equal(expected, input.BaseUrl);
        Assert.Null(input.EmbeddingDimensions);
        using var configuration = JsonDocument.Parse(input.ConfigurationJson);
        Assert.Equal(expected, configuration.RootElement.GetProperty("baseUrl").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ftp://192.168.1.50:8888/v1")]
    [InlineData("http://user:password@192.168.1.50:8888/v1")]
    [InlineData("http://192.168.1.50:8888/v1?key=value")]
    [InlineData("http://192.168.1.50:8888/v1#fragment")]
    public void TensorFoldConfigurationRejectsInvalidTransportEndpoints(string? endpoint)
    {
        Assert.False(ProviderConfig.TryNormalize(
            "TensorFold", ProviderTypes.TensorFold, endpoint, "served-model", 120,
            true, 0, null, TensorFoldProviderAdapter.PluginDescriptor,
            out var input, out var error));

        Assert.Null(input);
        Assert.NotNull(error);
    }

    [Fact]
    public void TensorFoldConfigurationRejectsUnknownFields()
    {
        using var document = JsonDocument.Parse("""
            {"baseUrl":"http://192.168.1.50:8888/v1","unsupportedSecret":"value"}
            """);
        Assert.False(ProviderConfig.TryNormalize(
            "TensorFold", ProviderTypes.TensorFold, "served-model", 120, true, 0,
            document.RootElement, TensorFoldProviderAdapter.PluginDescriptor,
            out _, out var unknownError));
        Assert.Contains("not supported", unknownError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"thinkingKeyword\":\"enable_thinking\"}")]
    [InlineData("{\"thinkingKeyword\":\"enable_thinking\",\"thinkingOnValue\":\"true\",\"thinkingOffValue\":\"true\"}")]
    [InlineData("{\"thinkingKeyword\":\"messages\",\"thinkingOnValue\":\"true\",\"thinkingOffValue\":\"false\"}")]
    [InlineData("{\"thinkingKeyword\":\"enable_thinking\",\"thinkingOnValue\":\"true\",\"thinkingOffValue\":\"false\",\"thinkingTopLevel\":true}")]
    public void TensorFoldConfigurationRejectsIncompleteUnsafeOrIneffectiveThinkingOverrides(string overrides)
    {
        using var document = JsonDocument.Parse(overrides[..^1]
            + ",\"baseUrl\":\"http://192.168.1.50:8888/v1\"}");

        Assert.False(ProviderConfig.TryNormalize("TensorFold", ProviderTypes.TensorFold,
            "selected-model", 120, true, 0, document.RootElement,
            TensorFoldProviderAdapter.PluginDescriptor, out var input, out var error));

        Assert.Null(input);
        Assert.Contains("Thinking", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TensorFoldConfigurationAcceptsCompleteNativeTemplateThinkingOverride()
    {
        using var document = JsonDocument.Parse("""
            {"baseUrl":"http://192.168.1.50:8888/v1","thinkingKeyword":"enable_thinking","thinkingOnValue":"true","thinkingOffValue":"false","thinkingTopLevel":false}
            """);

        Assert.True(ProviderConfig.TryNormalize("TensorFold", ProviderTypes.TensorFold,
            "selected-model", 120, true, 0, document.RootElement,
            TensorFoldProviderAdapter.PluginDescriptor, out var input, out var error), error);

        Assert.NotNull(input);
        Assert.Equal("http://192.168.1.50:8888/v1/", input.BaseUrl);
    }

    [Theory]
    [InlineData("bad\0name", "model")]
    [InlineData("provider", "bad\0model")]
    public void ProviderFieldsRejectUnpersistableText(string name, string model)
    {
        Assert.False(ProviderConfig.TryNormalize(name, "codex", null, model, 30,
            true, 0, null, CodexProviderAdapter.PluginDescriptor, out var input, out _));
        Assert.Null(input);
    }

    [Fact]
    public void DescriptorStringConfigurationCannotIntroduceNulIntoJsonb()
    {
        var descriptor = new ProviderPluginDescriptor("custom", "Custom", ProviderCapabilities.None,
            [new("label", "Label", ProviderConfigurationFieldType.String)]);
        using var json = JsonDocument.Parse("{\"label\":\"bad\\u0000label\"}");
        Assert.False(ProviderConfiguration.TryNormalize(descriptor, json.RootElement, out var normalized, out _));
        Assert.Null(normalized);
    }

    [Fact]
    public void ProviderConfig_NormalizesDescriptorDefinedConfigurationWithoutProviderBranches()
    {
        var descriptor = new ProviderPluginDescriptor(
            "custom", "Custom", ProviderCapabilities.None,
            [
                new("endpoint", "Endpoint", ProviderConfigurationFieldType.HttpUrl,
                    Required: true, MaximumLength: 2_000,
                    Projection: ProviderConfigurationProjection.BaseUrl),
                new("batchSize", "Batch size", ProviderConfigurationFieldType.Integer,
                    Minimum: 1, Maximum: 64),
                new("trace", "Trace", ProviderConfigurationFieldType.Boolean),
                new("label", "Label", ProviderConfigurationFieldType.String,
                    MaximumLength: 20)
            ]);
        using var document = JsonDocument.Parse("""
            {"endpoint":"https://custom.invalid/api","batchSize":8,"trace":false,"label":"local"}
            """);

        Assert.True(ProviderConfig.TryNormalize(
            "Custom", "custom", "model", 30, true, 0, document.RootElement,
            descriptor, out var input, out var error), error);
        Assert.Equal("https://custom.invalid/api/", input!.BaseUrl);
        Assert.Null(input.EmbeddingDimensions);
        Assert.Equal(
            "{\"endpoint\":\"https://custom.invalid/api/\",\"batchSize\":8,\"trace\":false,\"label\":\"local\"}",
            input.ConfigurationJson);

        var shortUrlDescriptor = descriptor with
        {
            ConfigurationFields =
            [
                new("endpoint", "Endpoint", ProviderConfigurationFieldType.HttpUrl,
                    Required: true, MaximumLength: 20,
                    Projection: ProviderConfigurationProjection.BaseUrl)
            ]
        };
        using var longEndpoint = JsonDocument.Parse(
            "{\"endpoint\":\"https://custom.invalid/api\"}");
        Assert.False(ProviderConfig.TryNormalize(
            "Custom", "custom", "model", 30, true, 0, longEndpoint.RootElement,
            shortUrlDescriptor, out _, out error));
        Assert.Contains("Endpoint", error, StringComparison.Ordinal);

        using var unknown = JsonDocument.Parse(
            "{\"endpoint\":\"https://custom.invalid\",\"providerSpecificSecret\":true}");
        Assert.False(ProviderConfig.TryNormalize(
            "Custom", "custom", "model", 30, true, 0, unknown.RootElement,
            descriptor, out _, out error));
        Assert.Contains("not supported", error, StringComparison.Ordinal);

        using var outOfRange = JsonDocument.Parse(
            "{\"endpoint\":\"https://custom.invalid\",\"batchSize\":65}");
        Assert.False(ProviderConfig.TryNormalize(
            "Custom", "custom", "model", 30, true, 0, outOfRange.RootElement,
            descriptor, out _, out error));
        Assert.Contains("Batch size", error, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task InitializeAsync_WidensLegacyRequestTimeoutBounds_AndIsStructurallyIdempotent()
    {
        var administrativeConnectionString = InstanceScope.ConnectionString!;
        var schema = $"provider_timeout_migration_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(
            schemaConnectionString,
            "provider-timeout-migration",
            "Provider timeout migration",
            ("LlamaCpp:BaseUrl", "https://provider-timeout-migration.invalid/root"),
            ("LlamaCpp:Model", "provider-timeout-migration-model"),
            ("LlamaCpp:RequestTimeoutSeconds", "30"));
        const string currentBound = "timeout_seconds <= 86400";
        const string legacyBound = "timeout_seconds <= 600";

        await using var administrativeConnection = await OpenAsync(administrativeConnectionString);
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            await TestDatabase.InitializeAsync(configuration);
            await using var connection = await OpenAsync(schemaConnectionString);
            async Task<(string Table, string Name, bool Validated, string Definition)[]> ReadBoundedChecksAsync()
            {
                await using var command = new NpgsqlCommand("""
                    SELECT conrelid::regclass::text, conname, convalidated, pg_get_constraintdef(oid)
                    FROM pg_constraint
                    WHERE connamespace = current_schema()::regnamespace
                      AND conname IN ('providers_request_timeout_seconds_check', 'runs_provider_snapshot_check',
                                      'conversation_compactions_provider_snapshot_check')
                    ORDER BY conname
                    """, connection);
                await using var reader = await command.ExecuteReaderAsync();
                var checks = new List<(string, string, bool, string)>();
                while (await reader.ReadAsync())
                    checks.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3)));
                return checks.ToArray();
            }

            // Reinstall each check exactly as the earlier 600-second schema defined it.
            var current = await ReadBoundedChecksAsync();
            Assert.Equal(3, current.Length);
            foreach (var check in current)
            {
                Assert.Equal(1, check.Definition.Split(currentBound).Length - 1);
                await using var legacy = new NpgsqlCommand(
                    $"ALTER TABLE {check.Table} DROP CONSTRAINT {check.Name}; " +
                    $"ALTER TABLE {check.Table} ADD CONSTRAINT {check.Name} " +
                    check.Definition.Replace(currentBound, legacyBound, StringComparison.Ordinal),
                    connection);
                await legacy.ExecuteNonQueryAsync();
            }
            Assert.All(await ReadBoundedChecksAsync(), check =>
                Assert.Contains(legacyBound, check.Definition, StringComparison.Ordinal));

            await DatabaseInitializer.MigrateAsync(configuration);
            var afterMigration = await ReadBoundedChecksAsync();
            var providerChecksAfterMigration = await ReadProviderCheckStructureAsync(connection);
            Assert.Equal(current, afterMigration);
            Assert.All(afterMigration, check => Assert.True(check.Validated));
            Assert.DoesNotContain(providerChecksAfterMigration,
                check => check.Name.StartsWith("__harness_expected", StringComparison.Ordinal));

            await DatabaseInitializer.MigrateAsync(configuration);
            Assert.Equal(afterMigration, await ReadBoundedChecksAsync());
            Assert.Equal(providerChecksAfterMigration, await ReadProviderCheckStructureAsync(connection));

            async Task InsertProvider(int timeoutSeconds)
            {
                await using var command = new NpgsqlCommand("""
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order)
                    VALUES (gen_random_uuid(), NULL, @name, 'vllm', 'https://timeout.invalid/', 'm', @timeout, TRUE, 10)
                    """, connection);
                command.Parameters.AddWithValue("name", $"timeout {timeoutSeconds}");
                command.Parameters.AddWithValue("timeout", timeoutSeconds);
                await command.ExecuteNonQueryAsync();
            }

            await InsertProvider(HarnessProviderLimits.MaxRequestTimeoutSeconds);
            var tooLong = await Assert.ThrowsAsync<PostgresException>(
                () => InsertProvider(HarnessProviderLimits.MaxRequestTimeoutSeconds + 1));
            Assert.Equal(PostgresErrorCodes.CheckViolation, tooLong.SqlState);
            Assert.Equal("providers_request_timeout_seconds_check", tooLong.ConstraintName);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task ProviderTransportAndSnapshotConstraints_AreProviderNeutralAndBounded()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "provider-transport-constraints");
        try
        {
            await using var connection = await OpenAsync(connectionString);
            var llamaProvider = Assert.Single(await ReadSharedProvidersAsync(connection));

            async Task<Guid> InsertProvider(string type, string? baseUrl)
            {
                var id = Guid.NewGuid();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order)
                    VALUES (@id, NULL, @name, @type, @base_url, 'snapshot-model', 30, TRUE, 10)
                    """, connection);
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("name", $"{type} constraint fixture");
                command.Parameters.AddWithValue("type", type);
                command.Parameters.Add("base_url", NpgsqlTypes.NpgsqlDbType.Text).Value =
                    baseUrl is null ? DBNull.Value : baseUrl;
                await command.ExecuteNonQueryAsync();
                return id;
            }

            async Task AssertProviderRejected(string type, string? baseUrl, string constraintName)
            {
                var exception = await Assert.ThrowsAsync<PostgresException>(() => InsertProvider(type, baseUrl));
                Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
                Assert.Equal(constraintName, exception.ConstraintName);
            }

            var localProvider = await InsertProvider("custom.local", null);
            var vllmProvider = await InsertProvider("vllm", "https://vllm-snapshot.invalid/");
            var remoteProvider = await InsertProvider("custom.remote", "https://sentinel.invalid/");
            await AssertProviderRejected("custom.invalid", "", "providers_transport_check");
            await AssertProviderRejected("custom.padded ", null, "providers_type_check");

            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            await using (var command = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Snapshot constraint agent', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Snapshot constraints');
                """, connection))
            {
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                await command.ExecuteNonQueryAsync();
            }

            async Task InsertRunSnapshot(Guid providerId, string type, string? baseUrl)
            {
                await using var command = new NpgsqlCommand("""
                    INSERT INTO runs (
                        id, owner_user_id, conversation_id, status, provider_id, provider_name,
                        provider_type, provider_base_url, provider_model, provider_request_timeout_seconds)
                    VALUES (
                        @id, @owner, @conversation, 'succeeded', @provider, 'Snapshot provider',
                        @type, @base_url, 'snapshot-model', 30)
                    """, connection);
                command.Parameters.AddWithValue("id", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("provider", providerId);
                command.Parameters.AddWithValue("type", type);
                command.Parameters.Add("base_url", NpgsqlTypes.NpgsqlDbType.Text).Value =
                    baseUrl is null ? DBNull.Value : baseUrl;
                await command.ExecuteNonQueryAsync();
            }

            async Task InsertCompactionSnapshot(Guid providerId, string type, string? baseUrl)
            {
                await using var command = new NpgsqlCommand("""
                    INSERT INTO conversation_compactions (
                        id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id,
                        cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest,
                        model, error, completed_at, provider_id, provider_name, provider_type,
                        provider_base_url, provider_model, provider_request_timeout_seconds)
                    VALUES (
                        @id, @owner, @conversation, 'failed', 'ordinary_turn', gen_random_uuid(),
                        clock_timestamp(), 1, 1, repeat('a', 64), 'snapshot-model', 'fixture',
                        clock_timestamp(), @provider, 'Snapshot provider', @type, @base_url,
                        'snapshot-model', 30)
                    """, connection);
                command.Parameters.AddWithValue("id", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("provider", providerId);
                command.Parameters.AddWithValue("type", type);
                command.Parameters.Add("base_url", NpgsqlTypes.NpgsqlDbType.Text).Value =
                    baseUrl is null ? DBNull.Value : baseUrl;
                await command.ExecuteNonQueryAsync();
            }

            async Task AssertSnapshotRejected(
                string constraintName,
                Func<Task> insert)
            {
                var exception = await Assert.ThrowsAsync<PostgresException>(insert);
                Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
                Assert.Equal(constraintName, exception.ConstraintName);
            }

            foreach (var (type, baseUrl, providerId) in new[]
                     {
                         ("llama.cpp", (string?)null, llamaProvider.Id),
                         ("custom.local", (string?)null, localProvider),
                         ("vllm", "https://vllm-snapshot.invalid/", vllmProvider),
                         ("custom.remote", "https://sentinel.invalid/", remoteProvider)
                     })
            {
                await InsertRunSnapshot(providerId, type, baseUrl);
                await InsertCompactionSnapshot(providerId, type, baseUrl);
            }

            await AssertSnapshotRejected(
                "runs_provider_snapshot_check",
                () => InsertRunSnapshot(remoteProvider, "custom.invalid", ""));
            await AssertSnapshotRejected(
                "conversation_compactions_provider_snapshot_check",
                () => InsertCompactionSnapshot(remoteProvider, "custom.invalid", ""));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Bootstrap_ImportsCompleteConfigurationsOnly_DeduplicatesCompaction_AndPreservesEditsOnRestart()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var users = new List<Guid>();
        try
        {
            var emptyConfiguration = Configuration(connectionString, $"provider-empty-{Guid.NewGuid():N}", "Empty");
            var empty = await TestDatabase.InitializeAsync(emptyConfiguration);
            users.Add(empty.Id);

            await using (var connection = await OpenAsync(connectionString))
            {
                Assert.Empty(await ReadSharedProvidersAsync(connection));
                Assert.Equal(0L, await ScalarLongAsync(connection,
                    "SELECT count(*) FROM providers WHERE owner_user_id=@owner", empty.Id));
                // The instance row always exists and starts empty; an account gets no row of its own.
                Assert.Equal(1L, await ScalarLongAsync(connection,
                    "SELECT count(*) FROM provider_defaults WHERE owner_user_id IS NULL AND default_chat_provider_id IS NULL"));
                Assert.Equal(0L, await ScalarLongAsync(connection,
                    "SELECT count(*) FROM provider_defaults WHERE owner_user_id=@owner", empty.Id));
                Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT count(*) FROM runtime_settings"));
                Assert.Equal(3L, await ScalarLongAsync(connection,
                    "SELECT count(*) FROM information_schema.tables WHERE table_schema=current_schema() AND table_name IN ('providers','provider_defaults','provider_registry_imports')"));
            }

            var chatConfiguration = Configuration(
                connectionString,
                $"provider-chat-{Guid.NewGuid():N}",
                "Chat",
                ("LlamaCpp:BaseUrl", "http://chat.invalid/root"),
                ("LlamaCpp:Model", " chat-model "),
                ("LlamaCpp:RequestTimeoutSeconds", "17"));
            var chat = await TestDatabase.InitializeAsync(chatConfiguration);
            users.Add(chat.Id);

            Guid importedId;
            await using (var connection = await OpenAsync(connectionString))
            {
                var imported = await ReadSharedProvidersAsync(connection);
                var provider = Assert.Single(imported);
                importedId = provider.Id;
                Assert.Equal("http://chat.invalid/root/", provider.BaseUrl);
                Assert.Equal("chat-model", provider.Model);
                Assert.Equal(17, provider.RequestTimeoutSeconds);
                var defaults = await ReadDefaultsAsync(connection);
                Assert.Equal(provider.Id, defaults.Chat);
                Assert.Equal(provider.Id, defaults.Compaction);

                await using var edit = new NpgsqlCommand(
                    "UPDATE providers SET name='Edited provider', model='edited-model', enabled=FALSE WHERE id=@id", connection);
                edit.Parameters.AddWithValue("id", provider.Id);
                await edit.ExecuteNonQueryAsync();
            }

            // The flags hold through the import and the whole migration, so the operator's edit stands.
            await TestDatabase.InitializeAsync(chatConfiguration);
            await DatabaseInitializer.MigrateAsync(chatConfiguration);
            await using (var connection = await OpenAsync(connectionString))
            {
                var provider = Assert.Single(await ReadSharedProvidersAsync(connection));
                Assert.Equal("Edited provider", provider.Name);
                Assert.Equal("edited-model", provider.Model);
                Assert.False(provider.Enabled);
                Assert.Equal(1L, await ScalarLongAsync(connection,
                    "SELECT count(*) FROM provider_registry_imports WHERE singleton AND chat_imported AND compaction_imported"));
            }

            // A later account, even with different configuration in front of it, imports nothing.
            var later = await TestDatabase.InitializeAsync(Configuration(
                connectionString,
                $"provider-later-{Guid.NewGuid():N}",
                "Later",
                ("LlamaCpp:BaseUrl", "https://later.invalid/v1/"),
                ("LlamaCpp:Model", "later"),
                ("LlamaCpp:RequestTimeoutSeconds", "20"),
                ("Compaction:BaseUrl", "https://later-compact.invalid/v1"),
                ("Compaction:Model", "later-compact"),
                ("Compaction:RequestTimeoutSeconds", "21")));
            users.Add(later.Id);
            await using (var connection = await OpenAsync(connectionString))
            {
                Assert.Equal(importedId, Assert.Single(await ReadSharedProvidersAsync(connection)).Id);
                Assert.Equal(importedId, (await ReadDefaultsAsync(connection)).Compaction);
                Assert.Equal(0L, await ScalarLongAsync(connection,
                    "SELECT count(*) FROM provider_defaults WHERE owner_user_id=@owner", later.Id));

                // Neither does a removal bring the import back.
                await using var remove = new NpgsqlCommand("""
                    UPDATE provider_defaults SET default_chat_provider_id=NULL, default_compaction_provider_id=NULL WHERE owner_user_id IS NULL;
                    DELETE FROM providers WHERE owner_user_id IS NULL;
                    """, connection);
                await remove.ExecuteNonQueryAsync();
            }
            await TestDatabase.InitializeAsync(chatConfiguration);
            await using (var connection = await OpenAsync(connectionString))
                Assert.Empty(await ReadSharedProvidersAsync(connection));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, users.ToArray());
        }
    }

    [PostgreSqlFact]
    public async Task Bootstrap_ImportsDistinctChatAndCompactionSectionsInDisplayOrder()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var distinct = await TestDatabase.InitializeAsync(Configuration(
            connectionString,
            $"provider-distinct-{Guid.NewGuid():N}",
            "Distinct",
            ("LlamaCpp:BaseUrl", "https://chat.invalid/v1/"),
            ("LlamaCpp:Model", "chat"),
            ("LlamaCpp:RequestTimeoutSeconds", "20"),
            ("Compaction:BaseUrl", "https://compact.invalid/v1"),
            ("Compaction:Model", "compact"),
            ("Compaction:RequestTimeoutSeconds", "21")));
        try
        {
            await using var connection = await OpenAsync(connectionString);
            var providers = await ReadSharedProvidersAsync(connection);
            Assert.Equal(2, providers.Count);
            Assert.Equal(new[] { 0, 1 }, providers.Select(provider => provider.DisplayOrder));
            var defaults = await ReadDefaultsAsync(connection);
            Assert.Equal(providers[0].Id, defaults.Chat);
            Assert.Equal(providers[1].Id, defaults.Compaction);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, distinct.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Bootstrap_ImportsSectionsIndependentlyAndPreservesAnExistingChatDefault()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var identityKey = $"provider-independent-{Guid.NewGuid():N}";
        var owner = await TestDatabase.InitializeAsync(
            Configuration(connectionString, identityKey, "Independent imports"));
        try
        {
            var codexId = Guid.NewGuid();
            await using (var connection = await OpenAsync(connectionString))
            await using (var command = new NpgsqlCommand("""
                INSERT INTO providers (
                    id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order)
                VALUES (@id, @owner, 'Existing native provider', 'codex', NULL,
                        'native-model', 30, TRUE, 0);
                INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id)
                VALUES (@owner, @id);
                """, connection))
            {
                command.Parameters.AddWithValue("id", codexId);
                command.Parameters.AddWithValue("owner", owner.Id);
                await command.ExecuteNonQueryAsync();
            }

            var backgroundConfiguration = Configuration(
                connectionString, identityKey, "Independent imports",
                ("Compaction:BaseUrl", "https://background.invalid/v1"),
                ("Compaction:Model", "background-model"),
                ("Compaction:RequestTimeoutSeconds", "21"),
                ("Embeddings:BaseUrl", "https://background.invalid/v1"),
                ("Embeddings:Model", "background-model"),
                ("Embeddings:RequestTimeoutSeconds", "21"),
                ("Embeddings:Dimensions", "7"));
            Assert.Equal(owner.Id, (await TestDatabase.InitializeAsync(
                backgroundConfiguration)).Id);

            await using (var connection = await OpenAsync(connectionString))
            {
                var providers = await ReadSharedProvidersAsync(connection);
                Assert.Single(providers);
                Assert.Single(await ReadNativeProvidersAsync(connection, owner.Id));
                var defaults = await ReadDefaultsAsync(connection);
                Assert.Null(defaults.Chat);
                Assert.Equal(codexId, await EffectiveChatAsync(connection, owner.Id));
                Assert.NotNull(defaults.Compaction);
                Assert.Equal(defaults.Compaction, defaults.Embedding);
                Assert.Equal(7, providers.Single(item => item.Id == defaults.Embedding).EmbeddingDimensions);
            }

            var allSectionsConfiguration = Configuration(
                connectionString, identityKey, "Independent imports",
                ("LlamaCpp:BaseUrl", "https://chat-import.invalid/v1"),
                ("LlamaCpp:Model", "imported-chat-model"),
                ("LlamaCpp:RequestTimeoutSeconds", "22"),
                ("Compaction:BaseUrl", "https://background.invalid/v1"),
                ("Compaction:Model", "background-model"),
                ("Compaction:RequestTimeoutSeconds", "21"),
                ("Embeddings:BaseUrl", "https://background.invalid/v1"),
                ("Embeddings:Model", "background-model"),
                ("Embeddings:RequestTimeoutSeconds", "21"),
                ("Embeddings:Dimensions", "7"));
            await TestDatabase.InitializeAsync(allSectionsConfiguration);

            await using (var connection = await OpenAsync(connectionString))
            {
                var providers = await ReadSharedProvidersAsync(connection);
                Assert.Equal(2, providers.Count);
                // The import fills the instance's empty Chat default; this account's preference stays in force.
                var instanceChat = (await ReadDefaultsAsync(connection)).Chat;
                Assert.Equal("imported-chat-model", providers.Single(item => item.Id == instanceChat).Model);
                Assert.Equal(codexId, await EffectiveChatAsync(connection, owner.Id));
                await using var marker = new NpgsqlCommand("""
                    SELECT chat_imported, compaction_imported, embedding_imported
                    FROM provider_registry_imports
                    """, connection);
                await using var reader = await marker.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
                Assert.True(reader.GetBoolean(2));
                Assert.False(await reader.ReadAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Bootstrap_ReusesMatchingImportedProviderForEmbeddings_Idempotently()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var users = new List<Guid>();
        try
        {
            var configuration = Configuration(
                connectionString,
                $"provider-embedding-reuse-{Guid.NewGuid():N}",
                "Embedding reuse",
                ("LlamaCpp:BaseUrl", "https://chat.invalid/v1"),
                ("LlamaCpp:Model", "chat"),
                ("LlamaCpp:RequestTimeoutSeconds", "20"),
                ("Compaction:BaseUrl", "https://shared.invalid/v1"),
                ("Compaction:Model", "shared-model"),
                ("Compaction:RequestTimeoutSeconds", "21"),
                ("Embeddings:BaseUrl", "https://shared.invalid/v1"),
                ("Embeddings:Model", "shared-model"),
                ("Embeddings:RequestTimeoutSeconds", "21"),
                ("Embeddings:Dimensions", "7"));

            var owner = await TestDatabase.InitializeAsync(configuration);
            users.Add(owner.Id);

            await using (var connection = await OpenAsync(connectionString))
            {
                var providers = await ReadSharedProvidersAsync(connection);
                Assert.Equal(2, providers.Count);
                var defaults = await ReadDefaultsAsync(connection);
                Assert.NotNull(defaults.Compaction);
                Assert.Equal(defaults.Compaction, defaults.Embedding);
                Assert.NotEqual(defaults.Chat, defaults.Embedding);
                Assert.Null(providers.Single(provider => provider.Id == defaults.Chat).EmbeddingDimensions);
                Assert.Equal(7, providers.Single(provider => provider.Id == defaults.Embedding).EmbeddingDimensions);
            }

            await TestDatabase.InitializeAsync(configuration);
            await using (var connection = await OpenAsync(connectionString))
            {
                Assert.Equal(2, (await ReadSharedProvidersAsync(connection)).Count);
                var defaults = await ReadDefaultsAsync(connection);
                Assert.Equal(defaults.Compaction, defaults.Embedding);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, users.ToArray());
        }
    }

    [PostgreSqlFact]
    public async Task BootstrapNeverReusesMatchingTensorFoldChatForUnsupportedEmbeddings()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var identityKey = $"provider-tensorfold-no-embedding-reuse-{Guid.NewGuid():N}";
        var owner = await TestDatabase.InitializeAsync(Configuration(connectionString, identityKey,
            "TensorFold reuse isolation", ("LlamaCpp:BaseUrl", "https://shared.invalid/root"),
            ("LlamaCpp:Model", "shared-model"), ("LlamaCpp:RequestTimeoutSeconds", "20")));
        try
        {
            Guid chatId;
            await using (var connection = await OpenAsync(connectionString))
            {
                chatId = (await ReadDefaultsAsync(connection)).Chat!.Value;
                await using var edit = new NpgsqlCommand(
                    "UPDATE providers SET type='tensorfold', name='User-selected TensorFold' WHERE id=@id AND owner_user_id IS NULL", connection);
                edit.Parameters.AddWithValue("id", chatId);
                Assert.Equal(1, await edit.ExecuteNonQueryAsync());
            }
            var startup = Configuration(connectionString, identityKey, "TensorFold reuse isolation",
                ("Embeddings:BaseUrl", "https://shared.invalid/root"), ("Embeddings:Model", "shared-model"),
                ("Embeddings:RequestTimeoutSeconds", "20"), ("Embeddings:Dimensions", "3"));
            await TestDatabase.InitializeAsync(startup);
            await TestDatabase.InitializeAsync(startup);
            await using var verified = await OpenAsync(connectionString);
            var defaults = await ReadDefaultsAsync(verified);
            var providers = await ReadSharedProvidersAsync(verified);
            Assert.Equal(2, providers.Count);
            Assert.Equal(chatId, defaults.Chat);
            Assert.NotEqual(chatId, defaults.Embedding);
            var tensorFold = Assert.Single(providers, provider => provider.Id == chatId);
            Assert.Equal("User-selected TensorFold", tensorFold.Name);
            Assert.Null(tensorFold.EmbeddingDimensions);
            Assert.Equal(3, Assert.Single(providers, provider => provider.Id == defaults.Embedding).EmbeddingDimensions);
            await using var configuration = new NpgsqlCommand("SELECT configuration::text FROM providers WHERE id=@id", verified);
            configuration.Parameters.AddWithValue("id", chatId);
            using var document = JsonDocument.Parse((string)(await configuration.ExecuteScalarAsync())!);
            Assert.False(document.RootElement.TryGetProperty("embeddingDimensions", out _));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task Bootstrap_DoesNotOverwriteExistingEmbeddingDefaultOrIncompatibleDimensions()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var users = new List<Guid>();
        try
        {
            var identityKey = $"provider-embedding-preserve-{Guid.NewGuid():N}";
            var initial = Configuration(
                connectionString,
                identityKey,
                "Embedding preserve",
                ("LlamaCpp:BaseUrl", "https://shared.invalid/v1"),
                ("LlamaCpp:Model", "shared-model"),
                ("LlamaCpp:RequestTimeoutSeconds", "20"),
                ("Embeddings:BaseUrl", "https://embedding.invalid/v1"),
                ("Embeddings:Model", "embedding-v1"),
                ("Embeddings:RequestTimeoutSeconds", "20"),
                ("Embeddings:Dimensions", "3"));
            var owner = await TestDatabase.InitializeAsync(initial);
            users.Add(owner.Id);

            Guid managedDefault;
            await using (var connection = await OpenAsync(connectionString))
            {
                var defaults = await ReadDefaultsAsync(connection);
                managedDefault = defaults.Embedding!.Value;
                await using var edit = new NpgsqlCommand(
                    "UPDATE providers SET name='User managed embedding' WHERE id=@id", connection);
                edit.Parameters.AddWithValue("id", managedDefault);
                await edit.ExecuteNonQueryAsync();
            }

            var changedStartup = Configuration(
                connectionString,
                identityKey,
                "Embedding preserve",
                ("LlamaCpp:BaseUrl", "https://shared.invalid/v1"),
                ("LlamaCpp:Model", "shared-model"),
                ("LlamaCpp:RequestTimeoutSeconds", "20"),
                ("Embeddings:BaseUrl", "https://shared.invalid/v1"),
                ("Embeddings:Model", "shared-model"),
                ("Embeddings:RequestTimeoutSeconds", "20"),
                ("Embeddings:Dimensions", "4"));
            await TestDatabase.InitializeAsync(changedStartup);

            await using (var connection = await OpenAsync(connectionString))
            {
                var providers = await ReadSharedProvidersAsync(connection);
                Assert.Equal(2, providers.Count);
                var defaults = await ReadDefaultsAsync(connection);
                Assert.Equal(managedDefault, defaults.Embedding);
                Assert.Equal("User managed embedding", providers.Single(provider => provider.Id == managedDefault).Name);
                Assert.Equal(3, providers.Single(provider => provider.Id == managedDefault).EmbeddingDimensions);
                Assert.Null(providers.Single(provider => provider.Id == defaults.Chat).EmbeddingDimensions);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, users.ToArray());
        }
    }

    [PostgreSqlFact]
    public async Task TensorFoldRegistryRoundTripsConfigurationAndRejectsUnsupportedEmbeddingPurpose()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "tensorfold-registry-owner");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var descriptor = factory.Services.GetRequiredService<ProviderPluginDescriptorCatalog>()
                .Get(ProviderTypes.TensorFold);
            Assert.Equal("TensorFold", descriptor.DisplayName);

            using var createdResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = " TensorFold ",
                type = ProviderTypes.TensorFold,
                model = " served-model ",
                requestTimeoutSeconds = 120,
                enabled = true,
                displayOrder = 1,
                configuration = new { baseUrl = "http://192.168.1.50:8888/v1" }
            });
            Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
            var created = (await createdResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;
            Assert.Equal(ProviderTypes.TensorFold, created.Type);
            Assert.Equal("TensorFold", created.Name);
            Assert.Equal("served-model", created.Model);
            Assert.Equal("http://192.168.1.50:8888/v1/", created.BaseUrl);
            Assert.Null(created.EmbeddingDimensions);
            Assert.Equal(created.BaseUrl, created.Configuration.GetProperty("baseUrl").GetString());

            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync(
                $"/api/providers/{created.Id}", new
                {
                    name = "TensorFold updated",
                    type = ProviderTypes.TensorFold,
                    model = "served-model",
                    requestTimeoutSeconds = 300,
                    enabled = true,
                    displayOrder = 1,
                    configuration = new { baseUrl = "http://192.168.1.50:8888" }
                }));

            var updated = Assert.Single(await ListSharedAsync(client), provider => provider.Id == created.Id);
            Assert.Equal("TensorFold updated", updated.Name);
            Assert.Equal("http://192.168.1.50:8888/", updated.BaseUrl);
            Assert.Equal(300, updated.RequestTimeoutSeconds);
            Assert.Equal(updated.BaseUrl, updated.Configuration.GetProperty("baseUrl").GetString());

            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/admin/providers/default-chat/{created.Id}", null));
            foreach (var purpose in new[] { "compaction", "memory-curator", "skill-learning" })
                await AssertStatusAsync(HttpStatusCode.NoContent,
                    client.PutAsync($"/api/providers/default-{purpose}/{created.Id}", null));
            var selected = Assert.Single(await ListSharedAsync(client), provider => provider.Id == created.Id);
            Assert.True(selected.IsDefaultChat);
            Assert.True(selected.IsDefaultCompaction);
            Assert.True(selected.IsDefaultMemoryCurator);
            Assert.True(selected.IsDefaultSkillLearning);

            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-embedding/{created.Id}", null));
            foreach (var purpose in new[] { "speech-to-text", "text-to-speech", "image-generation" })
                await AssertStatusAsync(HttpStatusCode.Conflict,
                    client.PutAsync($"/api/providers/default-{purpose}/{created.Id}", null));
            Assert.DoesNotContain(await ListSharedAsync(client), provider => provider.IsDefaultEmbedding);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ProviderContract_NormalizesValues_RejectsInvalidAndDuplicateConfigurations_AndListsInStableOrder()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "normalize-owner");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();

            using var createdResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "  Secondary  ",
                type = "llama.cpp",
                baseUrl = " HTTPS://Example.INVALID/api ",
                model = "  model-b  ",
                requestTimeoutSeconds = HarnessProviderLimits.MaxRequestTimeoutSeconds,
                enabled = false,
                displayOrder = 0
            });
            Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
            var created = (await createdResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;
            Assert.Equal("Secondary", created.Name);
            Assert.Equal("https://example.invalid/api/", created.BaseUrl);
            Assert.Equal("model-b", created.Model);
            Assert.Equal(86_400, created.RequestTimeoutSeconds);
            Assert.False(created.Enabled);
            Assert.Equal(0, created.DisplayOrder);

            using (var typeChange = await client.PutAsJsonAsync($"/api/providers/{created.Id}", new
            {
                name = created.Name,
                type = "vllm",
                baseUrl = created.BaseUrl,
                model = created.Model,
                requestTimeoutSeconds = created.RequestTimeoutSeconds,
                enabled = created.Enabled,
                displayOrder = created.DisplayOrder
            }))
            {
                Assert.Equal(HttpStatusCode.Conflict, typeChange.StatusCode);
                Assert.Contains("cannot be changed", await typeChange.Content.ReadAsStringAsync(),
                    StringComparison.Ordinal);
            }

            var providers = await ListSharedAsync(client);
            Assert.Equal(2, providers.Length);
            Assert.All(providers, provider => Assert.Null(provider.OwnerUserId));
            Assert.Equal(created.Id, providers[0].Id);
            Assert.Equal(new[] { 0, 1 }, providers.Select(provider => provider.DisplayOrder));

            using var vllmResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "vLLM",
                type = "vllm",
                model = "vllm-model",
                requestTimeoutSeconds = 30,
                enabled = true,
                displayOrder = 2,
                configuration = new { baseUrl = "http://vllm.invalid/api" }
            });
            Assert.Equal(HttpStatusCode.Created, vllmResponse.StatusCode);
            var vllm = (await vllmResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;
            Assert.Equal("vllm", vllm.Type);
            Assert.Equal("http://vllm.invalid/api/", vllm.BaseUrl);
            Assert.Equal("http://vllm.invalid/api/",
                vllm.Configuration.GetProperty("baseUrl").GetString());

            using var codexResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Codex subscription",
                type = "codex",
                baseUrl = (string?)null,
                model = "gpt-5.6-codex",
                requestTimeoutSeconds = 120,
                enabled = true,
                displayOrder = 3
            });
            Assert.Equal(HttpStatusCode.Created, codexResponse.StatusCode);
            var codex = (await codexResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;
            Assert.Equal("codex", codex.Type);
            Assert.Equal(owner.Id, codex.OwnerUserId);
            Assert.Null(codex.BaseUrl);
            Assert.Null(codex.EmbeddingDimensions);
            await using (var connection = await OpenAsync(connectionString))
            {
                var storedCodex = (await ReadNativeProvidersAsync(connection, owner.Id))
                    .Single(provider => provider.Id == codex.Id);
                Assert.Null(storedCodex.BaseUrl);
            }

            foreach (var invalid in new object[]
            {
                new { name = " ", type = "llama.cpp", baseUrl = "https://valid.invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "openai", baseUrl = "https://valid.invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "ftp://invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "https://valid.invalid?q=1", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "https://user@valid.invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "https://valid.invalid", model = " ", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "https://valid.invalid", model = "m", requestTimeoutSeconds = 0, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "https://valid.invalid", model = "m", requestTimeoutSeconds = HarnessProviderLimits.MaxRequestTimeoutSeconds + 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "llama.cpp", baseUrl = "https://valid.invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = -1 },
                new { name = "x", type = "codex", baseUrl = "https://sentinel.invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0 },
                new { name = "x", type = "codex", baseUrl = (string?)null, model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0, embeddingDimensions = 3 },
                new { name = "x", type = "vllm", baseUrl = "https://conflict.invalid", model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0, configuration = (object)new { baseUrl = "https://configured.invalid" } },
                new { name = "x", type = "vllm", baseUrl = (string?)null, model = "m", requestTimeoutSeconds = 1, enabled = true, displayOrder = 0, configuration = (object)new { baseUrl = "https://configured.invalid", unexpected = true } }
            })
            {
                using var invalidResponse = await client.PostAsJsonAsync("/api/providers", invalid);
                Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
            }

            using var sameEndpoint = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Same endpoint, distinct registry entry",
                type = "llama.cpp",
                baseUrl = "https://example.invalid/api/",
                model = "model-b",
                requestTimeoutSeconds = 600,
                enabled = true,
                displayOrder = 2
            });
            Assert.Equal(HttpStatusCode.Created, sameEndpoint.StatusCode);
            Assert.Equal(4, (await ListSharedAsync(client)).Length);
            // The consumer's union holds enabled shared services, without their endpoints, and this account's native rows.
            var visible = await ListVisibleAsync(client);
            Assert.Equal(4, visible.Length);
            Assert.DoesNotContain(visible, provider => provider.Id == created.Id);
            Assert.All(visible.Where(provider => provider.Id != codex.Id), provider =>
            {
                Assert.Equal(ProviderScope.Instance, provider.Scope);
                Assert.Null(provider.BaseUrl);
                Assert.Equal(JsonValueKind.Null, provider.Configuration.ValueKind);
                Assert.Null(provider.OwnerUserId);
            });
            Assert.Equal(ProviderScope.Personal, visible.Single(provider => provider.Id == codex.Id).Scope);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task FeedbackCurationChecksTheDestinationThatTheAdministratorReviewed()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "feedback-destination");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var provider = await CreateProviderAsync(client, "Reviewer", "https://models.lan", "curator", true, 1);
            var path = $"/api/providers/default-feedback-curation/{provider.Id}";
            var local = new { provider.Name, provider.Type, provider.Model, provider.BaseUrl, leavesNetwork = false };
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{provider.Id}",
                Mutation(provider, baseUrl: "https://external.invalid")));
            var updated = (await ListSharedAsync(client)).Single(item => item.Id == provider.Id);
            Assert.True(updated.LeavesNetwork);
            var outside = new { updated.Name, updated.Type, updated.Model, updated.BaseUrl, leavesNetwork = true };
            foreach (var obsolete in new[] { local, outside with { leavesNetwork = false }, outside with { Model = "other" } })
            {
                using var refused = await client.PutAsJsonAsync(path, obsolete);
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                var response = await refused.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("feedback_destination_changed", response.GetProperty("code").GetString());
                Assert.False((await ListSharedAsync(client)).Single(item => item.Id == provider.Id).IsDefaultFeedbackCuration);
            }
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync(path, outside));
            Assert.True((await ListSharedAsync(client)).Single(item => item.Id == provider.Id).IsDefaultFeedbackCuration);
            var edit = new
            {
                updated.Name,
                updated.Type,
                updated.Model,
                updated.RequestTimeoutSeconds,
                updated.Enabled,
                updated.DisplayOrder,
                baseUrl = "https://replacement.invalid/",
                expectedFeedbackCuration = new { assigned = false, updated.BaseUrl, updated.Model }
            };
            using (var stale = await client.PutAsJsonAsync($"/api/providers/{provider.Id}", edit))
            {
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.Equal("feedback_destination_changed", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
                Assert.Equal(updated.BaseUrl, (await ListSharedAsync(client)).Single(item => item.Id == provider.Id).BaseUrl);
            }
            var approved = edit with { expectedFeedbackCuration = edit.expectedFeedbackCuration with { assigned = true } };
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{provider.Id}", approved));
            // The assignment itself did not change. An older draft must not silently reapply
            // the old endpoint or model when editing an unrelated field.
            var renamed = approved with { Name = "Revised", baseUrl = updated.BaseUrl! };
            foreach (var staleSnapshot in new[] { approved.expectedFeedbackCuration, approved.expectedFeedbackCuration with { BaseUrl = approved.baseUrl, Model = "old" } })
            {
                using var stale = await client.PutAsJsonAsync($"/api/providers/{provider.Id}", renamed with { expectedFeedbackCuration = staleSnapshot });
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.Equal("feedback_destination_changed", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }
            var current = (await ListSharedAsync(client)).Single(item => item.Id == provider.Id);
            Assert.Equal(edit.baseUrl, current.BaseUrl);
            Assert.Equal(updated.Name, current.Name);
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-feedback-curation"));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync(path, null));
            Assert.True((await ListSharedAsync(client)).Single(item => item.Id == provider.Id).IsDefaultFeedbackCuration);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ProviderEndpoints_AreOwnershipScoped_EnforceDefaultsReferencesAndCompleteReordering()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "endpoint-owner");
        var other = await InitializeConfiguredAsync(connectionString, "endpoint-other");
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var original = Assert.Single(await ListSharedAsync(client));
            // What belongs to another account now is a native provider, which even an Administrator cannot reach.
            var foreign = await CreateProviderAsync(otherClient, "Foreign native", null, "foreign", true, 0, type: "codex");
            Assert.DoesNotContain(await ListVisibleAsync(client), p => p.Id == foreign.Id);
            Assert.Contains(await ListVisibleAsync(otherClient), p => p.Id == foreign.Id);
            Assert.Contains(await ListVisibleAsync(otherClient), p => p.Id == original.Id);

            var second = await CreateProviderAsync(client, "Second", "https://second.invalid", "second", true, 1);
            var third = await CreateProviderAsync(client, "Third", "https://third.invalid", "third", false, 2);

            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/admin/providers/default-chat/{Guid.NewGuid()}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/admin/providers/default-chat/{foreign.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/admin/providers/default-chat/{third.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/providers/default-chat/{foreign.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-chat/{third.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/admin/providers/default-chat/{second.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-compaction/{second.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-skill-learning/{second.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/providers/default-memory-curator/{Guid.NewGuid()}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/providers/default-memory-curator/{foreign.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-memory-curator/{third.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-memory-curator/{second.Id}", null));

            var defaults = await ListSharedAsync(client);
            Assert.True(defaults.Single(p => p.Id == second.Id).IsDefaultChat);
            Assert.True(defaults.Single(p => p.Id == second.Id).IsDefaultCompaction);
            Assert.True(defaults.Single(p => p.Id == second.Id).IsDefaultSkillLearning);
            Assert.True(defaults.Single(p => p.Id == second.Id).IsDefaultMemoryCurator);
            Assert.False(defaults.Single(p => p.Id == original.Id).IsDefaultMemoryCurator);
            // The refusal names the roles the provider holds and where to move them.
            using (var disableDefault = await client.PutAsJsonAsync($"/api/providers/{second.Id}", Mutation(second, enabled: false)))
            {
                Assert.Equal(HttpStatusCode.Conflict, disableDefault.StatusCode);
                using var body = JsonDocument.Parse(await disableDefault.Content.ReadAsStringAsync());
                var refusal = body.RootElement.GetProperty("error").GetString()!;
                Assert.Contains("This provider is the default for ", refusal);
                Assert.Contains("skill learning", refusal);
                Assert.Contains("Settings → Connections → Default providers before disabling it.", refusal);
            }
            await AssertStatusAsync(HttpStatusCode.Conflict, client.DeleteAsync($"/api/providers/{second.Id}"));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.DeleteAsync($"/api/providers/{Guid.NewGuid()}"));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.DeleteAsync($"/api/providers/{foreign.Id}"));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsJsonAsync($"/api/providers/{foreign.Id}", Mutation(foreign, name: "Taken")));

            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-compaction"));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-skill-learning"));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-memory-curator"));
            defaults = await ListSharedAsync(client);
            Assert.DoesNotContain(defaults, provider => provider.IsDefaultMemoryCurator);
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/admin/providers/default-chat/{original.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{second.Id}", Mutation(second, enabled: false)));

            using var agentResult = await client.PostAsJsonAsync("/api/agents", new { name = "Provider owner", systemPrompt = "" });
            var agent = (await agentResult.Content.ReadFromJsonAsync<AgentResponse>())!;
            using var conversationResult = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/conversations", new { title = "References default" });
            Assert.Equal(HttpStatusCode.Created, conversationResult.StatusCode);
            await AssertStatusAsync(HttpStatusCode.Conflict, client.DeleteAsync($"/api/providers/{original.Id}"));

            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PutAsJsonAsync("/api/providers/reorder", new { providerIds = new[] { original.Id, original.Id, second.Id } }));
            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PutAsJsonAsync("/api/providers/reorder", new { providerIds = new[] { original.Id, second.Id } }));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsJsonAsync("/api/providers/reorder", new { providerIds = new[] { original.Id, second.Id, foreign.Id } }));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync("/api/providers/reorder", new { providerIds = new[] { third.Id, original.Id, second.Id } }));

            var reordered = await ListSharedAsync(client);
            Assert.Equal(new[] { third.Id, original.Id, second.Id }, reordered.Select(provider => provider.Id));
            Assert.Equal(new[] { 0, 1, 2 }, reordered.Select(provider => provider.DisplayOrder));
            Assert.Equal(3, reordered.Select(provider => provider.DisplayOrder).Distinct().Count());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [Fact]
    public void UseFor_IsAnyCombinationOfTheThreePurposes_AndReadsWhatOlderClientsSend()
    {
        static ProviderConfigInput? Normalize(ProviderPluginDescriptor descriptor, string configuration, out string? error)
        {
            ProviderConfig.TryNormalize("Provider", descriptor.Type, "model", 30, true, 0,
                JsonDocument.Parse(configuration).RootElement, descriptor, out var input, out error);
            return input;
        }

        var llama = LlamaCppProviderAdapter.PluginDescriptor;
        // Not chosen: dimensions decide, and the choice is stored so it never depends on later references.
        var embeddings = Normalize(llama, """{"baseUrl":"https://e.invalid","embeddingDimensions":768}""", out var error);
        Assert.Equal(ProviderUseFor.Embeddings, embeddings!.UseFor);
        Assert.Equal("""{"baseUrl":"https://e.invalid/","useFor":["embeddings"]}""", embeddings.ConfigurationJson);
        // An API client may still send the dimensions; they go to the column, not into the configuration.
        Assert.Equal(768, embeddings.EmbeddingDimensions);
        Assert.Equal(ProviderUseFor.Conversations, Normalize(llama, """{"baseUrl":"https://c.invalid"}""", out error)!.UseFor);
        // Legacy projections (no configuration object) get the same rule.
        Assert.True(ProviderConfig.TryNormalize("Legacy", "llama.cpp", "https://l.invalid", "model", 30, true, 0, 8, llama, out var legacy, out error), error);
        Assert.Equal(ProviderUseFor.Embeddings, legacy!.UseFor);
        // Stored as an array in one order; the single word an older client sends is read as what it meant.
        foreach (var descriptor in new[] { llama, VllmProviderAdapter.PluginDescriptor, TensorFoldProviderAdapter.PluginDescriptor })
            foreach (var (sent, expected, stored) in new[]
            {
                ("\"conversations\"", ProviderUseFor.Conversations, """["conversations"]"""),
                ("\"embeddings\"", ProviderUseFor.Embeddings, """["embeddings"]"""),
                ("\"both\"", ProviderUseFor.Conversations | ProviderUseFor.Embeddings, """["conversations","embeddings"]"""),
                ("\"reranking\"", ProviderUseFor.Reranking, """["reranking"]"""),
                ("""["reranking","embeddings"]""", ProviderUseFor.Embeddings | ProviderUseFor.Reranking, """["embeddings","reranking"]"""),
                ("""["reranking","conversations"]""", ProviderUseFor.Conversations | ProviderUseFor.Reranking, """["conversations","reranking"]"""),
                ("""["embeddings","conversations","reranking"]""", ProviderUseFor.Conversations | ProviderUseFor.Embeddings | ProviderUseFor.Reranking,
                    """["conversations","embeddings","reranking"]""")
            })
            {
                var chosen = Normalize(descriptor, $$"""{"baseUrl":"https://v.invalid","useFor":{{sent}}}""", out error);
                Assert.Equal(expected, chosen!.UseFor);
                Assert.Equal(expected, ProviderUsage.Read(chosen.ConfigurationJson));
                Assert.Equal(stored, JsonDocument.Parse(chosen.ConfigurationJson).RootElement.GetProperty("useFor").GetRawText());
            }
        foreach (var invalid in new[] { "\"chat\"", "\"Both\"", "true", "1", "[]", """["both"]""", """["chat"]""", """["embeddings","embeddings"]""", "[1]" })
        {
            Assert.Null(Normalize(llama, $$"""{"baseUrl":"https://i.invalid","useFor":{{invalid}}}""", out error));
            Assert.Equal("Provider configuration field 'Use for' is invalid: choose one or more of conversations, embeddings, reranking.", error);
        }
        // Every refused value says what its field accepts.
        Assert.Null(Normalize(llama, """{"baseUrl":"https://d.invalid","embeddingDimensions":0}""", out error));
        Assert.Equal("Provider configuration field 'embeddingDimensions' is invalid: leave it out, or enter a whole number from 1 to 4096.", error);
        Assert.Null(Normalize(llama, """{"baseUrl":"ftp://d.invalid"}""", out error));
        Assert.Equal("Provider configuration field 'Base URL' is invalid: enter an absolute http or https URL of at most 2000 characters without credentials, query or fragment.", error);
        Assert.Null(Normalize(llama, """{"baseUrl":"https://d.invalid","thinkingKeyword":" padded"}""", out error));
        Assert.Equal("Provider configuration field 'Thinking control override' is invalid: enter 1 to 64 characters without leading or trailing spaces.", error);
        Assert.Null(Normalize(llama, """{"baseUrl":"https://d.invalid","thinkingTopLevel":"yes"}""", out error));
        Assert.Equal("Provider configuration field 'Send thinking override at request top level' is invalid: send true or false.", error);

        // The help under each field says what to enter: the address form each type takes, and what each Use for choice means.
        static string Help(ProviderPluginDescriptor descriptor, string key) =>
            descriptor.ConfigurationFields.Single(field => field.Key == key).HelpText!;
        foreach (var descriptor in new[] { llama, VllmProviderAdapter.PluginDescriptor })
            Assert.Contains("without /v1, for example http://", Help(descriptor, "baseUrl"), StringComparison.Ordinal);
        Assert.Contains("with or without /v1", Help(TensorFoldProviderAdapter.PluginDescriptor, "baseUrl"), StringComparison.Ordinal);
        foreach (var descriptor in new[] { llama, VllmProviderAdapter.PluginDescriptor, TensorFoldProviderAdapter.PluginDescriptor })
        {
            foreach (var choice in new[] { "Conversations: ", "Embeddings: ", "Reranking: " })
                Assert.Contains(choice, Help(descriptor, "useFor"), StringComparison.Ordinal);
            ProviderConfiguration.ValidateDescriptor(descriptor);
        }
        // A type without the setting does not know the field.
        Assert.Null(Normalize(Automatic1111ProviderAdapter.PluginDescriptor, """{"baseUrl":"https://t.invalid","useFor":["conversations"]}""", out error));
        Assert.Equal("Provider configuration field 'useFor' is not supported by this plugin.", error);
    }

    // One server can serve several models under one address: a purpose may name its own, and everything that sends its
    // requests sees that one through ProviderConfig.For.
    [Fact]
    public void APurposeUsesItsOwnModelAndOtherwiseTheMainOne()
    {
        var provider = new ProviderConfig(Guid.NewGuid(), null, "Everything", ProviderTypes.TensorFold, new Uri("https://e.invalid/"), "chat-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: """{"useFor": ["conversations", "embeddings", "reranking"], "embeddingModel": "embed-model"}""");
        var embedding = provider.For(ProviderPurpose.Embedding);
        Assert.Equal("embed-model", embedding.Model);
        Assert.Equal(embedding, embedding.For(ProviderPurpose.Embedding));
        Assert.Equal("chat-model", provider.For(ProviderPurpose.Reranking).Model);
        Assert.Equal("chat-model", provider.For(ProviderPurpose.Chat).Model);

        // The vectors' identity follows the embedding model, wherever it is named, and nothing of the reranking one.
        var alone = provider with { Model = "embed-model", ConfigurationJson = """{"useFor": ["embeddings"]}""" };
        Assert.Equal(EmbeddingIndexProfile.Fingerprint(alone), EmbeddingIndexProfile.Fingerprint(provider));
        Assert.Equal(EmbeddingIndexProfile.Fingerprint(alone), EmbeddingIndexProfile.Fingerprint(embedding));
        Assert.Equal(EmbeddingIndexProfile.Fingerprint(alone), EmbeddingIndexProfile.Fingerprint(alone with
            { ConfigurationJson = """{"useFor": ["embeddings", "reranking"], "rerankingModel": "score-model"}""" }));
        Assert.NotEqual(EmbeddingIndexProfile.Fingerprint(alone), EmbeddingIndexProfile.Fingerprint(alone with { Model = "chat-model" }));
        // What a conversation gets does not depend on either.
        Assert.Equal(HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "system"),
            HarnessToolCatalog.ContinuationFingerprint(provider with { ConfigurationJson = """{"useFor": ["conversations"]}""" }, "scope", "system"));
    }

    [Fact]
    public void UseForAndRequestsAtOnce_AreLeftOutOfIdentityHashesByteForByte()
    {
        // PostgreSQL's jsonb text: the shortest key first, ", " and ": " separators.
        Assert.Equal("""{"baseUrl": "https://e.invalid/"}""",
            ProviderUsage.WithoutRouting("""{"useFor": "embeddings", "baseUrl": "https://e.invalid/"}"""));
        Assert.Equal("""{"baseUrl": "https://e.invalid/", "embeddingDimensions": 8}""",
            ProviderUsage.WithoutRouting("""{"useFor": "both", "baseUrl": "https://e.invalid/", "embeddingDimensions": 8}"""));
        Assert.Equal("""{"a": 1, "b": 2}""", ProviderUsage.WithoutRouting("""{"a": 1, "useFor": "both", "b": 2}"""));
        Assert.Equal("""{"a": {"useFor": 1}}""", ProviderUsage.WithoutRouting("""{"a": {"useFor": 1}, "useFor": "both"}"""));
        Assert.Equal("{}", ProviderUsage.WithoutRouting("""{"useFor": "both"}"""));
        Assert.Equal("""{"baseUrl": "https://e.invalid/"}""",
            ProviderUsage.WithoutRouting("""{"useFor": "both", "baseUrl": "https://e.invalid/", "requestsAtOnce": 12}"""));
        Assert.Equal("{}", ProviderUsage.WithoutRouting("""{"requestsAtOnce": 12}"""));
        Assert.Equal("""{"baseUrl": "https://e.invalid/"}""", ProviderUsage.WithoutRouting(
            """{"useFor": ["conversations", "embeddings"], "baseUrl": "https://e.invalid/", "embeddingModel": "e", "rerankingModel": "r"}"""));
        Assert.Equal("""{"useFor":"x"}""".Replace("useFor", "useFor2"), ProviderUsage.WithoutRouting("""{"useFor2":"x"}"""));
        foreach (var unchanged in new[] { "{}", """{"baseUrl": "https://e.invalid/"}""", """{"thinkingOnValue": "\"useFor\": \"both\""}""" })
            Assert.Same(unchanged, ProviderUsage.WithoutRouting(unchanged));

        var provider = new ProviderConfig(Guid.NewGuid(), null, "Embeddings", "llama.cpp", new Uri("https://e.invalid/"), "embed",
            TimeSpan.FromSeconds(30), true, 0, 8, """{"baseUrl": "https://e.invalid/", "embeddingDimensions": 8}""");
        foreach (var useFor in new[] { "\"both\"", """["conversations"]""", """["embeddings"]""", """["conversations", "embeddings", "reranking"]""" })
        {
            var chosen = provider with { ConfigurationJson = $$"""{"useFor": {{useFor}}, "baseUrl": "https://e.invalid/", "embeddingDimensions": 8}""" };
            Assert.Equal(EmbeddingIndexProfile.Fingerprint(provider), EmbeddingIndexProfile.Fingerprint(chosen));
            Assert.Equal(EmbeddingIndexProfile.AttemptFingerprint(provider), EmbeddingIndexProfile.AttemptFingerprint(chosen));
            Assert.Equal(HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "system"),
                HarnessToolCatalog.ContinuationFingerprint(chosen, "scope", "system"));
            Assert.Equal(SkillContextSession.WindowKey(null, provider, null), SkillContextSession.WindowKey(null, chosen, null));
        }
        // Everything else still counts.
        Assert.NotEqual(EmbeddingIndexProfile.Fingerprint(provider),
            EmbeddingIndexProfile.Fingerprint(provider with { ConfigurationJson = """{"baseUrl": "https://e.invalid/", "embeddingDimensions": 9}""" }));
    }

    [PostgreSqlFact]
    public async Task UseFor_IsStoredAndExposed_NarrowsEverySelection_AndGuardsDefaultRoles()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "use-for");
        // The projects API needs a workspace root; no project here reaches git.
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-use-for-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, workspace);
            using var client = factory.CreateClient();
            Assert.Equal(ProviderUsage.SettingTypes.Order(StringComparer.Ordinal),
                factory.Services.GetRequiredService<ProviderPluginDescriptorCatalog>().All
                    .Where(descriptor => descriptor.OffersUseFor).Select(descriptor => descriptor.Type).Order(StringComparer.Ordinal));

            // The imported chat provider was settled by the migration: nothing gives it dimensions.
            var chat = Assert.Single(await ListSharedAsync(client));
            Assert.Equal(["conversations"], chat.UseFor!);
            Assert.Equal("""["conversations"]""", chat.Configuration.GetProperty("useFor").GetRawText());

            async Task<ProviderResponse> CreateAsync(string name, object configuration)
            {
                using var response = await client.PostAsJsonAsync("/api/providers", Configured(name, "llama.cpp", configuration));
                Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
                return (await response.Content.ReadFromJsonAsync<ProviderResponse>())!;
            }
            var embeddings = await CreateAsync("Embeddings", new { baseUrl = "https://embed.invalid", embeddingDimensions = 8 });
            Assert.Equal(["embeddings"], embeddings.UseFor!);
            var conversational = await CreateAsync("Conversational", new { baseUrl = "https://chat.invalid", embeddingDimensions = 8, useFor = "conversations" });
            Assert.Equal(["conversations"], conversational.UseFor!);
            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PostAsJsonAsync("/api/providers",
                Configured("Invalid", "llama.cpp", new { baseUrl = "https://invalid.invalid", useFor = "chat" })));

            // Every view reports it, the consumer's for shared rows whose configuration it hides; Chat options omit Embeddings.
            Assert.Equal(["embeddings"], (await ListSharedAsync(client)).Single(p => p.Id == embeddings.Id).UseFor!);
            var visible = (await ListVisibleAsync(client)).Single(p => p.Id == embeddings.Id);
            Assert.Equal(["embeddings"], visible.UseFor!);
            Assert.Equal(JsonValueKind.Null, visible.Configuration.ValueKind);
            using (var account = JsonDocument.Parse(await client.GetStringAsync("/api/account/providers")))
            {
                var options = account.RootElement.GetProperty("defaultChat").GetProperty("options").EnumerateArray()
                    .Select(option => option.GetProperty("id").GetGuid()).ToArray();
                Assert.DoesNotContain(embeddings.Id, options);
                Assert.Contains(conversational.Id, options);
            }

            // A project pins only a provider that can chat, on create and when the pin changes.
            using (var refusedProject = await client.PostAsJsonAsync("/api/projects", new { name = "Use for project", defaultProviderId = embeddings.Id }))
            {
                Assert.Equal(HttpStatusCode.Conflict, refusedProject.StatusCode);
                Assert.Contains(ProviderUsage.NotForConversations, await refusedProject.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            var project = Guid.NewGuid();
            await using (var connection = await OpenAsync(connectionString))
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit)
                    VALUES (@id, @owner, 'Use for project', 'main', 'ready', repeat('a', 40))
                    """, connection);
                insert.Parameters.AddWithValue("id", project);
                insert.Parameters.AddWithValue("owner", owner.Id);
                await insert.ExecuteNonQueryAsync();
            }
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsJsonAsync($"/api/projects/{project}",
                new { revision = 1, name = "Use for project", defaultProviderId = embeddings.Id }));
            await AssertStatusAsync(HttpStatusCode.OK, client.PutAsJsonAsync($"/api/projects/{project}",
                new { revision = 1, name = "Use for project", defaultProviderId = conversational.Id }));

            using var agentResult = await client.PostAsJsonAsync("/api/agents", new { name = "Use for", systemPrompt = "" });
            var agent = (await agentResult.Content.ReadFromJsonAsync<AgentResponse>())!;
            using var conversationResult = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/conversations", new { title = "Use for" });
            var conversation = (await conversationResult.Content.ReadFromJsonAsync<ProviderConversationResponse>())!;

            // An Embeddings provider serves no conversation work, a Conversations one no embeddings.
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{embeddings.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = embeddings.Id, model = embeddings.Model, reasoningEffort = (string?)null }));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-chat/{embeddings.Id}", null));
            foreach (var role in new[] { "chat", "compaction", "memory-curator", "skill-learning" })
                await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync(
                    role == "chat" ? $"/api/admin/providers/default-chat/{embeddings.Id}" : $"/api/providers/default-{role}/{embeddings.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-embedding/{conversational.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-embedding/{embeddings.Id}", null));
            // A provider for reranking alone serves nothing else, and one without it does not rerank.
            var reranking = await CreateAsync("Reranking", new { baseUrl = "https://rerank.invalid", useFor = "reranking" });
            Assert.Equal(["reranking"], reranking.UseFor!);
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{reranking.Id}", null));
            foreach (var role in new[] { "chat", "compaction", "memory-curator", "skill-learning", "embedding" })
                await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync(
                    role == "chat" ? $"/api/admin/providers/default-chat/{reranking.Id}" : $"/api/providers/default-{role}/{reranking.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-chat/{reranking.Id}", null));
            foreach (var other in new[] { embeddings, conversational, chat })
                await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-reranking/{other.Id}", null));
            using (var account = JsonDocument.Parse(await client.GetStringAsync("/api/account/providers")))
                Assert.DoesNotContain(reranking.Id, account.RootElement.GetProperty("defaultChat").GetProperty("options").EnumerateArray()
                    .Select(option => option.GetProperty("id").GetGuid()));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync($"/api/providers/{reranking.Id}"));

            // Changing it away from a role the provider is a default for is refused, as disabling one is.
            var before = await client.GetStringAsync("/api/admin/providers");
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsJsonAsync($"/api/providers/{embeddings.Id}",
                Configured(embeddings, new { baseUrl = "https://embed.invalid", embeddingDimensions = 8, useFor = "conversations" })));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsJsonAsync($"/api/providers/{chat.Id}",
                Configured(chat, new { baseUrl = chat.BaseUrl, useFor = "embeddings" })));
            Assert.Equal(before, await client.GetStringAsync("/api/admin/providers"));

            // The refusal names the role that still needs it.
            using (var refused = await client.PutAsJsonAsync($"/api/providers/{embeddings.Id}",
                Configured(embeddings, new { baseUrl = "https://embed.invalid", useFor = new[] { "conversations", "reranking" } })))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("embedding", await refused.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            }

            // An added purpose keeps the embedding default and makes it selectable for conversations. The single word is what
            // an API client from before several purposes sends.
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{embeddings.Id}",
                Configured(embeddings, new { baseUrl = "https://embed.invalid", embeddingDimensions = 8, useFor = "both" })));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{embeddings.Id}", null));

            // An update that does not choose keeps the setting: a client unaware of it cannot reroute the conversation.
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{embeddings.Id}",
                Configured(embeddings, new { baseUrl = "https://embed.invalid", embeddingDimensions = 8 })));
            Assert.Equal(["conversations", "embeddings"], (await ListSharedAsync(client)).Single(p => p.Id == embeddings.Id).UseFor!);

            // Back to Embeddings while a conversation selects it: allowed, as disabling is, and its next turn is refused.
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{embeddings.Id}",
                Configured(embeddings, new { baseUrl = "https://embed.invalid", embeddingDimensions = 8, useFor = "embeddings" })));
            using var turn = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "hello" });
            Assert.Equal(HttpStatusCode.Conflict, turn.StatusCode);
            Assert.Equal("This conversation's provider Embeddings is no longer used for conversations. Choose another provider for this conversation, "
                + "or ask an Administrator to change its Use for in Settings → Providers.",
                (await turn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
            var stored = (await ListSharedAsync(client)).Single(p => p.Id == embeddings.Id);
            Assert.Equal(["embeddings"], stored.UseFor!);
            Assert.True(stored.IsDefaultEmbedding);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task APersonalChatPreferenceThatBecameUnavailable_IsReportedByAccountProviders_UntilItIsChangedAgain()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "stale-preference");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            using var createdResponse = await client.PostAsJsonAsync("/api/providers",
                Configured("Preferred", "llama.cpp", new { baseUrl = "https://preferred.invalid", useFor = "conversations" }));
            Assert.True(createdResponse.StatusCode == HttpStatusCode.Created, await createdResponse.Content.ReadAsStringAsync());
            var preferred = (await createdResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;

            async Task<JsonElement> DefaultChatAsync()
            {
                using var account = JsonDocument.Parse(await client.GetStringAsync("/api/account/providers"));
                return account.RootElement.GetProperty("defaultChat").Clone();
            }

            // A usable preference is one of the options and nothing is reported.
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-chat/{preferred.Id}", null));
            var usable = await DefaultChatAsync();
            Assert.Equal(preferred.Id, usable.GetProperty("personalProviderId").GetGuid());
            Assert.Contains(usable.GetProperty("options").EnumerateArray(), option => option.GetProperty("id").GetGuid() == preferred.Id);
            Assert.Equal(JsonValueKind.Null, usable.GetProperty("personalUnavailable").ValueKind);

            // An Administrator may disable a shared service that is only somebody's preference. New conversations still
            // take it, so the page is told which provider that is: it is no longer an option the select could show.
            async Task<string?> TurnRefusalAsync(Guid conversation)
            {
                using var turn = await client.PostAsJsonAsync($"/api/conversations/{conversation}/turns", new { content = "hello" });
                Assert.Equal(HttpStatusCode.Conflict, turn.StatusCode);
                return (await turn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
            }
            // A conversation started while the preference was usable: it keeps that provider.
            var existing = await PostgresTestSupport.CreateConversation(client);
            var (agent, started) = (existing.AgentId, existing.Id);
            foreach (var (change, cause) in new (object, string)[]
                     {
                         (Configured(preferred with { Enabled = false }, new { baseUrl = "https://preferred.invalid", useFor = "conversations" }), "is disabled"),
                         (Configured(preferred, new { baseUrl = "https://preferred.invalid", useFor = "embeddings" }), "is no longer used for conversations")
                     })
            {
                await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{preferred.Id}", change));
                // A new conversation would take it (the preference is not replaced by the instance default), so the
                // create itself is refused, with the provider, the cause and where to change it; nothing is created.
                using (var created = await client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title = "Stale default" }))
                {
                    Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
                    var refusal = await created.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal($"Your default provider Preferred {cause}. Choose another under Account → Providers.", refusal.GetProperty("error").GetString());
                    Assert.Equal("default_provider_unusable", refusal.GetProperty("code").GetString());
                }
                Assert.Single((await client.GetFromJsonAsync<ConversationPage<JsonElement>>("/api/conversations"))!.Conversations);
                // The conversation that already has it says the same at its next turn.
                Assert.Equal($"Your default provider Preferred {cause}. Choose another under Account → Providers, "
                    + "then choose a provider for this conversation or start a new one.", await TurnRefusalAsync(started));
                var stale = await DefaultChatAsync();
                Assert.Equal(preferred.Id, stale.GetProperty("personalProviderId").GetGuid());
                Assert.DoesNotContain(stale.GetProperty("options").EnumerateArray(), option => option.GetProperty("id").GetGuid() == preferred.Id);
                var unavailable = stale.GetProperty("personalUnavailable");
                Assert.Equal(preferred.Id, unavailable.GetProperty("id").GetGuid());
                Assert.Equal("Preferred", unavailable.GetProperty("name").GetString());
                Assert.Equal(preferred.Model, unavailable.GetProperty("model").GetString());
                Assert.Equal("instance", unavailable.GetProperty("scope").GetString());
            }

            // Clearing the preference leaves the state.
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-chat"));
            var cleared = await DefaultChatAsync();
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("personalProviderId").ValueKind);
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("personalUnavailable").ValueKind);
            // New conversations are created again, on the instance default.
            using (var created = await client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title = "After the change" }))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                Assert.NotEqual(preferred.Id, (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("providerId").GetGuid());
            }
            // The conversation started on it keeps it, now as its own selection only.
            Assert.Equal("This conversation's provider Preferred is no longer used for conversations. Choose another provider for this conversation, "
                + "or ask an Administrator to change its Use for in Settings → Providers.", await TurnRefusalAsync(started));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{preferred.Id}",
                Configured(preferred with { Enabled = false }, new { baseUrl = "https://preferred.invalid", useFor = "conversations" })));
            Assert.Equal("This conversation's provider Preferred is disabled. Choose another provider for this conversation.", await TurnRefusalAsync(started));

            // A bound channel's readers need not be the owner: the same cause, and what the binding's owner can do.
            Assert.Equal("Harness could not accept that message because this conversation's chat provider Preferred is disabled. "
                + "The binding's owner can choose another provider for the binding under Channels, and another default under Account → Providers.",
                new RefusedConversationProvider("Preferred", PersonalDefault: true).ChannelMessage(ConversationTurnAdmissionStatus.ProviderDisabled));
            Assert.Equal("Harness could not accept that message because this conversation's chat provider Preferred is no longer used for conversations. "
                + "The binding's owner can choose another provider for the binding under Channels.",
                new RefusedConversationProvider("Preferred", PersonalDefault: false).ChannelMessage(ConversationTurnAdmissionStatus.ProviderUnsupported));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task UseForMigration_ReadsEveryOldValue_StartsRowsWithoutOne_AndChangesNoEmbeddingFingerprint()
    {
        // A schema of its own: the shared ones migrate once, and this reruns the migration job.
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var configuration = Configuration(connectionString, $"use-for-backfill-{Guid.NewGuid():N}", "use-for-backfill");
        var owner = await TestDatabase.InitializeAsync(configuration);
        {
            // Rows as older images left them: no useFor key, or one word.
            var rows = new Dictionary<string, (string Type, int? Dimensions, string Configuration)>
            {
                ["unused-embeddings"] = ("llama.cpp", 8, """{"baseUrl": "https://a.invalid/", "embeddingDimensions": 8}"""),
                ["chatting-embeddings"] = ("vllm", 8, """{"baseUrl": "https://b.invalid/", "embeddingDimensions": 8}"""),
                ["unused-chat"] = ("llama.cpp", null, """{"baseUrl": "https://c.invalid/"}"""),
                ["compaction-chat"] = ("llama.cpp", null, """{"baseUrl": "https://d.invalid/"}"""),
                ["embedding-default"] = ("llama.cpp", null, """{"baseUrl": "https://g.invalid/"}"""),
                ["tensorfold"] = ("tensorfold", null, """{"baseUrl": "https://e.invalid/"}"""),
                ["chosen"] = ("llama.cpp", 8, """{"useFor": "conversations", "baseUrl": "https://f.invalid/", "embeddingDimensions": 8}"""),
                ["both"] = ("vllm", 8, """{"useFor": "both", "baseUrl": "https://h.invalid/", "embeddingDimensions": 8}"""),
                ["embeddings"] = ("llama.cpp", 8, """{"useFor": "embeddings", "baseUrl": "https://i.invalid/", "embeddingDimensions": 8}"""),
                ["reranking"] = ("llama.cpp", null, """{"useFor": "reranking", "baseUrl": "https://j.invalid/"}"""),
            };
            var ids = rows.Keys.ToDictionary(name => name, _ => Guid.NewGuid());
            await using (var connection = await OpenAsync(connectionString))
            {
                var order = 10;
                foreach (var (name, (type, dimensions, json)) in rows)
                {
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled,
                            display_order, embedding_dimensions, configuration)
                        VALUES (@id, NULL, @name, @type, @configuration::jsonb->>'baseUrl', 'model', 30, TRUE, @order, @dimensions, @configuration::jsonb)
                        """, connection);
                    insert.Parameters.AddWithValue("id", ids[name]);
                    insert.Parameters.AddWithValue("name", name);
                    insert.Parameters.AddWithValue("type", type);
                    insert.Parameters.AddWithValue("order", order++);
                    insert.Parameters.Add("dimensions", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)dimensions ?? DBNull.Value;
                    insert.Parameters.AddWithValue("configuration", json);
                    await insert.ExecuteNonQueryAsync();
                }
                // A personal Chat preference is a conversation-family selection, as a conversation or project is.
                await using var references = new NpgsqlCommand("""
                    INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@owner, @chatting)
                    ON CONFLICT (owner_user_id) DO UPDATE SET default_chat_provider_id=EXCLUDED.default_chat_provider_id;
                    UPDATE provider_defaults SET default_compaction_provider_id=@compaction, default_embedding_provider_id=@embedding
                    WHERE owner_user_id IS NULL;
                    """, connection);
                references.Parameters.AddWithValue("owner", owner.Id);
                references.Parameters.AddWithValue("chatting", ids["chatting-embeddings"]);
                references.Parameters.AddWithValue("compaction", ids["compaction-chat"]);
                references.Parameters.AddWithValue("embedding", ids["embedding-default"]);
                await references.ExecuteNonQueryAsync();
            }
            var fingerprintsBefore = await EmbeddingFingerprintsAsync(connectionString, ids.Values);

            await DatabaseInitializer.MigrateAsync(TestDatabase.WithoutProviderSections(configuration));

            await using (var connection = await OpenAsync(connectionString))
            {
                await using var read = new NpgsqlCommand("SELECT id, (configuration->'useFor')::text FROM providers WHERE id = ANY(@ids)", connection);
                read.Parameters.AddWithValue("ids", ids.Values.ToArray());
                var useFor = new Dictionary<Guid, string?>();
                await using (var reader = await read.ExecuteReaderAsync())
                    while (await reader.ReadAsync()) useFor[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
                foreach (var (name, expected) in new[]
                {
                    ("unused-embeddings", """["embeddings"]"""), ("chatting-embeddings", """["conversations", "embeddings"]"""),
                    ("unused-chat", """["conversations"]"""), ("compaction-chat", """["conversations"]"""),
                    ("embedding-default", """["embeddings"]"""), ("tensorfold", """["conversations"]"""), ("chosen", """["conversations"]"""),
                    ("both", """["conversations", "embeddings"]"""), ("embeddings", """["embeddings"]"""), ("reranking", """["reranking"]""")
                })
                    Assert.Equal((name, expected), (name, useFor[ids[name]]));
            }
            // The setting changes no vector's identity, in SQL or in C#.
            var fingerprintsAfter = await EmbeddingFingerprintsAsync(connectionString, ids.Values);
            Assert.Equal(fingerprintsBefore, fingerprintsAfter);
            var store = new ProviderRegistryStore(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build());
            foreach (var name in new[] { "unused-embeddings", "chatting-embeddings", "chosen", "both", "embeddings" })
            {
                var provider = (await store.GetAsync(owner.Id, ids[name], CancellationToken.None))!;
                Assert.Contains("useFor", provider.ConfigurationJson, StringComparison.Ordinal);
                Assert.Equal(fingerprintsAfter[ids[name]], Convert.ToHexStringLower(EmbeddingIndexProfile.Fingerprint(provider))
                    + "/" + Convert.ToHexStringLower(EmbeddingIndexProfile.AttemptFingerprint(provider)));
            }
            // Rerunning settles nothing again.
            await DatabaseInitializer.MigrateAsync(TestDatabase.WithoutProviderSections(configuration));
            Assert.Equal(fingerprintsAfter, await EmbeddingFingerprintsAsync(connectionString, ids.Values));
        }
    }

    private static async Task<Dictionary<Guid, string>> EmbeddingFingerprintsAsync(string connectionString, IEnumerable<Guid> ids)
    {
        await using var connection = await OpenAsync(connectionString);
        await using var command = new NpgsqlCommand("""
            SELECT p.id, encode(harness_embedding_profile_fingerprint(p), 'hex') || '/' || encode(harness_embedding_attempt_fingerprint(p), 'hex')
            FROM providers p WHERE p.id = ANY(@ids)
            """, connection);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        var fingerprints = new Dictionary<Guid, string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) fingerprints[reader.GetGuid(0)] = reader.GetString(1);
        return fingerprints;
    }

    private static object Configured(string name, string type, object configuration) => new
    {
        name,
        type,
        model = $"{name.ToLowerInvariant()}-model",
        requestTimeoutSeconds = 30,
        enabled = true,
        displayOrder = 99,
        configuration
    };

    private static object Configured(ProviderResponse provider, object configuration) => new
    {
        name = provider.Name,
        type = provider.Type,
        model = provider.Model,
        requestTimeoutSeconds = provider.RequestTimeoutSeconds,
        enabled = provider.Enabled,
        displayOrder = provider.DisplayOrder,
        configuration
    };

    [PostgreSqlFact]
    public async Task ProviderPurposeValidation_AcceptsCodexForChat_ButRejectsUnsupportedBackgroundPurposesWithoutMutation()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "codex-default-capability-owner");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var original = Assert.Single(await ListSharedAsync(client));
            var codex = await CreateProviderAsync(
                client, "Codex", null, "gpt-5.6-codex", true, 1, type: "codex");
            var image = await CreateProviderAsync(client, "Images", "http://example.invalid:7860",
                "checkpoint", true, 1, type: ProviderTypes.Automatic1111);

            // A private preference may name the account's own native provider; the instance default never can.
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-chat/{codex.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound,
                client.PutAsync($"/api/admin/providers/default-chat/{codex.Id}", null));

            foreach (var purpose in new[] { "compaction", "memory-curator", "skill-learning" })
            {
                await AssertStatusAsync(HttpStatusCode.NotFound,
                    client.PutAsync($"/api/providers/default-{purpose}/{codex.Id}", null));
                using var response = await client.PutAsync($"/api/providers/default-{purpose}/{image.Id}", null);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal(
                    "{\"error\":\"This provider cannot hold that default: its type, or its Use for setting, does not include the purpose. Change Use for on the provider, or choose another provider.\"}",
                    await response.Content.ReadAsStringAsync());
            }

            var visible = await ListVisibleAsync(client);
            Assert.True(visible.Single(provider => provider.Id == codex.Id).IsDefaultChat);
            Assert.True(visible.Single(provider => provider.Id == codex.Id).IsPersonalDefaultChat);
            Assert.False(visible.Single(provider => provider.Id == original.Id).IsDefaultChat);
            var defaults = await ListSharedAsync(client);
            Assert.True(defaults.Single(provider => provider.Id == original.Id).IsDefaultChat);
            Assert.True(defaults.Single(provider => provider.Id == original.Id).IsDefaultCompaction);
            Assert.DoesNotContain(defaults, provider => provider.IsDefaultMemoryCurator);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SkillDefaultEnforcesScope()
    {
        var connectionString = InstanceScope.ConnectionString!;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // On the real schema the instance row names shared services only, and a private row holds Chat alone.
        var account = await InitializeConfiguredAsync(connectionString, "skill-default-scope");
        try
        {
            var native = Guid.NewGuid();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
                VALUES (@id, @owner, 'Native', 'codex', NULL, 'native-model', 30, TRUE, 0)
                """, connection))
            {
                insert.Parameters.AddWithValue("id", native);
                insert.Parameters.AddWithValue("owner", account.Id);
                await insert.ExecuteNonQueryAsync();
            }
            var shared = Assert.Single(await ReadSharedProvidersAsync(connection)).Id;
            await using var instanceNative = new NpgsqlCommand(
                "UPDATE provider_defaults SET default_skill_learning_provider_id=@provider WHERE owner_user_id IS NULL", connection);
            instanceNative.Parameters.AddWithValue("provider", native);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => instanceNative.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
            Assert.Equal("provider_defaults_scope_reference", refused.ConstraintName);
            await using var privateRole = new NpgsqlCommand("""
                INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id, default_skill_learning_provider_id)
                VALUES (@owner, @provider, @provider)
                """, connection);
            privateRole.Parameters.AddWithValue("owner", account.Id);
            privateRole.Parameters.AddWithValue("provider", shared);
            var chatOnly = await Assert.ThrowsAsync<PostgresException>(() => privateRole.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, chatOnly.SqlState);
            Assert.Equal("provider_defaults_private_chat_only", chatOnly.ConstraintName);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, account.Id); }
    }

    [PostgreSqlFact]
    public async Task SkillDefaultIsIndependentOwnedGuardedAndClearingSurvivesInitialization()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var identity = $"skill-provider-{Guid.NewGuid():N}";
        var configuration = Configuration(connectionString, identity, "skill-provider",
            ("LlamaCpp:BaseUrl", "https://skill-provider.invalid"), ("LlamaCpp:Model", "original"),
            ("LlamaCpp:RequestTimeoutSeconds", "30"));
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await InitializeConfiguredAsync(connectionString, "skill-provider-other");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = factory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var original = Assert.Single(await ListSharedAsync(client));
            var foreign = await CreateProviderAsync(otherClient, "Foreign native", null, "foreign", true, 0, type: "codex");
            var skills = await CreateProviderAsync(client, "Skills", "https://skills.invalid", "skills", true, 1);
            var disabled = await CreateProviderAsync(client, "Disabled", "https://disabled.invalid", "disabled", false, 2);
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/providers/default-skill-learning/{foreign.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/providers/default-skill-learning/{Guid.NewGuid()}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/providers/default-skill-learning/{disabled.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-memory-curator/{original.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/providers/default-skill-learning/{skills.Id}", null));
            IProviderRegistryReader registry = new ProviderRegistryStore(configuration);
            Assert.Equal(skills.Id, (await registry.GetDefaultSkillLearningAsync(owner.Id, CancellationToken.None))!.Id);
            Assert.Equal(skills.Id, (await registry.GetDefaultSkillLearningAsync(other.Id, CancellationToken.None))!.Id);
            Assert.Equal(original.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);
            var list = await ListSharedAsync(client);
            Assert.True(list.Single(p => p.Id == skills.Id).IsDefaultSkillLearning);
            Assert.False(list.Single(p => p.Id == original.Id).IsDefaultSkillLearning);
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsJsonAsync($"/api/providers/{skills.Id}", Mutation(skills, enabled: false)));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.DeleteAsync($"/api/providers/{skills.Id}"));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-skill-learning"));
            await DatabaseInitializer.MigrateAsync(configuration);
            await TestDatabase.InitializeAsync(configuration);
            Assert.Null(await registry.GetDefaultSkillLearningAsync(owner.Id, CancellationToken.None));
            Assert.Equal(original.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);
            Assert.DoesNotContain(await ListSharedAsync(client), p => p.IsDefaultSkillLearning);
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{skills.Id}", Mutation(skills, enabled: false)));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync($"/api/providers/{skills.Id}"));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task SpeechDefaults_AreIndependentCapabilityCheckedAndReadableByCore()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "speech-default-owner");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            using var sttResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Parakeet",
                type = ProviderTypes.OpenAiSpeechToText,
                model = "parakeet",
                requestTimeoutSeconds = 120,
                enabled = true,
                displayOrder = 1,
                configuration = new { baseUrl = "http://192.168.1.250:8006" }
            });
            Assert.Equal(HttpStatusCode.Created, sttResponse.StatusCode);
            var stt = (await sttResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;
            using var ttsResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Chatterbox",
                type = ProviderTypes.OpenAiTextToSpeech,
                model = "chatterbox",
                requestTimeoutSeconds = 120,
                enabled = true,
                displayOrder = 2,
                configuration = new
                {
                    baseUrl = "http://192.168.1.250:8005",
                    defaultVoice = "claudia"
                }
            });
            Assert.Equal(HttpStatusCode.Created, ttsResponse.StatusCode);
            var tts = (await ttsResponse.Content.ReadFromJsonAsync<ProviderResponse>())!;

            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-speech-to-text/{tts.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-text-to-speech/{stt.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-speech-to-text/{stt.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-text-to-speech/{tts.Id}", null));

            var registry = new ProviderRegistryStore(
                Configuration(connectionString, "unused", "unused"));
            Assert.Equal(stt.Id, (await registry.GetDefaultSpeechToTextAsync(
                owner.Id, CancellationToken.None))!.Id);
            Assert.Equal(tts.Id, (await registry.GetDefaultTextToSpeechAsync(
                owner.Id, CancellationToken.None))!.Id);
            var providers = await ListVisibleAsync(client);
            Assert.True(providers.Single(provider => provider.Id == stt.Id)
                .IsDefaultSpeechToText);
            Assert.True(providers.Single(provider => provider.Id == tts.Id)
                .IsDefaultTextToSpeech);
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.DeleteAsync($"/api/providers/{stt.Id}"));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.DeleteAsync($"/api/providers/{tts.Id}"));

            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.DeleteAsync("/api/providers/default-speech-to-text"));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.DeleteAsync("/api/providers/default-text-to-speech"));
            Assert.Null(await registry.GetDefaultSpeechToTextAsync(
                owner.Id, CancellationToken.None));
            Assert.Null(await registry.GetDefaultTextToSpeechAsync(
                owner.Id, CancellationToken.None));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ImageGenerationDefault_IsOptionalInstanceWideAndCapabilityChecked()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "image-default-owner");
        CurrentUser? otherOwner = null;
        try
        {
            otherOwner = await InitializeConfiguredAsync(connectionString, "image-default-other");
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, otherOwner);
            using var otherClient = otherFactory.CreateClient();
            await using var plainFactory = new DatabaseApplicationFactory(connectionString,
                new CurrentUser(otherOwner.Id, otherOwner.DisplayName, AccountRoles.User));
            using var plainClient = plainFactory.CreateClient();
            var registry = new ProviderRegistryStore(Configuration(connectionString, "unused", "unused"));
            IProviderRegistryReader reader = registry;
            Assert.Null(await reader.GetDefaultImageGenerationAsync(owner.Id, CancellationToken.None));
            var chat = Assert.Single(await ListVisibleAsync(client));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-image-generation/{chat.Id}", null));

            var image = await CreateProviderAsync(client, "Images", "http://example.invalid:7860",
                "checkpoint", true, 1, type: ProviderTypes.Automatic1111);
            var native = await CreateProviderAsync(otherClient, "Native", null, "native", true, 0, type: "codex");
            await AssertStatusAsync(HttpStatusCode.NotFound,
                otherClient.PutAsync($"/api/providers/default-image-generation/{native.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Forbidden,
                plainClient.PutAsync($"/api/providers/default-image-generation/{image.Id}", null));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE provider_defaults SET default_image_generation_provider_id=@provider
                    WHERE owner_user_id IS NULL
                    """, connection);
                command.Parameters.AddWithValue("provider", native.Id);
                var failure = await Assert.ThrowsAsync<PostgresException>(async () =>
                    await command.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
            }
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-chat/{image.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-image-generation/{image.Id}", null));
            Assert.Equal(image.Id, (await reader.GetDefaultImageGenerationAsync(owner.Id, CancellationToken.None))!.Id);
            Assert.Equal(image.Id, (await reader.GetDefaultImageGenerationAsync(otherOwner.Id, CancellationToken.None))!.Id);
            var listed = await ListSharedAsync(client);
            Assert.True(listed.Single(provider => provider.Id == image.Id).IsDefaultImageGeneration);
            Assert.True(listed.Single(provider => provider.Id == chat.Id).IsDefaultChat);
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsJsonAsync($"/api/providers/{image.Id}", new
                {
                    name = "Images",
                    type = ProviderTypes.LlamaCpp,
                    baseUrl = "http://example.invalid:7860",
                    model = "checkpoint",
                    requestTimeoutSeconds = 120,
                    enabled = true,
                    displayOrder = 1
                }));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsJsonAsync($"/api/providers/{image.Id}", new
                {
                    name = "Images",
                    type = ProviderTypes.Automatic1111,
                    baseUrl = "http://example.invalid:7860",
                    model = "checkpoint",
                    requestTimeoutSeconds = 120,
                    enabled = false,
                    displayOrder = 1
                }));
            using var preview = await client.GetAsync($"/api/providers/{image.Id}/deletion-preview");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Contains("Image generation", await preview.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            await AssertStatusAsync(HttpStatusCode.Conflict, client.DeleteAsync($"/api/providers/{image.Id}"));
            await AssertStatusAsync(HttpStatusCode.Forbidden,
                plainClient.DeleteAsync("/api/providers/default-image-generation"));
            Assert.Equal(image.Id, (await reader.GetDefaultImageGenerationAsync(owner.Id, CancellationToken.None))!.Id);
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.DeleteAsync("/api/providers/default-image-generation"));
            Assert.Null(await reader.GetDefaultImageGenerationAsync(owner.Id, CancellationToken.None));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync($"/api/providers/{image.Id}"));

            var disabled = await CreateProviderAsync(client, "Disabled images", "http://example.invalid:7860",
                "checkpoint", false, 1, type: ProviderTypes.Automatic1111);
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-image-generation/{disabled.Id}", null));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString,
                otherOwner is null ? [owner.Id] : [owner.Id, otherOwner.Id]);
        }
    }

    [PostgreSqlFact]
    public async Task RerankingDefault_IsOptionalInstanceWideAndCapabilityChecked()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "rerank-default-owner");
        CurrentUser? otherOwner = null;
        try
        {
            otherOwner = await InitializeConfiguredAsync(connectionString, "rerank-default-other");
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, otherOwner);
            using var otherClient = otherFactory.CreateClient();
            await using var plainFactory = new DatabaseApplicationFactory(connectionString,
                new CurrentUser(otherOwner.Id, otherOwner.DisplayName, AccountRoles.User));
            using var plainClient = plainFactory.CreateClient();
            IProviderRegistryReader reader = new ProviderRegistryStore(Configuration(connectionString, "unused", "unused"));
            Assert.Null(await reader.GetDefaultRerankingAsync(owner.Id, CancellationToken.None));
            // A llama.cpp provider that is not for Reranking cannot rerank.
            var chat = Assert.Single(await ListVisibleAsync(client));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-reranking/{chat.Id}", null));

            ProviderResponse reranker;
            using (var created = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Reranker",
                type = ProviderTypes.LlamaCpp,
                model = "qwen3-reranker",
                requestTimeoutSeconds = 30,
                enabled = true,
                displayOrder = 1,
                configuration = new { baseUrl = "http://reranker.invalid:18082", useFor = "reranking" }
            }))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                reranker = (await created.Content.ReadFromJsonAsync<ProviderResponse>())!;
            }
            Assert.Equal(ProviderTypes.LlamaCpp, reranker.Type);
            Assert.Equal(["reranking"], reranker.UseFor!);
            Assert.Null(reranker.OwnerUserId);
            // A personal provider is not a shared service: not found by the route, refused by the schema.
            var native = await CreateProviderAsync(otherClient, "Native", null, "native", true, 0, type: "codex");
            await AssertStatusAsync(HttpStatusCode.NotFound,
                otherClient.PutAsync($"/api/providers/default-reranking/{native.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Forbidden,
                plainClient.PutAsync($"/api/providers/default-reranking/{reranker.Id}", null));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using (var shared = new NpgsqlCommand(
                    "UPDATE provider_defaults SET default_reranking_provider_id=@provider WHERE owner_user_id IS NULL", connection))
                {
                    shared.Parameters.AddWithValue("provider", native.Id);
                    var failure = await Assert.ThrowsAsync<PostgresException>(async () => await shared.ExecuteNonQueryAsync());
                    Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
                }
                await using var personal = new NpgsqlCommand("""
                    INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id, default_reranking_provider_id)
                    VALUES (@owner, @chat, @provider)
                    ON CONFLICT (owner_user_id) DO UPDATE SET default_reranking_provider_id=EXCLUDED.default_reranking_provider_id
                    """, connection);
                personal.Parameters.AddWithValue("provider", reranker.Id);
                personal.Parameters.AddWithValue("chat", chat.Id);
                personal.Parameters.AddWithValue("owner", otherOwner.Id);
                var privateRow = await Assert.ThrowsAsync<PostgresException>(async () => await personal.ExecuteNonQueryAsync());
                Assert.Equal("provider_defaults_private_no_reranking", privateRow.ConstraintName);
                // Choosing a default ends an explicit unavailable state for its role.
                await using var unavailable = new NpgsqlCommand(
                    "UPDATE provider_defaults SET unavailable_default_roles=ARRAY['reranking'] WHERE owner_user_id IS NULL", connection);
                await unavailable.ExecuteNonQueryAsync();
            }
            // A reranker serves no other role.
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-embedding/{reranker.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-chat/{reranker.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-reranking/{reranker.Id}", null));
            Assert.Equal(reranker.Id, (await reader.GetDefaultRerankingAsync(owner.Id, CancellationToken.None))!.Id);
            Assert.Equal(reranker.Id, (await reader.GetDefaultRerankingAsync(otherOwner.Id, CancellationToken.None))!.Id);
            using (var catalog = await client.GetAsync("/api/admin/providers"))
            {
                Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
                var shared = (await catalog.Content.ReadFromJsonAsync<SharedProvidersResponse>())!;
                Assert.Empty(shared.UnavailableDefaultRoles);
                Assert.True(shared.Providers.Single(provider => provider.Id == reranker.Id).IsDefaultReranking);
                Assert.False(shared.Providers.Single(provider => provider.Id == chat.Id).IsDefaultReranking);
            }
            // The default cannot be disabled, stop being for Reranking or be removed; an edit that does not choose
            // Use for keeps it.
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsJsonAsync($"/api/providers/{reranker.Id}", Mutation(reranker, enabled: false)));
            foreach (var useFor in new object[] { "embeddings", new[] { "conversations", "embeddings" } })
                await AssertStatusAsync(HttpStatusCode.Conflict,
                    client.PutAsJsonAsync($"/api/providers/{reranker.Id}", new
                    {
                        name = "Reranker",
                        type = ProviderTypes.LlamaCpp,
                        model = "qwen3-reranker",
                        requestTimeoutSeconds = 30,
                        enabled = true,
                        displayOrder = 1,
                        configuration = new { baseUrl = "http://reranker.invalid:18082", useFor }
                    }));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsJsonAsync($"/api/providers/{reranker.Id}", Mutation(reranker, name: "Qwen3 reranker")));
            Assert.Equal(ProviderUseFor.Reranking, (await reader.GetDefaultRerankingAsync(owner.Id, CancellationToken.None))!.UseFor);
            using (var preview = await client.GetAsync($"/api/providers/{reranker.Id}/deletion-preview"))
            {
                Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
                Assert.Contains("Reranking", await preview.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            await AssertStatusAsync(HttpStatusCode.Conflict, client.DeleteAsync($"/api/providers/{reranker.Id}"));
            await AssertStatusAsync(HttpStatusCode.Forbidden, plainClient.DeleteAsync("/api/providers/default-reranking"));
            Assert.Equal(reranker.Id, (await reader.GetDefaultRerankingAsync(owner.Id, CancellationToken.None))!.Id);
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync("/api/providers/default-reranking"));
            Assert.Null(await reader.GetDefaultRerankingAsync(owner.Id, CancellationToken.None));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsJsonAsync($"/api/providers/{reranker.Id}", Mutation(reranker, enabled: false)));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsync($"/api/providers/default-reranking/{reranker.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.DeleteAsync($"/api/providers/{reranker.Id}"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString,
                otherOwner is null ? [owner.Id] : [owner.Id, otherOwner.Id]);
        }
    }

    [PostgreSqlFact]
    public async Task MemoryCuratorDefault_RegistryFallsBackFromExplicitToCompactionToChat()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "curator-fallback-owner");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var chat = Assert.Single(await ListVisibleAsync(client));
            var compaction = await CreateProviderAsync(client, "Compaction", "https://compaction.invalid", "compact", true, 1);
            var curator = await CreateProviderAsync(client, "Curator", "https://curator.invalid", "curate", true, 2);
            var registry = new ProviderRegistryStore(Configuration(connectionString, "unused", "unused"));

            Assert.Equal(chat.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);

            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-compaction/{compaction.Id}", null));
            Assert.Equal(compaction.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);

            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsync($"/api/providers/default-memory-curator/{curator.Id}", null));
            Assert.Equal(curator.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.PutAsJsonAsync($"/api/providers/{curator.Id}", Mutation(curator, enabled: false)));
            await AssertStatusAsync(HttpStatusCode.Conflict,
                client.DeleteAsync($"/api/providers/{curator.Id}"));

            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.DeleteAsync("/api/providers/default-memory-curator"));
            Assert.Equal(compaction.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.PutAsJsonAsync($"/api/providers/{curator.Id}", Mutation(curator, enabled: false)));
            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.DeleteAsync($"/api/providers/{curator.Id}"));

            await AssertStatusAsync(HttpStatusCode.NoContent,
                client.DeleteAsync("/api/providers/default-compaction"));
            Assert.Equal(chat.Id, (await registry.GetDefaultMemoryCuratorAsync(owner.Id, CancellationToken.None))!.Id);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Conversations_ExposeAndSwitchProviders_WhileTurnsSnapshotImmutableProviderConfiguration()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "conversation-owner");
        var other = await InitializeConfiguredAsync(connectionString, "conversation-other");
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var original = Assert.Single(await ListVisibleAsync(client));
            var foreign = await CreateProviderAsync(otherClient, "Foreign native", null, "foreign", true, 0, type: "codex");
            var selected = await CreateProviderAsync(client, "Selected", "https://selected.invalid/root", "selected-v1", true, 1, 31);
            var disabled = await CreateProviderAsync(client, "Disabled", "https://disabled.invalid", "disabled", false, 2);

            using var agentResult = await client.PostAsJsonAsync("/api/agents", new { name = "Switcher", systemPrompt = "Snapshot exactly." });
            var agent = (await agentResult.Content.ReadFromJsonAsync<AgentResponse>())!;
            using var conversationResult = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/conversations", new { title = "Provider switching" });
            var conversation = (await conversationResult.Content.ReadFromJsonAsync<ProviderConversationResponse>())!;
            Assert.Equal(original.Id, conversation.ProviderId);
            Assert.Equal(original.Name, conversation.ProviderName);

            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/conversations/{Guid.NewGuid()}/provider/{selected.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{Guid.NewGuid()}", null));
            await AssertStatusAsync(HttpStatusCode.NotFound, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{foreign.Id}", null));
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{disabled.Id}", null));
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{selected.Id}", null));

            var listed = Assert.Single((await client.GetFromJsonAsync<ConversationPage<ProviderConversationResponse>>("/api/conversations"))!.Conversations);
            Assert.Equal(selected.Id, listed.ProviderId);
            Assert.Equal("Selected", listed.ProviderName);

            using var turnResult = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "Snapshot this provider" });
            Assert.Equal(HttpStatusCode.Accepted, turnResult.StatusCode);
            var turn = (await turnResult.Content.ReadFromJsonAsync<ProviderTurnResponse>())!;
            Assert.Equal(selected.Id, turn.Run.ProviderId);
            Assert.Equal("Selected", turn.Run.ProviderName);

            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{original.Id}", null));

            using (var cancel = await client.PostAsync($"/api/runs/{turn.Run.Id}/cancel", null))
            {
                Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            }

            var changed = Mutation(selected, name: "Selected edited", model: "selected-v2", baseUrl: "https://selected.invalid/edited", timeout: 44, enabled: false);
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsJsonAsync($"/api/providers/{selected.Id}", changed));

            using var disabledTurn = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns",
                new { content = "Must not queue on a disabled provider" });
            Assert.Equal(HttpStatusCode.Conflict, disabledTurn.StatusCode);
            Assert.Contains(
                "disabled",
                await disabledTurn.Content.ReadAsStringAsync(),
                StringComparison.OrdinalIgnoreCase);

            await using (var connection = await OpenAsync(connectionString))
            await using (var command = new NpgsqlCommand("""
                SELECT provider_id, provider_name, provider_type, provider_base_url, provider_model,
                       provider_request_timeout_seconds, provider_configuration::text
                FROM runs WHERE id=@id
                """, connection))
            {
                command.Parameters.AddWithValue("id", turn.Run.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(selected.Id, reader.GetGuid(0));
                Assert.Equal("Selected", reader.GetString(1));
                Assert.Equal("llama.cpp", reader.GetString(2));
                Assert.Equal("https://selected.invalid/root/", reader.GetString(3));
                Assert.Equal("selected-v1", reader.GetString(4));
                Assert.Equal(31, reader.GetInt32(5));
                using var providerConfiguration = JsonDocument.Parse(reader.GetString(6));
                Assert.Equal("https://selected.invalid/root/", providerConfiguration.RootElement
                    .GetProperty("baseUrl").GetString());
            }

            var runs = (await client.GetFromJsonAsync<ProviderRunResponse[]>($"/api/conversations/{conversation.Id}/runs"))!;
            var snapshotted = Assert.Single(runs);
            Assert.Equal("Selected", snapshotted.ProviderName);

            await using (var connection = await OpenAsync(connectionString))
            await using (var command = new NpgsqlCommand("UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", connection))
            {
                command.Parameters.AddWithValue("id", turn.Run.Id);
                await command.ExecuteNonQueryAsync();
            }
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{original.Id}", null));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConversationProviderSwitch_ClearsCodexThreadOnlyWhenProviderChanges()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "conversation-thread-provider");
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var http = Assert.Single(await ListVisibleAsync(client));
            var codexA = await CreateProviderAsync(client, "Codex A", null, "gpt-5.6-codex", true, 1, type: "codex");
            var codexB = await CreateProviderAsync(client, "Codex B", null, "gpt-5.6-codex", true, 2, type: "codex");

            using var agentResult = await client.PostAsJsonAsync("/api/agents", new { name = "Thread switcher", systemPrompt = "Preserve coherent threads." });
            var agent = (await agentResult.Content.ReadFromJsonAsync<AgentResponse>())!;
            using var conversationResult = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/conversations", new { title = "Thread coherence" });
            var conversation = (await conversationResult.Content.ReadFromJsonAsync<ProviderConversationResponse>())!;
            Assert.Equal(http.Id, conversation.ProviderId);

            await using var connection = await OpenAsync(connectionString);

            async Task SetThreadAsync(string threadId)
            {
                await using var command = new NpgsqlCommand(
                    "UPDATE execution_scopes SET provider_continuation_id=@thread, provider_continuation_fingerprint=repeat('a', 64) WHERE conversation_id=@conversation AND owner_user_id=@owner",
                    connection);
                command.Parameters.AddWithValue("thread", threadId);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                command.Parameters.AddWithValue("owner", owner.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            async Task<string?> ReadThreadAsync()
            {
                await using var command = new NpgsqlCommand(
                    "SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id=@conversation AND owner_user_id=@owner",
                    connection);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                command.Parameters.AddWithValue("owner", owner.Id);
                var value = await command.ExecuteScalarAsync();
                return value is DBNull ? null : (string?)value;
            }

            await SetThreadAsync("stale-http-thread");
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{codexA.Id}", null));
            Assert.Null(await ReadThreadAsync());

            await SetThreadAsync("codex-a-thread");
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{codexA.Id}", null));
            Assert.Equal("codex-a-thread", await ReadThreadAsync());

            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{codexB.Id}", null));
            Assert.Null(await ReadThreadAsync());

            await SetThreadAsync("codex-b-thread");
            await AssertStatusAsync(HttpStatusCode.NoContent, client.PutAsync($"/api/conversations/{conversation.Id}/provider/{http.Id}", null));
            Assert.Null(await ReadThreadAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConversationProviderSelection_ValidatesCatalogAndSnapshotsModelAndReasoning()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await InitializeConfiguredAsync(connectionString, "conversation-selection-owner");
        var other = await InitializeConfiguredAsync(connectionString, "conversation-selection-other");
        var catalog = new SelectionCodexAccountService();
        static void Configure(IServiceCollection services, ICodexAccountService account)
        {
            NativeAdapters.UseInProcessWorker(services, new InProcessNativeWorker(account), durableMetadata: true);
            services.RemoveAll<LlamaCppSettings>();
            services.AddSingleton(new LlamaCppSettings(
                new Uri("http://selection-provider.invalid/"),
                "selection-placeholder", TimeSpan.FromSeconds(30)));
        }
        try
        {
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner, configureServices: services => Configure(services, catalog));
            await using var otherFactory = new DatabaseApplicationFactory(
                connectionString, other, configureServices: services => Configure(services, catalog));
            using var client = factory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var codex = await CreateProviderAsync(
                client, "Selectable Codex", null, "codex-a", true, 1, type: "codex");
            // Selection validates against the owner's verified catalog, which only an explicit refresh or a sign-in produces.
            using (var unverified = await client.GetAsync($"/api/providers/{codex.Id}/models"))
            using (var body = JsonDocument.Parse(await unverified.Content.ReadAsStringAsync()))
                Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
            using (var refresh = await client.PostAsync("/api/account/providers/codex/refresh", null))
                Assert.True(refresh.IsSuccessStatusCode, await refresh.Content.ReadAsStringAsync());
            using (var catalogResponse = await client.GetAsync($"/api/providers/{codex.Id}/models"))
            {
                Assert.True(catalogResponse.IsSuccessStatusCode,
                    await catalogResponse.Content.ReadAsStringAsync());
            }

            using var agentResult = await client.PostAsJsonAsync(
                "/api/agents", new { name = "Selector", systemPrompt = "Use snapshots." });
            var agent = (await agentResult.Content.ReadFromJsonAsync<AgentResponse>())!;
            using var createResult = await client.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/conversations", new { title = "Selection" });
            var conversation = (await createResult.Content.ReadFromJsonAsync<ProviderConversationResponse>())!;

            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "unknown", reasoningEffort = "high" }));
            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-hidden", reasoningEffort = "high" }));
            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-image", reasoningEffort = "high" }));
            await AssertStatusAsync(HttpStatusCode.BadRequest, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-a", reasoningEffort = "unsupported" }));
            await AssertStatusAsync(HttpStatusCode.NotFound, otherClient.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-a", reasoningEffort = "high" }));

            using (var selected = await client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-a", reasoningEffort = "high" }))
            {
                Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
                var response = (await selected.Content.ReadFromJsonAsync<ProviderConversationResponse>())!;
                Assert.Equal("codex-a", response.SelectedModel);
                Assert.Equal("high", response.ReasoningEffort);
            }

            await using var connection = await OpenAsync(connectionString);
            await using (var setThread = new NpgsqlCommand(
                "UPDATE execution_scopes SET provider_continuation_id='thread-a', provider_continuation_fingerprint=repeat('a', 64) WHERE conversation_id=@conversation", connection))
            {
                setThread.Parameters.AddWithValue("conversation", conversation.Id);
                Assert.Equal(1, await setThread.ExecuteNonQueryAsync());
            }
            await AssertStatusAsync(HttpStatusCode.OK, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-a", reasoningEffort = "high" }));
            Assert.Equal("thread-a", await ScalarStringAsync(connection,
                "SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id=@id", conversation.Id));

            await AssertStatusAsync(HttpStatusCode.OK, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-b", reasoningEffort = "low" }));
            Assert.Null(await ScalarStringAsync(connection,
                "SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id=@id", conversation.Id));

            var listed = Assert.Single((await client.GetFromJsonAsync<ConversationPage<ProviderConversationResponse>>(
                "/api/conversations"))!.Conversations);
            Assert.Equal("codex-b", listed.SelectedModel);
            Assert.Equal("low", listed.ReasoningEffort);

            using var turnResult = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns", new { content = "Snapshot selection" });
            var turn = (await turnResult.Content.ReadFromJsonAsync<ProviderTurnResponse>())!;
            Assert.Equal("codex-b", turn.Run.ProviderModel);
            Assert.Equal("low", turn.Run.ProviderReasoningEffort);
            await AssertStatusAsync(HttpStatusCode.Conflict, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-a", reasoningEffort = "high" }));
            await AssertStatusAsync(HttpStatusCode.OK, client.PostAsync($"/api/runs/{turn.Run.Id}/cancel", null));
            await AssertStatusAsync(HttpStatusCode.OK, client.PutAsJsonAsync(
                $"/api/conversations/{conversation.Id}/provider-selection",
                new { providerId = codex.Id, model = "codex-a", reasoningEffort = "high" }));

            var savedRun = (await client.GetFromJsonAsync<ProviderRunResponse>(
                $"/api/runs/{turn.Run.Id}"))!;
            Assert.Equal("codex-b", savedRun.ProviderModel);
            Assert.Equal("low", savedRun.ProviderReasoningEffort);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InitializeAsync_BackfillsLegacyProviderReferencesAndSnapshots_AndIsIdempotent()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var identityKey = $"provider-migration-{Guid.NewGuid():N}";
        var configuration = Configuration(
            connectionString,
            identityKey,
            "Migration",
            ("LlamaCpp:BaseUrl", "https://migration.invalid/root"),
            ("LlamaCpp:Model", "migration-model"),
            ("LlamaCpp:RequestTimeoutSeconds", "37"));
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            Guid conversationId;
            Guid runId;
            Guid compactionId;
            await using (var connection = await OpenAsync(connectionString))
            {
                var provider = Assert.Single(await ReadSharedProvidersAsync(connection));
                var agentId = Guid.NewGuid();
                conversationId = Guid.NewGuid();
                runId = Guid.NewGuid();
                compactionId = Guid.NewGuid();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Legacy agent', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Legacy conversation');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run, @owner, @conversation, 'succeeded');
                    INSERT INTO conversation_compactions (
                        id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id,
                        cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest, model)
                    VALUES (
                        @compaction, @owner, @conversation, 'pending', 'ordinary_turn', gen_random_uuid(),
                        clock_timestamp(), 1, 2, repeat('a', 64), 'legacy-compaction-model');
                    """, connection))
                {
                    seed.Parameters.AddWithValue("agent", agentId);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("conversation", conversationId);
                    seed.Parameters.AddWithValue("run", runId);
                    seed.Parameters.AddWithValue("compaction", compactionId);
                    // Committed before the legacy schema is simulated: deferred conversation
                    // triggers (MCP selection) must not be pending when the tables are altered.
                    await seed.ExecuteNonQueryAsync();
                }
                await using var command = new NpgsqlCommand("""
                    DROP TRIGGER conversation_compactions_success_immutable ON conversation_compactions;
                    ALTER TABLE conversations ALTER COLUMN provider_id DROP NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_id DROP NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_name DROP NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_type DROP NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_base_url DROP NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_model DROP NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_request_timeout_seconds DROP NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_id DROP NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_name DROP NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_type DROP NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_base_url DROP NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_model DROP NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_request_timeout_seconds DROP NOT NULL;
                    UPDATE conversations SET provider_id=NULL WHERE id=@conversation;
                    UPDATE runs SET provider_id=NULL, provider_name=NULL, provider_type=NULL,
                        provider_base_url=NULL, provider_model=NULL, provider_request_timeout_seconds=NULL WHERE id=@run;
                    UPDATE conversation_compactions SET provider_id=NULL, provider_name=NULL, provider_type=NULL,
                        provider_base_url=NULL, provider_model=NULL, provider_request_timeout_seconds=NULL WHERE id=@compaction;
                    """, connection);
                command.Parameters.AddWithValue("agent", agentId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("run", runId);
                command.Parameters.AddWithValue("compaction", compactionId);
                await command.ExecuteNonQueryAsync();
                Assert.NotEqual(Guid.Empty, provider.Id);
            }

            await DatabaseInitializer.MigrateAsync(configuration);
            await DatabaseInitializer.MigrateAsync(configuration);

            await using (var connection = await OpenAsync(connectionString))
            await using (var command = new NpgsqlCommand("""
                SELECT c.provider_id,
                       r.provider_id, r.provider_name, r.provider_type, r.provider_base_url,
                       r.provider_model, r.provider_request_timeout_seconds,
                       cc.provider_id, cc.provider_name, cc.provider_type, cc.provider_base_url,
                       cc.provider_model, cc.provider_request_timeout_seconds
                FROM conversations c
                INNER JOIN runs r ON r.conversation_id=c.id
                INNER JOIN conversation_compactions cc ON cc.conversation_id=c.id
                WHERE c.id=@conversation AND r.id=@run AND cc.id=@compaction
                """, connection))
            {
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("run", runId);
                command.Parameters.AddWithValue("compaction", compactionId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                var providerId = reader.GetGuid(0);
                Assert.Equal(providerId, reader.GetGuid(1));
                Assert.Equal("Default llama.cpp", reader.GetString(2));
                Assert.Equal("llama.cpp", reader.GetString(3));
                Assert.Equal("https://migration.invalid/root/", reader.GetString(4));
                Assert.Equal("migration-model", reader.GetString(5));
                Assert.Equal(37, reader.GetInt32(6));
                Assert.Equal(providerId, reader.GetGuid(7));
                Assert.Equal("Default llama.cpp", reader.GetString(8));
                Assert.Equal("llama.cpp", reader.GetString(9));
                Assert.Equal("https://migration.invalid/root/", reader.GetString(10));
                Assert.Equal("legacy-compaction-model", reader.GetString(11));
                Assert.Equal(37, reader.GetInt32(12));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static IConfiguration Configuration(
        string connectionString,
        string identityKey,
        string displayName,
        params (string Key, string Value)[] values)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["TestDatabase:IdentityKey"] = identityKey,
            ["TestDatabase:DisplayName"] = displayName
        };
        foreach (var (key, value) in values) settings[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static Task<CurrentUser> InitializeConfiguredAsync(string connectionString, string prefix) =>
        TestDatabase.InitializeAsync(Configuration(
            connectionString,
            $"{prefix}-{Guid.NewGuid():N}",
            prefix,
            ("LlamaCpp:BaseUrl", $"https://{prefix}.invalid/root"),
            ("LlamaCpp:Model", $"{prefix}-model"),
            ("LlamaCpp:RequestTimeoutSeconds", "30")));

    private static async Task<ProviderResponse> CreateProviderAsync(
        HttpClient client,
        string name,
        string? baseUrl,
        string model,
        bool enabled,
        int displayOrder,
        int timeout = 30,
        string type = "llama.cpp")
    {
        using var response = await client.PostAsJsonAsync("/api/providers", new
        {
            name,
            type,
            baseUrl,
            model,
            requestTimeoutSeconds = timeout,
            enabled,
            displayOrder
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProviderResponse>())!;
    }

    private static object Mutation(
        ProviderResponse provider,
        string? name = null,
        string? baseUrl = null,
        string? model = null,
        int? timeout = null,
        bool? enabled = null) => new
        {
            name = name ?? provider.Name,
            type = provider.Type,
            baseUrl = baseUrl ?? provider.BaseUrl,
            model = model ?? provider.Model,
            requestTimeoutSeconds = timeout ?? provider.RequestTimeoutSeconds,
            enabled = enabled ?? provider.Enabled,
            displayOrder = provider.DisplayOrder
        };

    private static async Task AssertStatusAsync(HttpStatusCode expected, Task<HttpResponseMessage> responseTask)
    {
        using var response = await responseTask;
        Assert.True(expected == response.StatusCode,
            $"Expected {(int)expected} but received {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<long> ScalarLongAsync(NpgsqlConnection connection, string sql, Guid? owner = null)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (owner is not null) command.Parameters.AddWithValue("owner", owner.Value);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<ProviderResponse[]> ListVisibleAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!;

    private static async Task<ProviderResponse[]> ListSharedAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<SharedProvidersResponse>("/api/admin/providers"))!.Providers;

    private static async Task<Guid?> EffectiveChatAsync(NpgsqlConnection connection, Guid owner)
    {
        await using var command = new NpgsqlCommand("SELECT harness_effective_chat_provider(@owner)", connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync() as Guid?;
    }

    private static async Task<string?> ScalarStringAsync(
        NpgsqlConnection connection, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : (string)value;
    }

    private static async Task<ProviderCheck[]> ReadProviderCheckStructureAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT conname, pg_get_constraintdef(oid, true)
            FROM pg_constraint
            WHERE conrelid = 'providers'::regclass AND contype = 'c'
            ORDER BY conname, pg_get_constraintdef(oid, true)
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var checks = new List<ProviderCheck>();
        while (await reader.ReadAsync()) checks.Add(new ProviderCheck(reader.GetString(0), reader.GetString(1)));
        return checks.ToArray();
    }

    private static Task<List<ProviderRow>> ReadSharedProvidersAsync(NpgsqlConnection connection) =>
        ReadProvidersAsync(connection, null);

    private static Task<List<ProviderRow>> ReadNativeProvidersAsync(NpgsqlConnection connection, Guid owner) =>
        ReadProvidersAsync(connection, owner);

    private static async Task<List<ProviderRow>> ReadProvidersAsync(NpgsqlConnection connection, Guid? owner)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, name, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions
            FROM providers WHERE owner_user_id IS NOT DISTINCT FROM @owner ORDER BY display_order, id
            """, connection);
        command.Parameters.Add("owner", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)owner ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync();
        var providers = new List<ProviderRow>();
        while (await reader.ReadAsync())
        {
            providers.Add(new ProviderRow(
                reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetBoolean(5), reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7)));
        }
        return providers;
    }

    private static async Task<(Guid? Chat, Guid? Compaction, Guid? Embedding)> ReadDefaultsAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT default_chat_provider_id, default_compaction_provider_id, default_embedding_provider_id
            FROM provider_defaults WHERE owner_user_id IS NULL
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (
            reader.IsDBNull(0) ? null : reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2));
    }

    private sealed record ProviderCheck(string Name, string Definition);

    private sealed record ProviderRow(
        Guid Id,
        string Name,
        string? BaseUrl,
        string Model,
        int RequestTimeoutSeconds,
        bool Enabled,
        int DisplayOrder,
        int? EmbeddingDimensions);

    // Both projections: the administrative catalog has an owner and transport; the consumer's union has a scope instead.
    private sealed record ProviderResponse(
        Guid Id,
        Guid? OwnerUserId,
        string Name,
        string Type,
        string? BaseUrl,
        string Model,
        int RequestTimeoutSeconds,
        bool Enabled,
        int DisplayOrder,
        int? EmbeddingDimensions,
        JsonElement Configuration,
        bool IsDefaultChat,
        bool IsDefaultCompaction,
        bool IsDefaultMemoryCurator,
        bool IsDefaultEmbedding,
        bool IsDefaultSpeechToText,
        bool IsDefaultTextToSpeech,
        bool IsDefaultImageGeneration,
        bool IsDefaultSkillLearning,
        string? Scope = null,
        bool IsPersonalDefaultChat = false,
        string[]? UseFor = null,
        bool IsDefaultReranking = false,
        bool LeavesNetwork = false,
        bool IsDefaultFeedbackCuration = false);

    private sealed record SharedProvidersResponse(ProviderResponse[] Providers, string[] UnavailableDefaultRoles);

    private sealed record ProviderConversationResponse(
        Guid Id,
        Guid OwnerUserId,
        Guid AgentId,
        string Title,
        Guid ProviderId,
        string ProviderName,
        string SelectedModel,
        string? ReasoningEffort);

    private sealed record AgentResponse(Guid Id, Guid OwnerUserId, string Name, string SystemPrompt);
    private sealed record ProviderTurnResponse(MessageResponse Message, ProviderRunResponse Run);
    private sealed record ProviderRunResponse(
        Guid Id,
        Guid OwnerUserId,
        Guid ConversationId,
        string Status,
        DateTime CreatedAt,
        DateTime? StartedAt,
        DateTime? CompletedAt,
        string? Error,
        long? PromptTokens,
        long? CompletionTokens,
        long? TotalTokens,
        long? CachedPromptTokens,
        Guid ProviderId,
        string ProviderName,
        string ProviderModel,
        string? ProviderReasoningEffort);

    private sealed class SelectionCodexAccountService : ICodexAccountService
    {
        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default) => Task.FromResult(
                new CodexAppServerProtocol.ModelListResponse(
                    [Model("codex-a"), Model("codex-b"), Model("codex-hidden", hidden: true),
                     Model("codex-image", inputModalities: ["image"])], null));

        private static CodexAppServerProtocol.Model Model(
            string id,
            bool hidden = false,
            IReadOnlyList<string>? inputModalities = null) => new(
            id, id, null, null, null, id, "Selectable test model", null, hidden,
            [new CodexAppServerProtocol.ReasoningEffortOption("low", "Low"),
             new CodexAppServerProtocol.ReasoningEffortOption("high", "High")],
            "high", inputModalities ?? ["text"], false, null, [], [], null, id == "codex-a");

        public Task<CodexLoginCompletion> CancelLoginAsync(
            string loginId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false));
        public Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<CodexLoginCompletion> PollLoginCompletionAsync(
            string loginId, TimeSpan wait, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
