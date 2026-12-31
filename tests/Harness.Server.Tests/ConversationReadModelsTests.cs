using System.Data;
using System.Data.Common;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationReadModelsTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void RunDecoderPreservesOffsetsNullsAndWireFieldOrder(int offset)
    {
        var id = Guid.NewGuid(); var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var provider = Guid.NewGuid();
        object?[] row = [id, owner, conversation, "succeeded", Created, Created, null, "error",
            31L, 7L, 38L, 12L, null, null, provider, "Provider", "model", null, "step_limit", false];
        WithRow(Enumerable.Repeat<object?>("unused prefix", offset).Concat(row).ToArray(), reader =>
        {
            var result = global::RunResponse.Read(reader, offset);
            Assert.Equal(id, result.Id);
            Assert.Equal(owner, result.OwnerUserId);
            Assert.Equal(conversation, result.ConversationId);
            Assert.Equal(provider, result.ProviderId);
            Assert.Equal(Created, result.CreatedAt);
            Assert.Null(result.CompletedAt);
            Assert.Equal(31, result.PromptTokens);
            Assert.Equal(12, result.CachedPromptTokens);
            Assert.Null(result.ProviderMetrics);
            Assert.Null(result.CacheWritePromptTokens);
            Assert.Equal("step_limit", result.StopReason);
            Fields(result, "id", "ownerUserId", "conversationId", "status", "createdAt", "startedAt", "completedAt", "error",
                "promptTokens", "completionTokens", "totalTokens", "cachedPromptTokens", "cacheWritePromptTokens", "providerMetrics",
                "providerId", "providerName", "providerModel", "providerReasoningEffort", "stopReason");
            Assert.False(result.Wake);
        });
        // The wake flag is the column after the run's own; it is written only for a turn Harness started.
        row[^1] = true;
        WithRow(Enumerable.Repeat<object?>("unused prefix", offset).Concat(row).ToArray(), reader =>
        {
            var result = global::RunResponse.Read(reader, offset);
            Assert.True(result.Wake);
            using var wire = JsonDocument.Parse(JsonSerializer.Serialize(result, WebJson));
            Assert.True(wire.RootElement.EnumerateObject().Last().Value.GetBoolean());
            Assert.Equal("wake", wire.RootElement.EnumerateObject().Last().Name);
        });
    }

    internal static JsonElement ReadRecoveredProviderWait(Guid runId, Guid owner, Guid conversation, RunExecutionSettlement settlement)
    {
        const string pause = """
            {"since":"2026-01-02T03:04:05Z","resuming":true,"outageSince":null,"nextAttemptAt":null,
             "failure":null,"partialContent":null,"partialReasoning":null}
            """;
        JsonElement wire = default;
        WithRow([runId, owner, conversation, "running", Created, Created, null, null, null, null, null,
            null, null, null, Guid.NewGuid(), "Provider", "model", null, null, false, pause], reader =>
        {
            var run = global::RunResponse.Read(reader, settlement: settlement);
            wire = JsonSerializer.SerializeToElement(run, WebJson).GetProperty("providerWait");
        });
        return wire;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunMetricsRehydrateSparseStorageAndKeepCallProvenanceOnTheWebWire(bool legacy)
    {
        var metrics = legacy ? new HarnessProviderMetrics(GenerationMilliseconds: 25)
            : new HarnessProviderMetrics(InputTokens: 100, CachedInputTokens: 20, OutputTokens: 40,
                InputProcessingMilliseconds: 400, GenerationMilliseconds: 2000,
                OutputTokensPerSecond: 19, ClientTimeToFirstTokenMilliseconds: 25,
                DerivedInputTokensPerSecond: 200, DerivedOutputTokensPerSecond: 20);
        var stored = ProviderTelemetryContract.SerializeMetrics(metrics);
        WithRow([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "succeeded", Created, Created, Created,
            null, 100000L, 90000L, 190000L, 50000L, null, stored, Guid.NewGuid(), "Provider", "model", null, null, false], reader =>
        {
            var result = global::RunResponse.Read(reader);
            Assert.Equal(metrics, result.ProviderMetrics);
            Assert.Equal(100000, result.PromptTokens);
            using var wire = JsonDocument.Parse(JsonSerializer.Serialize(result, WebJson));
            var latest = wire.RootElement.GetProperty("providerMetrics");
            Assert.Equal(legacy ? JsonValueKind.Null : JsonValueKind.Number,
                latest.GetProperty("clientTimeToFirstTokenMilliseconds").ValueKind);
            if (!legacy)
            {
                Assert.Equal(100, latest.GetProperty("inputTokens").GetInt64());
                Assert.Equal(20, latest.GetProperty("cachedInputTokens").GetInt64());
                Assert.Equal(40, latest.GetProperty("outputTokens").GetInt64());
                Assert.Equal(19, latest.GetProperty("outputTokensPerSecond").GetDouble());
                Assert.Equal(200, latest.GetProperty("derivedInputTokensPerSecond").GetDouble());
                Assert.Equal(20, latest.GetProperty("derivedOutputTokensPerSecond").GetDouble());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, latest.GetProperty("derivedInputTokensPerSecond").ValueKind);
                Assert.Equal(JsonValueKind.Null, latest.GetProperty("derivedOutputTokensPerSecond").ValueKind);
            }
        });
    }

    [Fact]
    public void MessageAndReasoningDecodersKeepCompletionUsageAndEmptyAttachmentList()
    {
        var id = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        WithRow([id, conversation, null, null, "user", "text 😀", Created, null, false, null, null], reader =>
        {
            var result = global::MessageResponse.Read(reader);
            Assert.Equal(id, result.Id);
            Assert.Null(result.RunId);
            Assert.Null(result.RunSequence);
            Assert.Null(result.CompletionTokens);
            Assert.Equal("text 😀", result.Content);
            Assert.Empty(result.Attachments);
            Fields(result, "id", "conversationId", "runId", "runSequence", "role", "content", "createdAt", "attachments", "completionTokens");
        });
        WithRow([id, conversation, run, 4, "assistant", "answer", Created, 17L, true, null, null], reader =>
        {
            var result = global::MessageResponse.Read(reader);
            Assert.Equal(run, result.RunId);
            Assert.Equal(4, result.RunSequence);
            Assert.Equal(17, result.CompletionTokens);
            // Only rows a rewind hid carry the flag, after the row's own fields.
            Assert.True(result.Rewound);
            Fields(result, "id", "conversationId", "runId", "runSequence", "role", "content", "createdAt", "attachments",
                "completionTokens", "rewound");
        });
        WithRow([id, conversation, run, 2, "reasoning", Created, false], reader =>
        {
            var result = global::ReasoningMessageResponse.Read(reader);
            Assert.Equal(run, result.RunId);
            Assert.Equal(2, result.RunSequence);
            Fields(result, "id", "conversationId", "runId", "runSequence", "content", "createdAt");
        });
        WithRow([id, conversation, run, 2, 9, Created, true], reader =>
        {
            var result = global::ReasoningMessageMetadataResponse.Read(reader);
            Assert.True(result.Rewound);
            Fields(result, "id", "conversationId", "runId", "runSequence", "contentBytes", "createdAt", "rewound");
        });
    }

    [Theory]
    [InlineData("succeeded", true)]
    [InlineData("running", false)]
    [InlineData("execution_failed", false)]
    public void ToolDecoderKeepsTheExistingQuestionProjectionWithoutExposingArguments(string status, bool hasQuestion)
    {
        var id = Guid.NewGuid();
        WithRow([id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2, 5, "call-id", null,
            AskUserTool.Name, "{\"prompt\":\"Choose?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}",
            null, status, "stdout", "stderr", null, null, Created, null, null, false, null], reader =>
        {
            var result = global::ToolExecutionResponse.Read(reader);
            Assert.Equal(id, result.Id);
            Assert.Equal(hasQuestion ? 1 : null, result.Questions?.Count);
            Assert.Null(result.Command);
            Assert.Null(result.ProviderTurnId);
            Assert.Equal("stderr", result.Stderr);
            string[] fields = ["id", "ownerUserId", "agentId", "conversationId", "runId", "sequence", "runSequence",
                "providerCallId", "providerTurnId", "providerToolName", "command", "status", "stdout", "stderr", "error",
                "exitCode", "requestedAt", "startedAt", "completedAt"];
            Fields(result, hasQuestion ? [.. fields, "questions"] : fields);
        });
    }

    [Fact]
    public void ToolDecoderShowsHowACommandStandsThatMovedToTheBackground()
    {
        WithRow([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2, 5, "call-id", null,
            ExecTool.Name, "{}", "make", "succeeded", "receipt", "", null, 0, Created, Created, Created, false,
            """{"Status": "failed", "ExitCode": 2, "CompletedAt": "2026-12-29T23:00:01.5+00:00"}"""], reader =>
        {
            var result = global::ToolExecutionResponse.Read(reader);
            Assert.Equal(("succeeded", "receipt"), (result.Status, result.Stdout));
            Assert.Equal(new MovedCommandResponse("failed", 2, new DateTime(2026, 12, 29, 23, 0, 1, 500, DateTimeKind.Utc)), result.Background);
        });
    }

    [Fact]
    public void CompactionDecoderKeepsExplicitUsageUnitsAndActiveFlag()
    {
        var id = Guid.NewGuid(); var conversation = Guid.NewGuid(); var cutoff = Guid.NewGuid();
        WithRow([id, conversation, null, null, "succeeded", "message", cutoff, 6L, 140L, 70L,
            null, 80L, 1000L, "tokens", 13, null, Created, Created, "Provider", "Model", true], reader =>
        {
            var result = global::ConversationCompactionResponse.Read(reader);
            Assert.Equal(id, result.Id);
            Assert.Equal(cutoff, result.CutoffSourceId);
            Assert.Equal(140, result.SourceUsage);
            Assert.Equal(70, result.OutputUsage);
            Assert.Null(result.ContextUsageBefore);
            Assert.Equal("tokens", result.ContextUsageUnit);
            Assert.Equal(13, result.SummaryBytes);
            Assert.True(result.Active);
            Fields(result, "id", "conversationId", "parentCompactionId", "triggerRunId", "status", "cutoffKind", "cutoffSourceId",
                "sourceUnitCount", "sourceUsage", "outputUsage", "contextUsageBefore", "contextUsageAfter", "contextUsageMaximum",
                "contextUsageUnit", "summaryBytes", "error", "createdAt", "completedAt", "providerName", "providerModel", "active");
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AttachmentIndexDecoderPreservesBinaryPrefixAndOffset(int offset)
    {
        byte[] bytes = [0xf0, 0x9f, 0x98];
        object?[] row = ["name", "file", "text/plain", 100L, "hash", bytes, true];
        WithRow(Enumerable.Repeat<object?>(Guid.NewGuid(), offset).Concat(row).ToArray(), reader =>
        {
            var result = AttachmentIndexSource.Read(reader, offset);
            Assert.Equal("name", result.FileName);
            Assert.Equal(100, result.ByteLength);
            Assert.Equal(bytes, result.TextPrefix);
            Assert.True(result.TextPrefixTruncated);
        });
        WithRow(["binary", "file", null, 0L, "hash", null, false], reader =>
        {
            var result = AttachmentIndexSource.Read(reader);
            Assert.Null(result.MediaType);
            Assert.Null(result.TextPrefix);
            Assert.False(result.TextPrefixTruncated);
        });
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(2, "image/png", true)]
    [InlineData(5, "application/octet-stream", false)]
    public void AttachmentMetadataReaderKeepsOffsetNullabilityAndPreviewPolicy(
        int offset, string? mediaType, bool previewable)
    {
        var id = Guid.NewGuid();
        var kind = mediaType == "image/png" ? "image" : "file";
        var tool = offset == 2 ? Guid.NewGuid() : (Guid?)null;
        object?[] row = [id, "image.png", kind, mediaType, 12L, "source-hash", "incoming/image.png", Created, tool];
        WithRow(Enumerable.Repeat<object?>("unused", offset).Concat(row).ToArray(), reader =>
        {
            var attachment = AttachmentMetadata.Read(reader, offset);
            Assert.Equal(id, attachment.Id);
            Assert.Equal(mediaType, attachment.MediaType);
            Assert.Equal(previewable, attachment.Previewable);
            Assert.Equal(12, attachment.ByteLength);
            Assert.Equal("source-hash", attachment.Sha256);
            Assert.Equal("incoming/image.png", attachment.WorkspacePath);
            Assert.Equal(Created, attachment.CreatedAt);
            Assert.Equal(tool, attachment.SourceToolExecutionId);
            Fields(attachment, "id", "fileName", "kind", "mediaType", "previewable", "byteLength",
                "sha256", "workspacePath", "createdAt", "sourceToolExecutionId");
        });
    }

    [Fact]
    public async Task GroupedAttachmentReaderPreservesRowOrderAndCallerOwnedResultSets()
    {
        var firstMessage = Guid.NewGuid(); var secondMessage = Guid.NewGuid();
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var third = Guid.NewGuid();
        using var table = new DataTable();
        for (var index = 0; index < 10; index++) table.Columns.Add($"column{index}", typeof(object));
        table.Rows.Add(firstMessage, first, "one.png", "file", "image/png", 1L, "hash1", "one.png", Created, DBNull.Value);
        table.Rows.Add(secondMessage, second, "two.bin", "file", DBNull.Value, 2L, "hash2", "two.bin", Created, DBNull.Value);
        table.Rows.Add(firstMessage, third, "three.txt", "file", "text/plain", 3L, "hash3", "three.txt", Created, DBNull.Value);
        using var following = new DataTable(); following.Columns.Add("marker", typeof(string));
        following.Rows.Add("caller-owned next result");
        using var reader = new DataTableReader([table, following]);
        var grouped = await AttachmentMetadata.ReadByMessageAsync(reader, TestContext.Current.CancellationToken);
        Assert.Equal(2, grouped.Count);
        Assert.Equal(new[] { first, third }, grouped[firstMessage].Select(item => item.Id));
        Assert.Equal(second, Assert.Single(grouped[secondMessage]).Id);
        Assert.Null(grouped[secondMessage][0].MediaType);
        Assert.False(reader.IsClosed);
        Assert.True(await reader.NextResultAsync(TestContext.Current.CancellationToken));
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("caller-owned next result", reader.GetString(0));
    }

    [Fact]
    public async Task EmptyGroupedAttachmentSetIsEmptyWithoutAdvancingOrClosingReader()
    {
        using var table = new DataTable(); table.Columns.Add("message_id", typeof(Guid));
        using var reader = table.CreateDataReader();
        Assert.Empty(await AttachmentMetadata.ReadByMessageAsync(reader, TestContext.Current.CancellationToken));
        Assert.False(reader.IsClosed);
    }

    [Fact]
    public async Task GroupedAttachmentReadPropagatesCancellationWithoutClosingCallerReader()
    {
        using var table = new DataTable(); table.Columns.Add("message_id", typeof(Guid));
        using var reader = table.CreateDataReader();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AttachmentMetadata.ReadByMessageAsync(reader, cancelled.Token));
        Assert.False(reader.IsClosed);
    }

    private static void WithRow(object?[] values, Action<DbDataReader> inspect)
    {
        using var table = new DataTable();
        for (var index = 0; index < values.Length; index++) table.Columns.Add($"column{index}", typeof(object));
        table.Rows.Add(values.Select(value => value ?? DBNull.Value).ToArray());
        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        inspect(reader);
        Assert.False(reader.Read());
    }

    private static void Fields<T>(T value, params string[] expected)
    {
        var element = JsonSerializer.SerializeToElement(value, WebJson);
        Assert.Equal(expected, element.EnumerateObject().Select(property => property.Name));
    }
}
