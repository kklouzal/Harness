using System.Globalization;
using Npgsql;

internal sealed record RuntimeSettings(
    int ReservedCompletionTokens,
    int ForegroundExecTimeoutSeconds,
    int BackgroundExecTimeoutSeconds,
    int InteractiveSessionLimit,
    int ArchiveSummaryTargetCharacters,
    int RecentSummaryTargetCharacters,
    long Revision,
    bool CompactionEnableThinking = false,
    bool CompactionPromptCaching = true,
    bool MemoryPromptCaching = true,
    bool SkillLearningPromptCaching = true,
    int DeviceCaptureRetentionDays = RuntimeSettingsDefaults.DefaultDeviceCaptureRetentionDays,
    bool TaskLedgerEnabled = true,
    int TaskLedgerMaximumContinuations = TaskLedgerStore.DefaultMaximumContinuations,
    int GoalMaximumFollowUps = ConversationGoals.DefaultMaximumFollowUps);

internal enum HarnessBackgroundPromptWorkload
{
    Compaction,
    Memory,
    SkillLearning
}

internal static class RuntimePromptCaching
{
    internal static HarnessPromptCaching For(RuntimeSettings settings, HarnessBackgroundPromptWorkload workload) =>
        (workload switch
        {
            HarnessBackgroundPromptWorkload.Compaction => settings.CompactionPromptCaching,
            HarnessBackgroundPromptWorkload.Memory => settings.MemoryPromptCaching,
            HarnessBackgroundPromptWorkload.SkillLearning => settings.SkillLearningPromptCaching,
            _ => throw new ArgumentOutOfRangeException(nameof(workload))
        })
            ? HarnessPromptCaching.PreferReuse
            : HarnessPromptCaching.NoReuse;
}

