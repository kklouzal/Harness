using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

internal static class PostgresTestSupport
{
    /// <summary>
    /// A seeded compaction's provider snapshot. The insert trigger's fallback reads instance defaults, which the
    /// shared schema does not have, and a snapshot has no foreign key: it records what a historical summary used.
    /// </summary>
    internal const string CompactionProviderColumns =
        "provider_id,provider_name,provider_type,provider_base_url,provider_model,provider_request_timeout_seconds";
    internal const string CompactionProviderValues =
        "gen_random_uuid(),'Compaction','llama.cpp','http://provider.invalid/','summary-model',120";

    /// <summary>
    /// Lets a test of what a query reads insert just those rows into a schema of its own: no table refers to another any
    /// more and no trigger of Harness runs. Run it last; a migration would put the references back.
    /// </summary>
    internal const string WithoutReferencesSql = """
        DO $$ DECLARE item record; BEGIN
            FOR item IN SELECT conrelid::regclass AS name, conname FROM pg_constraint
                    WHERE contype='f' AND conparentid=0 AND connamespace=current_schema()::regnamespace LOOP
                EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', item.name, item.conname);
            END LOOP;
            FOR item IN SELECT oid::regclass AS name FROM pg_class WHERE relkind='r' AND relnamespace=current_schema()::regnamespace LOOP
                EXECUTE format('ALTER TABLE %s DISABLE TRIGGER USER', item.name);
            END LOOP;
        END $$;
        """;

    internal static IConfiguration Configuration(
        string connectionString,
        string identityKey,
        string displayName,
        string providerBaseUrl = "http://provider.invalid/",
        string providerModel = "test-model",
        string providerRequestTimeoutSeconds = "120") =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["TestDatabase:IdentityKey"] = identityKey,
                ["TestDatabase:DisplayName"] = displayName,
                ["LlamaCpp:BaseUrl"] = providerBaseUrl,
                ["LlamaCpp:Model"] = providerModel,
                ["LlamaCpp:RequestTimeoutSeconds"] = providerRequestTimeoutSeconds,
                ["Embeddings:BaseUrl"] = providerBaseUrl,
                ["Embeddings:Model"] = "test-embedding-model",
                ["Embeddings:Dimensions"] = "3",
                ["Embeddings:RequestTimeoutSeconds"] = providerRequestTimeoutSeconds
            })
            .Build();

    internal static async Task<ConversationResponse> CreateConversation(HttpClient client)
    {
        using var agentResponse = await client.PostAsJsonAsync("/api/agents", new
        {
            name = "Runner",
            systemPrompt = "Answer carefully."
        });
        var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>())!;
        using var conversationResponse = await client.PostAsJsonAsync(
            $"/api/agents/{agent.Id}/conversations", new { title = "Run conversation" });
        return (await conversationResponse.Content.ReadFromJsonAsync<ConversationResponse>())!;
    }

    /// <summary>Returns once that many backends wait for a lock the holder has, or for one of those waiting for it.</summary>
    internal static async Task WaitForLockWaitersAsync(string connectionString, int holder, int waiters, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var monitor = new NpgsqlConnection(connectionString);
        await monitor.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand("""
            WITH blocked AS MATERIALIZED (SELECT pid,pg_blocking_pids(pid) AS blockers FROM pg_stat_activity WHERE wait_event_type='Lock')
            SELECT count(*)>=@waiters FROM blocked WHERE @holder=ANY(blockers)
                OR blockers && ARRAY(SELECT pid FROM blocked WHERE @holder=ANY(blockers));
            """, monitor);
        command.Parameters.AddWithValue("holder", holder);
        command.Parameters.AddWithValue("waiters", (long)waiters);
        while (await command.ExecuteScalarAsync(deadline.Token) is not true)
            await Task.Delay(10, deadline.Token);
    }

    internal static async Task DeleteUsers(string connectionString, params Guid[] userIds)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // Explicit owned fixture teardown, not a production deletion cascade.
        // Raw user DELETE survival is independently tested for pending copies.
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('managed_attachment_retirements') IS NOT NULL", connection))
            if ((bool)(await exists.ExecuteScalarAsync())!)
            {
                await using var retirements = new NpgsqlCommand("DELETE FROM managed_attachment_retirements WHERE owner_user_id=ANY(@ids)", connection);
                retirements.Parameters.AddWithValue("ids", userIds);
                await retirements.ExecuteNonQueryAsync();
            }
        // The cascade from the user row deletes its subagent teams' members, runs and branch rows: like a production deletion
        // (SubagentStore.LockTeamsAsync) it takes their team locks first, so a sweep that another test's ReconcileAsync runs
        // for this owner meanwhile finishes first or finds nothing.
        await using var transaction = await connection.BeginTransactionAsync();
        var teams = new List<Guid>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('team_members') IS NOT NULL", connection, transaction))
            if ((bool)(await exists.ExecuteScalarAsync())!)
            {
                await using var read = new NpgsqlCommand(
                    "SELECT DISTINCT team_conversation_id FROM team_members WHERE owner_user_id = ANY(@ids)", connection, transaction);
                read.Parameters.AddWithValue("ids", userIds);
                await using var reader = await read.ExecuteReaderAsync();
                while (await reader.ReadAsync()) teams.Add(reader.GetGuid(0));
            }
        await SubagentStore.LockTeamsAsync(connection, transaction, teams, CancellationToken.None);
        // Conversations first, as an account's purge does: the cascade from the user row reaches the user's tables in an order
        // PostgreSQL derives from object ids, and one that takes a compaction before its conversation is refused as an edit.
        await using (var conversations = new NpgsqlCommand(
            "SELECT to_regclass('conversations') IS NOT NULL", connection, transaction))
            if ((bool)(await conversations.ExecuteScalarAsync())!)
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversations WHERE owner_user_id = ANY(@ids)", connection, transaction);
                delete.Parameters.AddWithValue("ids", userIds);
                await delete.ExecuteNonQueryAsync();
            }
        await using (var command = new NpgsqlCommand("DELETE FROM users WHERE id = ANY(@ids)", connection, transaction))
        {
            command.Parameters.AddWithValue("ids", userIds);
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}

