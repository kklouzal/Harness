using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed class SynchronousDownload(byte[] content, long? stated = null) : IChannelInboundAttachmentsCapability
    {
        public Task DownloadAsync(ChannelAccountContext account, ChannelAttachmentReference attachment, Func<long, Stream> openDestination,
            CancellationToken cancellationToken)
        {
            var destination = openDestination(stated ?? content.Length);
            for (var offset = 0; offset < content.Length; offset += 64 * 1024)
                destination.Write(content, offset, Math.Min(64 * 1024, content.Length - offset));
            return Task.CompletedTask;
        }

        public long DownloadMemoryWeight(ChannelAttachmentReference attachment) => content.Length;
    }

    private static ChannelAttachmentIngressService Ingress(NativeFixture fixture, AttachmentPlugin plugin) =>
        new(fixture.Factory.Services.GetRequiredService<IConfiguration>(), fixture.Factory.Services, new ChannelAdapterCatalog([plugin]));

    private static ChannelInboundEnvelope TwoFiles(string key) => Envelope(key, "allowed", "retain both exact files") with
    {
        Attachments = [new("first", "first.txt", "file", "text/plain", null, new("server", "channel", null)),
            new("second", "second.txt", "file", "text/plain", null, new("server", "channel", null))]
    };

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelAttachmentCleanupPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData("unavailable")]
        [InlineData("limit")]
        [InlineData("protocol")]
        public async Task SecondFileTerminalFailureRetiresTheFirstCopyBeforeCompletingTheClaim(string kind)
        {
            var plugin = new AttachmentPlugin("first staged bytes"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            Exception failure = kind switch
            {
                "unavailable" => new ChannelAttachmentUnavailableException("second file unavailable", retryable: false),
                "limit" => new ChannelAttachmentLimitException("second file exceeds its limit"),
                "protocol" => new ChannelProtocolException("second file is malformed"),
                _ => throw new InvalidOperationException("Unsupported owned second-file fixture failure.")
            };
            plugin.BeforeDownload = _ => plugin.DownloadCount == 2 ? Task.FromException(failure) : Task.CompletedTask;
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("partial-terminal"), CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(receipt, CancellationToken.None);
            Assert.Equal("failed", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            Assert.Equal(kind == "limit" ? "attachment_limit" : "attachment_unavailable", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source", ("source", receipt.Id)));
            Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM managed_attachment_retirements WHERE source_channel_event_id=@source AND completed_at IS NOT NULL", ("source", receipt.Id)));
            Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", receipt.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM runs WHERE channel_origin_event_id=@source", ("source", receipt.Id)));
            var directory = Path.Combine(fixture.Factory.Services.GetRequiredService<WorkspaceSettings>().EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent), "inbox");
            Assert.True(!Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any());
            Assert.Equal(2, plugin.DownloadCount);
        }

        [PostgreSqlFact]
        public async Task AFileOverThePerFileLimitIsNamedInTheTurnAndTheRestIsDelivered()
        {
            var plugin = new AttachmentPlugin("first staged bytes"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            // The adapter reports the second file too large (Cloak's bridge does, by observed size).
            plugin.BeforeDownload = _ => plugin.DownloadCount == 2
                ? Task.FromException(new ChannelAttachmentTooLargeException("too large", 30 * 1024 * 1024 + 512 * 1024))
                : Task.CompletedTask;
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("one-too-large"), CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(receipt, CancellationToken.None);
            Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            var run = await fixture.ScalarAsync<Guid>("SELECT run_id FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id));
            Assert.Equal("retain both exact files\n\n[Not attached: \"second.txt\" (30.5 MiB), because it is larger than the per-file limit (256 MiB for an image, video or WAV file, 25 MiB for any other file).]",
                await fixture.ScalarAsync<string>("SELECT content FROM messages WHERE run_id=@run AND role='user'", ("run", run)));
            Assert.Equal("first.txt", await fixture.ScalarAsync<string>("""
                SELECT string_agg(a.original_file_name, ',') FROM message_attachments a
                JOIN messages m ON m.id=a.message_id WHERE m.run_id=@run
                """, ("run", run)));
            Assert.Equal(2, plugin.DownloadCount);
        }

        [Fact]
        public void SkippedFilesAreNamedWithTheirSizeAndLimitOnOneLineEach()
        {
            Assert.Null(ChannelStagedAttachments.None.Note);
            var staged = new ChannelStagedAttachments([], [
                new("clip \"final\"\n.mp4", 300 * 1024 * 1024, ChannelSkippedAttachment.FileSize),
                new("big.bin", null, ChannelSkippedAttachment.FileSize),
                new("tail.zip", 20 * 1024 * 1024, ChannelSkippedAttachment.TurnSize)]);
            Assert.Equal(
                "[Not attached: \"clip 'final' .mp4\" (300 MiB), because it is larger than the per-file limit (256 MiB for an image, video or WAV file, 25 MiB for any other file).]\n"
                + "[Not attached: \"big.bin\", because it is larger than the per-file limit (256 MiB for an image, video or WAV file, 25 MiB for any other file).]\n"
                + "[Not attached: \"tail.zip\" (20 MiB), because it would pass the 512 MiB per-message limit.]",
                staged.Note);
        }

        [Fact]
        public async Task ADownloadedFileIsStagedFromItsDownloadBufferWithoutASecondCopy()
        {
            // 48 MiB in 64 KiB writes, as the Cloak adapter copies its spool. The adapter states the length first,
            // so the file lands in one buffer of its size: a growing buffer allocates about 2.7 times the file here
            // (64 MiB retained), and copying the file out of it would add another whole copy. Allocation over the
            // download bounds its peak.
            const int size = 48 * 1024 * 1024;
            var content = new byte[size];
            Random.Shared.NextBytes(content);
            var capability = new SynchronousDownload(content);
            var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "test", ChannelConfiguration.Parse("{}"));
            var reference = new ChannelAttachmentReference("file", "clip.mp4", "file", "video/mp4", null,
                new ChannelNativeAddress("scope", "conversation", null));
            // The fake completes synchronously, so everything below runs and allocates on this thread.
            var before = GC.GetAllocatedBytesForCurrentThread();
            var task = ChannelAttachmentIngressService.DownloadAsync(capability, account, reference, CancellationToken.None);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(task.IsCompletedSuccessfully);
            var downloaded = await task;
            Assert.True(content.AsSpan().SequenceEqual(downloaded.Span));
            Assert.True(MemoryMarshal.TryGetArray(downloaded, out var buffer));
            Assert.Equal(size, buffer.Array!.Length);
            Assert.True(allocated < size + 64 * 1024,
                $"Downloading {size} bytes allocated {allocated} bytes; one buffer of the file's size is {size}.");
        }

        [Fact]
        public async Task ADownloadMustWriteExactlyTheLengthItStated()
        {
            var account = new ChannelAccountContext(Guid.NewGuid(), Guid.NewGuid(), "test", ChannelConfiguration.Parse("{}"));
            var reference = new ChannelAttachmentReference("file", "clip.mp4", "file", "video/mp4", null,
                new ChannelNativeAddress("scope", "conversation", null));
            Task<ReadOnlyMemory<byte>> Download(long stated, int written) => ChannelAttachmentIngressService.DownloadAsync(
                new SynchronousDownload(new byte[written], stated), account, reference, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Download(4, 5));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Download(4, 3));
            Assert.Equal(0, (await Download(0, 0)).Length);
            var tooLarge = await Assert.ThrowsAsync<ChannelAttachmentTooLargeException>(
                () => Download(AttachmentLimits.MediaCeilingBytes + 1, 0));
            Assert.Equal(AttachmentLimits.MediaCeilingBytes + 1, tooLarge.ByteLength);
        }

        // A download leases what its adapter says it costs, not its file's size: a Cloak download weighs more than a file
        // at the ceiling, so it takes turns with a view at the ceiling, and runs beside a smaller one.
        [PostgreSqlFact]
        public async Task ADownloadHoldsTheMediaBudgetItsAdapterStatesForIt()
        {
            var plugin = new AttachmentPlugin("weighted bytes"u8.ToArray()) { MemoryWeight = CloakDownloadMemory.Weight };
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            // No waiting: a download that does not fit now is requeued at once.
            var gate = new MediaMemoryGate(maximumWaiters: 0);
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            var worker = CreateInboxWorker(fixture.Factory, inbox, new ChannelAttachmentIngressService(
                fixture.Factory.Services.GetRequiredService<IConfiguration>(), fixture.Factory.Services, new ChannelAdapterCatalog([plugin]), gate));
            var view = await gate.AcquireAsync(AttachmentLimits.MediaCeilingBytes, TimeSpan.Zero, CancellationToken.None);
            Assert.NotNull(view);
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("weighted-download"), CancellationToken.None);
            var first = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(first, CancellationToken.None);
            Assert.Equal("attachment_retry", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", first.Id)));
            Assert.Equal(0, plugin.DownloadCount);
            view.Dispose();
            using var smallerView = await gate.AcquireAsync(MediaMemoryGate.DefaultBudgetBytes - CloakDownloadMemory.Weight, TimeSpan.Zero, CancellationToken.None);
            Assert.NotNull(smallerView);
            await fixture.ExecAsync("UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@source", ("source", first.Id));
            await worker.ProcessAsync(Require(await inbox.ClaimAsync(CancellationToken.None)), CancellationToken.None);
            Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", first.Id)));
            Assert.Equal(2, plugin.DownloadCount);
            Assert.Equal(MediaMemoryGate.DefaultBudgetBytes - CloakDownloadMemory.Weight, gate.HeldBytes);
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task IntentionalRetryOrBusyRequeueKeepsExactCopiesAndAdmitsThemWithoutRedownload(bool busy)
        {
            var plugin = new AttachmentPlugin("retained staged bytes"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            var worker = CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin));
            Guid? blockingRun = null;
            if (busy)
            {
                await inbox.ReceiveAsync(fixture.AccountContext, Envelope("busy-blocker", "allowed", "active turn"), CancellationToken.None);
                var blocker = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(blocker, CancellationToken.None);
                blockingRun = await fixture.ScalarAsync<Guid>("SELECT run_id FROM channel_inbound_events WHERE id=@source", ("source", blocker.Id));
            }
            else plugin.BeforeDownload = _ => plugin.DownloadCount == 2
                ? Task.FromException(new ChannelAttachmentUnavailableException("retry second file", retryable: true)) : Task.CompletedTask;
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("partial-requeue"), CancellationToken.None);
            var first = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(first, CancellationToken.None);
            Assert.Equal("received", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", first.Id)));
            Assert.Equal(busy ? "waiting_for_active_run" : "attachment_retry", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", first.Id)));
            var kept = await fixture.ScalarAsync<Guid>("SELECT id FROM message_attachments WHERE source_channel_event_id=@source AND native_source_attachment_id='first'", ("source", first.Id));
            var relative = await fixture.ScalarAsync<string>("SELECT workspace_relative_path FROM message_attachments WHERE id=@copy", ("copy", kept));
            var path = Path.Combine(fixture.Factory.Services.GetRequiredService<WorkspaceSettings>().EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent), relative);
            Assert.Equal(plugin.Bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal(busy ? 2L : 1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source AND message_id IS NULL", ("source", first.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM managed_attachment_retirements WHERE source_channel_event_id=@source", ("source", first.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", first.Id)));
            if (blockingRun is not null)
                await CompleteRunAsync(fixture.ConnectionString, blockingRun.Value, fixture.Owner.Id, fixture.Conversation, "complete blocker");
            plugin.BeforeDownload = null;
            await fixture.ExecAsync("UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@source", ("source", first.Id));
            var next = Require(await inbox.ClaimAsync(CancellationToken.None));
            Assert.Equal(first.Id, next.Id);
            Assert.Equal(first.AttemptCount + 1, next.AttemptCount);
            await worker.ProcessAsync(next, CancellationToken.None);
            Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", first.Id)));
            Assert.Equal(kept, await fixture.ScalarAsync<Guid>("SELECT id FROM message_attachments WHERE source_channel_event_id=@source AND native_source_attachment_id='first' AND message_id IS NOT NULL", ("source", first.Id)));
            Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source AND message_id IS NOT NULL", ("source", first.Id)));
            Assert.Equal(busy ? 2 : 3, plugin.DownloadCount);
            Assert.Equal(plugin.Bytes, await File.ReadAllBytesAsync(path));
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UnconfirmedPartialCopyCleanupPreservesBothFailuresAndProcessingOwnershipWithoutReply(bool nativeEdit)
        {
            var plugin = new AttachmentPlugin("expected original"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            var primary = new ChannelAttachmentUnavailableException("second file unavailable", retryable: false);
            Guid copy = default;
            plugin.BeforeDownload = async _ =>
            {
                if (plugin.DownloadCount != 2) return;
                copy = await fixture.ScalarAsync<Guid>("SELECT id FROM message_attachments WHERE owner_user_id=@owner AND native_source_attachment_id='first'");
                var relative = await fixture.ScalarAsync<string>("SELECT workspace_relative_path FROM message_attachments WHERE id=@copy", ("copy", copy));
                var path = Path.Combine(fixture.Factory.Services.GetRequiredService<WorkspaceSettings>().EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent), relative);
                await File.WriteAllBytesAsync(path, "fixture changed bytes"u8.ToArray());
                throw primary;
            };
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("partial-cleanup-held"), CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            var failure = await Assert.ThrowsAsync<ChannelInboxAttachmentCleanupException>(() =>
                CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(receipt, CancellationToken.None));
            var both = Assert.IsType<AggregateException>(failure.InnerException);
            Assert.Same(primary, both.InnerExceptions[0]);
            var cleanup = Assert.IsType<AttachmentRetirementCleanupException>(both.InnerExceptions[1]);
            Assert.Equal("copy_changed", cleanup.ErrorCode);
            await inbox.RecordAttachmentCleanupFailureAsync(receipt, CancellationToken.None);
            Assert.Equal("processing", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            Assert.Equal("attachment_cleanup_pending", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT lease_until IS NOT NULL AND error IS NOT NULL FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", receipt.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM runs WHERE channel_origin_event_id=@source", ("source", receipt.Id)));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NULL AND last_error_code='copy_changed' FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", copy)));
            var workspace = fixture.Factory.Services.GetRequiredService<WorkspaceSettings>().EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent);
            var retainedPath = File.Exists(Path.Combine(workspace, cleanup.Copy.WorkspacePath))
                ? Path.Combine(workspace, cleanup.Copy.WorkspacePath)
                : Path.Combine(fixture.Factory.Services.GetRequiredService<WorkspaceSettings>().ManagedRootPath, cleanup.Copy.QuarantinePath);
            Assert.Equal("fixture changed bytes"u8.ToArray(), await File.ReadAllBytesAsync(retainedPath));
            var attempts = await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", copy));
            await fixture.ExecAsync("UPDATE channel_inbound_events SET lease_until=clock_timestamp()-interval '1 second' WHERE id=@source", ("source", receipt.Id));
            var recovered = Require(await inbox.ClaimAsync(CancellationToken.None));
            Assert.Equal(receipt.Id, recovered.Id);
            Assert.True(recovered.AttachmentCleanupPending);
            Assert.Equal(receipt.AttemptCount + 1, recovered.AttemptCount);
            await Assert.ThrowsAsync<ChannelInboxAttachmentCleanupException>(() =>
                CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(recovered, CancellationToken.None));
            Assert.Equal(2, plugin.DownloadCount);
            Assert.Equal(attempts, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", copy)));
            Assert.Equal("processing", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", receipt.Id)));
            // An obsolete attempt cannot overwrite the newer claim's diagnostic.
            await fixture.ExecAsync("UPDATE channel_inbound_events SET disposition='newer_claim_marker' WHERE id=@source", ("source", receipt.Id));
            await inbox.RecordAttachmentCleanupFailureAsync(receipt, CancellationToken.None);
            Assert.Equal("newer_claim_marker", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
            await inbox.RecordAttachmentCleanupFailureAsync(recovered, CancellationToken.None);
            if (nativeEdit)
            {
                await fixture.Factory.Services.GetRequiredService<ChannelMessageMutationService>().ReceiveAsync(fixture.AccountContext,
                    new("cleanup-new-generation", "edit", receipt.NativeMessageId, "server", "channel", "new payload without those files", []), CancellationToken.None);
                await inbox.RecordAttachmentCleanupFailureAsync(recovered, CancellationToken.None);
                Assert.Equal("message_edited", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                // The old actor fails its exact-generation staging proof and queues
                // the new native payload; its old journal cannot block that payload.
                await CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(recovered, CancellationToken.None);
                var latest = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.False(latest.AttachmentCleanupPending);
                Assert.True(latest.SourceMutationRevision > recovered.SourceMutationRevision);
                Assert.Empty(latest.Attachments);
                await CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(latest, CancellationToken.None);
                Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.Equal(2, plugin.DownloadCount);
                Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NULL FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", copy)));
            }
            // Resolve only this owned fixture corruption; no held retirement escapes
            // into a later test's global background cleanup.
            await File.WriteAllBytesAsync(retainedPath, plugin.Bytes);
            Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString,
                fixture.Factory.Services.GetRequiredService<WorkspaceSettings>().AgentRoots(), cleanup.Copy,
                explicitReconciliation: true, CancellationToken.None));
            if (!nativeEdit)
            {
                plugin.BeforeDownload = null;
                await CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin)).ProcessAsync(recovered, CancellationToken.None);
                Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source AND message_id IS NOT NULL", ("source", receipt.Id)));
                Assert.Equal(4, plugin.DownloadCount);
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeferredCleanupRetainsProcessingForTerminalAndInitialConflictingStagePaths(bool initialConflict)
        {
            var plugin = new AttachmentPlugin("deferred physical copy"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            var worker = CreateInboxWorker(fixture.Factory, inbox, Ingress(fixture, plugin));
            var primary = new ChannelAttachmentUnavailableException("second file failed", retryable: initialConflict);
            plugin.BeforeDownload = _ => plugin.DownloadCount == 2 ? Task.FromException(primary) : Task.CompletedTask;
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("deferred-cleanup"), CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            Guid? originalCopy = null;
            if (initialConflict)
            {
                await worker.ProcessAsync(receipt, CancellationToken.None); // Intentional retry retains the first exact copy.
                originalCopy = await fixture.ScalarAsync<Guid>("SELECT id FROM message_attachments WHERE source_channel_event_id=@source AND message_id IS NULL", ("source", receipt.Id));
                // Model the durable native edit phase followed by process loss
                // BEFORE its separate post-COMMIT discard. Calling ReceiveAsync
                // to completion would already remove this conflict, never testing
                // Stage's boundary. The real semantic trigger owns the revision.
                var replacement = TwoFiles("replacement") with
                {
                    Attachments = [new("first", "renamed-first.txt", "file", "text/plain", null, new("server", "channel", null)),
                        new("second", "second.txt", "file", "text/plain", null, new("server", "channel", null))]
                };
                await fixture.ExecAsync("""
                    UPDATE channel_inbound_events SET native_attachments=@attachments::jsonb,content=@content,
                        disposition='message_edited',available_at=clock_timestamp()
                    WHERE id=@source AND owner_user_id=@owner AND account_id=@account
                        AND status='received' AND source_mutation_revision=@revision;
                    """, ("source", receipt.Id), ("revision", receipt.SourceMutationRevision),
                    ("attachments", JsonSerializer.Serialize(replacement.Attachments)), ("content", replacement.Content!));
                var next = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(receipt.Id, next.Id);
                Assert.Equal(receipt.SourceMutationRevision + 1, next.SourceMutationRevision);
                receipt = next;
                plugin.BeforeDownload = null;
            }

            // Owner-scoped fixture-only admission simulates another maintenance
            // owner deferring this exact receipt before the foreground cleanup call.
            var trigger = "zz_defer_retirement_" + Guid.NewGuid().ToString("N");
            await fixture.ExecAsync($"""
                CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $fixture$
                BEGIN
                    IF NEW.owner_user_id='{fixture.Owner.Id:D}'::uuid THEN
                        NEW.available_at := clock_timestamp()+interval '1 hour';
                    END IF;
                    RETURN NEW;
                END $fixture$;
                CREATE TRIGGER {trigger} BEFORE INSERT ON managed_attachment_retirements
                    FOR EACH ROW EXECUTE FUNCTION {trigger}();
                """);
            Exception? primaryFailure = null;
            try
            {
                var failed = await Assert.ThrowsAsync<ChannelInboxAttachmentCleanupException>(() => worker.ProcessAsync(receipt, CancellationToken.None));
                AttachmentRetirementCleanupException cleanup;
                if (initialConflict)
                    cleanup = Assert.IsType<AttachmentRetirementCleanupException>(failed.InnerException);
                else
                {
                    var both = Assert.IsType<AggregateException>(failed.InnerException);
                    Assert.Same(primary, both.InnerExceptions[0]);
                    cleanup = Assert.IsType<AttachmentRetirementCleanupException>(both.InnerExceptions[1]);
                }
                Assert.Equal("cleanup_unavailable", cleanup.ErrorCode);
                Assert.Equal(receipt.SourceMutationRevision, cleanup.Copy.ChannelSourceMutationRevision);
                if (originalCopy is not null) Assert.Equal(originalCopy.Value, cleanup.Copy.Id);
                // Intentionally omit the outer failure diagnostic: process loss
                // after retirement COMMIT must still leave atomic containment.
                Assert.Equal("processing", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.Equal("attachment_cleanup_pending", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.True(await fixture.ScalarAsync<bool>("SELECT lease_until IS NOT NULL FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NULL AND available_at>clock_timestamp() AND reason='channel_discarded' AND channel_source_mutation_revision=@revision FROM managed_attachment_retirements WHERE attachment_id=@copy",
                    ("revision", receipt.SourceMutationRevision), ("copy", cleanup.Copy.Id)));
                Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", cleanup.Copy.Id)));
                Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source", ("source", receipt.Id)));
                Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", receipt.Id)));
                Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM runs WHERE channel_origin_event_id=@source", ("source", receipt.Id)));
                var settings = fixture.Factory.Services.GetRequiredService<WorkspaceSettings>();
                var originalPath = Path.Combine(settings.EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent), cleanup.Copy.WorkspacePath);
                Assert.Equal(plugin.Bytes, await File.ReadAllBytesAsync(originalPath));
                Assert.Equal(2, plugin.DownloadCount);
                await fixture.ExecAsync("UPDATE channel_inbound_events SET lease_until=clock_timestamp()-interval '1 second' WHERE id=@source", ("source", receipt.Id));
                var recovered = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.True(recovered.AttachmentCleanupPending);
                Assert.Equal(receipt.AttemptCount + 1, recovered.AttemptCount);
                await Assert.ThrowsAsync<ChannelInboxAttachmentCleanupException>(() => worker.ProcessAsync(recovered, CancellationToken.None));
                Assert.Equal(2, plugin.DownloadCount);
                Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", cleanup.Copy.Id)));
                Assert.Equal(plugin.Bytes, await File.ReadAllBytesAsync(originalPath));
                Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, settings.AgentRoots(), cleanup.Copy,
                    explicitReconciliation: true, CancellationToken.None));
                Assert.False(File.Exists(originalPath));
                Assert.False(await inbox.HasPendingCurrentAttachmentCleanupAsync(recovered, CancellationToken.None));
                plugin.BeforeDownload = null;
                await worker.ProcessAsync(recovered, CancellationToken.None);
                Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source AND message_id IS NOT NULL", ("source", receipt.Id)));
                Assert.Equal(4, plugin.DownloadCount);
                Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", receipt.Id)));
            }
            catch (Exception failure) { primaryFailure = failure; throw; }
            finally
            {
                try { await fixture.ExecAsync($"DROP TRIGGER IF EXISTS {trigger} ON managed_attachment_retirements; DROP FUNCTION IF EXISTS {trigger}()"); }
                catch (Exception cleanup) when (primaryFailure is not null) { throw new AggregateException(primaryFailure, cleanup); }
            }
        }

        [PostgreSqlFact]
        public async Task TwoNativeEditsKeepOldRetirementSeparateFromTheCurrentCleanupOperation()
        {
            var plugin = new AttachmentPlugin("generation-owned bytes"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            var ingress = Ingress(fixture, plugin);
            var worker = CreateInboxWorker(fixture.Factory, inbox, ingress);
            var settings = fixture.Factory.Services.GetRequiredService<WorkspaceSettings>();
            var heldCopies = new List<AttachmentRetirementCleanupException>();
            plugin.BeforeDownload = async _ =>
            {
                if (plugin.DownloadCount is not (2 or 4)) return;
                var copy = await fixture.ScalarAsync<Guid>("SELECT id FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL ORDER BY created_at DESC,id DESC LIMIT 1");
                var relative = await fixture.ScalarAsync<string>("SELECT workspace_relative_path FROM message_attachments WHERE id=@copy", ("copy", copy));
                await File.WriteAllBytesAsync(Path.Combine(settings.EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent), relative), "changed owned copy"u8.ToArray());
                throw new ChannelAttachmentUnavailableException("second generation file failed", retryable: false);
            };
            await inbox.ReceiveAsync(fixture.AccountContext, TwoFiles("two-generation-cleanup"), CancellationToken.None);
            var original = Require(await inbox.ClaimAsync(CancellationToken.None));
            async Task HoldAsync(ChannelInboundReceipt receipt)
            {
                var failure = await Assert.ThrowsAsync<ChannelInboxAttachmentCleanupException>(() => worker.ProcessAsync(receipt, CancellationToken.None));
                var aggregate = Assert.IsType<AggregateException>(failure.InnerException);
                var cleanup = Assert.IsType<AttachmentRetirementCleanupException>(aggregate.InnerExceptions[1]);
                Assert.Equal("copy_changed", cleanup.ErrorCode);
                Assert.Equal(receipt.SourceMutationRevision, cleanup.Copy.ChannelSourceMutationRevision);
                heldCopies.Add(cleanup);
                await inbox.RecordAttachmentCleanupFailureAsync(receipt, CancellationToken.None);
            }
            await HoldAsync(original);
            var mutations = fixture.Factory.Services.GetRequiredService<ChannelMessageMutationService>();
            await mutations.ReceiveAsync(fixture.AccountContext,
                new("cleanup-edit-one", "edit", original.NativeMessageId, "server", "channel", "intermediate replacement", []), CancellationToken.None);
            var replacement = TwoFiles("replacement") with
            {
                Attachments = [new("replacement-first", "replacement-first.txt", "file", "text/plain", null, new("server", "channel", null)),
                    new("replacement-second", "replacement-second.txt", "file", "text/plain", null, new("server", "channel", null))]
            };
            await mutations.ReceiveAsync(fixture.AccountContext,
                new("cleanup-edit-two", "edit", original.NativeMessageId, "server", "channel", replacement.Content,
                    replacement.Attachments.Select(attachment => new ChannelMessageMutationAttachment(
                        attachment.NativeId, attachment.FileName, attachment.Kind, attachment.MediaType)).ToArray()), CancellationToken.None);
            await worker.ProcessAsync(original, CancellationToken.None); // Old actor only requeues the changed source.
            var current = Require(await inbox.ClaimAsync(CancellationToken.None));
            Assert.False(current.AttachmentCleanupPending);
            Assert.Equal(original.SourceMutationRevision + 2, current.SourceMutationRevision);
            await HoldAsync(current);
            Assert.Equal(4, plugin.DownloadCount);
            Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM managed_attachment_retirements WHERE source_channel_event_id=@source AND completed_at IS NULL", ("source", original.Id)));
            Assert.True(await inbox.HasPendingCurrentAttachmentCleanupAsync(current, CancellationToken.None));
            await ingress.DiscardAsync(original, CancellationToken.None); // Stale attempt/generation cannot relabel either journal.
            await inbox.RecordAttachmentCleanupFailureAsync(original, CancellationToken.None);
            Assert.Equal(current.SourceMutationRevision, await fixture.ScalarAsync<long>("SELECT channel_source_mutation_revision FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", heldCopies[1].Copy.Id)));
            var tampering = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecAsync(
                "UPDATE managed_attachment_retirements SET channel_source_mutation_revision=@revision WHERE attachment_id=@copy",
                ("revision", current.SourceMutationRevision), ("copy", heldCopies[0].Copy.Id)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, tampering.SqlState);

            async Task ResolveAsync(AttachmentRetirementCleanupException held)
            {
                var originalPath = Path.Combine(settings.EnsureAgentWorkspace(fixture.Owner.Id, fixture.Agent), held.Copy.WorkspacePath);
                var path = File.Exists(originalPath) ? originalPath : Path.Combine(settings.ManagedRootPath, held.Copy.QuarantinePath);
                await File.WriteAllBytesAsync(path, plugin.Bytes);
                Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, settings.AgentRoots(), held.Copy,
                    explicitReconciliation: true, CancellationToken.None));
            }
            await ResolveAsync(heldCopies[1]);
            Assert.False(await inbox.HasPendingCurrentAttachmentCleanupAsync(current, CancellationToken.None));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NULL AND channel_source_mutation_revision=@revision FROM managed_attachment_retirements WHERE attachment_id=@copy",
                ("revision", original.SourceMutationRevision), ("copy", heldCopies[0].Copy.Id)));
            var oldAttempts = await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", heldCopies[0].Copy.Id));
            await fixture.ExecAsync("UPDATE channel_inbound_events SET lease_until=clock_timestamp()-interval '1 second' WHERE id=@source", ("source", original.Id));
            var recovered = Require(await inbox.ClaimAsync(CancellationToken.None));
            Assert.True(recovered.AttachmentCleanupPending);
            Assert.Equal(current.SourceMutationRevision, recovered.SourceMutationRevision);
            plugin.BeforeDownload = null;
            await worker.ProcessAsync(recovered, CancellationToken.None);
            Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", original.Id)));
            Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@source AND message_id IS NOT NULL", ("source", original.Id)));
            Assert.Equal(6, plugin.DownloadCount);
            Assert.Equal(oldAttempts, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@copy", ("copy", heldCopies[0].Copy.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_outbox WHERE source_event_id=@source", ("source", original.Id)));
            await ResolveAsync(heldCopies[0]); // Do not leak a held fixture journal into later background cleanup.
        }
    }
}
