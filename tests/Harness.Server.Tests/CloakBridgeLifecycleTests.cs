using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CloakBridgeLifecycleTests(CloakSupervisorFixture native) : IClassFixture<CloakSupervisorFixture>
{
    [Fact]
    public async Task RetainedProofInodeCannotAuthorizeDeletingAReplacementName()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-proof-inode-").FullName;
        var proof = new CloakSettlementFile(root);
        proof.Initialize();
        try
        {
            File.Delete(proof.Path);
            await File.WriteAllTextAsync(proof.Path, "foreign replacement");
            var failure = Assert.Throws<ChannelAuthenticationUnavailableException>(proof.Dispose);
            Assert.Contains("replacement was not deleted", failure.Message);
            Assert.Equal("foreign replacement", await File.ReadAllTextAsync(proof.Path));
            File.Delete(proof.Path); // Explicit fixture-owned replacement cleanup.
            proof.Dispose();
        }
        finally
        {
            if (File.Exists(proof.Path)) File.Delete(proof.Path);
            proof.Dispose();
            Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedPipeDecoderRejectsOversizeOrMalformedUtf8BeforeParsing(bool malformed)
    {
        var bytes = malformed ? new byte[] { 0xff, (byte)'\n' } : new byte[8_388_608 + 1];
        await using var stream = new MemoryStream(bytes, writable: false);
        var decode = async () =>
        {
            await foreach (var _ in CloakBridgeProcess.ReadBoundedLinesAsync(stream))
                throw new InvalidOperationException("Invalid external data must not yield a line.");
        };
        if (malformed) await Assert.ThrowsAsync<DecoderFallbackException>(decode);
        else await Assert.ThrowsAsync<ChannelProtocolException>(decode);
        Assert.True(stream.Position <= 8_388_608 + 16_384);
    }

    [Fact]
    public async Task BoundedPipeDecoderPreservesSplitUnicodeAndRejectsIncompleteEof()
    {
        await using var valid = new MemoryStream(Encoding.UTF8.GetBytes("{\"text\":\"🐈\"}\r\n{}\n"));
        var lines = new List<string>();
        await foreach (var line in CloakBridgeProcess.ReadBoundedLinesAsync(valid)) lines.Add(line);
        Assert.Equal(["{\"text\":\"🐈\"}", "{}"], lines);
        await using var partial = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        await Assert.ThrowsAsync<ChannelProtocolException>(async () =>
        {
            await foreach (var _ in CloakBridgeProcess.ReadBoundedLinesAsync(partial)) { }
        });
    }

    [Fact]
    public async Task ConcurrentDisposersJoinOneCleanupBeforeReleasingProcessAndOperations()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-dispose-").FullName;
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const readline=require('node:readline');
            readline.createInterface({input:process.stdin}).on('line', line=>{
              const command=JSON.parse(line);
              if(command.type==='stop') process.exit(0);
              process.stdout.write('{"type":"test_callback"}\n');
            });
            """;
        var bridge = StartFakeBridge(root, script, async _ =>
        {
            callbackEntered.TrySetResult();
            await releaseCallback.Task;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await bridge.SetForumTargetsAsync([], deadline.Token);
            await callbackEntered.Task.WaitAsync(deadline.Token);
            var first = bridge.DisposeAsync().AsTask();
            var second = bridge.DisposeAsync().AsTask();
            Assert.Same(first, second);
            Assert.False(first.IsCompleted);
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => bridge.SetForumTargetsAsync([], deadline.Token));
            releaseCallback.TrySetResult();
            await first.WaitAsync(deadline.Token);
            Assert.True(bridge.HasExited);
            Assert.True(bridge.ProcessSettlementConfirmed);
            await bridge.DisposeAsync();
        }
        finally
        {
            releaseCallback.TrySetResult();
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LateTypingAcknowledgementCannotCompleteANewerStateChange()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-typing-").FullName;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const readline = require('node:readline');
            const emit = value => process.stdout.write(JSON.stringify(value)+'\n');
            let old, current;
            readline.createInterface({input:process.stdin}).on('line', line => {
              const c=JSON.parse(line);
              if(c.type==='stop') process.exit(0);
              if(c.type==='typing' && c.isTyping) {old=c;emit({type:'test_first'});}
              else if(c.type==='typing') {
                current=c;
                if(old.indicatorId===current.indicatorId || old.stateId!==current.stateId)
                  throw new Error('Typing operations must be unique with stable state identity');
                emit({type:'typing_result',indicatorId:old.indicatorId,succeeded:true});
                emit({type:'test_second'});
              } else if(c.type==='forum_targets')
                emit({type:'typing_result',indicatorId:current.indicatorId,succeeded:false,error:'current update failed'});
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_first") first.TrySetResult();
            if (value.GetProperty("type").GetString() == "test_second") second.TrySetResult();
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var indicator = new ChannelTypingIndicator(Guid.NewGuid(), "group", new("server", "channel", null), null);
            var start = bridge.SetTypingAsync(indicator, true, caller.Token);
            await first.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
            var stop = bridge.SetTypingAsync(indicator, false, deadline.Token);
            await second.Task.WaitAsync(deadline.Token);
            await bridge.SetForumTargetsAsync([], deadline.Token);
            var error = await Assert.ThrowsAsync<ChannelProtocolException>(() => stop);
            Assert.Contains("current update failed", error.Message);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DefinitelyUnsentFailuresAndPrecancelledCallsDoNotConsumePendingSlots()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-unsent-").FullName;
        const string script = """
            const readline = require('node:readline');
            readline.createInterface({input: process.stdin}).on('line', line => {
              const c = JSON.parse(line);
              if (c.type === 'stop') process.exit(0);
              if (c.type === 'send') process.stdout.write(JSON.stringify({type:'send_result',
                deliveryId:c.deliveryId, outcome:'sent', externalMessageId:'confirmed'})+'\n');
            });
            """;
        var bridge = StartFakeBridge(root, script, _ => Task.CompletedTask);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            for (var i = 0; i < 20; i++)
            {
                var delivery = new ChannelDelivery(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "hello");
                var failed = await bridge.SendAsync(delivery with
                {
                    Attachments = [new("invalid.txt", "file", "text/plain", -1,
                        _ => throw new InvalidOperationException("Invalid attachment must not be opened."))]
                }, deadline.Token);
                Assert.Equal(ChannelSendOutcome.Failed, failed.Outcome);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    bridge.SendAsync(delivery with { Id = Guid.NewGuid() }, cancelled.Token));
            }
            Assert.DoesNotContain(Directory.EnumerateFiles(root),
                path => !path.EndsWith(".settlement", StringComparison.Ordinal));
            var sent = await bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null),
                null, null, "still has capacity"), deadline.Token);
            Assert.Equal(ChannelSendOutcome.Sent, sent.Outcome);
            Assert.Equal("confirmed", sent.ExternalMessageId);
        }
        finally
        {
            await bridge.DisposeAsync();
            Assert.Empty(Directory.EnumerateFiles(root));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ShutdownIsBoundedWhenChildStopsConsumingStdinWithWriterHoldingLock()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-stalled-").FullName;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Keep stdin open but never consume it. The readable buffer/OS pipe is
        // smaller than the bounded 2 MiB command, so the writer cannot finish.
        const string script = """
            process.stdin.on('readable', () => {});
            process.stdout.write(JSON.stringify({type:'test_ready'})+'\n');
            """;
        CloakBridgeProcess? bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_ready") ready.TrySetResult();
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            await ready.Task.WaitAsync(deadline.Token);
            var write = bridge.WriteAsync(new { type = "test_large", content = new string('x', 2 * 1024 * 1024) },
                CancellationToken.None, () => writing.TrySetResult());
            await writing.Task.WaitAsync(deadline.Token);
            await bridge.DisposeAsync().AsTask().WaitAsync(deadline.Token);
            bridge = null;
            var failure = await Record.ExceptionAsync(() => write.WaitAsync(deadline.Token));
            Assert.NotNull(failure);
            Assert.True(write.IsCompleted, "Shutdown must physically join the writer before returning.");
            Assert.False(deadline.IsCancellationRequested, "Owned writer cancellation is not expiry of the test deadline.");
        }
        finally
        {
            if (bridge is not null) await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABridgeThatStopsEndsTheWaitForItsVerdictAtOnce(bool answers)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-verdict-").FullName;
        var verdict = new TaskCompletionSource<CloakBridgeIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = StartFakeBridge(root, answers ? "process.stdout.write('{\"type\":\"ready\"}\\n')" : "process.exit(1)", _ =>
        {
            verdict.TrySetResult(new("bot", "Bot"));
            return Task.CompletedTask;
        });
        try
        {
            // Far longer than the bridge lives: only its end, or its answer, can finish the wait in time.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var waiting = CloakBridgeLauncher.WaitForVerdictAsync(verdict.Task, bridge.OutputEnded, deadline.Token);
            if (answers) Assert.Equal(new CloakBridgeIdentity("bot", "Bot"), await waiting);
            else Assert.Contains("stopped before", (await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => waiting)).Message);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ACallerCancelledDuringItsLineNeverLeavesHalfOfItBeforeTheNextCommand()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-line-").FullName;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        // The bridge is busy until "resume" exists, so the 2 MiB line cannot fit into the pipe before it is cancelled.
        const string script = """
            const fs = require('node:fs');
            const emit = value => process.stdout.write(JSON.stringify(value)+'\n');
            emit({type:'test_ready'});
            const waiting = setInterval(() => {
              if (!fs.existsSync('resume')) return;
              clearInterval(waiting);
              require('node:readline').createInterface({input:process.stdin}).on('line', line => {
                let command;
                try { command = JSON.parse(line); }
                catch { emit({type:'test_line',kind:'malformed'}); return; }
                if (command.type === 'stop') process.exit(0);
                emit({type:'test_line',kind:command.type});
              });
            }, 10);
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_ready") ready.TrySetResult();
            else
            {
                lines.Add(value.GetProperty("kind").GetString()!);
                if (lines.Count == 2) received.TrySetResult();
            }
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            await ready.Task.WaitAsync(deadline.Token);
            var cancelled = bridge.WriteAsync(new { type = "test_large", content = new string('x', 2 * 1024 * 1024) },
                caller.Token, () => writing.TrySetResult());
            await writing.Task.WaitAsync(deadline.Token);
            await Task.Delay(200, deadline.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(deadline.Token));
            var next = bridge.WriteAsync(new { type = "test_next" }, deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(root, "resume"), "", deadline.Token);
            await next;
            await received.Task.WaitAsync(deadline.Token);
            Assert.Equal(["test_large", "test_next"], lines);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PlaybackReadinessUsesSnapshotWireWhilePublicStatusRequestsFreshRoster()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-playback-status-").FullName;
        const string script = """
            const readline = require('node:readline');
            const fs = require('node:fs');
            readline.createInterface({input:process.stdin}).on('line', line => {
              const c = JSON.parse(line);
              if (c.type === 'stop') process.exit(0);
              if (c.type === 'voice_status') {
                fs.appendFileSync('voice-status-requests.jsonl', JSON.stringify(c)+'\n');
                process.stdout.write(JSON.stringify({type:'voice_result',operationId:c.operationId,
                  succeeded:true,session:{status:'disconnected'}})+'\n');
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, _ => Task.CompletedTask);
        Exception? primary = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var snapshot = await bridge.ReadPlaybackSessionAsync(deadline.Token);
            var fresh = await bridge.ReadVoiceSessionAsync(deadline.Token);
            Assert.Equal("disconnected", snapshot.Status);
            Assert.Equal("disconnected", fresh.Status);
            var requests = await File.ReadAllLinesAsync(
                Path.Combine(root, "voice-status-requests.jsonl"), deadline.Token);
            Assert.Equal(2, requests.Length);
            using var snapshotRequest = JsonDocument.Parse(requests[0]);
            using var freshRequest = JsonDocument.Parse(requests[1]);
            Assert.Equal(JsonValueKind.False,
                snapshotRequest.RootElement.GetProperty("refreshRoster").ValueKind);
            Assert.Equal(JsonValueKind.True,
                freshRequest.RootElement.GetProperty("refreshRoster").ValueKind);
            Assert.NotEqual(
                snapshotRequest.RootElement.GetProperty("operationId").GetGuid(),
                freshRequest.RootElement.GetProperty("operationId").GetGuid());
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try
            {
                await bridge.DisposeAsync();
                Directory.Delete(root, recursive: true);
            }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Playback-status fixture and owned cleanup failed.", primary, cleanup); }
        }
    }

    private CloakBridgeProcess StartFakeBridge(string root, string script, Func<JsonElement, Task> onEvent, MediaMemoryGate? memory = null)
    {
        var proof = new CloakSettlementFile(root);
        proof.Initialize();
        var start = new ProcessStartInfo(native.ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root
        };
        start.ArgumentList.Add(proof.Path);
        start.ArgumentList.Add("node");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add(script);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Fake bridge did not start.");
        var bridge = new CloakBridgeProcess(process, root, onEvent, NullLogger.Instance, proof, memory ?? new MediaMemoryGate());
        try
        {
            bridge.WaitSupervisorReadyAsync(CancellationToken.None).GetAwaiter().GetResult();
            bridge.StartReading();
            return bridge;
        }
        catch (Exception primary)
        {
            try { bridge.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception cleanup) { throw new AggregateException("Fixture startup and owned native cleanup failed.", primary, cleanup); }
            throw;
        }
    }

    // The bridge holds a send's files in memory until the send completes, beside a download on its own queue, so the
    // send's included bytes count against the server's one media budget from before dispatch to its outcome. A send that
    // cannot get its turn is not dispatched and is deferred (back-pressure, no attempt used). Core reads only the files
    // Cloak sends, and only once the lease is held; a file over Cloak's limits is never read.
    [Fact]
    public async Task AttachmentSendsHoldTheirBytesInTheServerMediaBudgetUntilTheirOutcome()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-media-budget-").FullName;
        var dispatched = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
        const string script = """
            const readline=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');let pending=null;
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='send'){pending=c;emit({type:'test_dispatched',deliveryId:c.deliveryId});}
              if(c.type==='forum_targets'&&pending){
                emit({type:'send_result',deliveryId:pending.deliveryId,outcome:'sent',externalMessageId:'accepted'});pending=null;}
            });
            """;
        // No waiting room: a send that does not fit now is refused at once.
        var memory = new MediaMemoryGate(budgetBytes: 100, maximumWaiters: 0);
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_dispatched") dispatched.Writer.TryWrite(value.GetProperty("deliveryId").GetGuid());
            return Task.CompletedTask;
        }, memory);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var heldWhenRead = new List<long>();
            ChannelDelivery Delivery(int bytes) => new(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "attached",
                Attachments: [new("file.bin", "file", "application/octet-stream", bytes, _ =>
                    {
                        heldWhenRead.Add(memory.HeldBytes);
                        return Task.FromResult<Stream>(new MemoryStream(new byte[bytes], writable: false));
                    }),
                    new("large.bin", "file", "application/octet-stream", CloakOutboundAttachmentLimits.MaxFileBytes + 1,
                        _ => throw new InvalidOperationException("A file over Cloak's limits was read."))]);

            using (var download = await memory.AcquireAsync(95, TimeSpan.Zero, deadline.Token))
            {
                Assert.NotNull(download);
                var refused = await bridge.SendAsync(Delivery(10), deadline.Token);
                Assert.Equal(ChannelSendOutcome.Deferred, refused.Outcome);
                Assert.Empty(heldWhenRead);
                Assert.False(dispatched.Reader.TryRead(out _));
                Assert.Empty(Directory.EnumerateFiles(root, "*.outbound"));
                Assert.Equal(95, memory.HeldBytes);
            }

            var delivery = Delivery(10);
            var send = bridge.SendAsync(delivery, deadline.Token);
            Assert.Equal(delivery.Id, await dispatched.Reader.ReadAsync(deadline.Token));
            Assert.Equal(10, memory.HeldBytes);
            Assert.Equal([10L], heldWhenRead);
            await bridge.SetForumTargetsAsync([], deadline.Token);
            Assert.Equal(ChannelSendOutcome.Sent, (await send).Outcome);
            Assert.Equal(0, memory.HeldBytes);
            // Text alone holds nothing.
            var textDelivery = new ChannelDelivery(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "text");
            var text = bridge.SendAsync(textDelivery, deadline.Token);
            Assert.Equal(textDelivery.Id, await dispatched.Reader.ReadAsync(deadline.Token));
            await bridge.SetForumTargetsAsync([], deadline.Token);
            Assert.Equal(0, memory.HeldBytes);
            Assert.Equal(ChannelSendOutcome.Sent, (await text.WaitAsync(deadline.Token)).Outcome);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    // Core reads a send's files from its storage only when the send stages them. A file it can no longer read (a storage
    // failure, or a message deleted since the claim) sent nothing: the send is retryable, not failed, and the next claim
    // reads the delivery again.
    [Fact]
    public async Task ASendWhoseStoredFileCannotBeReadIsNotDispatchedAndStaysRetryable()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-unreadable-file-").FullName;
        var dispatched = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
        const string script = """
            const readline=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='send')emit({type:'test_dispatched',deliveryId:c.deliveryId});
            });
            """;
        var memory = new MediaMemoryGate(budgetBytes: 100);
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_dispatched") dispatched.Writer.TryWrite(value.GetProperty("deliveryId").GetGuid());
            return Task.CompletedTask;
        }, memory);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var result = await bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "attached",
                Attachments: [new("kept.bin", "file", "application/octet-stream", 4,
                        _ => Task.FromResult<Stream>(new MemoryStream(new byte[4], writable: false))),
                    new("gone.bin", "file", "application/octet-stream", 4,
                        _ => throw new ChannelAttachmentUnavailableException("The attached file 'gone.bin' is no longer stored.", retryable: true))]),
                deadline.Token);
            Assert.Equal(ChannelSendOutcome.Retryable, result.Outcome);
            Assert.Equal("The attached file 'gone.bin' is no longer stored.", result.Error);
            Assert.False(dispatched.Reader.TryRead(out _));
            Assert.Empty(Directory.EnumerateFiles(root, "*.outbound"));
            Assert.Equal(0, memory.HeldBytes);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    // A generated clip leads the message it is published with (docs/channels.md#generated-audio): the send command marks it
    // so the bridge sends it first, as its own message; every other file is not marked.
    [Fact]
    public async Task ASendMarksOnlyItsLeadingFilesForTheBridge()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-leading-file-").FullName;
        var sent = System.Threading.Channels.Channel.CreateUnbounded<string>();
        const string script = """
            const readline=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='send'){
                emit({type:'test_sent',files:JSON.stringify(c.attachments.map(a=>[a.fileName,a.leading]))});
                emit({type:'send_result',deliveryId:c.deliveryId,outcome:'sent',externalMessageId:'accepted'});}
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_sent") sent.Writer.TryWrite(value.GetProperty("files").GetString()!);
            return Task.CompletedTask;
        }, new MediaMemoryGate(budgetBytes: 100));
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            static Task<Stream> Bytes(CancellationToken _) => Task.FromResult<Stream>(new MemoryStream(new byte[3], writable: false));
            var result = await bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "Trumpets!",
                Attachments: [new("notes.txt", "file", "text/plain", 3, Bytes), new("music.ogg", "audio", "audio/ogg", 3, Bytes, Leading: true)]),
                deadline.Token);
            Assert.Equal(ChannelSendOutcome.Sent, result.Outcome);
            Assert.Equal("""[["notes.txt",false],["music.ogg",true]]""", await sent.Reader.ReadAsync(deadline.Token));
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    // A send waits up to 30 seconds for the media budget after the bridge took it among its pending sends, which a stopping
    // bridge settles as dispatched. One that stops or exits during the wait sent nothing: the send stays retryable, never
    // indeterminate (no retry) or failed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASendWaitingForTheMediaBudgetWhenTheBridgeStopsStaysRetryable(bool exits)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-media-wait-").FullName;
        var dispatched = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
        const string script = """
            const readline=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const c=JSON.parse(line);if(c.type==='stop'||c.type==='forum_targets')process.exit(0);
              if(c.type==='send')emit({type:'test_dispatched',deliveryId:c.deliveryId});
            });
            """;
        var memory = new MediaMemoryGate(budgetBytes: 100);
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_dispatched") dispatched.Writer.TryWrite(value.GetProperty("deliveryId").GetGuid());
            return Task.CompletedTask;
        }, memory);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var other = await memory.AcquireAsync(95, TimeSpan.Zero, deadline.Token);
            Assert.NotNull(other);
            // Everything before the wait is synchronous: this send is waiting once the call returns.
            var send = bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "attached",
                Attachments: [new("file.bin", "file", "application/octet-stream", 10,
                    _ => Task.FromResult<Stream>(new MemoryStream(new byte[10], writable: false)))]), deadline.Token);
            Assert.False(send.IsCompleted);
            if (exits)
            {
                // The process ends on its own; its media turn comes afterwards.
                await bridge.SetForumTargetsAsync([], deadline.Token);
                while (!bridge.HasExited) await Task.Delay(20, deadline.Token);
                other.Dispose();
            }
            else await bridge.DisposeAsync();
            var result = await send.WaitAsync(deadline.Token);
            Assert.Equal(ChannelSendOutcome.Retryable, result.Outcome);
            Assert.Equal("The Cloak bridge stopped before dispatch.", result.Error);
            Assert.False(dispatched.Reader.TryRead(out _));
            Assert.Empty(Directory.EnumerateFiles(root, "*.outbound"));
            other.Dispose();
            Assert.Equal(0, memory.HeldBytes);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AcceptedSendReceiptSurvivesArtifactFailureAndCleanupRetryDoesNotReplayTheSend()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-sent-cleanup-").FullName;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var countPath = Path.Combine(root, "fixture-send-count.txt");
        string? held = null;
        const string script = """
            const fs=require('node:fs');const readline=require('node:readline');let sends=0;
            const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='send'){
                sends++;fs.writeFileSync('fixture-send-count.txt',String(sends));const path=c.attachments[0].path;fs.unlinkSync(path);fs.mkdirSync(path);
                emit({type:'send_result',deliveryId:c.deliveryId,outcome:'sent',externalMessageId:'accepted'});
                emit({type:'observed',path,sends});
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "fatal") failed.TrySetResult();
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var result = await bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null),
                null, null, "one send", Attachments: [new("one.txt", "file", "text/plain", 1,
                    _ => Task.FromResult<Stream>(new MemoryStream([1])))]), deadline.Token);
            Assert.Equal(ChannelSendOutcome.Sent, result.Outcome);
            Assert.Equal("accepted", result.ExternalMessageId);
            await failed.Task.WaitAsync(deadline.Token);
            held = Assert.Single(Directory.EnumerateDirectories(root));
            Assert.False(bridge.IsAcceptingOperations);
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => bridge.DisposeAsync().AsTask());
            Directory.Delete(held);
            held = null;
            await bridge.DisposeAsync();
            Assert.Equal("1", await File.ReadAllTextAsync(countPath));
            File.Delete(countPath);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            // Cleanup fails immediately after the native receipt, before the
            // generic callback; no send retry or effects replay is performed.
        }
        finally
        {
            if (held is not null && Directory.Exists(held)) Directory.Delete(held);
            await bridge.DisposeAsync();
            if (File.Exists(countPath)) File.Delete(countPath);
            Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ManagedPersistenceFatalSettlesTheActualBlockedSdkOwnerWithoutCallerControlWrites(bool alreadyPublished, bool callbackFailure)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-persist-fatal-").FullName;
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        // This drives the actual SDK. Without it the bridge never reaches the blocked owner and the test only times out.
        var sdkFile = Path.Combine(repository, "src/Harness.CloakAdapter/node_modules/@cloak-software/bot-sdk/dist/index.js");
        Assert.True(File.Exists(sdkFile), $"Run npm ci in src/Harness.CloakAdapter first: {sdkFile} is missing.");
        var sdk = JsonSerializer.Serialize(new Uri(sdkFile).AbsoluteUri);
        var checkedModule = JsonSerializer.Serialize(new Uri(Path.Combine(repository, "src/Harness.CloakAdapter/keystore.mjs")).AbsoluteUri);
        var fatal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = $$$"""
            process.on('SIGTERM',()=>{});setInterval(()=>{},1000);
            (async()=>{const{KeyManager}=await import({{{sdk}}});const{createCheckedKeystore}=await import({{{checkedModule}}});
              let publications=0,baseline=0,writes=0;const runtime={{{JsonSerializer.Serialize(alreadyPublished)}}};
              const store=createCheckedKeystore({read:async()=>null,
                write:async()=>{if(runtime&&writes++===0)return;throw new Error('PRIVATE_FAULT_NOT_FOR_PUBLIC_DIAGNOSTICS')},describe:()=> 'owned fixture'},'ab',false,
                ()=>process.stdout.write(JSON.stringify({type:'fatal',category:'keystore_persistence_failed',publications:publications-baseline,
                  error:'Cloak canonical keystore persistence failed; authentication/readiness is unconfirmed.'})+'\n'));
              const signal={async initIdentity(){},setLocalUserId(){},exportIdentity(){return 'fixture private identity'},exportPeers(){return{}},importPeers(){}};
              const manager=new KeyManager({async request(){publications++;return[1]}},signal,{keystore:store,debug:true});
              await manager.ensureIdentityPublished('ab');
              if(runtime){baseline=publications;manager.setKey('target',Buffer.alloc(32),3);await manager.flush()}
              process.stdout.write('UNSAFE_RETURN');
            })().catch(()=>{process.exitCode=1});
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "fatal")
            {
                Assert.Equal(0, value.GetProperty("publications").GetInt32());
                fatal.TrySetResult();
                if (callbackFailure) throw new InvalidOperationException("Controlled account status callback failure.");
            }
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await fatal.Task.WaitAsync(deadline.Token);
            Assert.False(bridge.IsAcceptingOperations);
            // No test writes the private native control byte. The production
            // reader's owned finally must drive independent physical settlement.
            while (!bridge.ProcessSettlementConfirmed) await Task.Delay(10, deadline.Token);
            Assert.True(bridge.HasExited);
            await bridge.DisposeAsync();
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally { await bridge.DisposeAsync(); Directory.Delete(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledCallerDoesNotDeleteFilesStillOwnedByBridge(bool exitWithoutReceipt)
    {
        var mediaRoot = Directory.CreateTempSubdirectory("harness-cloak-lifecycle-").FullName;
        // The real supervisor reads this fake child's normal JSON protocol. A
        // second command releases the send; no timing/sleep assumption is used.
        const string fakeBridge = """
            import readline from 'node:readline';
            import fs from 'node:fs';
            const emit = value => process.stdout.write(JSON.stringify(value) + '\n');
            let pending;
            readline.createInterface({ input: process.stdin }).on('line', line => {
              const command = JSON.parse(line);
              if (command.type === 'stop') { process.exit(0); return; }
              if (command.type === 'send') {
                pending = command;
                emit({ type: 'test_staged', path: pending.attachments[0].path });
              } else if (command.type === 'forum_targets') {
                const content = fs.readFileSync(pending.attachments[0].path, 'utf8');
                emit({ type: 'test_read_after_cancellation', content });
                if (command.targets.length) {
                  process.stdout.write('', () => process.exit(0));
                } else {
                  emit({ type: 'send_result', deliveryId: pending.deliveryId,
                    outcome: 'sent', externalMessageId: 'persisted-native-message' });
                }
              }
            });
            """;
        var proof = new CloakSettlementFile(mediaRoot);
        proof.Initialize();
        var start = new ProcessStartInfo(native.ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = mediaRoot
        };
        start.ArgumentList.Add(proof.Path);
        start.ArgumentList.Add("node");
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add(fakeBridge);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var staged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readAfterCancellation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CloakBridgeProcess? bridge = null;
        try
        {
            var process = Process.Start(start) ?? throw new InvalidOperationException("Fake bridge did not start.");
            bridge = new CloakBridgeProcess(process, mediaRoot, value =>
            {
                switch (value.GetProperty("type").GetString())
                {
                    case "test_staged": staged.TrySetResult(value.GetProperty("path").GetString()!); break;
                    case "test_read_after_cancellation": readAfterCancellation.TrySetResult(value.GetProperty("content").GetString()!); break;
                    case "send_result": receipt.TrySetResult(); break;
                }
                return Task.CompletedTask;
            }, NullLogger.Instance, proof, new MediaMemoryGate());
            await bridge.WaitSupervisorReadyAsync(deadline.Token);
            bridge.StartReading();
            var bytes = Encoding.UTF8.GetBytes("attachment survives caller cancellation");
            var send = bridge.SendAsync(new ChannelDelivery(Guid.NewGuid(), "group", new("server", "channel", null),
                null, null, "attached", Attachments:
                [new("test.txt", "file", "text/plain", bytes.Length,
                    _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)))]), caller.Token);
            var path = await staged.Task.WaitAsync(deadline.Token);
            Assert.Equal(mediaRoot, Path.GetDirectoryName(path));
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
            Assert.True(File.Exists(path));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, deadline.Token));

            await bridge.SetForumTargetsAsync(exitWithoutReceipt
                ? [new CloakForumTarget("server", "exit-trigger")]
                : [], deadline.Token);
            Assert.Equal(Encoding.UTF8.GetString(bytes), await readAfterCancellation.Task.WaitAsync(deadline.Token));
            if (exitWithoutReceipt)
            {
                await process.WaitForExitAsync(deadline.Token);
                await bridge.DisposeAsync(); // joins reader cleanup after confirmed child exit
                bridge = null;
            }
            else
            {
                // The supervisor deletes spools before publishing this event.
                await receipt.Task.WaitAsync(deadline.Token);
            }
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.EnumerateFiles(mediaRoot, "*.outbound"));
        }
        finally
        {
            if (bridge is not null) await bridge.DisposeAsync();
            Directory.Delete(mediaRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledVoiceCallerRetainsOwnedAudioUntilCompletionOrExit(bool exitWithoutReceipt)
    {
        var parent = Directory.CreateTempSubdirectory("harness-cloak-voice-owned-").FullName;
        var account = Guid.NewGuid();
        var root = Path.Combine(parent, account.ToString("N"));
        Directory.CreateDirectory(root);
        var spools = Spools(parent);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const readline = require('node:readline');
            const fs = require('node:fs');
            const emit = value => process.stdout.write(JSON.stringify(value)+'\n');
            let pending;
            readline.createInterface({input:process.stdin}).on('line', line => {
              const c = JSON.parse(line);
              if (c.type === 'stop') { process.exit(0); return; }
              if (c.type === 'voice_play') {
                pending = c;
                emit({type:'test_staged'});
              } else if (c.type === 'forum_targets') {
                emit({type:'test_read', content:fs.readFileSync(pending.audioPath,'utf8')});
                if (c.targets.length) process.stdout.write('', () => process.exit(0));
                else emit({type:'voice_result', operationId:pending.operationId,
                  succeeded:true, session:{status:'disconnected'}});
              }
            });
            """;
        CloakBridgeProcess? bridge = StartFakeBridge(root, script, value =>
        {
            switch (value.GetProperty("type").GetString())
            {
                case "test_staged": staged.TrySetResult(); break;
                case "test_read": read.TrySetResult(value.GetProperty("content").GetString()!); break;
                case "voice_result": completed.TrySetResult(); break;
            }
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var path = Path.Combine(root, $"{Guid.NewGuid():N}.audio");
            await File.WriteAllTextAsync(path, "audio remains readable", deadline.Token);
            var playback = bridge.PlayOwnedAudioAsync(new("server", "channel"), spools.Reserve(account, path, ".audio", "N"), caller.Token);
            await staged.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => playback);
            Assert.True(File.Exists(path));
            spools.SweepOrphans(account);
            Assert.True(File.Exists(path), "Caller cancellation does not retire the native consumer's shared reservation.");
            await bridge.SetForumTargetsAsync(exitWithoutReceipt
                ? [new CloakForumTarget("server", "exit")]
                : [], deadline.Token);
            Assert.Equal("audio remains readable", await read.Task.WaitAsync(deadline.Token));
            if (exitWithoutReceipt)
            {
                await bridge.DisposeAsync(); // joins output-reader terminal cleanup
                bridge = null;
            }
            else await completed.Task.WaitAsync(deadline.Token);
            Assert.False(File.Exists(path));
            Assert.Equal(0, spools.OwnerCount);
        }
        finally
        {
            if (bridge is not null) await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
            Directory.Delete(parent);
        }
    }

    [Fact]
    public async Task HealthyVoiceCapacityRejectionDoesNotInterruptAnIndependentNativeTextReceipt()
    {
        var parent = Directory.CreateTempSubdirectory("harness-cloak-capacity-text-").FullName;
        var accountId = Guid.NewGuid();
        var root = Path.Combine(parent, accountId.ToString("N"));
        Directory.CreateDirectory(root);
        var settings = new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:MediaRootPath"] = parent }).Build());
        var spools = new CloakSpoolOwnership(settings);
        var queue = new ChannelVoiceIngressQueue(settings, spools);
        var account = new ChannelAccountContext(accountId, Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
        var owners = Enumerable.Range(0, CloakSpoolOwnership.MaximumOwners)
            .Select(_ => spools.Reserve(accountId, Path.Combine(root, $"{Guid.NewGuid():N}.audio"), ".audio", "N")).ToArray();
        var rejected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const fs=require('node:fs');const path=require('node:path');const crypto=require('node:crypto');
            const readline=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='send'){
                const audioPath=path.join(process.cwd(),crypto.randomUUID()+'.wav');fs.writeFileSync(audioPath,'audio');
                emit({type:'voice_utterance',eventKey:'voice:one',messageId:'one',scopeId:'server',conversationId:'voice',
                  userId:'speaker',audioPath,mediaType:'audio/wav'});
                emit({type:'send_result',deliveryId:c.deliveryId,outcome:'sent',externalMessageId:'independent-text'});
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "voice_utterance")
            {
                var utterance = CloakVoiceUtterance.Parse(value);
                Assert.False(queue.TryEnqueue(account, utterance));
                rejected.TrySetResult(utterance.AudioPath);
            }
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null), null, null, "independent text"), deadline.Token);
            Assert.Equal(ChannelSendOutcome.Sent, result.Outcome);
            Assert.Equal("independent-text", result.ExternalMessageId);
            Assert.False(File.Exists(await rejected.Task.WaitAsync(deadline.Token)));
            Assert.True(bridge.IsAcceptingOperations);
            Assert.False(spools.IsAccountClosed(accountId));
        }
        finally
        {
            await bridge.DisposeAsync();
            foreach (var owner in owners) owner.Finish();
            queue.CloseAndDiscardPending();
            Directory.Delete(root, recursive: true); Directory.Delete(parent);
        }
    }

    [Fact]
    public async Task PrecancelledVoicePlaybackConsumesAndDeletesOwnedFileWithoutLeakingSlots()
    {
        var parent = Directory.CreateTempSubdirectory("harness-cloak-voice-precancel-").FullName;
        var account = Guid.NewGuid();
        var root = Path.Combine(parent, account.ToString("N"));
        Directory.CreateDirectory(root);
        var spools = Spools(parent);
        const string script = """
            const readline = require('node:readline');
            readline.createInterface({input:process.stdin}).on('line', line => {
              const c = JSON.parse(line);
              if (c.type === 'stop') process.exit(0);
              if (c.type === 'voice_play') process.stdout.write(JSON.stringify({type:'voice_result',
                operationId:c.operationId, succeeded:true, session:{status:'disconnected'}})+'\n');
            });
            """;
        var bridge = StartFakeBridge(root, script, _ => Task.CompletedTask);
        try
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            for (var index = 0; index < 20; index++)
            {
                var path = Path.Combine(root, $"{Guid.NewGuid():N}.audio");
                await File.WriteAllTextAsync(path, "unused audio");
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    bridge.PlayOwnedAudioAsync(new("server", "channel"), spools.Reserve(account, path, ".audio", "N"), cancelled.Token));
                Assert.False(File.Exists(path));
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var last = Path.Combine(root, $"{Guid.NewGuid():N}.audio");
            await File.WriteAllTextAsync(last, "usable audio", deadline.Token);
            var lastSpool = spools.Reserve(account, last, ".audio", "N");
            var result = await bridge.PlayOwnedAudioAsync(new("server", "channel"), lastSpool, deadline.Token);
            await lastSpool.ConsumerCompletion.Task.WaitAsync(deadline.Token);
            Assert.Equal("disconnected", result.Session.Status);
            Assert.False(File.Exists(last));
            Assert.Equal(0, spools.OwnerCount);
        }
        finally
        {
            await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
            Directory.Delete(parent);
        }
    }

    // The bridge refuses to start without --expose-gc (bridge.test.mjs): it collects a download's SDK buffers before
    // reporting the download, so they are gone while Core still holds the download's media lease.
    [Fact]
    public void TheBridgeRunsWithGarbageCollectionExposedForItsDownloads()
    {
        var settings = new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Channels:Cloak:NodeExecutablePath"] = "/usr/local/bin/node",
            ["Channels:Cloak:BridgeScriptPath"] = "/app/CloakAdapter/bridge.mjs"
        }).Build());
        Assert.Equal(["/run/proof", "/usr/local/bin/node", "--expose-gc", "/app/CloakAdapter/bridge.mjs"],
            CloakBridgeLauncher.BridgeArguments("/run/proof", settings));
    }

    [Fact]
    public async Task ADownloadOpensItsDestinationOnceWithTheSpoolLength()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-download-length-").FullName;
        const string script = """
            const readline = require('node:readline');
            const fs = require('node:fs');
            const emit = value => process.stdout.write(JSON.stringify(value)+'\n');
            readline.createInterface({input:process.stdin}).on('line', line => {
              const c = JSON.parse(line);
              if (c.type === 'stop') { process.exit(0); return; }
              if (c.type === 'attachment_download') {
                fs.writeFileSync(c.operationId+'.attachment','spooled bytes');
                emit({type:'attachment_result', operationId:c.operationId,
                  succeeded:true, retryable:false, byteLength:13});
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, _ => Task.CompletedTask);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var destination = new MemoryStream();
            var lengths = new List<long>();
            await bridge.DownloadAttachmentAsync(new("file", "file.txt", "file", "text/plain", null,
                new("server", "channel", null)), length => { lengths.Add(length); return destination; }, deadline.Token);
            Assert.Equal([13L], lengths);
            Assert.Equal("spooled bytes"u8.ToArray(), destination.ToArray());
        }
        finally
        {
            await bridge.DisposeAsync();
            Assert.Empty(Directory.EnumerateFiles(root));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancelledDownloadRemovesFileProducedByLateBridgeCompletion()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-download-late-").FullName;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const readline = require('node:readline');
            const fs = require('node:fs');
            const emit = value => process.stdout.write(JSON.stringify(value)+'\n');
            let pending;
            readline.createInterface({input:process.stdin}).on('line', line => {
              const c = JSON.parse(line);
              if (c.type === 'stop') { process.exit(0); return; }
              if (c.type === 'attachment_download') {
                pending = c;
                emit({type:'test_started'});
              } else if (c.type === 'forum_targets') {
                fs.writeFileSync(pending.operationId+'.attachment','late');
                emit({type:'attachment_result', operationId:pending.operationId,
                  succeeded:true, retryable:false, byteLength:4});
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "test_started") started.TrySetResult();
            if (value.GetProperty("type").GetString() == "attachment_result") completed.TrySetResult();
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            using var destination = new MemoryStream();
            var download = bridge.DownloadAttachmentAsync(new("file", "file.txt", "file", "text/plain", 4,
                new("server", "channel", null)), _ => destination, caller.Token);
            await started.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            Assert.Empty(Directory.EnumerateFiles(root, "*.attachment"));
            await bridge.SetForumTargetsAsync([], deadline.Token);
            await completed.Task.WaitAsync(deadline.Token);
            Assert.Empty(Directory.EnumerateFiles(root, "*.attachment"));
            Assert.Equal(0, destination.Length);
        }
        finally
        {
            await bridge.DisposeAsync();
            Assert.Empty(Directory.EnumerateFiles(root));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void QuestionMapperPreservesOptionalCorrelation()
    {
        var question = Guid.NewGuid();
        Assert.Equal(question, CloakInboundMapper.Parse(Inbound("message", question.ToString())).QuestionId);
        Assert.Null(CloakInboundMapper.Parse(Inbound("message", null)).QuestionId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(123)]
    [InlineData(true)]
    public void QuestionMapperRejectsMalformedCorrelation(object question) =>
        Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(Inbound("message", question)));

    [Fact]
    public void QuestionMapperRejectsCorrelationOnCommands() =>
        Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(Inbound("command", Guid.NewGuid().ToString())));

    private static CloakSpoolOwnership Spools(string root) => new(new CloakAdapterSettings(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:MediaRootPath"] = root }).Build()));

    private static JsonElement Inbound(string kind, object? questionId) => JsonSerializer.SerializeToElement(new
    {
        eventKey = "interaction:one",
        kind,
        commandName = kind == "command" ? "stop" : null,
        conversationKind = "group",
        scopeId = "server",
        conversationId = "channel",
        userId = "user",
        messageId = "interaction:one",
        content = kind == "message" ? "1" : null,
        questionId
    });
}
