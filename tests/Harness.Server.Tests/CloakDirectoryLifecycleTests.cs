using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CloakBridgeLifecycleTests
{
    [Fact]
    public async Task PendingDirectoryReplyDoesNotBlockIndependentVoiceStatusOrStdinDispatch()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-directory-lane-").FullName;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const r=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');let directory;
            const data=c=>({scopeId:c.scopeId,observedAt:'2026-10-25T00:00:00Z',channels:[]});
            r.createInterface({input:process.stdin}).on('line',line=>{const c=JSON.parse(line);
              if(c.type==='stop')process.exit(0);
              if(c.type==='directory_channels'){directory=c;emit({type:'fixture_directory_started'});}
              if(c.type==='voice_status')emit({type:'voice_result',operationId:c.operationId,succeeded:true,session:{status:'disconnected'}});
              if(c.type==='forum_targets'&&directory){emit({type:'directory_result',operationId:directory.operationId,succeeded:true,retryable:false,data:data(directory)});directory=null;}
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "fixture_directory_started") started.TrySetResult();
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var directory = bridge.ReadDirectoryAsync("server", deadline.Token);
            await started.Task.WaitAsync(deadline.Token);
            var status = await bridge.ReadPlaybackSessionAsync(deadline.Token);
            Assert.Equal("disconnected", status.Status);
            Assert.False(directory.IsCompleted);
            await bridge.SetForumTargetsAsync([], deadline.Token);
            var result = await directory;
            Assert.Equal("server", result.ScopeId);
            Assert.Empty(result.Channels);
        }
        finally { await bridge.DisposeAsync(); Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CancelledDirectoryCallsRetainFourAdmissionsUntilTheirNativeRepliesSettle()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-directory-cancel-").FullName;
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            const r=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');let pending=[],open=false;
            const reply=c=>emit({type:'directory_result',operationId:c.operationId,succeeded:true,retryable:false,data:{scopeId:c.scopeId,observedAt:'2026-10-25T00:00:00Z',channels:[]}});
            r.createInterface({input:process.stdin}).on('line',line=>{const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='directory_channels'){if(open)reply(c);else{pending.push(c);if(pending.length===4)emit({type:'fixture_directory_full'});}}
              if(c.type==='forum_targets'){open=true;pending.forEach(reply);pending=[];emit({type:'fixture_directory_released'});}
            });
            """;
        var bridge = StartFakeBridge(root, script, value =>
        {
            if (value.GetProperty("type").GetString() == "fixture_directory_full") full.TrySetResult();
            if (value.GetProperty("type").GetString() == "fixture_directory_released") released.TrySetResult();
            return Task.CompletedTask;
        });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var caller = new CancellationTokenSource();
            var calls = Enumerable.Range(0, 4).Select(index => bridge.ReadDirectoryAsync($"server-{index}", caller.Token)).ToArray();
            await full.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            foreach (var call in calls) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => bridge.ReadDirectoryAsync("overflow", deadline.Token));
            await bridge.SetForumTargetsAsync([], deadline.Token);
            await released.Task.WaitAsync(deadline.Token);
            Assert.Empty((await bridge.ReadDirectoryAsync("next", deadline.Token)).Channels);
        }
        finally { await bridge.DisposeAsync(); Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("missingBoolean")]
    [InlineData("stringType")]
    [InlineData("unsupported")]
    public async Task DirectoryMetadataRejectsWrongScopeMissingFieldsCoercionAndUnsupportedTypeClaims(string mode)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-directory-schema-").FullName;
        var script = "const mode=" + JsonSerializer.Serialize(mode) + ";" + """
            const r=require('node:readline');const emit=x=>process.stdout.write(JSON.stringify(x)+'\n');
            r.createInterface({input:process.stdin}).on('line',line=>{const c=JSON.parse(line);if(c.type==='stop')process.exit(0);
              if(c.type==='directory_channels'){
                const row={nativeConversationId:'channel',name:'',kind:'text',nativeType:0,parentId:'parent',canBind:true,availabilityNote:null};
                if(mode==='missingBoolean')delete row.canBind;if(mode==='stringType')row.nativeType='0';
                if(mode==='unsupported')row.nativeType=2;
                emit({type:'directory_result',operationId:c.operationId,succeeded:true,retryable:false,data:{scopeId:mode==='scope'?'other':c.scopeId,observedAt:'2026-10-25T00:00:00Z',channels:[row]}});
              }
            });
            """;
        var bridge = StartFakeBridge(root, script, _ => Task.CompletedTask);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<ChannelProtocolException>(() => bridge.ReadDirectoryAsync("server", deadline.Token));
        }
        finally { await bridge.DisposeAsync(); Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DirectoryInputUsesTheSameBoundaryWhitespaceAsEcmaScript()
    {
        Assert.Equal("server", ChannelDirectoryInput.Normalize("\ufeff server \ufeff", "Scope", 500));
        Assert.Equal("\u0085Alice", ChannelDirectoryInput.Normalize("\u0085Alice", "Prefix", 256));
        Assert.Throws<ChannelManagementValidationException>(() => ChannelDirectoryInput.Normalize(" \ufeff ", "Prefix", 256));
        Assert.Throws<ChannelManagementValidationException>(() => ChannelDirectoryInput.Normalize("bad\0id", "Scope", 500));
    }
}