/// <summary>
/// A schema of its own for one test class, for what exists once per database: the instance record and
/// counts across every owner. Classes beside it in the shared database neither see it nor disturb it.
/// Fixtures seed through <see cref="ConnectionString"/>, as the migration role that owns the tables, and give
/// application code <see cref="RuntimeConnectionString"/>, the restricted serving role row-level security binds.
/// That is part of this string rather than <see cref="OwnerDb.TestAssumedRole"/>, a process-wide static that
/// classes running in parallel would turn on and off under each other.
/// </summary>
public sealed class PrivatePostgresSchema : IAsyncLifetime
{
    private readonly string _name = $"harness_private_{Guid.NewGuid():N}";

    internal const string RuntimeRole = "harness_test_runtime";

    internal string ConnectionString { get; private set; } = "";
    internal string RuntimeConnectionString => $"{ConnectionString};Options=-c role={RuntimeRole}";

    public async ValueTask InitializeAsync()
    {
        if (PostgreSqlFactAttribute.ConnectionString is not { Length: > 0 } shared) return;
        await using var connection = new NpgsqlConnection(shared);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{_name}\"", connection);
        await create.ExecuteNonQueryAsync();
        ConnectionString = new NpgsqlConnectionStringBuilder(shared) { SearchPath = $"{_name},public" }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (ConnectionString.Length == 0) return;
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{_name}\" CASCADE", connection);
        await drop.ExecuteNonQueryAsync();
    }
}

internal sealed class DatabaseApplicationFactory(
    string connectionString,
    CurrentUser user,
    string? workspaceRoot = null,
    Action<IServiceCollection>? configureServices = null)
    : HarnessWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (workspaceRoot is not null) TestWorkspaces.Provision(workspaceRoot);
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["Workspaces:RootPath"] = workspaceRoot
            }));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<CurrentIdentity>();
            services.AddSingleton(new CurrentIdentity(user));
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new NoopExecRuntime()));
            configureServices?.Invoke(services);
        });
    }
}

