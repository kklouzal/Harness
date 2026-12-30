using System.Text;
using Npgsql;
using NpgsqlTypes;

/// <summary>Why a side question was not answered: a stable command disposition and the user-facing reason.</summary>
internal sealed class SideQuestionException(string disposition, string message, Exception? cause = null)
    : Exception(message, cause)
{
    internal string Disposition { get; } = disposition;
}

/// <param name="CutAtTokens">The completion limit that cut the answer; null for a whole one.</param>
internal sealed record SideAnswer(string Content, int? CutAtTokens, long? PromptTokens, long? CompletionTokens);

/// <summary>
/// Side questions (<c>/btw</c>, docs/commands.md): one bounded generation that answers from the
/// conversation's current model context without changing it. The request is exactly the next
/// turn's projection (<see cref="ConversationContextService.PrepareNextTurnAsync"/>) with the
/// question as its input: same system prompt, transcript, frames and advertised tools with tool
/// choice <c>auto</c>, so the prompt prefix the conversation's runs cached is reused instead of
/// evicted (tool choice <c>none</c> is not prefix-preserving everywhere: TensorFold then renders no
/// tools). The question asks for no tool use; a reply that calls a tool is refused, never executed.
/// Nothing is written to messages, tool history or any context; one <c>side_question_calls</c> row
/// records the provider call and its usage. Refused while a turn is queued or running (the
/// context is changing and the run owns the provider lane) or a compaction is pending, and for
/// native-thread providers (Codex, Claude Code), whose only generation path is a turn on the
/// conversation's own native thread. One side question per conversation at a time.
/// </summary>
internal sealed class SideQuestionService(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    ConversationContextService contexts,
    ILogger<SideQuestionService> logger,
    TimeProvider? timeProvider = null)
{
    internal const int MaximumCompletionTokens = 4_096;
    internal const int MinimumCompletionTokens = 256;
    // Below the channel inbox processing lease (2 minutes), so a channel /btw is never re-delivered.
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(100);
    // A started row older than this outlived every possible call (crash, lost accounting write).
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS side_question_calls (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            provider_id uuid NOT NULL,
            provider_model text NOT NULL,
            surface text NOT NULL CHECK (surface IN ('web', 'channel')),
            status text NOT NULL CHECK (status IN ('started', 'completed', 'failed', 'unknown')),
            failure text CHECK (failure IS NULL OR char_length(failure) BETWEEN 1 AND 64),
            prompt_tokens bigint,
            completion_tokens bigint,
            total_tokens bigint,
            cached_prompt_tokens bigint,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE,
            CHECK ((prompt_tokens IS NULL AND completion_tokens IS NULL AND total_tokens IS NULL)
                OR (prompt_tokens >= 0 AND completion_tokens >= 0 AND total_tokens = prompt_tokens + completion_tokens)),
            CHECK (cached_prompt_tokens IS NULL OR (cached_prompt_tokens >= 0 AND prompt_tokens IS NOT NULL
                AND cached_prompt_tokens <= prompt_tokens)),
            CHECK ((status = 'started') = (completed_at IS NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS side_question_calls_one_started_idx
            ON side_question_calls(conversation_id) WHERE status = 'started';
        CREATE INDEX IF NOT EXISTS side_question_calls_conversation_idx ON side_question_calls(conversation_id, created_at);
        -- Startup: no side question survives a restart (one server replica), so its usage is unknown.
        UPDATE side_question_calls SET status = 'unknown', completed_at = clock_timestamp() WHERE status = 'started';
        """;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    internal string ConnectionString => _connectionString;

    /// <summary>
    /// The model-facing input: the question, framed so the model answers from context alone. It names today's date, because the last
    /// status in the conversation, and the date a template writes first, can be days old.
    /// </summary>
    internal static string Input(string question, DateOnly today) =>
        "[Harness side question]\n" +
        "The user asks a side question about this conversation. Answer it directly from the conversation so far. " +
        "Your answer is shown to the user separately and is not added to the conversation. Do not call tools; if " +
        "answering needs information you do not have, say what you would check. Today is " +
        today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".\n[/Harness side question]\n\n" + question;

    /// <param name="routeProvider">The conversation's provider as the invoker's route saw it.</param>
    internal async Task<SideAnswer> AskAsync(Guid ownerUserId, Guid conversationId, ProviderConfig routeProvider, string question,
        CommandSurface surface, CancellationToken cancellationToken)
    {
        // Native-thread providers keep the conversation in their own thread; a separate generation
        // would add a turn to it or start an unbounded agent session. Deferred tool execution
        // guarantees that no tool runs; exact prompt measurement (below) bounds the request.
        var descriptor = providerAdapters.GetDescriptor(routeProvider.Type);
        if (descriptor.Supports(ProviderCapabilities.NativeContinuation)
            || !descriptor.Supports(ProviderCapabilities.DeferredToolExecution))
            throw new SideQuestionException("side_question_unavailable",
                $"{descriptor.DisplayName} keeps this conversation in its own native thread, so Harness cannot ask it a side " +
                "question without changing that thread. Side questions work with llama.cpp, vLLM and TensorFold providers.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        ConversationNextTurnRequest? request;
        try
        {
            await RefuseBusyAsync(ownerUserId, conversationId, cancellationToken);
            request = await contexts.PrepareNextTurnAsync(conversationId, ownerUserId,
                Input(question, InstanceTimeZone.Day(_clock.GetUtcNow().UtcDateTime, InstanceTimeZone.Current)), deadline.Token);
        }
        catch (ProviderContextUnavailableException exception)
        {
            throw new SideQuestionException("side_question_unavailable",
                "Side questions need a provider whose prompts Harness measures exactly (llama.cpp, vLLM or TensorFold): " +
                exception.Message, exception);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw TimedOut();
        }
        if (request is null) throw new KeyNotFoundException("The conversation was not found.");
        var provider = request.Provider;
        if (provider.Id != routeProvider.Id || provider.Type != routeProvider.Type)
            throw new SideQuestionException("side_question_changed", "The conversation's provider changed; ask again.");
        if (!provider.Enabled)
            throw new SideQuestionException("side_question_unavailable", $"The provider \"{provider.Name}\" is disabled.");
        var available = request.ContextMaximum - (long)request.PromptTokens;
        if (available < MinimumCompletionTokens)
            throw new SideQuestionException("side_question_rejected",
                "The conversation's context is too full to answer a side question; compact it first.");
        var maxCompletionTokens = (int)Math.Min(MaximumCompletionTokens, available);

        var callId = await BeginAsync(ownerUserId, conversationId, provider, surface, cancellationToken);
        HarnessTurnUsage? usage = null;
        string failure = "provider_failed";
        var status = "failed";
        try
        {
            var executor = providerAdapters.ResolveCapability<IProviderChatCapability>(provider.Type).TurnExecutor;
            HarnessTurnResult result;
            try
            {
                result = await executor.ExecuteTurnAsync(provider, new HarnessTurnRequest(
                    request.Messages, provider.Model,
                    Tools: request.Tools,
                    MaxCompletionTokens: maxCompletionTokens,
                    ReasoningEffort: request.ReasoningEffort,
                    ThinkingTokenBudget: -1,
                    ToolChoice: HarnessToolChoice.Auto,
                    PromptCaching: HarnessPromptCaching.PreferReuse,
                    RequestLane: HarnessProviderRequestLane.ForegroundConversation,
                    Attribution: ProviderCallAttribution.For(ownerUserId, ProviderCallPurpose.SideQuestion)), deadline.Token);
            }
            catch (Exception exception) when (exception is IHarnessCompletionLimitFailure limit)
            {
                usage = limit.Usage;
                var partial = limit.PartialTurn.Content;
                if (string.IsNullOrWhiteSpace(partial))
                {
                    failure = "output_limit";
                    throw new SideQuestionException("side_question_failed",
                        $"The model used its {maxCompletionTokens:N0}-token side-answer budget before answering. Ask a narrower question.",
                        exception);
                }
                status = "completed";
                failure = "";
                return new(partial.Trim(), maxCompletionTokens, usage?.PromptTokens, usage?.CompletionTokens);
            }
            RunWorker.ValidateProviderTurnResult(result, descriptor.DisplayName, allowDeferredToolCalls: true,
                allowNativeIds: false, allowOrderedOutput: false);
            usage = result.Usage;
            if (result.ToolCalls.Count > 0
                || TextualToolCall.Detect(result.AssistantContent, request.Tools) is not null)
            {
                failure = "tool_call";
                throw new SideQuestionException("side_question_failed",
                    "The model tried to use a tool instead of answering. Side questions answer from the conversation only; " +
                    "ask in the conversation to let it investigate.");
            }
            if (string.IsNullOrWhiteSpace(result.AssistantContent))
            {
                failure = "empty_answer";
                throw new SideQuestionException("side_question_failed", "The model returned no answer. Try asking again.");
            }
            if (Encoding.UTF8.GetByteCount(result.AssistantContent) > HarnessProviderLimits.MaxAssistantContentBytes)
            {
                failure = "answer_too_large";
                throw new SideQuestionException("side_question_failed", "The model's answer exceeded Harness's reply size limit.");
            }
            status = "completed";
            failure = "";
            return new(result.AssistantContent.Trim(), null, usage.PromptTokens, usage.CompletionTokens);
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            failure = "timed_out";
            status = "unknown";
            throw TimedOut(exception);
        }
        catch (OperationCanceledException)
        {
            failure = "cancelled";
            status = "unknown";
            throw;
        }
        catch (SideQuestionException) { throw; }
        catch (Exception exception) when (exception is ProviderUnavailableException or ProviderProtocolException
                                              or InvalidOperationException or HttpRequestException)
        {
            throw new SideQuestionException("side_question_failed", "The provider could not answer: " +
                TextBounds.BoundDiagnostic(exception.Message, 300), exception);
        }
        finally
        {
            await FinishAsync(ownerUserId, callId, status, failure.Length == 0 ? null : failure, usage);
        }
    }

    private static SideQuestionException TimedOut(Exception? cause = null) => new("side_question_failed",
        $"The side answer took longer than {Deadline.TotalSeconds:N0} seconds and was stopped.", cause);

    // A side question reads the context the next turn would see; while a turn is queued or running
    // (or a compaction or files-and-conversation rewind is pending) that context is changing and
    // the run owns the provider lane.
    private async Task RefuseBusyAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id = @conversation AND owner_user_id = @owner
                       AND status IN ('queued', 'running')),
                   EXISTS(SELECT 1 FROM conversation_compactions WHERE conversation_id = @conversation
                       AND owner_user_id = @owner AND status = 'pending'),
                   {CodingStore.PendingRewindSql("@conversation")};
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.GetBoolean(0))
            throw new SideQuestionException("side_question_busy",
                "The conversation is working on a turn. Ask the side question when it finishes, or stop it first.");
        if (reader.GetBoolean(1))
            throw new SideQuestionException("side_question_busy",
                "The conversation is being compacted. Ask the side question when that finishes.");
        // The next turn applies the pending rewind's mask; its projection is not built here.
        if (reader.GetBoolean(2))
            throw new SideQuestionException("side_question_busy",
                "A rewind of this conversation is pending: send the next message (which applies it) or redo it, then ask.");
    }

    private async Task<Guid> BeginAsync(Guid ownerUserId, Guid conversationId, ProviderConfig provider, CommandSurface surface,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE side_question_calls SET status = 'unknown', completed_at = clock_timestamp()
            WHERE owner_user_id = @owner AND status = 'started' AND created_at < clock_timestamp() - @stale;
            INSERT INTO side_question_calls(id, owner_user_id, conversation_id, provider_id, provider_model, surface, status)
            VALUES (@id, @owner, @conversation, @provider, @model, @surface, 'started');
            """, connection);
        command.Parameters.AddWithValue("stale", StaleAfter);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("provider", provider.Id);
        command.Parameters.AddWithValue("model", provider.Model);
        command.Parameters.AddWithValue("surface", surface == CommandSurface.Web ? "web" : "channel");
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "side_question_calls_one_started_idx")
        {
            throw new SideQuestionException("side_question_busy",
                "Another side question of this conversation is still being answered.", exception);
        }
        return id;
    }

    // Accounting never replaces the call's own outcome; a lost write leaves the row started until
    // the stale sweep or the next startup marks it unknown.
    private async Task FinishAsync(Guid ownerUserId, Guid callId, string status, string? failure, HarnessTurnUsage? usage)
    {
        var known = usage is { PromptTokens: long prompt, CompletionTokens: long completion } && prompt >= 0 && completion >= 0;
        try
        {
            using var accounting = new CancellationTokenSource(TimeSpan.FromSeconds(7), _clock);
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, accounting.Token);
            var connection = ownerDb.Connection;
            await using var command = new NpgsqlCommand("""
                UPDATE side_question_calls
                SET status = @status, failure = @failure, prompt_tokens = @prompt, completion_tokens = @completion,
                    total_tokens = @prompt + @completion, cached_prompt_tokens = @cached, completed_at = clock_timestamp()
                WHERE id = @id AND owner_user_id = @owner AND status = 'started';
                """, connection);
            command.Parameters.AddWithValue("id", callId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.Add("failure", NpgsqlDbType.Text).Value = (object?)failure ?? DBNull.Value;
            command.Parameters.Add("prompt", NpgsqlDbType.Bigint).Value = known ? usage!.PromptTokens!.Value : DBNull.Value;
            command.Parameters.Add("completion", NpgsqlDbType.Bigint).Value = known ? usage!.CompletionTokens!.Value : DBNull.Value;
            command.Parameters.Add("cached", NpgsqlDbType.Bigint).Value =
                known && usage!.CachedPromptTokens is long cached && cached >= 0 && cached <= usage.PromptTokens!.Value
                    ? cached : DBNull.Value;
            await command.ExecuteNonQueryAsync(accounting.Token);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Side question call {CallId} usage could not be recorded; it stays unknown", callId);
        }
    }
}

