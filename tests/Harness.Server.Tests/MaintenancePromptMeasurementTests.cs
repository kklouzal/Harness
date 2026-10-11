using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MaintenancePromptMeasurementTests
{
    [Fact]
    public async Task AllFragmentShapesUseTheSameRealUserEnvelopeAndKeepToolIdentity()
    {
        List<IReadOnlyList<HarnessMessage>> submitted = [];
        Task<int> Count(IReadOnlyList<HarnessMessage> window)
        {
            Assert.Contains(window, message => message.Kind == HarnessMessageKind.User);
            HarnessTranscript.Validate(window);
            submitted.Add(window.ToArray());
            return Task.FromResult(11 + window.Sum(message => Encoding.UTF8.GetByteCount(message.Content ?? "")
                + message.ToolCalls.Sum(call => call.ArgumentsJson.Length + call.Name.Length)));
        }
        var measurement = await MaintenancePromptMeasurement.CreateAsync(
            [HarnessMessage.User("long real user query"), HarnessMessage.User("real")], Count);
        IReadOnlyList<HarnessMessage>[] fragments =
        [
            [],
            [HarnessMessage.Instruction("instructions")],
            [HarnessMessage.Instruction(""), HarnessMessage.Assistant("answer")],
            [HarnessMessage.Instruction(""), HarnessMessage.Assistant(null,
                [new HarnessToolCall("call-a", "lookup", "{\"value\":1}")]),
                HarnessMessage.ToolResult("call-a", "result")],
            [HarnessMessage.Instruction(""), HarnessMessage.User("another real query"), HarnessMessage.Assistant("reply")]
        ];
        foreach (var fragment in fragments)
            Assert.True(await measurement.WeightAsync(fragment) >= 0);

        Assert.Equal(fragments.Length + 1, submitted.Count);
        Assert.All(submitted, window => Assert.Equal("real", window[1].Content));
        var toolWindow = submitted[4];
        var call = Assert.Single(toolWindow[2].ToolCalls);
        Assert.Equal("call-a", call.CallId);
        Assert.Equal("lookup", call.Name);
        Assert.Equal("{\"value\":1}", call.ArgumentsJson);
        Assert.Equal("call-a", toolWindow[3].ToolCallId);
        Assert.Equal("result", toolWindow[3].Content);
    }

    [Fact]
    public async Task AnchorSelectionIsUtf8BoundedAndStableAtEqualSize()
    {
        IReadOnlyList<HarnessMessage>? baseline = null;
        _ = await MaintenancePromptMeasurement.CreateAsync(
            [HarnessMessage.User("🦊"), HarnessMessage.User("abc"), HarnessMessage.User("xyz")],
            window => { baseline = window; return Task.FromResult(10); });
        Assert.Equal("abc", baseline![1].Content);
    }

    [Fact]
    public async Task MissingUserFailsWithoutSendingInventedQuery()
    {
        var requests = 0;
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            MaintenancePromptMeasurement.CreateAsync([HarnessMessage.Instruction("private fragment")],
                _ => { requests++; return Task.FromResult(1); }));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task TensorFoldAnchorSkipsProtocolWrapperAndMatchesNativeQueryGuard()
    {
        const string real = "A sufficiently long real query which must win over a short protocol wrapper.";
        IReadOnlyList<HarnessMessage>? baseline = null;
        Task<int> NativeCount(IReadOnlyList<HarnessMessage> messages)
        {
            // Independent served-template rule: no Trim or generic XML guessing.
            Assert.Contains(messages, message => message.Kind == HarnessMessageKind.User
                && !(message.Content!.StartsWith("<tool_response>", StringComparison.Ordinal)
                    && message.Content.EndsWith("</tool_response>", StringComparison.Ordinal)));
            baseline ??= messages;
            return Task.FromResult(messages.Sum(message => message.Content?.Length ?? 0) + 1);
        }
        var measurement = await MaintenancePromptMeasurement.CreateAsync(
            [HarnessMessage.User("<tool_response>x</tool_response>"), HarnessMessage.User(real)],
            NativeCount, ProviderTypes.TensorFold);
        Assert.Equal(real, baseline![1].Content);
        Assert.True(await measurement.WeightAsync([HarnessMessage.Assistant("answer")]) > 0);
    }

    [Fact]
    public async Task TensorFoldAllProtocolUsersFailPreciselyWithoutProbeRetries()
    {
        var requests = 0;
        var error = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            MaintenancePromptMeasurement.CreateAsync([HarnessMessage.User("<tool_response>x</tool_response>")],
                _ => { requests++; return Task.FromResult(1); }, ProviderTypes.TensorFold));
        Assert.Equal(MaintenancePromptMeasurement.MissingQueryDiagnostic, error.Message);
        Assert.Equal(0, requests);
        Assert.Contains("tool-response wrappers", ConversationMaintenanceFailures.Diagnostic(error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonTensorFoldQueryContractIsNotRestrictedByTensorFoldWrapperRule()
    {
        const string text = "<tool_response>x</tool_response>";
        IReadOnlyList<HarnessMessage>? baseline = null;
        _ = await MaintenancePromptMeasurement.CreateAsync([HarnessMessage.User(text)],
            messages => { baseline = messages; return Task.FromResult(1); }, ProviderTypes.LlamaCpp);
        Assert.Equal(text, baseline![1].Content);
    }

    [Fact]
    public async Task ArchivalWeightsNeverMaterializeOversizedWholeHistory()
    {
        var source = new[] { HarnessMessage.User("real") }
            .Concat(Enumerable.Range(0, 64).Select(_ => HarnessMessage.Assistant(new string('x', 140_000)))).ToArray();
        var submitted = 0;
        Task<int> Count(IReadOnlyList<HarnessMessage> window)
        {
            HarnessTranscript.Validate(window);
            var bytes = HarnessTranscript.MeasureUtf8(window);
            Assert.True(bytes < HarnessProviderLimits.MaxConversationContextContentBytes);
            submitted++;
            return Task.FromResult(bytes);
        }
        var measurement = await MaintenancePromptMeasurement.CreateAsync(source, Count);
        foreach (var message in source)
            _ = await measurement.WeightAsync([HarnessMessage.Instruction(""), message]);
        Assert.Equal(source.Length + 1, submitted);
        Assert.True(source.Sum(message => Encoding.UTF8.GetByteCount(message.Content!))
            > HarnessProviderLimits.MaxConversationContextContentBytes);
    }

    [Fact]
    public async Task RawAndSummaryPairsShareEnvelopeAndNativeCountsDriveSavings()
    {
        List<IReadOnlyList<HarnessMessage>> windows = [];
        Task<int> Count(IReadOnlyList<HarnessMessage> window)
        {
            windows.Add(window);
            return Task.FromResult(20 + window.Sum(message => message.Content?.Length ?? 0));
        }
        var measurement = await MaintenancePromptMeasurement.CreateAsync([HarnessMessage.User("real")], Count);
        var call = HarnessMessage.Assistant(null, [new HarnessToolCall("pair", "exec", "{}")]);
        var raw = await measurement.WeightAsync([HarnessMessage.Instruction(""), call,
            HarnessMessage.ToolResult("pair", new string('r', 100))]);
        var summary = await measurement.WeightAsync([HarnessMessage.Instruction(""), call,
            HarnessMessage.ToolResult("pair", "summary")]);
        Assert.True(ToolPairCompactionMaintenance.ProvidesUsefulSavings(raw, summary));
        Assert.Equal(windows[1][0].Kind, windows[2][0].Kind);
        Assert.Equal(windows[1][0].Content, windows[2][0].Content);
        Assert.Same(windows[1][1], windows[2][1]);
        Assert.Same(call, windows[1][2]);
        Assert.Same(call, windows[2][2]);
        Assert.Equal(100, raw);
        Assert.Equal(7, summary);
    }

    [Fact]
    public async Task NativeOverheadReductionIsZeroWeightNotFabricatedCount()
    {
        var calls = 0;
        var measurement = await MaintenancePromptMeasurement.CreateAsync([HarnessMessage.User("real")],
            _ => Task.FromResult(++calls == 1 ? 20 : 15));
        Assert.Equal(20, measurement.BaseWindowTokens);
        Assert.Equal(0, await measurement.WeightAsync([HarnessMessage.Assistant("small")]));
    }

    [Fact]
    public async Task CancellationIsCheckedBeforeAndAfterAnIgnoringCounter()
    {
        using var before = new CancellationTokenSource();
        before.Cancel();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MaintenancePromptMeasurement.CreateAsync(
            [HarnessMessage.User("real")], _ => { calls++; return Task.FromResult(10); },
            cancellationToken: before.Token));
        Assert.Equal(0, calls);
        using var during = new CancellationTokenSource();
        var measurement = await MaintenancePromptMeasurement.CreateAsync([HarnessMessage.User("real")],
            _ => { if (++calls == 2) during.Cancel(); return Task.FromResult(10); }, cancellationToken: during.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measurement.WeightAsync([HarnessMessage.Assistant("answer")]));
        Assert.Equal(2, calls);
    }
}
