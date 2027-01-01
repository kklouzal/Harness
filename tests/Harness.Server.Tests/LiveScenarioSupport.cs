using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The model provider of the opt-in live scenarios (SubagentLiveScenarioTests, SubagentTeamLiveScenarioTests,
/// SubagentWorktreeLiveScenarioTests), chosen by environment:
/// <list type="bullet">
/// <item><c>HARNESS_TEST_LIVE_PROVIDER=vllm</c>: a shared vLLM provider created through <c>POST /api/providers</c> as an
/// Administrator creates one in Settings → Providers: type vllm, base URL, model, Use for Conversations and a bearer
/// credential (<c>HARNESS_TEST_VLLM_BASE_URL</c>, <c>HARNESS_TEST_VLLM_MODEL</c>, <c>HARNESS_TEST_VLLM_KEY</c>). The key is
/// read from the environment only and is never written to a file or a record. Nothing on the scenario path needs the
/// server's <c>/tokenize</c> (a LiteLLM route in front of vLLM has none).</item>
/// <item><c>HARNESS_TEST_LIVE_PROVIDER=llama.cpp</c>: the same way, a llama.cpp provider without a credential
/// (<c>HARNESS_TEST_LLAMACPP_BASE_URL</c>, <c>HARNESS_TEST_LLAMACPP_MODEL</c>).</item>
/// <item>Otherwise TensorFold (<c>HARNESS_TEST_TENSORFOLD_BASE_URL</c>, <c>HARNESS_TEST_TENSORFOLD_MODEL</c>): set by the
/// instance configuration, or with <c>HARNESS_TEST_TENSORFOLD_KEY</c> created as the vLLM one is, its key a bearer credential.</item>
/// </list>
/// </summary>
internal sealed class LiveProvider
{
    private LiveProvider(string type, string baseUrl, string model, string? key) => (Type, BaseUrl, Model, Key) = (type, baseUrl, model, key);

    private string Type { get; }
    // Created through the API after the server started, rather than by the instance configuration.
    private bool Registered => Type != ProviderTypes.TensorFold || Key is not null;
    internal string BaseUrl { get; }
    internal string Model { get; }
    private string? Key { get; }
    private Guid? _providerId;
    // The credential key of this test host's server; a fresh one per scenario.
    private readonly CredentialProtector _protector = new(RandomNumberGenerator.GetBytes(32));

    internal string Label => $"{Type} {Model}";

    /// <summary>The configured provider, or a skip naming the variables to set.</summary>
    internal static LiveProvider Require()
    {
        LiveProvider? provider = null;
        if (string.Equals(Environment.GetEnvironmentVariable("HARNESS_TEST_LIVE_PROVIDER"), "vllm", StringComparison.OrdinalIgnoreCase))
        {
            var (baseUrl, model, key) = (Environment.GetEnvironmentVariable("HARNESS_TEST_VLLM_BASE_URL"),
                Environment.GetEnvironmentVariable("HARNESS_TEST_VLLM_MODEL"), Environment.GetEnvironmentVariable("HARNESS_TEST_VLLM_KEY"));
            if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(model))
                provider = new(ProviderTypes.Vllm, baseUrl, model, string.IsNullOrWhiteSpace(key) ? null : key);
        }
        else if (string.Equals(Environment.GetEnvironmentVariable("HARNESS_TEST_LIVE_PROVIDER"), "llama.cpp", StringComparison.OrdinalIgnoreCase))
        {
            var (baseUrl, model) = (Environment.GetEnvironmentVariable("HARNESS_TEST_LLAMACPP_BASE_URL"),
                Environment.GetEnvironmentVariable("HARNESS_TEST_LLAMACPP_MODEL"));
            if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(model)) provider = new(ProviderTypes.LlamaCpp, baseUrl, model, null);
        }
        else
        {
            var (baseUrl, model, key) = (Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL"),
                Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL"), Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_KEY"));
            if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(model))
                provider = new(ProviderTypes.TensorFold, baseUrl, model, string.IsNullOrWhiteSpace(key) ? null : key);
        }
        Assert.SkipWhen(provider is null || PostgreSqlFactAttribute.ConnectionString is null,
            "Set HARNESS_TEST_TENSORFOLD_BASE_URL, HARNESS_TEST_TENSORFOLD_MODEL and, if the server asks for one, HARNESS_TEST_TENSORFOLD_KEY, " +
            "or HARNESS_TEST_LIVE_PROVIDER=vllm with " +
            "HARNESS_TEST_VLLM_BASE_URL, HARNESS_TEST_VLLM_MODEL and HARNESS_TEST_VLLM_KEY, or =llama.cpp with HARNESS_TEST_LLAMACPP_BASE_URL " +
            "and HARNESS_TEST_LLAMACPP_MODEL, and the test database, to run the live scenario.");
        return provider!;
    }

    /// <summary>A provider that an address in this process answers for (<see cref="BenchAgent"/>).</summary>
    internal static LiveProvider InProcess(string baseUrl, string model) => new(ProviderTypes.TensorFold, baseUrl, model, "unused");

    /// <summary>The instance configuration: TensorFold's provider, or an unreachable placeholder the created provider replaces.</summary>
    internal IConfiguration Configuration(string cs, string username) => Registered
        ? PostgresTestSupport.Configuration(cs, username, "Live", "http://provider.invalid/", "unused")
        : PostgresTestSupport.Configuration(cs, username, "Live", BaseUrl, Model);

    /// <summary>Before the server starts: TensorFold's type and timeout on the configured provider row.</summary>
    internal async Task PrepareDatabaseAsync(NpgsqlConnection connection, CancellationToken token)
    {
        if (Registered) return;
        await using var provider = new NpgsqlCommand("UPDATE providers SET type='tensorfold', request_timeout_seconds=600 WHERE model=@model", connection);
        provider.Parameters.AddWithValue("model", Model);
        Assert.True(await provider.ExecuteNonQueryAsync(token) >= 1);
    }

    /// <summary>The server's credential key, so a provider credential can be stored as in production.</summary>
    /// <param name="traffic">Bounds and records what is sent; by default as HARNESS_TEST_LIVE_TRAFFIC says.</param>
    internal void ConfigureServices(IServiceCollection services, LiveTraffic? traffic = null)
    {
        (traffic ?? LiveTraffic.FromEnvironment(BaseUrl))?.Attach(services);
        services.RemoveAll<CredentialProtector>();
        services.AddSingleton(_protector);
    }

    /// <summary>
    /// After the server started: the provider the instance configuration does not set, created as an Administrator does, and
    /// made the owner's chat preference. A conversation created before this call is pointed at it with <see cref="UseAsync"/>.
    /// </summary>
    internal async Task RegisterAsync(HttpClient client, CancellationToken token)
    {
        if (!Registered) return;
        using (var created = await client.PostAsJsonAsync("/api/providers", new
        {
            name = "Live scenario",
            type = Type,
            model = Model,
            requestTimeoutSeconds = 600,
            enabled = true,
            displayOrder = 0,
            configuration = new { baseUrl = BaseUrl, useFor = "conversations" },
            credential = Key is null ? null : (object)new { action = "replace", kind = "bearer", token = Key }
        }, token))
        {
            Assert.True(created.IsSuccessStatusCode, $"The {Type} provider was not created: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync(token)}");
            using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync(token));
            _providerId = body.RootElement.GetProperty("id").GetGuid();
        }
        using var preferred = await client.PutAsync($"/api/providers/default-chat/{_providerId}", null, token);
        Assert.True(preferred.IsSuccessStatusCode, $"The {Type} provider was not made the chat preference: {(int)preferred.StatusCode}.");
    }

    /// <summary>After <see cref="RegisterAsync"/>: the instance's compaction provider is this one too, so history can be summarized.</summary>
    internal async Task SummarizeAsync(string cs, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT DO NOTHING;
            UPDATE provider_defaults SET default_compaction_provider_id=(SELECT id FROM providers WHERE model=@model ORDER BY (id=@provider) DESC LIMIT 1)
            WHERE owner_user_id IS NULL;
            """, connection);
        command.Parameters.AddWithValue("model", Model);
        command.Parameters.AddWithValue("provider", _providerId ?? Guid.Empty);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Points a conversation at the created provider (its members inherit it from the runs that create them).</summary>
    internal async Task UseAsync(string cs, Guid conversation, CancellationToken token)
    {
        if (_providerId is not { } provider) return;
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("UPDATE conversations SET provider_id=@provider,selected_model=@model WHERE id=@conversation",
            connection);
        command.Parameters.AddWithValue("provider", provider);
        command.Parameters.AddWithValue("model", Model);
        command.Parameters.AddWithValue("conversation", conversation);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
    }
}

/// <summary>
/// The execution runtime of the chat live scenarios: foreground and background exec in the agent workspace, in this
/// process, for an allowlist of harmless commands only (sleep, echo, date, ls, cat, pwd and combinations of them);
/// anything else runs a refusal in their place that fails with exit code 126, so a model's other command never runs on
/// the test host. Background jobs go through the tracked file-execution registry as in an owner's Pod.
/// </summary>
internal sealed partial class ScenarioRuntime(WorkspaceSettings workspaces) : IExecRuntime
{
    private readonly TrackedFileExecutionRegistry _files = new(Guid.NewGuid());
    private const string Refusal = "echo 'This test host runs only sleep, echo, date, ls, cat and pwd.' >&2; exit 126";

    [GeneratedRegex(@"^\s*(?:(?:sleep \d{1,3}|echo(?: [\w .,:'""!?=+-]{0,80})?|date|pwd|ls(?: [\w./-]{1,60})?|cat [\w./-]{1,60})\s*(?:&&|;|\|\|)?\s*){1,6}$")]
    private static partial Regex Allowed();

    // Harness prefixes every exec command with the conversation's browser session (ExecTool.WithConversationBrowserSession).
    [GeneratedRegex(@"^export PLAYWRIGHT_CLI_SESSION=conversation-[0-9a-f]{32}\n")]
    private static partial Regex SessionPrefix();

    internal static string Admit(string command)
    {
        var prefix = SessionPrefix().Match(command) is { Success: true } match ? match.Value : "";
        var body = command[prefix.Length..];
        return Allowed().IsMatch(body) && !body.Contains("..", StringComparison.Ordinal) ? command : prefix + Refusal;
    }

    public ExecFileFence FileExecutionFence => _files.State().Fence;
    public Task<ExecFileControlResult> RecoverFileExecutionsAsync(CancellationToken token) => _files.ResetAsync(FileExecutionFence, token);
    public Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token) =>
        _files.CancelAndJoinAsync(fence, id, token);
    public Task<ExecFileResult> ExecuteBackgroundAsync(ExecRootDescriptor root, Guid id, ExecFileFence fence, string command,
        string stdoutPath, string stderrPath, TimeSpan? timeout, CancellationToken token) =>
        _files.DispatchAsync(fence, id, (owner, lifetime) => ExecFileExecution.ExecuteAsync(Admit(command),
            workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId), stdoutPath, stderrPath, timeout, lifetime, false, owner),
            CancellationToken.None).WaitAsync(token);
    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
        CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) =>
        ExecTool.ExecuteAsync(Admit(command), workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId), timeout, cancellationToken,
            executionId);
    public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlaywrightOwnershipCatalog(FileExecutionFence, []));
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
        PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
