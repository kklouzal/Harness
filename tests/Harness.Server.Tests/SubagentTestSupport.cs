using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Harness.Server.Tests;

/// <summary>
/// A subagent member is started by the wake scheduler (its task prompt is an agent message), so a test that needs the
/// member's first activation creates the member and then admits the activation exactly as ConversationWakeWorker does.
/// </summary>
internal static class SubagentTestSupport
{
    internal sealed record Started(Guid RunId, Guid ConversationId, string Handle);

    internal static SubagentTools.Arguments CreateArguments(string title, string prompt, string? effort = null) =>
        new(SubagentTools.Create, title, prompt, ReasoningEffort: effort);

    internal static async Task<(Guid Conversation, string Handle)> CreateAsync(SubagentStore store, string connectionString,
        RunWorker.RunClaim parent, Guid tool, string title, string prompt, CancellationToken token,
        IReadOnlyList<string>? efforts = null, string? effort = null)
    {
        using var result = JsonDocument.Parse(await store.CreateAsync(parent, tool, CreateArguments(title, prompt, effort), efforts, token));
        var handle = result.RootElement.GetProperty("handle").GetString()!;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "SELECT conversation_id FROM team_members WHERE parent_conversation_id=@team AND handle=@handle", connection);
        command.Parameters.AddWithValue("team", parent.ConversationId);
        command.Parameters.AddWithValue("handle", handle);
        return ((Guid)(await command.ExecuteScalarAsync(token))!, handle);
    }

    /// <summary>Queues the member's next activation from its due wakes, or returns null when none is admitted.</summary>
    internal static async Task<Guid?> ActivateAsync(IConfiguration configuration, Guid owner, Guid conversation, string providerType,
        CancellationToken token, SubagentWakeSignal? subagentWake = null)
    {
        using var signal = new ConversationWakeSignal();
        var queued = await new ConversationWakeStore(configuration, signal, subagentWake: subagentWake).TryQueueDueRunAsync(owner, conversation, providerType, null,
            DateTime.UtcNow.AddSeconds(1), token);
        return queued?.RunId;
    }

    internal static async Task<Started> CreateAndStartAsync(SubagentStore store, IConfiguration configuration, string connectionString,
        RunWorker.RunClaim parent, Guid tool, string title, string prompt, CancellationToken token, SubagentWakeSignal? subagentWake = null)
    {
        var (conversation, handle) = await CreateAsync(store, connectionString, parent, tool, title, prompt, token);
        var run = await ActivateAsync(configuration, parent.OwnerUserId, conversation, parent.ProviderType, token, subagentWake)
            ?? throw new InvalidOperationException("The member's first activation was not admitted.");
        return new(run, conversation, handle);
    }
}
