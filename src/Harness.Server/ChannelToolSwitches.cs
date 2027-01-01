using Npgsql;

/// <summary>
/// Per-binding tool switches (docs/design/ssh-implementation.md section 7). An Administrator switches built-in tools
/// off for one Cloak binding. Harness stores the tools that are off, so a tool added later starts on. A run takes
/// the set at claim. A subagent child takes its parent run's set, so delegating cannot reach a switched-off tool.
/// The catalog leaves those tools out, and the <see cref="ChannelToolsPolicy"/> refuses them at dispatch, because
/// name resolution falls back to every known tool.
/// </summary>
internal static class ChannelToolSwitches
{
    internal const int MaximumDisabled = 128;

    internal const string SchemaSql = """
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS disabled_tools text[] NOT NULL DEFAULT '{}';
        DO $channel_tools$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_disabled_tools_bound
                CHECK (cardinality(disabled_tools) <= 128);
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $channel_tools$;
        -- Null until claimed; a resumed or recovered run keeps its own set.
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS disabled_tools text[];

        CREATE OR REPLACE FUNCTION harness_run_disabled_tools(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE plpgsql STABLE AS $body$
        DECLARE
            result text[];
        BEGIN
            SELECT parent.disabled_tools INTO result
            FROM subagent_tasks task JOIN runs parent ON parent.id = task.parent_run_id
            WHERE task.child_conversation_id = p_conversation AND task.owner_user_id = p_owner
            ORDER BY task.created_at DESC, task.id DESC LIMIT 1;
            IF FOUND THEN RETURN COALESCE(result, '{}'); END IF;
            SELECT b.disabled_tools INTO result FROM channel_bindings b
            WHERE b.conversation_id = p_conversation AND b.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            SELECT b.disabled_tools INTO result FROM channel_binding_subconversations sc
            JOIN channel_bindings b ON b.id = sc.binding_id AND b.owner_user_id = sc.owner_user_id
            WHERE sc.conversation_id = p_conversation AND sc.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            RETURN '{}';
        END $body$;
        """;

