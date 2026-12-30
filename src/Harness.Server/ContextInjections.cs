using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

// A diagnostic record of what Harness adds to a conversation's model input and the transcript does
// not show. It compares each outgoing message with the text the UI has for that message, so an
// injection from any source is captured without a list of sources; only text added below the
// message list (media labels, native wrappers and steering) is reported explicitly. Recording never
// changes a request and never fails a run. Separate model calls (compaction, curator,
// Dream, skill learning, side questions) are not this conversation's context and are not recorded.
internal enum ContextInjectionAnchor { None, Message, Tool }

internal sealed record ContextInjection(string Kind, string Label, string Carrier,
    ContextInjectionAnchor AnchorKind, Guid? AnchorId, string Position, string Content);

/// <summary>Text sent to a provider below the message list; placed at the run's input.</summary>
internal sealed record ContextWireText(string Kind, string Label, string Carrier, string Content, string Position = "before");

internal static partial class ContextInjectionExtractor
{
    internal const string SystemPromptCarrier = "system_prompt";
    internal const string ToolDefinitionsCarrier = "tool_definitions";
    private const string ToolResultCarrier = "tool_result";

    // Model-facing fields a tool result carries that are not the tool's own output.
    private static readonly string[] ToolResultAdditions =
        ["project_instructions", "harness_note", ExecutionPressureNotice.NoteKey, CodingLead.ReminderKey, McpToolNotice.NoteKey, "note", "path_note",
            "coding_invariant_violations", "diagnostics"];

