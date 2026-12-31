using System.Text;

/// <summary>
/// Coding-conversation commands (GAP-REPORT §6): <c>/plan</c>, <c>/build</c>, <c>/undo</c>,
/// <c>/redo</c>, <c>/checkpoints</c> and <c>/diff</c>, available only in a conversation that codes in a
/// project (not in a subagent transcript). Handlers re-read the invoker's route under lock before
/// acting, then run the same service operations as the web API.
/// </summary>
// The coding service (and its workspace configuration) is resolved on first use: the
// command registry is built at startup for adapter discovery, and hosts without a
// workspace root still serve every non-coding command.
internal sealed class CodingCommands(IServiceProvider services) : ICommandModule
{
    private CodingService Service => services.GetRequiredService<CodingService>();
    private CodingStore Store => services.GetRequiredService<CodingStore>();

    private async ValueTask<bool> CodingConversationAsync(CommandRoute route, CommandSurface surface, CancellationToken token) =>
        !route.IsSubagentChild && await Store.GetBranchAsync(route.OwnerUserId, route.ConversationId, token)
            is { ConversationExists: true };

    // Commands that run git on the worktree (/undo, /redo, /diff: up to the runner's timeouts) or
    // wait for job cancellation and terminal cleanup (/plan) are LongRunning: channels run them
    // beside the inbox loop, so /stop and other routes are not held behind them.
    public IEnumerable<CommandDefinition> Commands =>
    [
        new("plan", "Switch this coding conversation to Plan mode", CommandKind.Control, PlanAsync,
            new("cancel", "cancel: also cancel running background commands and close open terminals", "[cancel]"),
            Availability: CodingConversationAsync, HelpSummary: "plan without changing files", LongRunning: true),
        new("build", "Switch this coding conversation to Build mode", CommandKind.Control, BuildAsync,
            Availability: CodingConversationAsync, HelpSummary: "allow changes again"),
        new("undo", "Rewind files and conversation to before the last turn", CommandKind.Control, UndoAsync,
            Availability: CodingConversationAsync, HelpSummary: "undo the last turn's changes", LongRunning: true),
        new("redo", "Redo the last rewind before the next message", CommandKind.Control, RedoAsync,
            Availability: CodingConversationAsync, HelpSummary: "redo the last rewind", LongRunning: true),
        new("checkpoints", "List this conversation's recent checkpoints", CommandKind.Control, CheckpointsAsync,
            Availability: CodingConversationAsync, HelpSummary: "list recent checkpoints"),
        new("diff", "Summarize this branch's changes against its base", CommandKind.Control, DiffAsync,
            Availability: CodingConversationAsync, HelpSummary: "show changed files against the base", LongRunning: true),
    ];

