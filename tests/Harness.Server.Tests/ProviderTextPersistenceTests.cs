using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderTextPersistenceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void InvalidTextCannotCrossAnyPersistedProviderBoundary(int invalidCharacter)
    {
        var text = "before" + (char)invalidCharacter + "after";
        Assert.False(ProviderResultContract.ValidText(text, 100));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateToolCall(
            new HarnessToolCall(text, "exec", "{}")));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateToolCall(
            new HarnessToolCall("call", text, "{}")));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateToolCall(
            new HarnessToolCall("call", "exec", text)));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateToolCallStart(
            new HarnessToolCallStart("call", text)));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateTextCompletion(
            new HarnessTextCompletion(text, HarnessFinishReason.Completed, null), 100));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateOrderedOutput([
            new HarnessOutputItem(false, text)]));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateOrderedOutput([
            new HarnessOutputItem(true, text)]));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidatePartialTurn(
            new HarnessPartialTurn(text, null)));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidatePartialTurn(
            new HarnessPartialTurn(null, text)));
        var accumulated = 4;
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.AccumulateStreamingDelta(
            ref accumulated, text, 100, "assistant"));
        Assert.Equal(4, accumulated);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void NativeAccumulatorRejectsInvalidTextBeforeChangingTheAcceptedPrefix(int invalidCharacter)
    {
        var text = "broken" + (char)invalidCharacter;
        var content = new StringBuilder("accepted");
        Assert.Throws<CodexAppServerProtocolException>(() => CodexAppServerRuntime.AppendBoundedContent(
            content, text, 8, 100, "assistant"));
        Assert.Equal("accepted", content.ToString());
        Assert.Throws<CodexAppServerProtocolException>(() => CodexAppServerRuntime.ReplaceBoundedContent(
            content, text, 100, "assistant"));
        Assert.Equal("accepted", content.ToString());
        Assert.Throws<CodexAppServerProtocolException>(() => CodexAppServerRuntime.ReplaceBoundedSuffix(
            content, 3, 3, text, 100, "assistant"));
        Assert.Equal("accepted", content.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void FinalTurnTextIsCheckedBeforePersistence(int invalidCharacter)
    {
        var text = "broken" + (char)invalidCharacter;
        var baseline = new HarnessTurnResult(null, null, "valid", null, [],
            new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
        foreach (var invalid in new[]
        {
            baseline with { AssistantContent = text },
            baseline with { ReasoningContent = text },
            baseline with { ContinuationId = text },
            baseline with { NativeTurnId = text }
        })
            Assert.Throws<ProviderProtocolException>(() => RunWorker.ValidateProviderTurnResult(
                invalid, "Test", allowDeferredToolCalls: true, allowNativeIds: true, allowOrderedOutput: true));
        RunWorker.ValidateProviderTurnResult(baseline, "Test",
            allowDeferredToolCalls: true, allowNativeIds: true, allowOrderedOutput: true);
    }

    [Fact]
    public void ValidTextAndEscapedArgumentsKeepTheirExactBytes()
    {
        const string text = "hello 😀\r\n\t世界";
        var bytes = Encoding.UTF8.GetByteCount(text);
        var accumulator = new StringBuilder();
        Assert.Equal(bytes, CodexAppServerRuntime.AppendBoundedContent(accumulator, text, 0, 100, "assistant"));
        Assert.Equal(text, accumulator.ToString());
        Assert.Equal(text, ProviderResultContract.ValidateTextCompletion(
            new HarnessTextCompletion(text, HarnessFinishReason.Completed, null), 100).Content);
        const string json = "{\"input_hex\":\"00\",\"example\":\"\\u0000\"}";
        Assert.Equal(json, ProviderResultContract.ValidateToolCall(
            new HarnessToolCall("call", "exec_interactive", json)).ArgumentsJson);
        ProviderResultContract.ValidatePartialTurn(new HarnessPartialTurn("", null));
        var streamed = 0;
        ProviderResultContract.AccumulateStreamingDelta(ref streamed, "", 100, "assistant");
        Assert.Equal(0, streamed);
    }
}