    /// <summary>The run's set, else the conversation's latest claimed run's, else what a claim would take now.</summary>
    internal static async Task<IReadOnlySet<string>> ReadSnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid conversation, Guid? runId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(
                (SELECT r.disabled_tools FROM runs r WHERE r.id=@run AND r.owner_user_id=@owner),
                (SELECT r.disabled_tools FROM runs r
                 WHERE r.owner_user_id=@owner AND r.conversation_id=@conversation AND r.disabled_tools IS NOT NULL
                 ORDER BY r.created_at DESC, r.id DESC LIMIT 1),
                (SELECT voice.disabled_tools || 'ledger'::text FROM esphome_voice_devices voice
                 WHERE voice.owner_user_id=@owner AND voice.conversation_id=@conversation AND NOT voice.needs_private_conversation),
                harness_run_tool_exclusions(@owner,@conversation))
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.Add("run", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)runId ?? DBNull.Value;
        return await command.ExecuteScalarAsync(cancellationToken) is string[] names ? Set(names) : Empty;
    }

    internal static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.Ordinal);

    internal static IReadOnlySet<string> Set(IEnumerable<string>? names) =>
        names is null ? Empty : new HashSet<string>(names, StringComparer.Ordinal);

    internal static IReadOnlyList<HarnessToolDefinition> Without(IReadOnlyList<HarnessToolDefinition> tools, IReadOnlySet<string> disabled) =>
        disabled.Count == 0 ? tools : Array.AsReadOnly(tools.Where(tool => !disabled.Contains(tool.Name))
            // Without the ledger there are no parts to name.
            .Select(tool => ReferenceEquals(tool, SubagentTools.LedgerSubagentDefinition) && disabled.Contains(TaskLedgerTool.Name)
                ? SubagentTools.CodingSubagentDefinition : tool).ToArray());

    /// <summary>
    /// The tools an Administrator can switch, each with a group and short label for the binding editor. Every known
    /// built-in tool has an entry, and a test keeps the two lists equal.
    /// </summary>
    internal static readonly IReadOnlyList<(string Name, string Group, string Label)> Catalog = BuildCatalog();

    private static IReadOnlyList<(string, string, string)> BuildCatalog()
    {
        (string, string, string)[] entries =
        [
            (ExecTool.Name, "Commands", "Run commands"),
            (ExecInteractiveTool.Name, "Commands", "Interactive terminal sessions"),
            (ExecStatusTool.Name, "Commands", "Background job status"),
            (ExecHistoryTool.Name, "Commands", "Command history"),
            (ExecCancelTool.Name, "Commands", "Cancel background jobs"),
            (FileTools.ListName, "Files", "List files"),
            (FileTools.SearchName, "Files", "Search files"),
            (FileTools.ReadName, "Files", "Read files"),
            (FileTools.EditName, "Files", "Edit files"),
            (FileTools.CreateName, "Files", "Create files"),
            (AttachFileTool.Name, "Files", "Attach files to replies"),
            (WebSearchTool.Name, "Web", "Web search"),
            (WebFetchTool.Name, "Web", "Read web pages"),
            (EbayTool.Name, "Web", "eBay search"),
            (PlaywrightPageTool.Name, "Web", "Browser: open pages"),
            (PlaywrightPageTool.ActName, "Web", "Browser: act on pages"),
            (PlaywrightPageTool.InspectName, "Web", "Browser: inspect pages"),
            (TextToSpeechTool.Name, "Media", "Text to speech"),
            (ImageGenerateTool.Name, "Media", "Generate images"),
            (ImageEditTool.Name, "Media", "Edit images"),
            (ImageUpscaleTool.Name, "Media", "Enlarge images"),
            (VideoGenerateTool.Name, "Media", "Generate videos"),
            (GenerateAudioTool.Name, "Media", "Generate music and sound effects"),
            (MediaViewTool.Name, "Media", "View images and video"),
            (MemoryTools.SearchName, "Memory", "Search memory"),
            (MemoryTools.GetName, "Memory", "Read memory"),
            (MemoryTools.ListName, "Memory", "List memory"),
            (MemoryTools.EditName, "Memory", "Edit memory"),
            (SkillLookupTool.Name, "Memory", "Look up skills"),
            (SkillSaveTool.Name, "Memory", "Save skills"),
            (CronTools.ListName, "Schedules", "List scheduled jobs"),
            (CronTools.EditName, "Schedules", "Create and edit scheduled jobs"),
            (YieldUntilTool.Name, "Schedules", "Continue later"),
            (ContextTools.StatusName, "Conversation", "Context status"),
            (ContextTools.CompactName, "Conversation", "Compact context"),
            (AskUserTool.Name, "Conversation", "Ask the user"),
            (TaskLedgerTool.Name, "Conversation", "Task ledger"),
            (SshTool.Name, "Devices", "SSH hosts"),
        ];
        var all = entries.ToList();
        // A channel's conversation is a root: subagent alone delegates, messages and waits there (team is a member's tool).
        all.Add((SubagentTools.SubagentName, "Subagents", Humanize(SubagentTools.SubagentName)));
        foreach (var tool in NodeTools.DeviceDefinitions) all.Add((tool.Name, "Devices", Humanize(tool.Name)));
        foreach (var tool in CloakTools.Definitions.Concat(CloakTools.VoiceDefinitions)) all.Add((tool.Name, "Cloak", Humanize(tool.Name)));
        foreach (var tool in GitTools.Definitions) all.Add((tool.Name, "Coding", Humanize(tool.Name)));
        foreach (var tool in LanguageTools.Definitions) all.Add((tool.Name, "Coding", Humanize(tool.Name)));
        return all.DistinctBy(entry => entry.Item1).ToArray();
    }

    private static string Humanize(string name)
    {
        var words = name.Replace('_', ' ');
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    internal static IReadOnlySet<string> Names { get; } = new HashSet<string>(Catalog.Select(entry => entry.Name), StringComparer.Ordinal);

    /// <summary>Validated and de-duplicated, in catalog order; null input means none.</summary>
    internal static string[] Normalize(IReadOnlyList<string>? names, out string? error)
    {
        error = null;
        if (names is null) return [];
        // A loop, not FirstOrDefault: a null entry would be indistinguishable from "none found" and slip through.
        foreach (var name in names)
        {
            if (name is not null && Names.Contains(name)) continue;
            error = $"'{(name is { Length: <= 64 } ? name : "?")}' is not a tool that can be switched off.";
            return [];
        }
        var set = names.ToHashSet(StringComparer.Ordinal);
        return Catalog.Select(entry => entry.Name).Where(set.Contains).ToArray();
    }
}

/// <summary>
/// Refuses a call to a tool switched off for the run's channel binding (section 7), or a memory retrieval tool of a
/// multi-user conversation (<see cref="MultiUserMemoryLookups"/>): the run's claim-time set.
/// </summary>
internal sealed class ChannelToolsPolicy : IToolCallPolicy
{
    internal const string PolicyName = "channel_tools";

    public string Name => PolicyName;

    public ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
        CancellationToken cancellationToken) => ValueTask.FromResult(Evaluate(subject, operation));

    internal static ToolPolicyDecision Evaluate(ToolPolicySubject subject, ToolPolicyOperation operation)
    {
        if (subject.DisabledTools is not { Count: > 0 } disabled || !disabled.Contains(operation.ToolName)) return ToolPolicyDecision.Allowed;
        // A retrieval tool may be off because the channel is multi-user (MultiUserMemoryLookups), not only by a switch.
        // The ledger may be off for the whole instance (harness_run_tool_exclusions).
        var error = operation.ToolName == TaskLedgerTool.Name
            ? $"{operation.ToolName} was not run: the task ledger is off here. Go on without it."
            : MultiUserMemoryLookups.IsRetrieval(operation.ToolName)
            ? $"{operation.ToolName} was not run: memory lookups are off in this channel. Answer without the agent's memory, or tell the user it is unavailable here."
            : $"{operation.ToolName} was not run: an Administrator switched it off for this channel. Use another tool, or tell the user it is unavailable here.";
        return new(new(PolicyName, error, ModelInputJson.Serialize(new { status = "refused", error, policy = PolicyName })));
    }
}