/// <summary><c>/btw &lt;question&gt;</c>: a side question answered from the conversation's context (web and channels).</summary>
internal sealed class SideQuestionCommands(SideQuestionService service) : ICommandModule
{
    internal const string AnsweredDisposition = "side_answer";

    public IEnumerable<CommandDefinition> Commands =>
    [
        new("btw", "Ask a side question without adding it to the conversation", CommandKind.Control, AskAsync,
            new("question", "The question to answer from this conversation", "<question>"),
            Availability: (route, _, _) => ValueTask.FromResult(!route.IsSubagentChild),
            HelpSummary: "ask a side question that stays out of the conversation", LongRunning: true),
    ];

    internal async Task<CommandResult> AskAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments is not { } question)
            return CommandResult.Failed("side_question_rejected", "Ask a question: /btw <question>.");
        var planned = invocation.RequiredRoute;
        // The route must still be the invoker's (a channel binding can rotate between listing and invoking).
        await using (var ownerDb = await OwnerDb.ScopeAsync(service.ConnectionString, planned.OwnerUserId, cancellationToken))
        {
            var route = await invocation.Authority.ReadAsync(ownerDb.Connection, ownerDb.Transaction, lockRows: false, cancellationToken);
            if (route is null || route.ConversationId != planned.ConversationId || route.OwnerUserId != planned.OwnerUserId)
                return CommandResult.Failed("side_question_changed", "This conversation changed; ask again.");
        }
        try
        {
            var answer = await service.AskAsync(planned.OwnerUserId, planned.ConversationId, planned.Provider, question,
                invocation.Surface, cancellationToken);
            var text = answer.CutAtTokens is { } limit
                ? answer.Content + $"\n\n[Cut at the {limit:N0}-token side-answer limit.]"
                : answer.Content;
            return CommandResult.Completed(AnsweredDisposition, invocation.Surface == CommandSurface.Channel
                ? "Side answer (not added to the conversation):\n\n" + text
                : text);
        }
        catch (SideQuestionException exception)
        {
            return CommandResult.Failed(exception.Disposition, exception.Message);
        }
    }
}
