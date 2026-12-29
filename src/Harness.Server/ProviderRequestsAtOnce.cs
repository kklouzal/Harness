using System.Data.Common;

/// <summary>
/// A provider's optional Requests at once: how many runs Harness executes on its server side by side (RunProviderPlaces),
/// instead of the number the server reports. It is read where runs are claimed, not from a run's provider snapshot, so a
/// change applies to the next run. It never changes what a provider generates, so it is left out of every identity hash
/// (<see cref="ProviderUsage.WithoutRouting"/>).
/// </summary>
internal static class ProviderRequestsAtOnce
{
    internal const string ConfigurationKey = "requestsAtOnce";
    // The most runs one installation executes (RunWorker:MaxConcurrency).
    private const int Maximum = 64;
    private const string Shared = " Subagents wait for a free place. People's conversations and the main agent never wait behind them, so a few more can run at the same time.";

    internal static readonly ProviderConfigurationFieldDescriptor TensorFoldField = Field(
        "Leave blank to use the number the server reports (its lanes). Providers with the same address share the smallest number set.");
    internal static readonly ProviderConfigurationFieldDescriptor LlamaCppField = Field(
        "Leave blank to use the number the server reports (its slots). Providers with the same address share the smallest number set.");
    internal static readonly ProviderConfigurationFieldDescriptor VllmField = Field(
        "Leave blank to let Harness add work while the server has no request waiting (it reads /metrics), else 4. Set it for a hosted service, to what your plan allows. Providers with the same address share the smallest number set.");
    internal static readonly ProviderConfigurationFieldDescriptor CodexField = Field(
        "Leave blank for 4. More subagents at once use up the account's limits faster. All your Codex providers share the smallest number set.");
    internal static readonly ProviderConfigurationFieldDescriptor ClaudeCodeField = Field(
        "Leave blank for 4. More subagents at once use up the account's limits faster. All your Claude Code providers share the smallest number set. At most 8, for the memory of the account's container.",
        ClaudeCodeSettings.MaximumRequestsAtOnce);

    private static ProviderConfigurationFieldDescriptor Field(string unset, int maximum = Maximum) => new(
        ConfigurationKey, "Requests at once", ProviderConfigurationFieldType.Integer,
        HelpText: "Optional: how many conversations and subagents Harness runs on this provider at the same time. " + unset + Shared,
        Minimum: 1, Maximum: maximum);

    /// <summary>Every number set on a provider the account can use.</summary>
    internal const string StatedSql = """

        SELECT id, owner_user_id, type, base_url, (configuration->>'requestsAtOnce')::integer
        FROM providers WHERE enabled AND configuration ? 'requestsAtOnce';
        """;

    /// <summary>The rows of <see cref="StatedSql"/> as one number per server (<see cref="RunProviderPlaces.ServerKey"/>): the smallest.</summary>
    internal static async Task<Dictionary<string, int>> ReadStatedAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        var stated = new Dictionary<string, int>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = RunProviderPlaces.ServerKey(new ProviderConfig(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), "",
                reader.GetString(2), reader.IsDBNull(3) ? null : new Uri(reader.GetString(3)), "", TimeSpan.Zero, Enabled: true, DisplayOrder: 0));
            var requests = reader.GetInt32(4);
            stated[key] = stated.TryGetValue(key, out var other) ? Math.Min(other, requests) : requests;
        }
        return stated;
    }
}