internal sealed record RuntimeSettingsDefaults(
    int ReservedCompletionTokens,
    int ForegroundExecTimeoutSeconds = 900,
    int BackgroundExecTimeoutSeconds = 3_600,
    int InteractiveSessionLimit = 3,
    int ArchiveSummaryTargetCharacters = 4_096,
    int RecentSummaryTargetCharacters = 8_192)
{
    // How long Harness keeps device captures and their previews (companion specification 16.4).
    internal const int DefaultDeviceCaptureRetentionDays = 7;
    internal const int MinimumDeviceCaptureRetentionDays = 1;
    internal const int MaximumDeviceCaptureRetentionDays = 365;
    internal const int MinimumReservedCompletionTokens = 1;
    internal const int MaximumReservedCompletionTokens = 131_072;
    internal const int DefaultReservedCompletionTokens = 4_096;
    internal const int MinimumExecTimeoutSeconds = 1;
    internal const int MaximumForegroundExecTimeoutSeconds = 86_400;
    internal const int MaximumBackgroundExecTimeoutSeconds = 604_800;
    internal const int DefaultForegroundExecTimeoutSeconds = 900;
    internal const int DefaultBackgroundExecTimeoutSeconds = 3_600;
    internal const int MinimumInteractiveSessionLimit = 1;
    internal const int MaximumInteractiveSessionLimit = 8;
    internal const int DefaultInteractiveSessionLimit = 3;
    internal const int MinimumSummaryTargetCharacters = 512;
    internal const int MaximumSummaryTargetCharacters = 32_768;
    internal const int DefaultArchiveSummaryTargetCharacters = 4_096;
    internal const int DefaultRecentSummaryTargetCharacters = 8_192;

    internal static RuntimeSettingsDefaults FromConfiguration(IConfiguration configuration)
    {
        // Retain the legacy key as the one-time durable-store seed during provider-registry migration.
        var value = configuration["LlamaCpp:ReservedCompletionTokens"]
            ?? DefaultReservedCompletionTokens.ToString(CultureInfo.InvariantCulture);
        if (!int.TryParse(value, out var reservedCompletionTokens)
            || !IsValidReservedCompletionTokens(reservedCompletionTokens))
        {
            throw new InvalidOperationException(
                "Configuration 'LlamaCpp:ReservedCompletionTokens' must be an integer from 1 to 131072.");
        }

        var archiveCharacters = ReadSummaryTargetCharacters(
            configuration,
            "Compaction:ArchiveSummaryTargetCharacters",
            DefaultArchiveSummaryTargetCharacters);
        var recentCharacters = ReadSummaryTargetCharacters(
            configuration,
            "Compaction:RecentSummaryTargetCharacters",
            DefaultRecentSummaryTargetCharacters);
        if (recentCharacters < archiveCharacters)
        {
            throw new InvalidOperationException(
                "Configuration 'Compaction:RecentSummaryTargetCharacters' must be greater than or equal to " +
                "'Compaction:ArchiveSummaryTargetCharacters'.");
        }

        return new RuntimeSettingsDefaults(
            reservedCompletionTokens,
            ArchiveSummaryTargetCharacters: archiveCharacters,
            RecentSummaryTargetCharacters: recentCharacters);
    }

    internal static bool IsValidReservedCompletionTokens(int value) =>
        value is >= MinimumReservedCompletionTokens and <= MaximumReservedCompletionTokens;

    internal static bool IsValidForegroundExecTimeoutSeconds(int value) =>
        value is >= MinimumExecTimeoutSeconds and <= MaximumForegroundExecTimeoutSeconds;

    internal static bool IsValidBackgroundExecTimeoutSeconds(int value) =>
        value is >= MinimumExecTimeoutSeconds and <= MaximumBackgroundExecTimeoutSeconds;

    internal static bool IsValidDeviceCaptureRetentionDays(int value) =>
        value is >= MinimumDeviceCaptureRetentionDays and <= MaximumDeviceCaptureRetentionDays;

    internal static bool IsValidTaskLedgerMaximumContinuations(int value) =>
        value is >= 0 and <= TaskLedgerStore.HighestMaximumContinuations;

    internal static bool IsValidGoalMaximumFollowUps(int value) =>
        value is >= 1 and <= ConversationGoals.HighestMaximumFollowUps;

    internal static bool IsValidInteractiveSessionLimit(int value) =>
        value is >= MinimumInteractiveSessionLimit and <= MaximumInteractiveSessionLimit;

    internal static bool IsValidSummaryTargetCharacters(int value) =>
        value is >= MinimumSummaryTargetCharacters and <= MaximumSummaryTargetCharacters;

    private static int ReadSummaryTargetCharacters(
        IConfiguration configuration,
        string key,
        int defaultValue)
    {
        var configured = configuration[key]
            ?? defaultValue.ToString(CultureInfo.InvariantCulture);
        if (!int.TryParse(configured, out var value) || !IsValidSummaryTargetCharacters(value))
        {
            throw new InvalidOperationException(
                $"Configuration '{key}' must be an integer from {MinimumSummaryTargetCharacters} " +
                $"to {MaximumSummaryTargetCharacters}.");
        }
        return value;
    }
}

internal interface IRuntimeSettingsAccessor
{
    Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default);
}

internal interface IRuntimeSettingsStore : IRuntimeSettingsAccessor
{
    Task<RuntimeSettings?> UpdateAsync(
        int reservedCompletionTokens,
        int foregroundExecTimeoutSeconds,
        int backgroundExecTimeoutSeconds,
        int interactiveSessionLimit,
        int archiveSummaryTargetCharacters,
        int recentSummaryTargetCharacters,
        long expectedRevision,
        CancellationToken cancellationToken = default,
        bool? compactionEnableThinking = null,
        bool? compactionPromptCaching = null,
        bool? memoryPromptCaching = null,
        bool? skillLearningPromptCaching = null,
        int? deviceCaptureRetentionDays = null,
        bool? taskLedgerEnabled = null,
        int? taskLedgerMaximumContinuations = null,
        int? goalMaximumFollowUps = null);
}

