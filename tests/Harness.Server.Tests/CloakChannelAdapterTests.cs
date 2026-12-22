using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakChannelAdapterTests
{
    [Theory]
    [InlineData("sent", "native-message-id", true)]
    [InlineData("sent", null, false)]
    [InlineData("sent", "", false)]
    [InlineData("sent", " bad ", false)]
    [InlineData("sent", "bad\nvalue", false)]
    [InlineData("indeterminate", "native-message-id", false)]
    [InlineData("indeterminate", null, true)]
    [InlineData("unknown", null, false)]
    public void BridgeReceiptsRequireAnExplicitBoundedSuccessfulIdentity(string outcome, string? externalMessageId, bool valid)
    {
        var id = Guid.NewGuid();
        var parsed = CloakBridgeProcess.TryReadSendResult(JsonSerializer.SerializeToElement(new
        {
            deliveryId = id,
            outcome,
            externalMessageId
        }), out var deliveryId, out var result);
        Assert.Equal(valid, parsed);
        if (!valid) return;
        Assert.Equal(id, deliveryId);
        Assert.Equal(externalMessageId, result!.ExternalMessageId);
        Assert.Equal(outcome == "sent" ? ChannelSendOutcome.Sent : ChannelSendOutcome.Indeterminate, result.Outcome);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"deliveryId\":1,\"outcome\":\"sent\"}")]
    [InlineData("{\"deliveryId\":\"00000000-0000-0000-0000-000000000000\",\"outcome\":\"sent\"}")]
    public void MalformedBridgeReceiptCannotBecomeSuccess(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.False(CloakBridgeProcess.TryReadSendResult(document.RootElement, out _, out _));
    }

    [Theory]
    [InlineData("error", "123")]
    [InlineData("rejectionCode", "\"123\"")]
    [InlineData("rejectionCode", "1.5")]
    public void MalformedReceiptFailureFieldsCannotBeDiscarded(string property, string value)
    {
        using var document = JsonDocument.Parse($$"""
            {"deliveryId":"{{Guid.NewGuid()}}","outcome":"sent","externalMessageId":"native","{{property}}":{{value}}}
            """);
        Assert.False(CloakBridgeProcess.TryReadSendResult(document.RootElement, out _, out _));
    }

    [Theory]
    [InlineData("\"skippedAttachments\":2", true, 2)]
    [InlineData("\"skippedAttachments\":0", false, 0)]
    [InlineData("\"skippedAttachments\":65", false, 0)]
    [InlineData("\"skippedAttachments\":\"2\"", false, 0)]
    [InlineData("\"skippedAttachments\":1.5", false, 0)]
    public void SkippedAttachmentCountsRideOnlyBoundedSuccessfulReceipts(string field, bool valid, int expected)
    {
        using var document = JsonDocument.Parse($$"""
            {"deliveryId":"{{Guid.NewGuid()}}","outcome":"sent","externalMessageId":"native",{{field}}}
            """);
        Assert.Equal(valid, CloakBridgeProcess.TryReadSendResult(
            document.RootElement, out _, out _, out var skipped));
        Assert.Equal(expected, skipped);
        using var failed = JsonDocument.Parse($$"""
            {"deliveryId":"{{Guid.NewGuid()}}","outcome":"failed","error":"x","skippedAttachments":1}
            """);
        Assert.False(CloakBridgeProcess.TryReadSendResult(failed.RootElement, out _, out _, out _));
    }

    [Fact]
    public void OutboundAttachmentsOverTheCloakLimitsAreSkippedByNameNotFailed()
    {
        static ChannelAttachmentUpload File(string name, long bytes) =>
            new(name, "file", null, bytes, _ => Task.FromResult<Stream>(Stream.Null));
        const long MiB = 1024 * 1024;
        var (included, skipped) = CloakOutboundAttachmentLimits.Partition(
        [
            File("a.txt", 3),
            File("clip.mp4", 12 * MiB),
            File("b.bin", 10 * MiB),
            File("c.bin", 10 * MiB),
            File("d.bin", 9 * MiB),
            File("e.bin", 5 * MiB - 3)
        ]);
        Assert.Equal(new[] { "a.txt", "b.bin", "c.bin", "e.bin" }, included.Select(item => item.FileName));
        Assert.Equal(CloakOutboundAttachmentLimits.MaxTotalBytes, included.Sum(item => item.ByteLength));
        Assert.Equal(
            new ChannelSkippedAttachment[]
            {
                new("clip.mp4", 12 * MiB, "file_size"), new("d.bin", 9 * MiB, "total_size")
            },
            skipped);

        var many = Enumerable.Range(0, CloakOutboundAttachmentLimits.MaxFiles + 2)
            .Select(index => File($"{index}.txt", 1)).ToArray();
        (included, skipped) = CloakOutboundAttachmentLimits.Partition(many);
        Assert.Equal(CloakOutboundAttachmentLimits.MaxFiles, included.Count);
        Assert.All(skipped, item => Assert.Equal("file_count", item.Reason));
        Assert.Equal(2, skipped.Count);

        (included, skipped) = CloakOutboundAttachmentLimits.Partition([]);
        Assert.Empty(included);
        Assert.Empty(skipped);
    }

    [Theory]
    [InlineData("{\"succeeded\":false,\"retryable\":false,\"tooLarge\":true,\"observedByteLength\":268435457}", true)]
    [InlineData("{\"succeeded\":false,\"retryable\":false,\"tooLarge\":true,\"observedByteLength\":268435456}", false)]
    [InlineData("{\"succeeded\":false,\"retryable\":false,\"tooLarge\":true}", false)]
    [InlineData("{\"succeeded\":false,\"retryable\":true,\"tooLarge\":true,\"observedByteLength\":268435457}", false)]
    [InlineData("{\"succeeded\":true,\"retryable\":false,\"byteLength\":3,\"tooLarge\":true,\"observedByteLength\":268435457}", false)]
    [InlineData("{\"succeeded\":false,\"retryable\":false,\"tooLarge\":\"yes\",\"observedByteLength\":268435457}", false)]
    [InlineData("{\"succeeded\":false,\"retryable\":false,\"tooLarge\":false}", true)]
    // Malformed numbers are a rejected result, never an exception out of the bridge reader.
    [InlineData("{\"succeeded\":false,\"retryable\":false,\"tooLarge\":true,\"observedByteLength\":\"268435457\"}", false)]
    [InlineData("{\"succeeded\":true,\"retryable\":false,\"byteLength\":\"3\"}", false)]
    public void TooLargeDownloadsAreAPermanentFailureWithTheirObservedSize(string fields, bool valid)
    {
        using var document = JsonDocument.Parse(fields.Insert(1, $"\"operationId\":\"{Guid.NewGuid()}\","));
        Assert.Equal(valid, CloakBridgeProcess.TryReadAttachmentResult(document.RootElement, out _, out var result));
        if (!valid) return;
        Assert.Equal(fields.Contains("\"tooLarge\":true"), result!.TooLarge);
        Assert.Equal(result.TooLarge ? 268435457 : null, result.ByteLength);
    }

    [Fact]
    public void AccountConfigurationKeepsSelfHostedServiceLanesExplicitAndSecure()
    {
        var hosted = CloakAccountConfiguration.Parse(
            JsonSerializer.SerializeToElement(new { }));
        Assert.Null(hosted.GatewayUrl);
        Assert.Null(hosted.RestUrl);
        Assert.Null(hosted.LivekitUrl);

        var selfHosted = CloakAccountConfiguration.Parse(
            JsonSerializer.SerializeToElement(new
            {
                gatewayUrl = "ws://cloak.local:2001",
                restUrl = "http://127.0.0.1:3000/",
                livekitUrl = "ws://cloak.local:7880/",
                allowInsecure = true
            }));
        Assert.Equal("ws://cloak.local:2001/", selfHosted.GatewayUrl);
        Assert.Equal("http://127.0.0.1:3000", selfHosted.RestUrl);
        Assert.Equal("ws://cloak.local:7880/", selfHosted.LivekitUrl);

        var ipv6Loopback = CloakAccountConfiguration.Parse(
            JsonSerializer.SerializeToElement(new
            {
                restUrl = "http://[::1]:3000/"
            }));
        Assert.Equal("http://[::1]:3000", ipv6Loopback.RestUrl);

        Assert.Throws<ChannelProtocolException>(() => CloakAccountConfiguration.Parse(
            JsonSerializer.SerializeToElement(new
            {
                gatewayUrl = "wss://cloak.local:2001"
            })));
        Assert.Throws<ChannelProtocolException>(() => CloakAccountConfiguration.Parse(
            JsonSerializer.SerializeToElement(new
            {
                restUrl = "http://cloak.local:3000",
                allowInsecure = true
            })));
        Assert.Throws<ChannelProtocolException>(() => CloakAccountConfiguration.Parse(
            JsonSerializer.SerializeToElement(new
            {
                livekitUrl = "ws://cloak.local:7880"
            })));
    }

    [Fact]
    public async Task OutboundAttachmentSpoolingRequiresTheExactDeclaredLength()
    {
        await using var exact = new MemoryStream();
        await CloakBridgeProcess.CopyExactAsync(
            new MemoryStream([1, 2, 3]), exact, 3, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 2, 3 }, exact.ToArray());

        await Assert.ThrowsAsync<ChannelProtocolException>(() =>
            CloakBridgeProcess.CopyExactAsync(
                new MemoryStream([1, 2]), new MemoryStream(), 3,
                CancellationToken.None));
        await Assert.ThrowsAsync<ChannelProtocolException>(() =>
            CloakBridgeProcess.CopyExactAsync(
                new MemoryStream([1, 2, 3]), new MemoryStream(), 2,
                CancellationToken.None));
    }

    [Fact]
    public void InboundMapperPreservesCloakTopologyAndRejectsContradictions()
    {
        var group = CloakInboundMapper.Parse(JsonSerializer.SerializeToElement(new
        {
            type = "inbound",
            eventKey = "message:m1",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            threadId = (string?)null,
            userId = "user",
            userDisplayName = "Person",
            messageId = "m1",
            groupId = "group",
            content = "hello",
            occurredAt = "2026-08-30T12:00:00.000Z"
        }));

        Assert.Equal("message:m1", group.EventKey);
        Assert.Equal("server", group.Address.ScopeId);
        Assert.Equal("channel", group.Address.ConversationId);
        Assert.Equal("group", group.NativeGroupId);
        Assert.Equal(DateTimeKind.Utc, group.OccurredAt!.Value.Kind);

        var contradictory = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m2",
            kind = "message",
            conversationKind = "direct",
            scopeId = "server",
            conversationId = "dm",
            userId = "user",
            messageId = "m2",
            content = "hello"
        });
        Assert.Throws<ChannelProtocolException>(() =>
            CloakInboundMapper.Parse(contradictory));

        var oversizedCommand = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m3",
            kind = "command",
            commandName = "model",
            conversationKind = "direct",
            scopeId = (string?)null,
            conversationId = "dm",
            userId = "user",
            messageId = "m3",
            content = new string('x', 501)
        });
        Assert.Throws<ChannelProtocolException>(() =>
            CloakInboundMapper.Parse(oversizedCommand));
    }

    [Fact]
    public void InboundMapperPreservesNativeRepliesMentionsAndAttachments()
    {
        var value = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m1",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            userId = "user",
            messageId = "m1",
            content = "inspect this",
            repliedTo = new
            {
                messageId = "prior",
                userId = "other",
                occurredAt = "2026-09-01T12:00:00Z",
                content = "context"
            },
            mentions = new[] { new { kind = "user", nativeId = "bot" } },
            attachments = new[]
            {
                new
                {
                    nativeId = "file-id",
                    fileName = "report.pdf",
                    kind = "file",
                    mediaType = (string?)null
                }
            }
        });
        var message = CloakInboundMapper.Parse(value);
        Assert.Equal("prior", message.RepliedTo!.NativeMessageId);
        Assert.Equal("context", message.RepliedTo.Content);
        Assert.Null(message.RepliedTo.NativeUserDisplayName);
        Assert.Equal(new ChannelMentionTarget("user", "bot"),
            Assert.Single(message.Mentions!));
        var attachment = Assert.Single(message.Attachments!);
        Assert.Equal("file-id", attachment.NativeId);
        Assert.Equal(message.Address, attachment.Address);
    }

    // The bridge reports up to eight files; Core answers a message over its own six (never a protocol error, which
    // would end the bridge's reader).
    [Theory]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void InboundAndEditMappersAcceptWhatTheBridgeMayReport(int files, bool accepted)
    {
        var attachments = Enumerable.Range(1, files).Select(index => new
        {
            nativeId = $"file-{index}",
            fileName = $"{index}.txt",
            kind = "file",
            mediaType = (string?)null
        }).ToArray();
        var message = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m1",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            userId = "user",
            messageId = "m1",
            content = "files",
            attachments
        });
        var edit = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message_edit:m1:v2",
            kind = "edit",
            messageId = "m1",
            scopeId = "server",
            conversationId = "channel",
            content = "files",
            attachments
        });
        if (accepted)
        {
            Assert.Equal(files, CloakInboundMapper.Parse(message).Attachments!.Count);
            Assert.Equal(files, CloakMessageMutationMapper.Parse(edit).Attachments!.Count);
        }
        else
        {
            Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(message));
            Assert.Throws<ChannelProtocolException>(() => CloakMessageMutationMapper.Parse(edit));
        }
    }

    [Fact]
    public void InboundMapperReadsTheRepliedToAuthorsUsernameWithTheSenderNameBounds()
    {
        JsonElement Reply(object? userName) => JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m1",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            userId = "user",
            messageId = "m1",
            content = "agreed",
            repliedTo = new { messageId = "prior", userId = "other", userDisplayName = "Ann Nick", userName }
        });
        Assert.Equal("ann", CloakInboundMapper.Parse(Reply("ann")).RepliedTo!.NativeUserName);
        Assert.Null(CloakInboundMapper.Parse(Reply(null)).RepliedTo!.NativeUserName);
        Assert.Equal(500, CloakInboundMapper.Parse(Reply(new string('a', 500))).RepliedTo!.NativeUserName!.Length);
        Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(Reply(new string('a', 501))));
        Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(Reply(7)));
    }

    [Fact]
    public void InboundMapperReadsTheRepliedToAuthorsVisibleNameWithTheSenderNameBounds()
    {
        JsonElement Reply(object? name) => JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m1",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            userId = "user",
            userDisplayName = "Sender Nick",
            messageId = "m1",
            content = "agreed",
            repliedTo = new { messageId = "prior", userId = "other", userDisplayName = name }
        });
        var message = CloakInboundMapper.Parse(Reply("Ann Nick"));
        Assert.Equal(("Sender Nick", "Ann Nick"), (message.NativeUserDisplayName, message.RepliedTo!.NativeUserDisplayName));
        // The sender's username travels beside the visible name, under the same bounds.
        Assert.Null(message.NativeUserName);
        var withUsername = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m2",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            userId = "user",
            userDisplayName = "Sender Nick",
            userName = "sender",
            messageId = "m2",
            content = "hi"
        });
        Assert.Equal("sender", ChannelInboundContract.Validate(CloakInboundMapper.Parse(withUsername)).NativeUserName);
        Assert.Null(CloakInboundMapper.Parse(Reply(null)).RepliedTo!.NativeUserDisplayName);
        Assert.Equal(new string('a', 500), CloakInboundMapper.Parse(Reply(new string('a', 500))).RepliedTo!.NativeUserDisplayName);
        foreach (var invalid in new object[] { "", "   ", new string('a', 501), 7 })
            Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(Reply(invalid)));
        // The shared adapter contract applies the same bound to any adapter's reply name.
        var envelope = new ChannelInboundEnvelope("message:m1", "message", "group", new("server", "channel", null),
            "user", "Sender", "m1", null, "agreed", null,
            RepliedTo: new("prior", "other", null, null, new string('a', 501)));
        Assert.Throws<ChannelManagementValidationException>(() => ChannelInboundContract.Validate(envelope));
        Assert.Throws<ChannelManagementValidationException>(() => ChannelInboundContract.Validate(envelope with
        { NativeUserDisplayName = new string('a', 501), RepliedTo = envelope.RepliedTo! with { NativeUserDisplayName = null } }));
        Assert.Equal("Ann", ChannelInboundContract.Validate(envelope with
        { RepliedTo = envelope.RepliedTo! with { NativeUserDisplayName = "Ann" } }).RepliedTo!.NativeUserDisplayName);
        Assert.Throws<ChannelManagementValidationException>(() => ChannelInboundContract.Validate(envelope with
        { NativeUserName = new string('a', 501), RepliedTo = null }));
    }

    [Fact]
    public void TopologyMapperRequiresProviderNeutralExactShapes()
    {
        var item = CloakTopologyMapper.Parse(JsonSerializer.SerializeToElement(new
        {
            eventKey = "topology:one",
            kind = "subconversation_unavailable",
            scopeId = "server",
            conversationId = "channel",
            subconversationId = "thread",
            groupId = (string?)null,
            occurredAt = "2026-09-01T12:00:00Z"
        }));
        Assert.Equal("thread", item.NativeSubconversationId);
        Assert.Throws<ChannelProtocolException>(() => CloakTopologyMapper.Parse(
            JsonSerializer.SerializeToElement(new
            {
                eventKey = "topology:bad",
                kind = "conversation_unavailable",
                scopeId = "server"
            })));
    }

    [Fact]
    public void BindingVisibilityMapperRequiresBoundedExactObservations()
    {
        var snapshot = CloakBindingVisibilityMapper.Parse(
            JsonSerializer.SerializeToElement(new
            {
                type = "binding_visibility",
                observations = new object[]
                {
                    new
                    {
                        scopeId = "server",
                        conversationId = "channel",
                        threadId = (string?)null,
                        available = true,
                        reason = (string?)null
                    },
                    new
                    {
                        scopeId = "server-2",
                        conversationId = "missing-channel",
                        threadId = (string?)null,
                        available = false,
                        reason = "conversation_unavailable"
                    }
                },
                observedAt = "2026-09-04T21:54:08.712Z"
            }));
        Assert.Equal(2, snapshot.Observations.Count);
        Assert.True(snapshot.Observations[0].Available);
        Assert.Equal("server-2", snapshot.Observations[1].ScopeId);
        Assert.Equal(DateTimeKind.Utc, snapshot.ObservedAt.Kind);

        Assert.Throws<ChannelProtocolException>(() =>
            CloakBindingVisibilityMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                observations = new[]
                {
                    new
                    {
                        scopeId = "server",
                        conversationId = "channel",
                        threadId = (string?)null,
                        available = true,
                        reason = "contradiction"
                    }
                },
                observedAt = "2026-09-04T21:54:08.712Z"
            })));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBindingVisibilityMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                observations = new[]
                {
                    new
                    {
                        scopeId = "server",
                        conversationId = "channel",
                        threadId = (string?)null,
                        available = false,
                        reason = "conversation_key_pending"
                    }
                },
                observedAt = "2026-09-04T21:54:08.712Z"
            })));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBindingVisibilityMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                observations = new[]
                {
                    new
                    {
                        scopeId = "server",
                        conversationId = "channel",
                        threadId = (string?)null,
                        available = true
                    }
                },
                observedAt = "2026-09-04T21:54:08.712Z"
            })));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBindingVisibilityMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                observations = new[]
                {
                    new
                    {
                        scopeId = (string?)null,
                        conversationId = "dm",
                        threadId = (string?)null,
                        available = false,
                        reason = "conversation_unavailable"
                    }
                },
                observedAt = "2026-09-04T21:54:08.712Z"
            })));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBindingVisibilityMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                observations = new[]
                {
                    new
                    {
                        scopeId = "server",
                        conversationId = "channel",
                        threadId = (string?)null,
                        available = false,
                        reason = "subconversation_unavailable"
                    }
                },
                observedAt = "2026-09-04T21:54:08.712Z"
            })));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBindingVisibilityMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                observations = Enumerable.Range(
                        0, CloakBridgeConfigurationLimits.MaxTargets + 1)
                    .Select(index => new
                    {
                        scopeId = "server",
                        conversationId = $"channel-{index}",
                        threadId = (string?)null,
                        available = true,
                        reason = (string?)null
                    }),
                observedAt = "2026-09-04T21:54:08.712Z"
            })));
    }

    [Fact]
    public void DisconnectRecoveryMapperRequiresAnExactClearableResult()
    {
        var complete = CloakDisconnectRecoveryMapper.Parse(
            JsonSerializer.SerializeToElement(new
            {
                type = "disconnect_recovery",
                complete = true,
                recoveredCount = 3,
                warning = (string?)null
            }));
        Assert.True(complete.Complete);
        Assert.Equal(3, complete.RecoveredCount);
        Assert.Null(complete.Warning);

        var partial = CloakDisconnectRecoveryMapper.Parse(
            JsonSerializer.SerializeToElement(new
            {
                type = "disconnect_recovery",
                complete = false,
                recoveredCount = 1,
                warning = "Recovery was limited to the configured window."
            }));
        Assert.False(partial.Complete);
        Assert.NotNull(partial.Warning);

        foreach (var invalid in new[]
                 {
                     new { complete = true, recoveredCount = 0,
                         warning = (string?)"unexpected" },
                     new { complete = false, recoveredCount = 0,
                         warning = (string?)null },
                     new { complete = false, recoveredCount = 1_001,
                         warning = (string?)"too many" }
                 })
            Assert.Throws<ChannelProtocolException>(() =>
                CloakDisconnectRecoveryMapper.Parse(
                    JsonSerializer.SerializeToElement(invalid)));
        Assert.Throws<ChannelProtocolException>(() => CloakDisconnectRecoveryMapper.Parse(
            JsonSerializer.SerializeToElement(new { complete = true, recoveredCount = "3", warning = (string?)null })));
    }

    [Fact]
    public void BindingTargetCommandUsesTheProviderNeutralBoundedContract()
    {
        var command = JsonSerializer.SerializeToElement(
            CloakBridgeProcess.CreateBindingTargetsCommand([
                new("server", "channel", "thread", "group", "single", "text"),
                new(null, "dm", null, "direct", "single", "text")
            ]));
        Assert.Equal("binding_targets", command.GetProperty("type").GetString());
        var targets = command.GetProperty("targets");
        Assert.Equal(2, targets.GetArrayLength());
        var first = targets[0];
        Assert.Equal("server", first.GetProperty("scopeId").GetString());
        Assert.Equal("channel", first.GetProperty("conversationId").GetString());
        Assert.Equal("thread", first.GetProperty("threadId").GetString());
        Assert.Equal("group", first.GetProperty("conversationKind").GetString());
        Assert.Equal("single", first.GetProperty("routingMode").GetString());
        Assert.Equal("text", first.GetProperty("channelMode").GetString());

        Assert.Throws<ChannelProtocolException>(() =>
            CloakBridgeProcess.CreateBindingTargetsCommand(
                Enumerable.Range(0, CloakBridgeConfigurationLimits.MaxTargets + 1)
                    .Select(index => new CloakBindingTarget(
                        "server", $"channel-{index}", null,
                        "group", "single", "text"))
                    .ToArray()));
    }

    [Fact]
    public void ForumAndVoiceCommandsEnforceBoundedConfigurations()
    {
        var forum = JsonSerializer.SerializeToElement(
            CloakBridgeProcess.CreateForumTargetsCommand([
                new("server", "forum")
            ]));
        Assert.Equal("forum_targets", forum.GetProperty("type").GetString());
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBridgeProcess.CreateForumTargetsCommand(
                Enumerable.Range(0, CloakBridgeConfigurationLimits.MaxTargets + 1)
                    .Select(index => new CloakForumTarget(
                        "server", $"forum-{index}"))
                    .ToArray()));

        var voice = JsonSerializer.SerializeToElement(
            CloakBridgeProcess.CreateVoiceConfigurationCommand(new(
                "follow-user",
                [new("server", "voice")])));
        Assert.Equal("voice_configuration", voice.GetProperty("type").GetString());
        Assert.True(voice.GetProperty("collectRoomContext").GetBoolean());
        var target = Assert.Single(voice.GetProperty("targets").EnumerateArray());
        Assert.Equal("server", target.GetProperty("scopeId").GetString());
        Assert.Equal("voice", target.GetProperty("conversationId").GetString());
        Assert.False(target.TryGetProperty("allowedSpeakerIds", out _));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBridgeProcess.CreateVoiceConfigurationCommand(new(
                "follow-user",
                Enumerable.Range(0, CloakBridgeConfigurationLimits.MaxTargets + 1)
                    .Select(index => new CloakVoiceTargetConfiguration(
                        "server", $"voice-{index}"))
                    .ToArray())));
        Assert.Throws<ChannelProtocolException>(() =>
            CloakBridgeProcess.CreateVoiceConfigurationCommand(new(
                "follow-user", [], TargetsOverflowed: true)));

        Assert.Contains("forum monitoring",
            CloakRuntimeHost.ConfigurationOverflowWarning(
                bindingTargets: true, forumTargets: true,
                voiceTargets: false));
        Assert.Contains("single-route disconnect recovery",
            CloakRuntimeHost.ConfigurationOverflowWarning(
                bindingTargets: true, forumTargets: false,
                voiceTargets: false));
        Assert.Contains("voice configuration",
            CloakRuntimeHost.ConfigurationOverflowWarning(
                bindingTargets: false, forumTargets: false,
                voiceTargets: true));
    }

    [Fact]
    public void MessageMutationMapperPreservesOnlyCorrelationAndReplacementContent()
    {
        var edit = CloakMessageMutationMapper.Parse(JsonSerializer.SerializeToElement(new
        {
            type = "message_mutation",
            eventKey = "message_edit:m1:hash",
            kind = "edit",
            messageId = "m1",
            scopeId = "server",
            conversationId = "channel",
            content = "replacement"
        }));
        Assert.Equal("edit", edit.Kind);
        Assert.Equal("replacement", edit.Content);
        Assert.Equal("server", edit.NativeScopeId);

        var directDelete = CloakMessageMutationMapper.Parse(
            JsonSerializer.SerializeToElement(new
            {
                eventKey = "message_delete:dm1",
                kind = "delete",
                messageId = "dm1",
                scopeId = (string?)null,
                conversationId = "dm"
            }));
        Assert.Equal("delete", directDelete.Kind);
        Assert.Null(directDelete.NativeScopeId);
        Assert.Equal("dm", directDelete.NativeConversationId);

        Assert.Throws<ChannelProtocolException>(() =>
            CloakMessageMutationMapper.Parse(JsonSerializer.SerializeToElement(new
            {
                eventKey = "message_delete:m1",
                kind = "delete",
                messageId = "m1",
                scopeId = "server",
                conversationId = "channel",
                content = "must not be present"
            })));
    }

    [Fact]
    public void CoreIngressContractRejectsBlankMessagesAndAmbiguousTimes()
    {
        var input = new ChannelInboundEnvelope(
            "message:1", "message", "direct", new(null, "dm", null),
            "user", null, "1", null, "   ", DateTime.UtcNow);
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelInboundContract.Validate(input));

        input = input with
        {
            Content = "hello",
            OccurredAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)
        };
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelInboundContract.Validate(input));
    }

    [Fact]
    public void CoreIngressContractAcceptsOnlyGenericCommandsWithBoundedArguments()
    {
        var command = new ChannelInboundEnvelope(
            "message:command", "command", "direct", new(null, "dm", null),
            "user", null, "command", null, null, DateTime.UtcNow, CommandName: "status");
        Assert.Equal("status", ChannelInboundContract.Validate(command).CommandName);
        Assert.Equal("model-id", ChannelInboundContract.Validate(
            command with { CommandName = "model", Content = "model-id" }).Content);
        // Whether a command takes an argument is the registry's decision (it answers help).
        Assert.Equal("unexpected", ChannelInboundContract.Validate(
            command with { CommandName = "stop", Content = "unexpected" }).Content);
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { CommandName = "think", Content = " high " }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { CommandName = "model", Content = new string('x', 501) }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { CommandName = null }));
        foreach (var invalid in new[] { "Status", "-status", "", new string('x', 33), "provider specific" })
            Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
                command with { CommandName = invalid }));
        foreach (var legacy in new[] { "status", "start_fresh", "cancel", "model", "think", "help", "provider_specific" })
            Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
                command with { Kind = legacy, CommandName = null }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { Kind = "message", Content = "/status" }));
    }

    [Fact]
    public void VoiceContractNormalizesSafeStateAndRejectsContradictions()
    {
        var joined = ChannelVoiceContract.Validate(new(
            "connected", "server", "voice", DateTime.UtcNow,
            [new("user", false, false, false, false, false)],
            MediaState: "unavailable"));
        Assert.Equal("voice", joined.ConversationId);
        Assert.Single(joined.Participants!);
        Assert.Empty(ChannelVoiceContract.Validate(new("disconnected")).Participants!);
        Assert.Throws<ChannelProtocolException>(() => ChannelVoiceContract.Validate(
            new("disconnected", "server")));
        Assert.Throws<ChannelProtocolException>(() => ChannelVoiceContract.Validate(new(
            "connected", "server", "voice", DateTime.UtcNow,
            [
                new("user", false, false, false, false, false),
                new("user", true, false, false, false, false)
            ])));
    }

    [Fact]
    public void VoiceIngressAndSpeechChunkContractsStayBounded()
    {
        var voice = new ChannelInboundEnvelope(
            "voice:event", "message", "group", new("server", "channel", null),
            "speaker", "Speaker", "utterance", null, "hello", DateTime.UtcNow,
            "voice");
        Assert.Equal("voice", ChannelInboundContract.Validate(voice).ChannelMode);
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelInboundContract.Validate(voice with { Kind = "command", CommandName = "status", Content = null }));
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelInboundContract.Validate(voice with
            {
                Address = new("server", "channel", "thread")
            }));

        var chunks = ChannelVoiceOutboxWorker.SpeechChunks(
            new string('a', ProviderSpeechContract.MaxTextCharacters) + "😀tail");
        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1,
            ProviderSpeechContract.MaxTextCharacters));
        Assert.Equal("😀tail", chunks[1]);

        var spoken = ChannelVoiceOutboxWorker.SpokenContent(
            new string('x', ChannelVoiceOutboxWorker.MaxSpokenResponseCharacters) +
            "😀 text that remains in the transcript");
        Assert.InRange(spoken.Length, 1,
            ChannelVoiceOutboxWorker.MaxSpokenResponseCharacters);
        Assert.Contains("full response is available in the Harness transcript", spoken);
        Assert.DoesNotContain('\uFFFD', spoken);
        Assert.Single(ChannelVoiceOutboxWorker.SpeechChunks(spoken));

        var noticeAt = spoken.IndexOf("\n\nThe response", StringComparison.Ordinal);
        Assert.True(noticeAt > 1);
        var surrogateBoundary = ChannelVoiceOutboxWorker.SpokenContent(
            new string('x', noticeAt - 1) + "😀" + new string('y', 5_000));
        var surrogateNoticeAt = surrogateBoundary.IndexOf(
            "\n\nThe response", StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(surrogateBoundary[surrogateNoticeAt - 1]));
    }

    // A voice delivery with generated clips speaks several texts between them (docs/channels.md#generated-audio): they share
    // the one spoken limit, the text that would pass it ends with the shortening notice, and nothing after it plays.
    [Fact]
    public void VoiceSegmentsShareTheSpokenLimitAndEndAtTheShorteningNotice()
    {
        const int limit = ChannelVoiceOutboxWorker.MaxSpokenResponseCharacters;
        static ChannelVoiceSegment Text(string text) => new(text, null);
        var (first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        // A reply alone is spoken exactly as before the clips existed.
        var reply = new string('r', limit + 500) + " end";
        Assert.Equal(ChannelVoiceOutboxWorker.SpeechChunks(ChannelVoiceOutboxWorker.SpokenContent(reply)),
            ChannelVoiceOutboxWorker.PlanSegments([Text(reply)]).Select(segment => segment.Text!));

        var planned = ChannelVoiceOutboxWorker.PlanSegments([Text(new string('a', limit - 1_000)), new(null, first),
            Text(new string('b', 2_000)), new(null, second), Text("Never spoken.")]);
        Assert.Equal([null, first, null], planned.Select(segment => segment.Clip));
        Assert.Equal(limit - 1_000, planned[0].Text!.Length);
        Assert.StartsWith("bbb", planned[2].Text, StringComparison.Ordinal);
        Assert.EndsWith("The full response is available in the Harness transcript.", planned[2].Text, StringComparison.Ordinal);
        Assert.InRange(planned.Sum(segment => segment.Text?.Length ?? 0), 1, limit);

        // A budget spent exactly: the clip at its call still plays, and the text after it is only the notice.
        planned = ChannelVoiceOutboxWorker.PlanSegments([Text(new string('a', limit)), new(null, first), Text("After."),
            new(null, third)]);
        Assert.Equal([null, first, null], planned.Select(segment => segment.Clip));
        Assert.Equal("The response was shortened for voice. The full response is available in the Harness transcript.", planned[2].Text);
        // Blank texts are skipped and clips keep their order.
        Assert.Equal([first, second], ChannelVoiceOutboxWorker.PlanSegments([new(null, first), Text("  "), new(null, second)])
            .Select(segment => segment.Clip!.Value));
    }

    [Fact]
    public void VoiceUtteranceParserRejectsNonAudioAndAmbiguousTimes()
    {
        var value = JsonSerializer.SerializeToElement(new
        {
            type = "voice_utterance",
            eventKey = "voice:one",
            messageId = "one",
            scopeId = "server",
            conversationId = "voice",
            userId = "speaker",
            userDisplayName = "Speaker",
            audioPath = "/tmp/one.wav",
            mediaType = "audio/wav",
            occurredAt = "2026-09-01T00:00:00Z"
        });
        Assert.Equal("speaker", CloakVoiceUtterance.Parse(value).NativeUserId);
        Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(
            JsonSerializer.SerializeToElement(new
            {
                eventKey = "voice:one",
                messageId = "one",
                scopeId = "server",
                conversationId = "voice",
                userId = "speaker",
                audioPath = "/tmp/one.wav",
                mediaType = "text/plain"
            })));
        Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(
            JsonSerializer.SerializeToElement(new
            {
                eventKey = "voice:one",
                messageId = "one",
                scopeId = "server",
                conversationId = "voice",
                userId = "speaker",
                audioPath = "/tmp/one.wav",
                mediaType = "audio/wav",
                occurredAt = "2026-09-01T00:00:00"
            })));
    }

    [Theory]
    [InlineData("userDisplayName")]
    [InlineData("userName")]
    public void VoiceNamesDistinguishMissingNullAndInvalidPresentValues(string field)
    {
        const string prefix = "{\"eventKey\":\"voice:one\",\"messageId\":\"one\",\"scopeId\":\"server\",\"conversationId\":\"voice\",\"userId\":\"speaker\",\"audioPath\":\"/tmp/one.wav\",\"mediaType\":\"audio/wav\"";
        string? Read(CloakVoiceUtterance utterance) =>
            field == "userName" ? utterance.NativeUserName : utterance.NativeUserDisplayName;
        foreach (var tail in new[] { "}", $",\"{field}\":null}}" })
        {
            using var document = JsonDocument.Parse(prefix + tail);
            Assert.Null(Read(CloakVoiceUtterance.Parse(document.RootElement)));
        }
        foreach (var raw in new[] { "123", "true", "[]", "\"\"", "\"\\u0000\"", "\"\\uD800\"", JsonSerializer.Serialize(new string('x', 501)) })
        {
            using var document = JsonDocument.Parse(prefix + $",\"{field}\":" + raw + "}");
            var error = Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(document.RootElement));
            Assert.Equal($"Cloak returned an invalid voice {field} field.", error.Message);
            Assert.Null(error.InnerException);
        }
        using var valid = JsonDocument.Parse(prefix + $",\"{field}\":\"Speaker 😀\"}}");
        Assert.Equal("Speaker 😀", Read(CloakVoiceUtterance.Parse(valid.RootElement)));
    }

    [Fact]
    public void VoiceSpoolCleanupDeletesInvalidOwnedFilesOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"harness-cloak-voice-{Guid.NewGuid():N}");
        var accountId = Guid.NewGuid();
        var accountRoot = Path.Combine(root, accountId.ToString("N"));
        var outside = Path.Combine(root, "outside.audio");
        var owned = Path.Combine(accountRoot, $"{Guid.NewGuid():D}.wav");
        Directory.CreateDirectory(accountRoot);
        File.WriteAllBytes(owned, []);
        File.WriteAllBytes(outside, []);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Channels:Cloak:MediaRootPath"] = root
            }).Build();
        var settings = new CloakAdapterSettings(configuration);
        var queue = new ChannelVoiceIngressQueue(settings, new CloakSpoolOwnership(settings));
        try
        {
            queue.DeleteIfOwned(accountId, owned);
            Assert.Throws<ChannelProtocolException>(() => queue.DeleteIfOwned(accountId, outside));
            Assert.Throws<ChannelProtocolException>(() => queue.DeleteIfOwned(accountId, "\0"));

            Assert.False(File.Exists(owned));
            Assert.True(File.Exists(outside));
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
            if (Directory.Exists(accountRoot)) Directory.Delete(accountRoot);
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }

    [Fact]
    public async Task CredentialStoreIsWriteOnlyPreservesKeysOnClearAndPurgesOnDelete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"harness-cloak-{Guid.NewGuid():N}");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Channels:Cloak:StatePath"] = root
            }).Build();
        var settings = new CloakAdapterSettings(configuration);
        var store = new CloakCredentialStore(settings);
        var account = new ChannelAccountContext(
            Guid.NewGuid(), Guid.NewGuid(), CloakChannelAdapter.Type,
            JsonSerializer.SerializeToElement(new { }));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store.KeystorePath(account))!);
            await File.WriteAllTextAsync(store.KeystorePath(account), "durable-keys");
            await store.WriteAsync(account, "bot.token.secret",
                new("bot-id", "Harness bot"), CancellationToken.None);

            Assert.Equal("bot.token.secret",
                await store.ReadTokenAsync(account, CancellationToken.None));
            Assert.Equal(new CloakStoredIdentity("bot-id", "Harness bot"),
                await store.ReadIdentityAsync(account, CancellationToken.None));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(Path.Combine(
                    Path.GetDirectoryName(store.KeystorePath(account))!, "token"));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            await File.WriteAllTextAsync(
                Path.Combine(Path.GetDirectoryName(store.KeystorePath(account))!, "token"),
                "corrupt-token");
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.ReadTokenAsync(account, CancellationToken.None));
            await store.WriteAsync(account, "bot.token.secret",
                new("bot-id", "Harness bot"), CancellationToken.None);
            await File.WriteAllTextAsync(
                Path.Combine(Path.GetDirectoryName(store.KeystorePath(account))!, "identity.json"),
                "{\"botId\":null,\"displayName\":\"Harness bot\"}");
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.ReadIdentityAsync(account, CancellationToken.None));
            await store.WriteAsync(account, "bot.token.secret",
                new("bot-id", "Harness bot"), CancellationToken.None);

            if (settings.ManagedProcessLifetimeSupported)
            {
                var directory = Path.GetDirectoryName(store.KeystorePath(account))!;
                var tokenPath = Path.Combine(directory, "token");
                var clearSyncFailure = new IOException("Injected credential-retirement sync failure.");
                var failedClear = new CloakCredentialStore(settings, (path, noFollow) =>
                {
                    if (path == directory && !File.Exists(tokenPath)) throw clearSyncFailure;
                    LinuxDirectoryDurability.Synchronize(path, "Cloak fixture directory", noFollow);
                }, (source, target) => File.Move(source, target, overwrite: true), File.Delete);
                var clearFailure = Assert.Throws<ChannelAuthenticationUnavailableException>(() => failedClear.ClearToken(account));
                Assert.Same(clearSyncFailure, clearFailure.InnerException);
                Assert.False(File.Exists(tokenPath));
                Assert.True(File.Exists(store.KeystorePath(account)));
                Assert.Equal(new CloakStoredIdentity("bot-id", "Harness bot"),
                    await store.ReadIdentityAsync(account, CancellationToken.None));
                // An explicit later retirement confirms absence. Failure did
                // not report success, restore the token, or remove the keys.
                store.ClearToken(account);
                Assert.Null(await store.ReadTokenAsync(account, CancellationToken.None));
                Assert.True(File.Exists(store.KeystorePath(account)));
                var owner = Path.GetDirectoryName(directory)!;
                var deletionSyncFailure = new IOException("Injected account-retirement sync failure.");
                var failedDelete = new CloakCredentialStore(settings, (path, noFollow) =>
                {
                    if (path == owner && !Directory.Exists(directory)) throw deletionSyncFailure;
                    LinuxDirectoryDurability.Synchronize(path, "Cloak fixture directory", noFollow);
                }, (source, target) => File.Move(source, target, overwrite: true), File.Delete);
                var deleteFailure = Assert.Throws<ChannelAuthenticationUnavailableException>(() => failedDelete.DeleteAccountState(account));
                Assert.Same(deletionSyncFailure, deleteFailure.InnerException);
                Assert.False(Directory.Exists(directory));
                Assert.True(Directory.Exists(owner));
                store.DeleteAccountState(account);
                Assert.False(Directory.Exists(Path.GetDirectoryName(store.KeystorePath(account))!));
            }
            else
            {
                Assert.Throws<ChannelAuthenticationUnavailableException>(() => store.ClearToken(account));
                Assert.Throws<ChannelAuthenticationUnavailableException>(() => store.DeleteAccountState(account));
                Assert.Equal("bot.token.secret", await store.ReadTokenAsync(account, CancellationToken.None));
                Assert.True(File.Exists(store.KeystorePath(account)));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeCatalogRequiresOutboundDescriptorsAndTransportsToAgree()
    {
        var adapter = new OutboundPlugin();
        var adapters = new ChannelAdapterCatalog([adapter]);
        Assert.Throws<InvalidOperationException>(() =>
            new ChannelRuntimeTransportCatalog([], adapters));
        var transport = new TestTransport("other");
        Assert.Throws<InvalidOperationException>(() =>
            new ChannelRuntimeTransportCatalog([transport], adapters));
        var catalog = new ChannelRuntimeTransportCatalog(
            [new TestTransport("outbound")], adapters);
        Assert.Equal("outbound", catalog.Resolve("outbound").ChannelType);
    }

    [Fact]
    public void PermissionUpdatesRequireBoundedServerAndAllRequiredVerdicts()
    {
        var value = JsonSerializer.SerializeToElement(new
        {
            serverId = "server-1",
            viewText = true,
            messageSend = false,
            embedLink = true,
            uploadFile = true,
            sendInThread = true,
            reactionAdd = true,
            messageReadHistory = true,
            commands = true,
            voiceConnect = true,
            voiceListen = true,
            voiceSpeak = false
        });
        Assert.True(CloakRuntimeHost.TryReadPermissions(
            value, out var serverId, out var viewText, out var messageSend,
            out var embedLink,
            out var uploadFile,
            out var sendInThread, out var reactionAdd, out var messageReadHistory,
            out var commands, out var voiceConnect, out var voiceListen, out var voiceSpeak));
        Assert.Equal("server-1", serverId);
        Assert.True(viewText);
        Assert.False(messageSend);
        Assert.True(embedLink);
        Assert.True(uploadFile);
        Assert.True(sendInThread);
        Assert.True(reactionAdd);
        Assert.True(messageReadHistory);
        Assert.True(commands);
        Assert.True(voiceConnect);
        Assert.True(voiceListen);
        Assert.False(voiceSpeak);
        Assert.False(CloakRuntimeHost.TryReadPermissions(
            JsonSerializer.SerializeToElement(new
            {
                serverId = "server-1",
                viewText = true
            }), out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void BridgeFatalCategoryRecognizesOnlyProtocolValues()
    {
        Assert.Equal("credentials_rejected", CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "credentials_rejected"
            })));
        Assert.Equal("sdk_outdated", CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "sdk_outdated"
            })));
        Assert.Equal("media_cleanup_failed", CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "media_cleanup_failed"
            })));
        Assert.Null(CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "invented"
            })));
    }

    [Fact]
    public void RuntimeRetryBackoffAccumulatesForSameRevisionAndCapsSafely()
    {
        var accountId = Guid.Parse("2f5179ac-2ba2-40e6-87a9-af71284dad96");
        const long revision = 7;

        var retry = CloakRuntimeHost.CalculateRetry(accountId, revision, null, 0);
        Assert.Equal(1, retry.AttemptCount);
        var firstDelay = retry.Delay;
        for (var expected = 2; expected <= 8; expected++)
        {
            retry = CloakRuntimeHost.CalculateRetry(
                accountId, revision, revision, retry.AttemptCount);
            Assert.Equal(expected, retry.AttemptCount);
        }
        var capped = CloakRuntimeHost.CalculateRetry(
            accountId, revision, revision, retry.AttemptCount);
        Assert.Equal(8, capped.AttemptCount);
        Assert.Equal(retry.Delay, capped.Delay);
        Assert.True(retry.Delay > firstDelay);
        Assert.InRange(retry.Delay.TotalSeconds, 204.8, 307.2);

        var revised = CloakRuntimeHost.CalculateRetry(
            accountId, revision + 1, revision, retry.AttemptCount);
        Assert.Equal(1, revised.AttemptCount);
        Assert.Equal(firstDelay, revised.Delay);
    }

    [Fact]
    public void BridgeTypingResultsRequireExactOperationIdentityAndBooleanOutcome()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadTypingResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "typing_result",
                indicatorId = id,
                succeeded = true
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.True(result.Succeeded);
        Assert.Null(result.Error);

        Assert.False(CloakBridgeProcess.TryReadTypingResult(
            JsonSerializer.SerializeToElement(new
            {
                indicatorId = "not-a-guid",
                succeeded = true
            }), out _, out _));
        Assert.False(CloakBridgeProcess.TryReadTypingResult(
            JsonSerializer.SerializeToElement(new
            {
                indicatorId = id,
                succeeded = "true"
            }), out _, out _));
    }

    [Fact]
    public void BridgeMusicResultsCarryABoundedResultObjectOrTheError()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadMusicResult(JsonSerializer.SerializeToElement(new
        {
            type = "music_result",
            operationId = id,
            succeeded = true,
            result = new { message = "Paused.", volume = 6 }
        }), out var parsedId, out var ok));
        Assert.Equal(id, parsedId);
        Assert.True(ok.Succeeded);
        Assert.Equal("""{"message":"Paused.","volume":6}""", ok.Result.GetRawText());

        Assert.True(CloakBridgeProcess.TryReadMusicResult(JsonSerializer.SerializeToElement(new
        {
            operationId = id,
            succeeded = false,
            error = "The bot is not in a voice channel in this server."
        }), out _, out var failed));
        Assert.Equal((false, "The bot is not in a voice channel in this server."), (failed.Succeeded, failed.Error));

        // A success without a result object, or one too large for a tool result, is a failure.
        foreach (var body in new object?[] { null, "text", new { message = new string('x', 17_000) } })
        {
            Assert.True(CloakBridgeProcess.TryReadMusicResult(JsonSerializer.SerializeToElement(new
            {
                operationId = id,
                succeeded = true,
                result = body
            }), out _, out var invalid));
            Assert.False(invalid.Succeeded);
        }
        Assert.False(CloakBridgeProcess.TryReadMusicResult(JsonSerializer.SerializeToElement(new
        {
            operationId = "not-a-guid",
            succeeded = true,
            result = new { }
        }), out _, out _));
        Assert.False(CloakBridgeProcess.TryReadMusicResult(JsonSerializer.SerializeToElement(new
        {
            operationId = id,
            succeeded = "yes"
        }), out _, out _));
    }

    [Fact]
    public void BridgeActivityResultsRequireExactOperationIdentityAndBooleanOutcome()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadActivityResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "activity_result",
                activityId = id,
                succeeded = true,
                retryable = false
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.True(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Null(result.Error);

        Assert.False(CloakBridgeProcess.TryReadActivityResult(
            JsonSerializer.SerializeToElement(new
            {
                activityId = "not-a-guid",
                succeeded = true,
                retryable = true
            }), out _, out _));
    }

    [Fact]
    public void BridgeQuestionRetirementResultsAreReadByTheirOperationIdentity()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadActivityResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "question_retire_result",
                operationId = id,
                succeeded = false,
                retryable = false,
                error = "Cloak could not find the question card in its conversation."
            }), out var parsedId, out var result, "operationId"));
        Assert.Equal(id, parsedId);
        Assert.Equal((false, false, "Cloak could not find the question card in its conversation."), result);
        // An activity identity is not an operation identity.
        Assert.False(CloakBridgeProcess.TryReadActivityResult(
            JsonSerializer.SerializeToElement(new { activityId = id, succeeded = true, retryable = false }),
            out _, out _, "operationId"));
        Assert.True(typeof(IChannelQuestionRetirementCapability).IsAssignableFrom(typeof(CloakChannelAdapter)));
    }

    [Fact]
    public void BridgeChannelResultsPreserveAuthoritativeTypeAndRejectMalformedTopology()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadChannelResolutionResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "channel_result",
                operationId = id,
                succeeded = true,
                retryable = false,
                channel = new
                {
                    id = "channel",
                    name = "Support",
                    type = 4,
                    typeName = "FORUM",
                    topology = "forum"
                }
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.Equal("forum", result!.Channel!.Topology);
        Assert.Equal(4, result.Channel.Type);

        Assert.False(CloakBridgeProcess.TryReadChannelResolutionResult(
            JsonSerializer.SerializeToElement(new
            {
                operationId = id,
                succeeded = true,
                retryable = false,
                channel = new
                {
                    id = "channel",
                    name = "Support",
                    type = 4,
                    typeName = "FORUM",
                    topology = "invented"
                }
            }), out _, out _));

        Assert.True(CloakBridgeProcess.TryReadChannelResolutionResult(
            JsonSerializer.SerializeToElement(new
            {
                operationId = id,
                succeeded = false,
                retryable = false,
                error = "not visible"
            }), out _, out var failure));
        Assert.Null(failure!.Channel);
        Assert.False(failure.Retryable);
    }

    // A room-guarded leave says whether it left; elsewhere the session it reports is the unchanged one.
    [Fact]
    public void BridgeVoiceLeaveResultsCarryTheirOutcome()
    {
        object Result(object? leave) => new
        {
            type = "voice_result",
            operationId = Guid.NewGuid(),
            succeeded = true,
            leave,
            session = new
            {
                status = "connected",
                scopeId = "server",
                conversationId = "theirs",
                joinedAt = "2026-09-01T00:00:00Z",
                participants = Array.Empty<object>(),
                mediaReady = false,
                mediaState = "unavailable",
                canListen = false,
                canSpeak = false
            }
        };
        Assert.True(CloakBridgeProcess.TryReadVoiceResult(JsonSerializer.SerializeToElement(Result("not_in_room")), out _, out var elsewhere));
        Assert.False(elsewhere!.Left);
        Assert.Equal("theirs", elsewhere.Session!.ConversationId);
        Assert.True(CloakBridgeProcess.TryReadVoiceResult(JsonSerializer.SerializeToElement(Result("left")), out _, out var left));
        Assert.True(left!.Left);
        foreach (var invalid in new object?[] { "maybe", true, 1 })
            Assert.False(CloakBridgeProcess.TryReadVoiceResult(JsonSerializer.SerializeToElement(Result(invalid)), out _, out _));
        // Other operations carry none.
        Assert.True(CloakBridgeProcess.TryReadVoiceResult(JsonSerializer.SerializeToElement(new
        {
            operationId = Guid.NewGuid(),
            succeeded = true,
            session = new { status = "disconnected" }
        }), out _, out var status));
        Assert.Null(status!.Left);
    }

    [Fact]
    public void BridgeVoiceResultsExposeOnlyBoundedSanitizedSessionState()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadVoiceResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "voice_result",
                operationId = id,
                succeeded = true,
                session = new
                {
                    status = "connected",
                    scopeId = "server",
                    conversationId = "voice",
                    joinedAt = "2026-09-01T00:00:00Z",
                    participants = new[]
                    {
                        new
                        {
                            nativeUserId = "user",
                            muted = false,
                            deafened = false,
                            serverMuted = false,
                            serverDeafened = false,
                            reconnecting = false
                        }
                    },
                    mediaReady = true,
                    mediaState = "publishReady",
                    canListen = false,
                    canSpeak = true,
                    token = "must-not-be-read",
                    url = "wss://must-not-be-read.example"
                }
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.True(result!.Succeeded);
        Assert.Equal("voice", result.Session!.ConversationId);
        Assert.Equal("user", Assert.Single(result.Session.Participants!).NativeUserId);

        Assert.False(CloakBridgeProcess.TryReadVoiceResult(
            JsonSerializer.SerializeToElement(new
            {
                operationId = id,
                succeeded = true,
                session = new
                {
                    status = "connected",
                    scopeId = "server",
                    conversationId = "voice",
                    joinedAt = "not-a-time",
                    participants = Array.Empty<object>(),
                    mediaReady = false,
                    mediaState = "unavailable",
                    canListen = false,
                    canSpeak = false
                }
            }), out _, out _));
    }

    [Fact]
    public void CloakBindingTopologyRequiresServerChannelsAndUnscopedDms()
    {
        Assert.Equal(new ChannelNativeAddress("server", "channel", null),
            CloakChannelAdapter.ValidateAddress("group", new("server", "channel", null)));
        Assert.Equal(new ChannelNativeAddress("server", "channel", "thread"),
            CloakChannelAdapter.ValidateAddress("group", new("server", "channel", "thread")));
        Assert.Equal(new ChannelNativeAddress(null, "dm", null),
            CloakChannelAdapter.ValidateAddress("direct", new(null, "dm", null)));
        Assert.Throws<ChannelManagementValidationException>(() =>
            CloakChannelAdapter.ValidateAddress("group", new(null, "channel", null)));
        Assert.Throws<ChannelManagementValidationException>(() =>
            CloakChannelAdapter.ValidateAddress("direct", new("server", "dm", null)));
        Assert.Throws<ChannelManagementValidationException>(() =>
            CloakChannelAdapter.ValidateAddress("direct", new(null, "dm", "thread")));
    }

    private sealed class OutboundPlugin :
        IChannelPlugin,
        IChannelOutboundTextCapability,
        IChannelOutboundDirectMessagesCapability
    {
        public ChannelPluginDescriptor Descriptor { get; } = new(
            "outbound", "Outbound",
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.OutboundDirectMessages, []);
    }

    private sealed class TestTransport(string type) : IChannelRuntimeTransport
    {
        public string ChannelType => type;
        public Task<ChannelSendResult> SendAsync(
            Guid accountId,
            ChannelDelivery delivery,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelSendResult(ChannelSendOutcome.Indeterminate));
    }
}