    // The route must still be the invoker's (a channel binding can rotate between listing and invoking).
    private static async Task<CommandRoute?> CurrentRouteAsync(CommandInvocation invocation, CodingStore store,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await store.BeginAsync(invocation.RequiredRoute.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var route = await invocation.Authority.ReadAsync(connection, transaction, lockRows: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var planned = invocation.RequiredRoute;
        return route is not null && route.ConversationId == planned.ConversationId && route.OwnerUserId == planned.OwnerUserId
            ? route : null;
    }

    private async Task<CommandResult> RunAsync(CommandInvocation invocation, CancellationToken cancellationToken,
        Func<CommandRoute, Task<CommandResult>> action)
    {
        var route = await CurrentRouteAsync(invocation, Service.Store, cancellationToken);
        if (route is null) return CommandResult.Failed("coding_route_changed", "This conversation changed; run the command again.");
        try { return await action(route); }
        catch (CodingRunningJobsException exception)
        {
            var busy = string.Join(" and ", new[]
            {
                exception.Jobs.Count > 0 ? $"{exception.Jobs.Count} background {(exception.Jobs.Count == 1 ? "command" : "commands")}" : null,
                exception.Terminals.Count > 0 ? $"{exception.Terminals.Count} {(exception.Terminals.Count == 1 ? "terminal" : "terminals")}" : null
            }.Where(part => part is not null));
            return CommandResult.Failed("coding_mode_busy",
                $"{busy} {(exception.Jobs.Count + exception.Terminals.Count == 1 ? "is" : "are")} running with write access. Use /plan cancel to stop them and switch.");
        }
        catch (CodingConflictException exception) { return CommandResult.Failed("coding_busy", exception.Message); }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException or GitOperationException
                                              or InvalidOperationException)
        {
            return CommandResult.Failed("coding_failed", exception.Message);
        }
    }

    internal Task<CommandResult> PlanAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
        RunAsync(invocation, cancellationToken, async route =>
        {
            var argument = invocation.Arguments?.Trim().ToLowerInvariant();
            if (argument is not (null or "cancel"))
                return CommandResult.Failed("coding_mode_rejected", "Use /plan, or /plan cancel to also cancel running background commands.");
            await Service.SetModeAsync(route.OwnerUserId, route.ConversationId, CodingMode.Plan, null, argument == "cancel",
                cancellationToken);
            return CommandResult.Completed("coding_mode_set",
                "Plan mode: the agent investigates and writes a plan; files and the branch stay unchanged until /build.", conversationChanged: true);
        });

    internal Task<CommandResult> BuildAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
        RunAsync(invocation, cancellationToken, async route =>
        {
            await Service.SetModeAsync(route.OwnerUserId, route.ConversationId, CodingMode.Build, null, false, cancellationToken);
            return CommandResult.Completed("coding_mode_set", "Build mode: the agent can change files again.", conversationChanged: true);
        });

    internal Task<CommandResult> UndoAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
        RunAsync(invocation, cancellationToken, async route =>
        {
            var outcome = await Service.UndoAsync(route.OwnerUserId, route.ConversationId, cancellationToken);
            return CommandResult.Completed("coding_rewound",
                $"Restored {outcome.RestoredPaths} {(outcome.RestoredPaths == 1 ? "file" : "files")} to checkpoint {outcome.Checkpoint.Sequence}." +
                (outcome.Rewind.Scope == "files_and_conversation"
                    ? " The later messages are hidden when you send the next message; /redo undoes this until then (or until you sync or save a milestone)."
                    : " The conversation is unchanged; /redo undoes this until the next message (or until you sync or save a milestone)."), conversationChanged: true);
        });

    internal Task<CommandResult> RedoAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
        RunAsync(invocation, cancellationToken, async route =>
        {
            await Service.RedoAsync(route.OwnerUserId, route.ConversationId, cancellationToken);
            // Rewinds redo newest first: an earlier one this redo uncovered is in effect again.
            var earlier = await Service.Store.PendingRewindAsync(route.OwnerUserId, route.ConversationId, cancellationToken);
            return CommandResult.Completed("coding_redone", earlier is null
                    ? "The rewind was redone: files and branch are back as they were."
                    : $"The last rewind was redone. An earlier rewind to checkpoint {earlier.Sequence} is still in effect ({(earlier.Scope == "files_and_conversation" ? "files and conversation" : "files only")})" +
                      (earlier.Redoable ? "; /redo again returns that too." : "; it cannot be redone, because you synced or saved a milestone after it."),
                conversationChanged: true);
        });

    internal Task<CommandResult> CheckpointsAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
        RunAsync(invocation, cancellationToken, async route =>
        {
            var checkpoints = await Service.Store.ListCheckpointsAsync(route.OwnerUserId, route.ConversationId, 10, null, cancellationToken);
            var text = new StringBuilder("Recent checkpoints (newest first):\n");
            foreach (var checkpoint in checkpoints)
                text.Append($"{checkpoint.Sequence}. {CodingCheckpoint.KindName(checkpoint.Kind)} {checkpoint.CommitSha[..10]} ")
                    .Append($"+{checkpoint.Insertions}/-{checkpoint.Deletions} in {checkpoint.FilesChanged} {(checkpoint.FilesChanged == 1 ? "file" : "files")}")
                    .Append(checkpoint.Label is null ? "" : $" — {checkpoint.Label}").Append('\n');
            return CommandResult.Completed("coding_checkpoints", checkpoints.Count == 0 ? "No checkpoints yet." : text.ToString().TrimEnd());
        });

    internal Task<CommandResult> DiffAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
        RunAsync(invocation, cancellationToken, async route =>
        {
            var branch = await Service.RequireLiveBranchAsync(route.OwnerUserId, route.ConversationId, cancellationToken);
            var worktree = Service.Worktree(branch);
            var from = await Service.MergeBaseAsync(worktree, cancellationToken);
            var tree = await Service.CaptureAsync(worktree, cancellationToken);
            var fromTree = await Service.Engine.TreeOfAsync(worktree.Root, from, cancellationToken);
            var (text, truncated) = await Service.Engine.DiffAsync(worktree.Root, fromTree, tree.TreeSha, null, statOnly: true,
                3500, cancellationToken);
            return CommandResult.Completed("coding_diff", text.Trim().Length == 0
                ? $"No changes against {branch.DefaultBranch}."
                : $"Changes against {branch.DefaultBranch}:\n{text.TrimEnd()}" + (truncated ? "\n…" : ""));
        });
}