internal sealed class RuntimeSettingsStore(IConfiguration configuration) : IRuntimeSettingsStore
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // DatabaseInitializer seeds the single row before any reader starts, and nothing deletes it, so a read only reads.
    public async Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT reserved_completion_tokens, foreground_exec_timeout_seconds,
                   background_exec_timeout_seconds, interactive_session_limit,
                   archive_summary_target_characters,
                   recent_summary_target_characters, revision,
                   compaction_enable_thinking, compaction_prompt_caching,
                   memory_prompt_caching, skill_learning_prompt_caching, device_capture_retention_days,
                   task_ledger_enabled, task_ledger_maximum_continuations, goal_maximum_follow_ups
            FROM runtime_settings
            WHERE singleton = TRUE;
            """;

        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The runtime settings row is missing; database initialization seeds it.");
        }
        return Read(reader);
    }

    public async Task<RuntimeSettings?> UpdateAsync(
        int reservedCompletionTokens,
        int foregroundExecTimeoutSeconds,
        int backgroundExecTimeoutSeconds,
        int interactiveSessionLimit,
        int archiveSummaryTargetCharacters,
        int recentSummaryTargetCharacters,
        long expectedRevision,
        CancellationToken cancellationToken = default,
        bool? compactionEnableThinking = null,
        bool? compactionPromptCaching = null,
        bool? memoryPromptCaching = null,
        bool? skillLearningPromptCaching = null,
        int? deviceCaptureRetentionDays = null,
        bool? taskLedgerEnabled = null,
        int? taskLedgerMaximumContinuations = null,
        int? goalMaximumFollowUps = null)
    {
        if (deviceCaptureRetentionDays is { } retention && !RuntimeSettingsDefaults.IsValidDeviceCaptureRetentionDays(retention))
            throw new ArgumentOutOfRangeException(nameof(deviceCaptureRetentionDays));
        if (taskLedgerMaximumContinuations is { } continuations && !RuntimeSettingsDefaults.IsValidTaskLedgerMaximumContinuations(continuations))
            throw new ArgumentOutOfRangeException(nameof(taskLedgerMaximumContinuations));
        if (goalMaximumFollowUps is { } followUps && !RuntimeSettingsDefaults.IsValidGoalMaximumFollowUps(followUps))
            throw new ArgumentOutOfRangeException(nameof(goalMaximumFollowUps));
        ValidateReservedCompletionTokens(reservedCompletionTokens);
        ValidateForegroundExecTimeoutSeconds(foregroundExecTimeoutSeconds);
        ValidateBackgroundExecTimeoutSeconds(backgroundExecTimeoutSeconds);
        ValidateInteractiveSessionLimit(interactiveSessionLimit);
        ValidateSummaryTargetCharacters(archiveSummaryTargetCharacters);
        ValidateSummaryTargetCharacters(recentSummaryTargetCharacters);
        if (recentSummaryTargetCharacters < archiveSummaryTargetCharacters)
            throw new ArgumentException("The recent summary target must not be smaller than the archive target.");
        const string sql = """
            UPDATE runtime_settings
            SET reserved_completion_tokens = @reserved_completion_tokens,
                foreground_exec_timeout_seconds = @foreground_exec_timeout_seconds,
                background_exec_timeout_seconds = @background_exec_timeout_seconds,
                interactive_session_limit = @interactive_session_limit,
                archive_summary_target_characters = @archive_summary_target_characters,
                recent_summary_target_characters = @recent_summary_target_characters,
                compaction_enable_thinking = COALESCE(@compaction_enable_thinking, compaction_enable_thinking),
                compaction_prompt_caching = COALESCE(@compaction_prompt_caching, compaction_prompt_caching),
                memory_prompt_caching = COALESCE(@memory_prompt_caching, memory_prompt_caching),
                skill_learning_prompt_caching = COALESCE(@skill_learning_prompt_caching, skill_learning_prompt_caching),
                device_capture_retention_days = COALESCE(@device_capture_retention_days, device_capture_retention_days),
                task_ledger_enabled = COALESCE(@task_ledger_enabled, task_ledger_enabled),
                task_ledger_maximum_continuations = COALESCE(@task_ledger_maximum_continuations, task_ledger_maximum_continuations),
                goal_maximum_follow_ups = COALESCE(@goal_maximum_follow_ups, goal_maximum_follow_ups),
                revision = revision + 1,
                updated_at = clock_timestamp()
            WHERE singleton = TRUE AND revision = @expected_revision
            RETURNING reserved_completion_tokens, foreground_exec_timeout_seconds,
                      background_exec_timeout_seconds, interactive_session_limit,
                      archive_summary_target_characters,
                      recent_summary_target_characters, revision,
                   compaction_enable_thinking, compaction_prompt_caching,
                   memory_prompt_caching, skill_learning_prompt_caching, device_capture_retention_days,
                   task_ledger_enabled, task_ledger_maximum_continuations, goal_maximum_follow_ups;
            """;

        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("reserved_completion_tokens", reservedCompletionTokens);
        command.Parameters.AddWithValue("foreground_exec_timeout_seconds", foregroundExecTimeoutSeconds);
        command.Parameters.AddWithValue("background_exec_timeout_seconds", backgroundExecTimeoutSeconds);
        command.Parameters.AddWithValue("interactive_session_limit", interactiveSessionLimit);
        command.Parameters.AddWithValue("archive_summary_target_characters", archiveSummaryTargetCharacters);
        command.Parameters.AddWithValue("recent_summary_target_characters", recentSummaryTargetCharacters);
        command.Parameters.AddWithValue("expected_revision", expectedRevision);
        command.Parameters.Add("compaction_enable_thinking", NpgsqlTypes.NpgsqlDbType.Boolean).Value = (object?)compactionEnableThinking ?? DBNull.Value;
        command.Parameters.Add("compaction_prompt_caching", NpgsqlTypes.NpgsqlDbType.Boolean).Value = (object?)compactionPromptCaching ?? DBNull.Value;
        command.Parameters.Add("memory_prompt_caching", NpgsqlTypes.NpgsqlDbType.Boolean).Value = (object?)memoryPromptCaching ?? DBNull.Value;
        command.Parameters.Add("skill_learning_prompt_caching", NpgsqlTypes.NpgsqlDbType.Boolean).Value = (object?)skillLearningPromptCaching ?? DBNull.Value;
        command.Parameters.Add("device_capture_retention_days", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)deviceCaptureRetentionDays ?? DBNull.Value;
        command.Parameters.Add("task_ledger_enabled", NpgsqlTypes.NpgsqlDbType.Boolean).Value = (object?)taskLedgerEnabled ?? DBNull.Value;
        command.Parameters.Add("task_ledger_maximum_continuations", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)taskLedgerMaximumContinuations ?? DBNull.Value;
        command.Parameters.Add("goal_maximum_follow_ups", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)goalMaximumFollowUps ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Read(reader)
            : null;
    }

    internal static void ValidateReservedCompletionTokens(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidReservedCompletionTokens(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    internal static void ValidateForegroundExecTimeoutSeconds(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidForegroundExecTimeoutSeconds(value))
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    internal static void ValidateBackgroundExecTimeoutSeconds(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidBackgroundExecTimeoutSeconds(value))
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    internal static void ValidateInteractiveSessionLimit(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidInteractiveSessionLimit(value))
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    internal static void ValidateSummaryTargetCharacters(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidSummaryTargetCharacters(value))
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    private static RuntimeSettings Read(NpgsqlDataReader reader) => new(
        reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
        reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt64(6),
        reader.GetBoolean(7), reader.GetBoolean(8), reader.GetBoolean(9), reader.GetBoolean(10), reader.GetInt32(11),
        reader.GetBoolean(12), reader.GetInt32(13), reader.GetInt32(14));
}
