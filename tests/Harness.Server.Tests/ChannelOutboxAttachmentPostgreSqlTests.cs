using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private static async Task<byte[]> ReadAllAsync(ChannelAttachmentUpload file)
    {
        await using var stream = await file.OpenReadAsync(CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelOutboxAttachmentPostgreSqlCases
    {
        // The claim reads each file's description only. Its bytes are read when the transport opens the file, which Cloak does
        // only for the files it sends and only under its media lease, so a delivery holds no file in memory while it waits,
        // and none it will skip. Content is never rewritten in production; the test rewrites it to observe when it is read.
        [PostgreSqlFact]
        public async Task AClaimHoldsNoFileBytesAndEachFileIsReadOnlyWhenTheTransportOpensIt()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-lazy-files-{Guid.NewGuid():N}", "Lazy outbound files"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));
                await inbox.ReceiveAsync(account, Envelope("lazy-files", "allowed", "make files"), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id, "two files");
                var messageId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM messages WHERE run_id=@id AND role='assistant'", runId);
                await InsertMessageAttachmentAsync(connectionString, owner.Id, conversation.AgentId, conversation.Id, messageId,
                    "first bytes"u8.ToArray(), ordinal: 0, fileName: "first.txt");
                await InsertMessageAttachmentAsync(connectionString, owner.Id, conversation.AgentId, conversation.Id, messageId,
                    "second bytes"u8.ToArray(), ordinal: 1, fileName: "second.txt");
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                Assert.True(await outbox.PrepareNextPresentationAsync(owner.Id, CancellationToken.None));
                // A generated file (a coding turn's diff) is stored with the row before the claim.
                await ExecuteAsync(connectionString, """
                    UPDATE channel_outbox
                    SET generated_file_name='turn.diff', generated_file_media_type='text/x-diff', generated_file='diff one'::bytea
                    WHERE source_run_id=@id;
                    """, runId);

                var item = Require(await outbox.ClaimAsync(CancellationToken.None));
                var files = item.Delivery.Attachments!;
                Assert.Equal(["first.txt", "second.txt", "turn.diff"], files.Select(file => file.FileName));
                Assert.Equal([11L, 12L, 8L], files.Select(file => file.ByteLength));

                await ExecuteAsync(connectionString, """
                    UPDATE message_attachments SET content='FIRST BYTES'::bytea WHERE message_id=@id AND ordinal=0;
                    DELETE FROM message_attachments WHERE message_id=@id AND ordinal=1;
                    """, messageId);
                await ExecuteAsync(connectionString,
                    "UPDATE channel_outbox SET generated_file='DIFF ONE'::bytea WHERE id=@id", item.Id);
                Assert.Equal("FIRST BYTES"u8.ToArray(), await ReadAllAsync(files[0]));
                Assert.Equal("DIFF ONE"u8.ToArray(), await ReadAllAsync(files[2]));
                // A file gone since the claim (its message was deleted) sent nothing: the delivery is retryable, and its next
                // claim reads the delivery again.
                var gone = await Assert.ThrowsAsync<ChannelAttachmentUnavailableException>(() => ReadAllAsync(files[1]));
                Assert.True(gone.Retryable);
                Assert.Contains("second.txt", gone.Message, StringComparison.Ordinal);
                await outbox.CompleteAsync(item, new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // A send refused because the server's media budget is busy is back-pressure. The outbox queues it again as it was,
        // without counting an attempt, so a saturation longer than eight attempts' backoff delays it but never fails it.
        [PostgreSqlFact]
        public async Task ADeliveryDeferredByABusyMediaBudgetUsesNoAttemptAndOutlastsTheRetryLimit()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-deferred-{Guid.NewGuid():N}", "Deferred delivery"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));
                await inbox.ReceiveAsync(account, Envelope("deferred", "allowed", "hello"), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.True(await inbox.FinishWithResponseAsync(receipt, "ignored", "test_reply", "reply", CancellationToken.None));
                const string busy = "The server has too much media in memory to send these attachments now; this delivery was not dispatched.";

                Guid? deliveryId = null;
                for (var refusal = 1; refusal <= 10; refusal++)
                {
                    var item = Require(await outbox.ClaimAsync(CancellationToken.None));
                    deliveryId ??= item.Id;
                    Assert.Equal(deliveryId, item.Id);
                    Assert.Equal(1, item.AttemptNumber);
                    await outbox.CompleteAsync(item, new(ChannelSendOutcome.Deferred, busy), CancellationToken.None);
                    Assert.Equal("queued", await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.Equal(0, await ScalarAsync<int>(connectionString,
                        "SELECT attempt_count FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                        "SELECT count(*) FROM channel_delivery_attempts WHERE outbox_id=@id", item.Id));
                    Assert.Equal(busy, await ScalarAsync<string>(connectionString,
                        "SELECT last_error FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.True(await ScalarAsync<bool>(connectionString, """
                        SELECT available_at > clock_timestamp() + interval '10 seconds' AND lease_until IS NULL
                        FROM channel_outbox WHERE id=@id
                        """, item.Id));
                    // It waits for its delay before its next claim.
                    Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                    await ExecuteAsync(connectionString,
                        "UPDATE channel_outbox SET available_at=clock_timestamp() WHERE id=@id", item.Id);
                }

                var sent = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(1, sent.AttemptNumber);
                await outbox.CompleteAsync(sent, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-sent"), CancellationToken.None);
                Assert.Equal("sent", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", sent.Id));
                Assert.Equal("sent", await ScalarAsync<string>(connectionString,
                    "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id AND attempt_number=1", sent.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // A transport may stop reading a stored file part-way: its bridge stops while it stages the file (the read is cancelled),
        // or the copy fails. A cancelled read reports the cancellation, never a storage failure, so Cloak's send stays Retryable
        // (nothing dispatched) instead of escaping as an exception the outbox records as Indeterminate. Disposing the stream
        // after a partial read releases its owner scope and the transaction it reads in.
        [PostgreSqlFact]
        public async Task AStoredFileReadStoppedPartWayReleasesItsScopeAndACancellationStaysACancellation()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-file-cancel-{Guid.NewGuid():N}", "Cancelled file read"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));
                await inbox.ReceiveAsync(account, Envelope("cancel-file", "allowed", "make a file"), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id, "one file");
                var messageId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM messages WHERE run_id=@id AND role='assistant'", runId);
                var bytes = new byte[8 * 1024 * 1024];
                Random.Shared.NextBytes(bytes);
                await InsertMessageAttachmentAsync(connectionString, owner.Id, conversation.AgentId, conversation.Id, messageId,
                    bytes, fileName: "large.bin");
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                Assert.True(await outbox.PrepareNextPresentationAsync(owner.Id, CancellationToken.None));
                var item = Require(await outbox.ClaimAsync(CancellationToken.None));
                var file = Assert.Single(item.Delivery.Attachments!);

                var buffer = new byte[64 * 1024];
                var partial = await file.OpenReadAsync(CancellationToken.None);
                Assert.True(await partial.ReadAsync(buffer, CancellationToken.None) > 0);
                await partial.DisposeAsync();
                // Nothing of the read lingers: its session is idle (back in the pool), neither still sending nor in a transaction.
                Assert.Equal(0L, await ScalarAsync<long>(connectionString, """
                    SELECT count(*) FROM pg_stat_activity
                    WHERE state<>'idle' AND query LIKE 'SELECT content FROM message_attachments%'
                      AND application_name = current_setting('application_name')
                      AND pid<>pg_backend_pid() AND @id::uuid IS NOT NULL
                    """, item.Id));

                using (var stop = new CancellationTokenSource())
                {
                    var stream = await file.OpenReadAsync(stop.Token);
                    Assert.True(await stream.ReadAsync(buffer, stop.Token) > 0);
                    await stop.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    {
                        while (await stream.ReadAsync(buffer, stop.Token) > 0) { }
                    });
                    await stream.DisposeAsync();
                }
                // The file reads whole again.
                Assert.Equal(bytes, await ReadAllAsync(file));
                await outbox.CompleteAsync(item, new(ChannelSendOutcome.Retryable, "stopped"), CancellationToken.None);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