    /// <summary>
    /// Every part of <paramref name="messages"/> that is not the visible text of its source row.
    /// <paramref name="visibleMessages"/> and <paramref name="visibleTools"/> hold that text by source
    /// id; a sourced message missing from them is not compared. <paramref name="skip"/> takes a message
    /// index, because equal text at another position is a separate injection. <paramref name="replyAnchors"/>
    /// gives, by index, the durable reply a live notice follows: the live list holds that reply without a source.
    /// </summary>
    internal static List<ContextInjection> Extract(
        IReadOnlyList<HarnessMessage> messages,
        IReadOnlyDictionary<Guid, string> visibleMessages,
        IReadOnlyDictionary<Guid, string> visibleTools,
        Guid? runInputMessageId,
        Func<int, bool>? skip = null,
        bool mediaEvidenceLabels = true,
        IReadOnlyDictionary<int, Guid>? replyAnchors = null)
    {
        var result = new List<ContextInjection>();
        var delivered = messages.Where(message => message.Delivery is not null)
            .ToLookup(message => message.Delivery!.MessageId, message => message.Delivery!.Part);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (skip?.Invoke(index) == true) continue;
            switch (message.Kind)
            {
                case HarnessMessageKind.Instruction:
                    result.Add(new("system_prompt", "System prompt", SystemPromptCarrier,
                        runInputMessageId is null ? ContextInjectionAnchor.None : ContextInjectionAnchor.Message,
                        runInputMessageId, "before", message.Content!));
                    break;
                case HarnessMessageKind.RuntimeInstruction:
                    Standalone(messages, index, "runtime", "system_message", result);
                    break;
                case HarnessMessageKind.SkillGuidance:
                    // Kept whole: withdrawing a skill finds its copies by the id in this header.
                    Standalone(messages, index, "skill", message.Skill?.SystemRole == true ? "system_message" : "guidance", result, split: false);
                    break;
                case HarnessMessageKind.Guidance:
                    Standalone(messages, index, "guidance", message.SystemRole ? "system_message" : "guidance", result);
                    break;
                case HarnessMessageKind.User when message.Delivery is { } delivery:
                    // Text of the run's input message, which the transcript shows in its place (InputSpans): only a memory note is an
                    // addition. "Input" stands for the text before it there, so the note gets the same row wherever it renders.
                    Compare("Input\n\n" + message.Content, "Input\n\n" + delivery.Text, ContextInjectionAnchor.Message,
                        delivery.MessageId, "user", result);
                    break;
                case HarnessMessageKind.User when message.SourceMessageId is { } source:
                    if (visibleMessages.TryGetValue(source, out var visible))
                        Compare(message.Content!, DeliveredInput.Without(visible, delivered[source]), ContextInjectionAnchor.Message,
                            source, "user", result);
                    break;
                case HarnessMessageKind.User:
                    Standalone(messages, index, "notice", "user_message", result,
                        afterReply: replyAnchors?.TryGetValue(index, out var liveReply) == true ? liveReply : null);
                    break;
                case HarnessMessageKind.Assistant when message.SourceMessageId is { } source && message.Content is { } content:
                    if (visibleMessages.TryGetValue(source, out var reply))
                        Compare(content, reply, ContextInjectionAnchor.Message, source, "assistant", result);
                    break;
                case HarnessMessageKind.ToolResult when message.SourceMessageId is { } source:
                    if (visibleTools.TryGetValue(source, out var stored))
                        ToolResult(message.Content!, stored, source, result);
                    break;
            }
            if (!mediaEvidenceLabels) continue;
            foreach (var label in OpenAiChatMessageTranslator.MediaEvidenceText(message))
                result.Add(new("media", "Media evidence label", "media_evidence",
                    message.SourceMessageId is null ? ContextInjectionAnchor.None : ContextInjectionAnchor.Tool,
                    message.SourceMessageId, "after", label));
        }
        return result;
    }

    // Own message in the request: placed after the nearest earlier sourced message, else before the next.
    private static void Standalone(IReadOnlyList<HarnessMessage> messages, int index, string kind, string carrier,
        List<ContextInjection> result, bool split = true, Guid? afterReply = null)
    {
        var content = messages[index].Content!;
        var (anchorKind, anchor, position) = afterReply is { } reply
            ? (ContextInjectionAnchor.Message, reply, "after") : Placement(messages, index);
        foreach (var part in split ? Parts(content) : [content])
            result.Add(new(kind, LabelOf(part, kind), carrier, anchorKind, anchor, position, part));
    }

    private static (ContextInjectionAnchor Kind, Guid? Id, string Position) Placement(
        IReadOnlyList<HarnessMessage> messages, int index)
    {
        for (var earlier = index - 1; earlier >= 0; earlier--)
            if (messages[earlier].SourceMessageId is { } id) return (AnchorOf(messages[earlier]), id, "after");
        for (var later = index + 1; later < messages.Count; later++)
            if (messages[later].SourceMessageId is { } id) return (AnchorOf(messages[later]), id, "before");
        return (ContextInjectionAnchor.None, null, "before");
    }

    private static ContextInjectionAnchor AnchorOf(HarnessMessage message) =>
        message.Kind == HarnessMessageKind.ToolResult ? ContextInjectionAnchor.Tool : ContextInjectionAnchor.Message;

    private static void Compare(string sent, string visible, ContextInjectionAnchor anchorKind, Guid anchor, string role,
        List<ContextInjection> result)
    {
        if (string.Equals(sent, visible, StringComparison.Ordinal)) return;
        // An active memory note of a steering follow-up sits inside the message, where that follow-up starts.
        if (role == "user" && sent.Contains("\n\n" + ActiveMemoryService.BlockOpen + "\n", StringComparison.Ordinal))
            foreach (Match note in InlineNote().Matches(sent).Reverse())
            {
                if (note.Index == 0) continue;
                result.Add(new("inline", ActiveMemoryLabel, "user_inline", anchorKind, anchor, "after", note.Groups[1].Value));
                sent = sent.Remove(note.Index, note.Length);
            }
        if (string.Equals(sent, visible, StringComparison.Ordinal)) return;
        var at = TranscriptOffset(sent, visible);
        if (at < 0)
        {
            result.Add(new("replaced", $"Sent instead of this {role} message", $"{role}_replaced", anchorKind, anchor, "after", sent));
            return;
        }
        foreach (var part in Parts(sent[..at]))
            result.Add(new("prefix", LabelOf(part, "prefix"), $"{role}_prefix", anchorKind, anchor, "before", part));
        foreach (var part in Parts(sent[(at + visible.Length)..]))
            result.Add(new("suffix", LabelOf(part, "suffix"), $"{role}_suffix", anchorKind, anchor, "after", part));
    }

    // Where the transcript text sits in what was sent. Frames precede it and an attachment manifest
    // follows it, each across a blank line, and short text can also occur inside a frame, so the last
    // occurrence delimited that way is the real one.
    private static int TranscriptOffset(string sent, string visible)
    {
        if (visible.Length == 0) return sent.Length;
        for (var at = sent.LastIndexOf(visible, StringComparison.Ordinal); at >= 0;
             at = at == 0 ? -1 : sent.LastIndexOf(visible, at + visible.Length - 2, StringComparison.Ordinal))
        {
            var end = at + visible.Length;
            if ((at == 0 || sent.AsSpan(0, at).EndsWith("\n\n")) && (end == sent.Length || sent.AsSpan(end).StartsWith("\n\n")))
                return at;
        }
        return sent.EndsWith(visible, StringComparison.Ordinal) ? sent.Length - visible.Length
            : sent.IndexOf(visible, StringComparison.Ordinal);
    }

    private static void ToolResult(string sent, string stored, Guid tool, List<ContextInjection> result)
    {
        // Harness's own notes are the only difference to the stored result, so the whole result is not reported again.
        var noted = false;
        if (sent.TrimStart().StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(sent);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var name in ToolResultAdditions)
                        if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
                        {
                            noted |= name is "harness_note" or ExecutionPressureNotice.NoteKey or CodingLead.ReminderKey or McpToolNotice.NoteKey;
                            result.Add(new("tool_addition", $"Tool result: {name}", ToolResultCarrier,
                                ContextInjectionAnchor.Tool, tool, "after", value.ToString()));
                        }
            }
            catch (JsonException)
            {
                // Tool output that only looks like JSON has no structured additions.
            }
        }
        // Only the guard's own final line: the same words earlier in a tool's output are that output.
        var marker = stored.LastIndexOf(CodingRunSession.InvariantViolationsMarker, StringComparison.Ordinal);
        if (marker >= 0 && !stored.AsSpan(marker + 1).Contains('\n'))
        {
            var line = stored[(marker + 1)..];
            result.Add(new("tool_addition", LabelOf(line, "Tool result note"), ToolResultCarrier,
                ContextInjectionAnchor.Tool, tool, "after", line));
        }
        if (string.Equals(sent, stored, StringComparison.Ordinal) || noted) return;
        // Retention can leave no stored result (empty here), and every text starts with an empty one.
        if (stored.Length > 0 && sent.StartsWith(stored, StringComparison.Ordinal))
        {
            foreach (var part in Parts(sent[stored.Length..]))
                result.Add(new("tool_addition", LabelOf(part, "Added after this tool result"), ToolResultCarrier,
                    ContextInjectionAnchor.Tool, tool, "after", part));
            return;
        }
        result.Add(new("tool_result", "Sent instead of this tool's stored result", ToolResultCarrier,
            ContextInjectionAnchor.Tool, tool, "after", sent));
        // A summarized pair also replaces the call's arguments, in the assistant message before it.
        if (sent.StartsWith(HarnessTranscript.SummaryResultPrefix, StringComparison.Ordinal))
            result.Add(new("tool_result", "Sent instead of this tool's arguments", ToolResultCarrier,
                ContextInjectionAnchor.Tool, tool, "before", HarnessTranscript.SummaryDerivedArguments()));
    }

    // Frames that share one carrier are shown as the separate blocks they were recorded as.
    internal static IEnumerable<string> Parts(string text)
    {
        var trimmed = text.Trim('\n');
        if (trimmed.Length == 0) yield break;
        var start = 0;
        foreach (Match match in BlockStart().Matches(trimmed))
        {
            if (match.Index == 0) continue;
            yield return trimmed[start..match.Index].TrimEnd('\n');
            start = match.Index;
        }
        yield return trimmed[start..];
    }

    private static string LabelOf(string content, string fallback)
    {
        var match = Bracketed().Match(content);
        if (match.Success) return match.Groups[1].Value;
        if (content.StartsWith(HarnessTranscript.ArchivedConversationSummaryPrefix, StringComparison.Ordinal)
            || content.StartsWith(HarnessTranscript.RecentConversationSummaryPrefix, StringComparison.Ordinal))
            return "Compaction summary";
        return fallback switch
        {
            "notice" => "Notice",
            "runtime" => "Runtime instruction",
            "skill" => SkillTitle().Match(content) is { Success: true } title ? "Skill guidance: " + title.Groups[1].Value.TrimEnd() : "Skill guidance",
            "guidance" => "Guidance",
            "prefix" => "Added before this message",
            "suffix" => "Added after this message",
            _ => fallback,
        };
    }

    private static readonly string ActiveMemoryLabel = ActiveMemoryService.BlockOpen.Trim('[', ']');

    [GeneratedRegex(@"\n\n(\[Harness active memory\]\n[^\n]*\n\[/Harness active memory\])(?=\n\n\[User steering follow-up\]\n)",
        RegexOptions.CultureInvariant)]
    private static partial Regex InlineNote();

    // Harness blocks only: a paragraph of a skill or project file can start with any other bracket.
    [GeneratedRegex(@"(?<=\n\n)\[Harness [^\]\n]{0,80}\]", RegexOptions.CultureInvariant)]
    private static partial Regex BlockStart();

    [GeneratedRegex(@"^\[([A-Za-z][^\]\n]{0,80})\]", RegexOptions.CultureInvariant)]
    private static partial Regex Bracketed();

    // The title line of a rendered skill body (SkillContract.Render), below the guidance header.
    [GeneratedRegex(@"(?<=\n)# ([^\n]{1,200})", RegexOptions.CultureInvariant)]
    private static partial Regex SkillTitle();
}

