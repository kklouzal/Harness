using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CloakBridgeLifecycleTests
{
    [Fact]
    public async Task UnconfirmedMediaCleanupRequiresPhysicalProcessSettlementBeforeFileRetirement()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-media-unconfirmed-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "captures"));
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const fs=require('node:fs'),path=require('node:path'),readline=require('node:readline');
            const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const command=JSON.parse(line);
              if(command.type==='stop') process.exit(0);
              if(command.type==='media_capture') {
                const output=path.join(process.cwd(),'captures',command.operationId+'.png');
                fs.writeFileSync(output,'native cleanup not confirmed');
                emit({type:'capture_started',path:output});
                emit({type:'media_result',operationId:command.operationId,succeeded:false,nativeSettled:false,error:'Native reader cleanup was not confirmed.'});
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "capture_started") started.TrySetResult(value.GetProperty("path").GetString()!);
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var capture = bridge.CaptureMediaAsync(new("server", "room"), new(Mode: "image", UserId: "user", PublicationId: "pub"), deadline.Token);
            var path = await started.Task.WaitAsync(deadline.Token);
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => capture);
            Assert.True(bridge.ProcessSettlementConfirmed);
            Assert.False(File.Exists(path));
        }
        finally { await bridge.DisposeAsync(); Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MediaCancellationAndUnknownReceiptsRetainNativeOutputUntilMatchingSettlement()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-media-cancel-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "captures"));
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unknown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = """
            const fs=require('node:fs'),path=require('node:path'),readline=require('node:readline');
            let capture,output;
            const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            readline.createInterface({input:process.stdin}).on('line',line=>{
              const command=JSON.parse(line);
              if(command.type==='stop') process.exit(0);
              if(command.type==='media_capture') {
                capture=command; output=path.join(process.cwd(),'captures',command.operationId+'.png');
                fs.writeFileSync(output,'native writer still owns this file');
                emit({type:'capture_started',path:output});
                emit({type:'media_result',operationId:'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',succeeded:true,result:{files:[{path:output}]}});
              }
              if(command.type==='media_cancel') emit({type:'cancel_requested'});
              if(command.type==='forum_targets') emit({type:'media_result',operationId:capture.operationId,succeeded:false,nativeSettled:true,error:'Capture cancelled after native writer joined.'});
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            switch (value.GetProperty("type").GetString())
            {
                case "capture_started": started.TrySetResult(value.GetProperty("path").GetString()!); break;
                case "cancel_requested": cancelled.TrySetResult(); break;
                case "media_result" when value.GetProperty("operationId").GetString() == "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa": unknown.TrySetResult(); break;
                case "media_result": settled.TrySetResult(); break;
            }
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var capture = bridge.CaptureMediaAsync(new("server", "room"), new(Mode: "image", UserId: "user", PublicationId: "pub"), caller.Token);
            var path = await started.Task.WaitAsync(deadline.Token);
            await unknown.Task.WaitAsync(deadline.Token);
            Assert.True(File.Exists(path));
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
            await cancelled.Task.WaitAsync(deadline.Token);
            Assert.True(File.Exists(path));
            await bridge.SetForumTargetsAsync([], deadline.Token);
            await settled.Task.WaitAsync(deadline.Token);
            Assert.False(File.Exists(path));
        }
        finally { await bridge.DisposeAsync(); Directory.Delete(root, recursive: true); }
    }
}