internal sealed class NoopExecRuntime : IExecRuntime
{
    // Every native admission below throws before effects. This fixture owns no
    // browser processes; its empty-scope proof is explicit rather than a
    // production fallback for a runtime with unknown capabilities.
    private readonly ExecFileFence _browserFixtureFence = new(Guid.NewGuid(), 0);
    public ExecFileFence? FileExecutionFence => _browserFixtureFence;
    public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlaywrightOwnershipCatalog(_browserFixtureFence, []));

    public Task<ExecTool.ExecResult> ExecuteAsync(
        ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
        CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();

    public Task<InteractiveResult> ExecuteInteractiveAsync(
        ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
        Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<InteractiveResult> ReadInteractiveAsync(
        Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
        Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);

    public Task CloseInteractiveSessionsAsync(
        Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

internal sealed class PostgreSqlFactAttribute : FactAttribute
{
    internal static string? ConnectionString => TestDatabase.ConnectionString;

    public PostgreSqlFactAttribute(
        [CallerFilePath] string sourceFilePath = "",
        [CallerLineNumber] int sourceLineNumber = 0)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            Skip = "Set HARNESS_TEST_POSTGRES to run this PostgreSQL-backed integration test.";
        }
    }
}

internal sealed class PostgreSqlTheoryAttribute : TheoryAttribute
{
    public PostgreSqlTheoryAttribute(
        [CallerFilePath] string sourceFilePath = "",
        [CallerLineNumber] int sourceLineNumber = 0)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (string.IsNullOrWhiteSpace(PostgreSqlFactAttribute.ConnectionString))
            Skip = "Set HARNESS_TEST_POSTGRES to run this PostgreSQL-backed integration test.";
    }
}

internal sealed record AgentResponse(Guid Id, Guid OwnerUserId, string Name, string SystemPrompt);
internal sealed record ConversationResponse(Guid Id, Guid OwnerUserId, Guid AgentId, string Title);
/// <summary>What <c>GET /api/conversations</c> answers: a page of the chat list, or the conversations read by ID.</summary>
internal sealed record ConversationPage<T>(T[] Conversations, string? NextCursor);
internal sealed record AttachmentResponse(
    Guid Id, string FileName, string Kind, string? MediaType, bool Previewable,
    long ByteLength, string Sha256, string WorkspacePath, DateTime CreatedAt);
internal sealed record MessageResponse(
    Guid Id, Guid ConversationId, Guid? RunId, int? RunSequence, string Role,
    string Content, DateTime CreatedAt,
    IReadOnlyList<AttachmentResponse>? Attachments = null, long? CompletionTokens = null);
internal sealed record ReasoningMessageResponse(Guid Id, Guid ConversationId, Guid RunId, int RunSequence, string Content, DateTime CreatedAt);
internal sealed record RunResponse(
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
    long? CachedPromptTokens);
internal sealed record ToolExecutionResponse(
    Guid Id,
    Guid OwnerUserId,
    Guid AgentId,
    Guid ConversationId,
    Guid RunId,
    int Sequence,
    int RunSequence,
    string ProviderCallId,
    Guid? ProviderTurnId,
    string? ProviderToolName,
    string? Command,
    string Status,
    string Stdout,
    string Stderr,
    string? Error,
    int? ExitCode,
    DateTime RequestedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    IReadOnlyList<UserQuestionResponse>? Questions);
internal sealed record UserQuestionResponse(
    string Id,
    string Prompt,
    IReadOnlyList<UserQuestionChoiceResponse> Choices,
    bool AllowMultiple,
    bool AllowCustomResponse);
internal sealed record UserQuestionChoiceResponse(
    string Id,
    string Label,
    string? Description);

internal static class ExecutionRootTestSupport
{
    /// <summary>Resolver for tests without coding projects: every conversation uses its agent root.</summary>
    internal static ExecutionRootResolver AgentRoots(this WorkspaceSettings workspaces) =>
        new(workspaces, NoCodingRootSource.Instance);
}

/// <summary>In-memory coding bindings and subagent parents for resolver-dependent tests.</summary>
internal sealed class TestCodingRoots : ICodingRootSource
{
    internal Dictionary<Guid, CodingRootBinding> Bindings { get; } = [];
    internal Dictionary<Guid, Guid> Parents { get; } = [];

    public Task<CodingRootBinding?> FindCodingConversationAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        Task.FromResult(Bindings.TryGetValue(conversationId, out var binding) ? binding : null);

    public Task<Guid?> FindSubagentParentAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        Task.FromResult(Parents.TryGetValue(conversationId, out var parent) ? parent : (Guid?)null);
}
