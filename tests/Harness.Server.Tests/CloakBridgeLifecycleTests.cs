using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakBridgeLifecycleTests
{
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
            Assert.Empty(Directory.EnumerateFiles(root));
            var sent = await bridge.SendAsync(new(Guid.NewGuid(), "group", new("server", "channel", null),
                null, null, "still has capacity"), deadline.Token);
            Assert.Equal(ChannelSendOutcome.Sent, sent.Outcome);
            Assert.Equal("confirmed", sent.ExternalMessageId);
        }
        finally
        {
            await bridge.DisposeAsync();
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
            Assert.False(failure is OperationCanceledException, "Writer must finish after child termination, not outlive the test deadline.");
        }
        finally
        {
            if (bridge is not null) await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static CloakBridgeProcess StartFakeBridge(string root, string script, Func<JsonElement, Task> onEvent)
    {
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root
        };
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add(script);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Fake bridge did not start.");
        var bridge = new CloakBridgeProcess(process, root, onEvent, NullLogger.Instance);
        bridge.StartReading();
        return bridge;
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
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = mediaRoot
        };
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
            }, NullLogger.Instance);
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
        var root = Directory.CreateTempSubdirectory("harness-cloak-voice-owned-").FullName;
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
            var path = Path.Combine(root, "voice.audio");
            await File.WriteAllTextAsync(path, "audio remains readable", deadline.Token);
            var playback = bridge.PlayOwnedAudioAsync(new("server", "channel"), path, caller.Token);
            await staged.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => playback);
            Assert.True(File.Exists(path));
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
        }
        finally
        {
            if (bridge is not null) await bridge.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrecancelledVoicePlaybackConsumesAndDeletesOwnedFileWithoutLeakingSlots()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-voice-precancel-").FullName;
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
                var path = Path.Combine(root, $"{index}.audio");
                await File.WriteAllTextAsync(path, "unused audio");
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    bridge.PlayOwnedAudioAsync(new("server", "channel"), path, cancelled.Token));
                Assert.False(File.Exists(path));
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var last = Path.Combine(root, "last.audio");
            await File.WriteAllTextAsync(last, "usable audio", deadline.Token);
            var result = await bridge.PlayOwnedAudioAsync(new("server", "channel"), last, deadline.Token);
            Assert.Equal("disconnected", result.Status);
            Assert.False(File.Exists(last));
        }
        finally
        {
            await bridge.DisposeAsync();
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
                new("server", "channel", null)), destination, caller.Token);
            await started.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            Assert.Empty(Directory.EnumerateFiles(root));
            await bridge.SetForumTargetsAsync([], deadline.Token);
            await completed.Task.WaitAsync(deadline.Token);
            Assert.Empty(Directory.EnumerateFiles(root, "*.attachment"));
            Assert.Equal(0, destination.Length);
        }
        finally
        {
            await bridge.DisposeAsync();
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
        Assert.Throws<ChannelProtocolException>(() => CloakInboundMapper.Parse(Inbound("cancel", Guid.NewGuid().ToString())));

    private static JsonElement Inbound(string kind, object? questionId) => JsonSerializer.SerializeToElement(new
    {
        eventKey = "interaction:one",
        kind,
        conversationKind = "group",
        scopeId = "server",
        conversationId = "channel",
        userId = "user",
        messageId = "interaction:one",
        content = kind == "message" ? "1" : null,
        questionId
    });
}
