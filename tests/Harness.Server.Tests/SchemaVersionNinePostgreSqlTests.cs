using Microsoft.Extensions.Configuration;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 9: the llama.cpp reranker is a llama.cpp provider with Use for Reranking (ProviderUsage), not a type of its own.
/// A schema-8 database's reranker row migrates in place, keeping its identity, settings and the reranking default, and
/// the database ends with the catalog a fresh schema-9 database has. RestoreSchemaEightSql is also the release's down-SQL
/// (it gives a converted row back its schema-8 type and configuration, which held only the base URL).
/// </summary>
public sealed class SchemaVersionNinePostgreSqlTests
{
    internal static readonly string RestoreSchemaEightSql = SchemaVersionTenPostgreSqlTests.RestoreSchemaNineSql + """
        UPDATE harness_schema_version SET version = 8;
        UPDATE providers
        SET type = 'llama.cpp-reranker', embedding_dimensions = NULL,
            configuration = jsonb_strip_nulls(jsonb_build_object('baseUrl', configuration->'baseUrl'))
        WHERE type = 'llama.cpp' AND configuration->>'useFor' = 'reranking';

        """;

    [PostgreSqlFact]
    public async Task SchemaEightRerankerBecomesALlamaCppProviderForReranking()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema9-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema9-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaEightSql);
        // A schema-8 reranker that is the instance reranking default.
        var reranker = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
            VALUES (@reranker, NULL, 'Qwen3 reranker', 'llama.cpp-reranker', 'http://rerank.test:18082/', 'qwen3-reranker', 30, TRUE, 91,
                '{"baseUrl":"http://rerank.test:18082/"}');
            UPDATE provider_defaults SET default_reranking_provider_id=@reranker WHERE owner_user_id IS NULL;
            """, ("reranker", reranker));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 8 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE type='llama.cpp-reranker'"));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT type='llama.cpp' AND name='Qwen3 reranker' AND base_url='http://rerank.test:18082/' AND model='qwen3-reranker'
                AND request_timeout_seconds=30 AND enabled AND display_order=91 AND embedding_dimensions IS NULL
                AND credential_kind='none' AND owner_user_id IS NULL
                AND configuration='{"baseUrl":"http://rerank.test:18082/","useFor":["reranking"]}'::jsonb
            FROM providers WHERE id=@reranker
            """, ("reranker", reranker)));
        Assert.Equal(reranker, await ScalarAsync<Guid>(cs, "SELECT default_reranking_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));

        // The serving code reads the default as a llama.cpp provider that serves reranking and nothing else, and its
        // stored configuration normalizes unchanged, so the Settings form saves it back as it is.
        var registry = new ProviderRegistryStore(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = cs }).Build());
        var provider = await registry.GetDefaultRerankingAsync(owner, token);
        Assert.NotNull(provider);
        Assert.Equal(ProviderUseFor.Reranking, provider.UseFor);
        var descriptor = LlamaCppProviderAdapter.PluginDescriptor;
        Assert.True(descriptor.Supports(ProviderPurpose.Reranking, provider.UseFor));
        Assert.False(descriptor.Supports(ProviderPurpose.Chat, provider.UseFor));
        Assert.False(descriptor.Supports(ProviderPurpose.Embedding, provider.UseFor));
        Assert.True(ProviderConfiguration.TryNormalize(descriptor, ProviderConfiguration.Parse(provider.ConfigurationJson),
            out var normalized, out var error), error);
        Assert.Equal(ProviderUseFor.Reranking, normalized!.UseFor);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(provider.ConfigurationJson),
            System.Text.Json.Nodes.JsonNode.Parse(normalized.Json)));
        // The profile key names the reranker by model alone, so the built-in calibrated thresholds still apply.
        var embedding = new ProviderConfig(Guid.NewGuid(), null, "EmbeddingGemma 2", ProviderTypes.LlamaCpp, new Uri("http://embed.test/"),
            "embeddinggemma2", TimeSpan.FromSeconds(120), true, 90, 768, """{"useFor":"embeddings"}""");
        Assert.True(ActiveMemoryProfile.Calibrated.ContainsKey(ActiveMemoryProfile.Key(embedding, provider)));

        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));

        // The down-SQL gives the row back its schema-8 shape.
        await ExecuteAsync(cs, RestoreSchemaEightSql);
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT type='llama.cpp-reranker' AND configuration='{"baseUrl":"http://rerank.test:18082/"}'::jsonb
            FROM providers WHERE id=@reranker
            """, ("reranker", reranker)));
    }

    // The migration's one import reuses a shared row on the configured endpoint only when it serves conversations: a
    // Reranking (or Embeddings) llama.cpp row with the same base URL, model and timeout is never made a text default.
    [PostgreSqlFact]
    public async Task TheCompactionImportDoesNotReuseARerankingRow()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(cs, $"schema9-import-{Guid.NewGuid():N}", "Import"), token);
        var reranker = Guid.NewGuid();
        var embedder = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
            VALUES (@reranker, NULL, 'Reranker', 'llama.cpp', 'http://shared.test/', 'shared-model', 30, TRUE, 0,
                    '{"baseUrl":"http://shared.test/","useFor":["reranking"]}'),
                   (@embedder, NULL, 'Embedder', 'llama.cpp', 'http://shared.test/', 'shared-model', 30, TRUE, 1,
                    '{"baseUrl":"http://shared.test/","useFor":["embeddings"]}');
            UPDATE provider_registry_imports SET compaction_imported=FALSE;
            """, ("reranker", reranker), ("embedder", embedder));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Compaction:BaseUrl"] = "http://shared.test/",
            ["Compaction:Model"] = "shared-model",
            ["Compaction:RequestTimeoutSeconds"] = "30"
        }).Build();
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await ProviderRegistryStore.ImportConfiguredServicesAsync(connection, transaction, configuration, token);
            await transaction.CommitAsync(token);
        }

        var compaction = await ScalarAsync<Guid>(cs, "SELECT default_compaction_provider_id FROM provider_defaults WHERE owner_user_id IS NULL");
        Assert.NotEqual(reranker, compaction);
        Assert.NotEqual(embedder, compaction);
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT name='Compaction llama.cpp' AND type='llama.cpp' AND configuration->'useFor'='["conversations"]'
            FROM providers WHERE id=@id
            """, ("id", compaction)));
        Assert.Equal(2L, await ScalarAsync<long>(cs,
            """SELECT count(*) FROM providers WHERE id IN (@reranker, @embedder) AND configuration->'useFor' IN ('["reranking"]','["embeddings"]')""",
            ("reranker", reranker), ("embedder", embedder)));
    }
}
