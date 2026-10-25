using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PlaywrightSessionOwnerTests
{
    [Fact]
    public async Task OperationProofWaitsForActualParticipantAndCanRecoverFromUnknownObservation()
    {
        var context = new BrowserOperationContext(Guid.NewGuid());
        var participant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = true;
        context.Register(participant.Task, () => live);
        var joining = context.SealAndWaitAsync();
        Assert.False(context.Settlement.IsCompleted);
        Assert.True(context.PendingLive);
        live = false;
        Assert.False(context.PendingLive);
        Assert.False(context.Settlement.IsCompleted); // Unknown is not an irreversible positive/negative proof.
        participant.TrySetResult();
        await joining;
        Assert.True(context.Settlement.IsCompletedSuccessfully);
        Assert.False(context.PendingLive);
        Assert.Same(joining, context.SealAndWaitAsync());
        Assert.Throws<InvalidOperationException>(() => context.Register(Task.CompletedTask, () => false));
    }

    [Fact]
    public async Task FaultedParticipantCannotManufactureExternalSettlement()
    {
        var context = new BrowserOperationContext(Guid.NewGuid());
        context.Register(Task.FromException(new IOException("fixture unknown settlement")), () => false);
        await Assert.ThrowsAsync<IOException>(() => context.SealAndWaitAsync());
        Assert.False(context.Settlement.IsCompleted);
        Assert.False(context.PendingLive);
    }

    [Fact]
    public void CommandEncodingPreservesExactArgumentsWithoutAShellOrDelimiterCoercion()
    {
        var arguments = new[] { "--json", "-s=conversation-fixture", "fill", "#field", "line\n😀 $(literal); `literal`", "" };
        var payload = PlaywrightSessionOwner.EncodeCommand(0x0102030405060708, arguments);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, payload[..8]);
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(8)));
        var offset = 12;
        foreach (var expected in arguments)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(offset)));
            offset += 4;
            Assert.Equal(expected, new UTF8Encoding(false, true).GetString(payload, offset, length));
            offset += length;
        }
        Assert.Equal(payload.Length, offset);
    }

    [Fact]
    public void InvalidCommandIdentityArgumentsAndWireExhaustionFailBeforePublication()
    {
        Assert.Throws<ArgumentException>(() => PlaywrightSessionOwner.EncodeCommand(0, ["--json", "-s=fixture", "open"]));
        Assert.Throws<ArgumentException>(() => PlaywrightSessionOwner.EncodeCommand(1, ["--json"]));
        Assert.Throws<ArgumentException>(() => PlaywrightSessionOwner.EncodeCommand(1,
            Enumerable.Repeat("x", PlaywrightOwnerProtocol.MaxArgs + 1).ToArray()));
        Assert.Throws<ArgumentException>(() => PlaywrightSessionOwner.EncodeCommand(1, ["--json", "-s=fixture", "a\0b"]));
        Assert.Throws<ArgumentException>(() => PlaywrightSessionOwner.EncodeCommand(1,
            ["--json", "-s=fixture", new string('x', PlaywrightOwnerProtocol.MaxInput)]));
        Assert.Throws<EncoderFallbackException>(() => PlaywrightSessionOwner.EncodeCommand(1,
            ["--json", "-s=fixture", "\ud800"]));
    }

    [Theory]
    [InlineData(0, "{\"result\":\"complete\"}", "", true, true)]
    [InlineData(0, "", "", false, false)]
    [InlineData(0, "{}", "", false, false)]
    [InlineData(1, "{\"isError\":true,\"error\":\"target missing\"}", "", true, true)]
    [InlineData(1, "{\"isError\":true}", "", false, false)]
    [InlineData(1, "", "Session socket disconnected", false, false)]
    [InlineData(1, "partial {", "Session socket disconnected", false, false)]
    [InlineData(143, "", "CLI terminated", false, false)]
    public void CliReceiptAndLostTransportHaveDifferentActionSettlement(
        int exit, string stdout, string stderr, bool receipt, bool settled)
    {
        var reply = PlaywrightSessionOwner.DecodeReply(Reply(exit, stdout, stderr, receipt));
        Assert.Equal(exit, reply.ExitCode);
        Assert.Equal(stdout, reply.Stdout);
        Assert.Equal(stderr, reply.Stderr);
        Assert.Equal(settled, reply.ActionSettled);
        Assert.False(reply.StdoutTruncated);
        Assert.False(reply.StderrTruncated);
    }

    [Theory]
    [InlineData("negative_exit")]
    [InlineData("large_exit")]
    [InlineData("stdout_flag")]
    [InlineData("stderr_flag")]
    [InlineData("stdout_length")]
    [InlineData("false_stdout_truncation")]
    [InlineData("false_stderr_truncation")]
    [InlineData("receipt_flag")]
    [InlineData("receipt_exit")]
    public void InvalidReplyMetadataCannotBecomeAnActionReceipt(string defect)
    {
        var payload = Reply(0, "{}", "");
        switch (defect)
        {
            case "negative_exit": BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(8), -1); break;
            case "large_exit": BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(8), 256); break;
            case "stdout_flag": BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(12), 2); break;
            case "stderr_flag": BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), 2); break;
            case "stdout_length": BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(20), 10); break;
            case "false_stdout_truncation": BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(12), 1); break;
            case "false_stderr_truncation": BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), 1); break;
            case "receipt_flag": BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(24), 2); break;
            case "receipt_exit": BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(8), 7); break;
        }
        Assert.Throws<IOException>(() => PlaywrightSessionOwner.DecodeReply(payload));
    }

    [Fact]
    public void TruncatedUtf8IsReportedWithoutDecodingAnIncompleteSuffix()
    {
        var payload = Reply(0, new string('x', PlaywrightOwnerProtocol.MaxStdout), "");
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(12), 1);
        payload[^1] = 0xf0;
        var truncated = PlaywrightSessionOwner.DecodeReply(payload);
        Assert.True(truncated.StdoutTruncated);
        Assert.Equal("", truncated.Stdout);
        Assert.True(truncated.ActionSettled); // Actual successful CLI receipt; output omitted by its explicit quota.
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(24), 0);
        Assert.False(PlaywrightSessionOwner.DecodeReply(payload).ActionSettled);

        var invalid = Reply(0, "x", "");
        invalid[^1] = 0xff;
        Assert.Throws<DecoderFallbackException>(() => PlaywrightSessionOwner.DecodeReply(invalid));
    }

    [Fact]
    public void NativeWireQuotasMatchTheSupportedToolOutputContract()
    {
        Assert.Equal(PlaywrightPageTool.MaxResultBytes, PlaywrightOwnerProtocol.MaxStdout);
        Assert.Equal(PlaywrightPageTool.MaxDiagnosticBytes, PlaywrightOwnerProtocol.MaxStderr);
        Assert.Throws<IOException>(() => PlaywrightSessionOwner.DecodeReply(new byte[PlaywrightOwnerProtocol.ReplyFixedBytes - 1]));
        Assert.Throws<IOException>(() => PlaywrightSessionOwner.DecodeReply(
            new byte[PlaywrightOwnerProtocol.ReplyFixedBytes + 1 + PlaywrightOwnerProtocol.MaxStdout + PlaywrightOwnerProtocol.MaxStderr]));
    }

    private static byte[] Reply(int exit, string stdout, string stderr, bool receipt = true)
    {
        var output = Encoding.UTF8.GetBytes(stdout);
        var diagnostics = Encoding.UTF8.GetBytes(stderr);
        var payload = new byte[PlaywrightOwnerProtocol.ReplyFixedBytes + output.Length + diagnostics.Length];
        BinaryPrimitives.WriteUInt64BigEndian(payload, 1);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(8), exit);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(20), (uint)output.Length);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(24), receipt ? 1u : 0u);
        output.CopyTo(payload, PlaywrightOwnerProtocol.ReplyFixedBytes);
        diagnostics.CopyTo(payload, PlaywrightOwnerProtocol.ReplyFixedBytes + output.Length);
        return payload;
    }
}