internal static class ContextInjectionStore
{
    internal const int MaxContentUtf16 = 256 * 1024;
    internal const int MaxRowsPerConversation = 2_000;
    internal const int PageRows = 200;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS context_injections (
            sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            run_id uuid REFERENCES runs(id) ON DELETE SET NULL,
            provider_request integer NOT NULL CHECK (provider_request >= 0),
            kind text NOT NULL,
            label text NOT NULL,
            carrier text NOT NULL,
            anchor_kind text NOT NULL CHECK (anchor_kind IN ('none','message','tool')),
            anchor_id uuid,
            position text NOT NULL CHECK (position IN ('before','after')),
            content text NOT NULL,
            content_chars integer NOT NULL CHECK (content_chars >= 0),
            content_sha256 bytea NOT NULL CHECK (octet_length(content_sha256)=32),
            dedupe_key bytea NOT NULL CHECK (octet_length(dedupe_key)=32),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_context_injections_dedupe
            ON context_injections(conversation_id, dedupe_key);
        CREATE INDEX IF NOT EXISTS ix_context_injections_owner_conversation
            ON context_injections(owner_user_id, conversation_id, sequence);
        CREATE INDEX IF NOT EXISTS ix_context_injections_run ON context_injections(run_id);
        """;

    // System prompt and tool definitions are context-wide: a row marks each change, not each message.
    private static bool ChangeTracked(ContextInjection item) =>
        item.Carrier is ContextInjectionExtractor.SystemPromptCarrier or ContextInjectionExtractor.ToolDefinitionsCarrier;

    // A change-tracked row is only attempted when the text differs from the latest row, so its key
    // separates requests: a change back to earlier text in the same run is still a change.
    internal static byte[] DedupeKey(ContextInjection item, Guid? runId, int providerRequest = 0)
    {
        var identity = ChangeTracked(item)
            ? $"{item.Carrier}\0{runId:D}\0{providerRequest}"
            : $"{item.Kind}\0{item.Carrier}\0{item.AnchorKind}\0{item.AnchorId:D}\0{item.Position}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(identity + "\0" + item.Content));
    }

    internal static async Task RecordAsync(NpgsqlConnection connection, Guid ownerUserId, Guid conversationId, Guid? runId,
        int providerRequest, IReadOnlyList<ContextInjection> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return;
        await using var batch = new NpgsqlBatch(connection);
        // One writer per conversation (the batch is one transaction), so a row never commits behind a
        // sequence a reader's cursor has already passed: a run and a steering request can record together.
        var order = new NpgsqlBatchCommand("SELECT pg_advisory_xact_lock(hashtextextended('context_injections:' || @conversation::text, 0));");
        order.Parameters.AddWithValue("conversation", conversationId);
        batch.BatchCommands.Add(order);
        foreach (var item in items)
        {
            var bounded = TextBounds.BoundDiagnostic(item.Content, MaxContentUtf16);
            if (bounded.Length < item.Content.Length)
                bounded += $"\n\n[Harness diagnostic: {item.Content.Length - bounded.Length} more characters not stored]";
            var command = new NpgsqlBatchCommand($"""
                INSERT INTO context_injections (owner_user_id, conversation_id, run_id, provider_request, kind, label, carrier,
                    anchor_kind, anchor_id, position, content, content_chars, content_sha256, dedupe_key)
                SELECT @owner, @conversation, @run, @request, @kind, @label, @carrier, @anchor_kind, @anchor, @position, @content,
                    @chars, @sha, @dedupe
                WHERE {(ChangeTracked(item) ? """
                    @sha IS DISTINCT FROM (SELECT latest.content_sha256 FROM context_injections latest
                        WHERE latest.owner_user_id=@owner AND latest.conversation_id=@conversation AND latest.carrier=@carrier
                        ORDER BY latest.sequence DESC LIMIT 1)
                    """ : "TRUE")}
                ON CONFLICT (conversation_id, dedupe_key) DO NOTHING;
                """);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("run", NpgsqlDbType.Uuid, (object?)runId ?? DBNull.Value);
            command.Parameters.AddWithValue("request", providerRequest);
            command.Parameters.AddWithValue("kind", item.Kind);
            command.Parameters.AddWithValue("label", TextBounds.BoundDiagnostic(item.Label, 200));
            command.Parameters.AddWithValue("carrier", item.Carrier);
            command.Parameters.AddWithValue("anchor_kind", item.AnchorKind.ToString().ToLowerInvariant());
            command.Parameters.AddWithValue("anchor", NpgsqlDbType.Uuid, (object?)item.AnchorId ?? DBNull.Value);
            command.Parameters.AddWithValue("position", item.Position);
            command.Parameters.AddWithValue("content", bounded);
            command.Parameters.AddWithValue("chars", item.Content.Length);
            command.Parameters.AddWithValue("sha", NpgsqlDbType.Bytea, SHA256.HashData(Encoding.UTF8.GetBytes(item.Content)));
            command.Parameters.AddWithValue("dedupe", NpgsqlDbType.Bytea, DedupeKey(item, runId, providerRequest));
            batch.BatchCommands.Add(command);
        }
        var trim = new NpgsqlBatchCommand("""
            DELETE FROM context_injections doomed
            WHERE doomed.owner_user_id=@owner AND doomed.conversation_id=@conversation AND doomed.sequence <= (
                SELECT kept.sequence FROM context_injections kept WHERE kept.owner_user_id=@owner AND kept.conversation_id=@conversation
                ORDER BY kept.sequence DESC OFFSET @keep LIMIT 1);
            """);
        trim.Parameters.AddWithValue("owner", ownerUserId);
        trim.Parameters.AddWithValue("conversation", conversationId);
        trim.Parameters.AddWithValue("keep", MaxRowsPerConversation);
        batch.BatchCommands.Add(trim);
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    internal sealed record Row(Guid Id, long Sequence, Guid? RunId, int ProviderRequest, string Kind, string Label, string Carrier,
        string AnchorKind, Guid? AnchorId, string Position, string Content, int ContentChars, DateTime CreatedAt);

    /// <summary>Text of a user row as the model has it: one that Harness wrote, or one that reached a working agent with a label
    /// before it, which the transcript leaves out.</summary>
    internal sealed record InputSpan(Guid MessageId, string Origin, string Content);

    /// <summary>One page of up to <see cref="PageRows"/> injections after a sequence cursor. <c>InputSpans</c> (the newest 500)
    /// come with the last page, the one whose <c>NextSequence</c> is null; earlier pages carry none.</summary>
    internal sealed record Page(IReadOnlyList<Row> Injections, IReadOnlyList<InputSpan> InputSpans, long? NextSequence);

    internal static async Task<Page?> ReadAsync(string connectionString, Guid ownerUserId, Guid conversationId, long after,
        CancellationToken cancellationToken)
    {
        // One snapshot for the statements: the spans' last-page test must see the rows the page returns, or an injection
        // committed between them would end the record with a last page that carries no spans.
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken,
            System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner);
            SELECT id, sequence, run_id, provider_request, kind, label, carrier, anchor_kind, anchor_id, position, content,
                   content_chars, created_at
            FROM context_injections
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND sequence > @after
            ORDER BY sequence LIMIT @limit;
            SELECT span.message_id, span.origin, span.content FROM (
                SELECT append.id AS message_id, append.origin,
                       left(substring(message.content FROM append.start_offset + 1 FOR append.end_offset - append.start_offset), 65536) AS content,
                       message.created_at, append.start_offset
                FROM conversation_input_appends append
                JOIN messages message ON message.id=append.message_id
                WHERE message.owner_user_id=@owner AND message.conversation_id=@conversation
                UNION ALL
                SELECT message.id, 'wake_turn', '', message.created_at, 0
                FROM messages message JOIN runs run ON run.id=message.run_id
                WHERE message.owner_user_id=@owner AND message.conversation_id=@conversation
                  AND message.run_sequence=0 AND run.request_id LIKE 'wake:%'
                ORDER BY created_at DESC LIMIT 500
            ) span
            -- Spans come with the last page only: a reader walking the pages needs them once, after the last.
            WHERE (SELECT count(*) FROM (SELECT 1 FROM context_injections
                WHERE owner_user_id=@owner AND conversation_id=@conversation AND sequence > @after LIMIT @limit) remaining) < @limit
            ORDER BY span.created_at, span.start_offset;
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("after", after);
        command.Parameters.AddWithValue("limit", PageRows + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !reader.GetBoolean(0)) return null;
        await reader.NextResultAsync(cancellationToken);
        var rows = new List<Row>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetInt32(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetString(9), reader.GetString(10), reader.GetInt32(11),
                reader.GetDateTime(12)));
        await reader.NextResultAsync(cancellationToken);
        var spans = new List<InputSpan>();
        while (await reader.ReadAsync(cancellationToken))
            spans.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        var more = rows.Count > PageRows;
        if (more) rows.RemoveAt(rows.Count - 1);
        return new(rows, spans, more ? rows[^1].Sequence : null);
    }

    internal static void MapContextInjections(this WebApplication app) =>
        app.MapGet("/api/conversations/{conversationId:guid}/context-injections", async (Guid conversationId, long? after,
            IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken) =>
        {
            var connectionString = configuration.GetConnectionString("Postgres")
                ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
            var page = await ReadAsync(connectionString, currentIdentity.User.Id, conversationId, Math.Max(0, after ?? 0), cancellationToken);
            return page is null ? ApiErrors.NotFound("conversation") : Results.Ok(page);
        });
}

/// <summary>
/// One run's capture. Text already compared at its place is not read again: only a message whose
/// outgoing text is new costs a read, so a run pays for its whole history once, then per new message.
/// </summary>
internal sealed class ContextInjectionRecorder(string connectionString, Guid ownerUserId, Guid conversationId, Guid runId, ILogger? logger)
{
    private const string StoredToolTextSql = "SELECT id, COALESCE(provider_result_content, '') FROM tool_executions WHERE owner_user_id=@owner AND id=ANY(@ids);";
    private static readonly TimeSpan RecordDeadline = TimeSpan.FromSeconds(2);
    private readonly HashSet<ComparedMessage> _compared = [];
    private ComparedMessage? _latestInstruction;
    private IReadOnlyList<HarnessToolDefinition>? _recordedTools;
    // Written by the native tool callback and read by the guidance receipt, which the adapter can run beside it.
    private volatile StrongBox<Guid>? _latestNativeTool;
    private Guid? _runInput;
    private int _providerRequest;
    private const int MaxPendingCaptures = 16;
    private readonly object _queueGate = new();
    private Task _queue = Task.CompletedTask;
    private int _pendingCaptures;

    // A message without a source is told apart by what it follows: the same notice after a later message or reply is new.
    private readonly record struct ComparedMessage(Guid? Source, Guid? After, int AfterReply, HarnessMessageKind Kind, int Length, int Hash);

    internal void CaptureRequest(IReadOnlyList<HarnessMessage> liveMessages, IReadOnlyList<HarnessToolDefinition>? tools,
        bool mediaEvidenceLabels = true, IReadOnlyList<ContextWireText>? wireTexts = null)
    {
        var request = Interlocked.Increment(ref _providerRequest);
        // The run keeps changing its list; the record describes this request.
        IReadOnlyList<HarnessMessage> messages = liveMessages.ToArray();
        Enqueue(async (connection, token) =>
        {
            var fresh = new Dictionary<int, ComparedMessage>();
            var replyAnchors = new Dictionary<int, Guid>();
            Guid? latestSource = null;
            for (var index = 0; index < messages.Count; index++)
            {
                var message = messages[index];
                if (message.Content is { } content)
                {
                    var unsourced = message.SourceMessageId is null;
                    var reply = unsourced && message.Kind == HarnessMessageKind.User && index > 0
                        && messages[index - 1] is { Kind: HarnessMessageKind.Assistant, SourceMessageId: null, Content: { } text } ? text : null;
                    var key = new ComparedMessage(message.SourceMessageId, unsourced ? latestSource : null,
                        reply?.GetHashCode(StringComparison.Ordinal) ?? 0, message.Kind, content.Length, content.GetHashCode(StringComparison.Ordinal));
                    // Prompt text can change back, so only its latest text counts as already recorded.
                    if (message.Kind == HarnessMessageKind.Instruction ? key != _latestInstruction : !_compared.Contains(key))
                    {
                        fresh[index] = key;
                        if (reply is not null && await ReadRunReplyAsync(connection, reply, token) is { } replyId) replyAnchors[index] = replyId;
                    }
                }
                latestSource = message.SourceMessageId ?? latestSource;
            }
            var messageSources = fresh.Keys.Where(index => messages[index].Kind != HarnessMessageKind.ToolResult)
                .Select(index => messages[index].SourceMessageId).OfType<Guid>().Distinct().ToArray();
            var toolSources = fresh.Keys.Where(index => messages[index].Kind == HarnessMessageKind.ToolResult)
                .Select(index => messages[index].SourceMessageId).OfType<Guid>().Distinct().ToArray();
            var visibleMessages = await ReadTextAsync(connection, $"SELECT m.id, {DeliveredInput.VisibleContentSql} FROM messages m WHERE m.owner_user_id=@owner AND m.id=ANY(@ids);", messageSources, token);
            var visibleTools = await ReadTextAsync(connection, StoredToolTextSql, toolSources, token);
            _runInput ??= await ReadRunInputAsync(connection, token);
            var items = ContextInjectionExtractor.Extract(messages, visibleMessages, visibleTools, _runInput,
                index => !fresh.ContainsKey(index), mediaEvidenceLabels, replyAnchors);
            var newTools = tools is { Count: > 0 } && !ReferenceEquals(tools, _recordedTools);
            if (newTools)
                items.Add(new("tools", "Tool definitions", ContextInjectionExtractor.ToolDefinitionsCarrier,
                    _runInput is null ? ContextInjectionAnchor.None : ContextInjectionAnchor.Message, _runInput, "before",
                    JsonSerializer.Serialize(tools!.Select(tool => new { tool.Name, tool.Description, Parameters = tool.InputSchema }))));
            if (wireTexts is not null) items.AddRange(wireTexts.Select(text => Placed(text)));
            await ContextInjectionStore.RecordAsync(connection, ownerUserId, conversationId, runId, request, items, token);
            _compared.UnionWith(fresh.Values);
            foreach (var (index, key) in fresh)
                if (messages[index].Kind == HarnessMessageKind.Instruction) _latestInstruction = key;
            if (newTools) _recordedTools = tools;
        });
    }

    // Text sent outside a request's message list, such as native mid-turn guidance.
    internal void CaptureWireText(ContextWireText text)
    {
        var request = Volatile.Read(ref _providerRequest);
        var latestTool = _latestNativeTool;
        Enqueue(async (connection, token) =>
        {
            _runInput ??= await ReadRunInputAsync(connection, token);
            await ContextInjectionStore.RecordAsync(connection, ownerUserId, conversationId, runId, request, [Placed(text, latestTool)], token);
        });
    }

    // A native tool result reaches the provider through its callback, not the message list.
    internal void CaptureNativeToolResult(Guid executionId, string providerCallId, string sent)
    {
        _latestNativeTool = new(executionId);
        var request = Volatile.Read(ref _providerRequest);
        Enqueue(async (connection, token) =>
        {
            var stored = await ReadTextAsync(connection, StoredToolTextSql, [executionId], token);
            var items = ContextInjectionExtractor.Extract([HarnessMessage.ToolResult(providerCallId, sent).WithSource(executionId)],
                new Dictionary<Guid, string>(), stored, null, mediaEvidenceLabels: false);
            await ContextInjectionStore.RecordAsync(connection, ownerUserId, conversationId, runId, request, items, token);
        });
    }

    // Text sent during a native turn follows that turn's latest tool; anything else goes with the run's input.
    private ContextInjection Placed(ContextWireText text, StrongBox<Guid>? latestTool = null) => text.Position == "after" && latestTool is { } tool
        ? new(text.Kind, text.Label, text.Carrier, ContextInjectionAnchor.Tool, tool.Value, text.Position, text.Content)
        : new(text.Kind, text.Label, text.Carrier, _runInput is null ? ContextInjectionAnchor.None : ContextInjectionAnchor.Message,
            _runInput, text.Position, text.Content);

    // A diagnostic adds no wait to the turn it describes (measured: 15-70 ms per request when awaited).
    // Captures run one at a time, in order, independent of the run's cancellation: what was sent was sent.
    // A message whose capture was dropped or failed stays uncompared, so the next request records it.
    private void Enqueue(Func<NpgsqlConnection, CancellationToken, Task> capture)
    {
        if (Interlocked.Increment(ref _pendingCaptures) > MaxPendingCaptures)
        {
            Interlocked.Decrement(ref _pendingCaptures);
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning("Context injection capture queue is full for run {RunId}", runId);
            return;
        }
        lock (_queueGate)
            _queue = _queue.ContinueWith(_ => RunCaptureAsync(capture), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task RunCaptureAsync(Func<NpgsqlConnection, CancellationToken, Task> capture)
    {
        using var deadline = new CancellationTokenSource(RecordDeadline);
        try
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, deadline.Token);
            var connection = ownerDb.Connection;
            await capture(connection, deadline.Token);
        }
        catch (Exception exception)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning("Context injection capture failed for run {RunId}: {FailureType}", runId, exception.GetType().Name);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingCaptures);
        }
    }

    /// <summary>Completes when everything captured so far has been recorded or given up on.</summary>
    internal Task DrainAsync()
    {
        lock (_queueGate) return _queue;
    }

    private async Task<Dictionary<Guid, string>> ReadTextAsync(NpgsqlConnection connection, string sql, Guid[] ids, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, string>();
        if (ids.Length == 0) return result;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result[reader.GetGuid(0)] = reader.GetString(1);
        return result;
    }

    private async Task<Guid?> ReadRunReplyAsync(NpgsqlConnection connection, string content, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id FROM messages WHERE owner_user_id=@owner AND run_id=@run AND role='assistant' AND content=@content
            ORDER BY run_sequence DESC LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("content", content);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private async Task<Guid?> ReadRunInputAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id FROM messages WHERE owner_user_id=@owner AND run_id=@run AND run_sequence=0;", connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("run", runId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }
}
