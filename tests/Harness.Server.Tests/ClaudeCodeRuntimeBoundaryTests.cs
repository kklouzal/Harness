using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

[Collection("Process environment tests")]
public sealed class ClaudeCodeRuntimeBoundaryTests
{
    [Fact]
    public async Task CompletedNativeTurnExplicitlyClosesItsExactRedirectedReadDescriptors()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The descriptor oracle requires the declared Linux native host.");
        await using var fixture = new Fixture("pipe_receipt");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = fixture.ExecuteAsync(async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return new("Synthetic completed pipe receipt.", true);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var targets = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(fixture.Home, "pipe-targets")))!;
        Assert.Equal(2, targets.Distinct(StringComparer.Ordinal).Count());
        var before = OpenPipeTargets();
        Assert.All(targets, target => Assert.Contains(target, before));
        var noGc = false;
        Exception? primary = null;
        try
        {
            // Startup and fixture setup occur before this short diagnostic
            // region. Prevent a finalizer from concealing absent explicit
            // closure;32MiB covers only the tiny terminal/cleanup path. The
            // nonparallel collection excludes unrelated allocation/sampling.
            noGc = GC.TryStartNoGCRegion(32 * 1024 * 1024);
            Assert.True(noGc, "The explicit pipe-close oracle requires a supported bounded no-GC region.");
            release.SetResult();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
            var after = OpenPipeTargets();
            Assert.All(targets, target => Assert.DoesNotContain(target, after));
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            release.TrySetResult();
            // End also reports if the predeclared allocation bound was
            // exhausted; never silently accept a GC-masked observation.
            if (noGc)
            {
                try { GC.EndNoGCRegion(); }
                catch (Exception cleanupFailure) when (primary is not null)
                { throw new AggregateException(primary, cleanupFailure); }
            }
        }

        static HashSet<string> OpenPipeTargets()
        {
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var descriptor in Directory.EnumerateFiles("/proc/self/fd"))
            {
                try
                {
                    if (new FileInfo(descriptor).LinkTarget is { } target) targets.Add(target);
                }
                catch (FileNotFoundException) { /* A concurrently retired descriptor no longer exists. */ }
            }
            return targets;
        }
    }

    [Theory]
    [InlineData("missing_rpc_id")]
    [InlineData("object_rpc_id")]
    [InlineData("wrong_jsonrpc")]
    [InlineData("wrong_tool_id")]
    public async Task InvalidNativeDispatchIdentityCannotExecuteAHarnessTool(string mode)
    {
        await using var fixture = new Fixture(mode);
        var calls = 0;
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync((_, _) =>
        { calls++; return Task.FromResult(new HarnessToolResult("Should not execute.", true)); }));
        Assert.Equal(0, calls);
    }

    // Offered tools only, in the order written; a call the response broke off, and one nothing came of, is dropped.
    [Fact]
    public async Task ACallIsReportedAsTheModelWritesIt()
    {
        await using var fixture = new Fixture("written_calls");
        var pieces = new List<HarnessToolCallDelta>();
        await fixture.ExecuteAsync((_, _) => Task.FromResult(new HarnessToolResult("Not called.", true)),
            written: piece => { pieces.Add(piece); return ValueTask.CompletedTask; });
        Assert.Equal(
        [
            new(0, "toolu_a", "exec", ""), new(0, null, null, "{\"command\":"), new(0, null, null, "\"ls\"}"),
            new(0, null, null, "", Dropped: true),
            new(1, "toolu_b", "exec", ""), new(1, null, null, "{\"comm"), new(1, null, null, "", Dropped: true)
        ], pieces);
    }

    [Fact]
    public async Task PingIsAcknowledgedWhileMainToolCallbackIsSuspended()
    {
        await using var fixture = new Fixture("ping");
        HarnessTurnResult result;
        try
        {
            result = await fixture.ExecuteAsync(async (_, token) =>
            {
                while (!File.Exists(Path.Combine(fixture.Home, "ping-received"))) await Task.Delay(10, token);
                return new("Callback resumed after transport ping.", true);
            });
        }
        catch (Exception failure)
        {
            var trace = File.ReadAllText(Path.Combine(fixture.Home, "control-trace"));
            throw new InvalidOperationException("Synthetic native control trace:\n" + trace, failure);
        }
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    [Theory]
    [InlineData("outer_cancel")]
    [InlineData("inner_cancel")]
    public async Task NativeCancellationReachesTheOwnedCallbackBeforeItsResult(string mode)
    {
        await using var fixture = new Fixture(mode);
        var observed = false;
        var result = await fixture.ExecuteAsync(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { observed = true; }
            return new("Cancellation physically settled.", false);
        });
        Assert.True(observed);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    // Native cancels the call a checkpoint interrupt aborted; answering that cancellation
    // must not send the interrupt again (one request, one response).
    [Fact]
    public async Task CheckpointInterruptIsSentOnceDespiteLaterMcpMessages()
    {
        await using var fixture = new Fixture("checkpoint_cancel");
        var result = await fixture.ExecuteAsync((_, _) =>
            Task.FromResult(new HarnessToolResult("Checkpoint now.", true, ContextCheckpointRequested: true)));
        Assert.True(result.ContextCheckpoint);
        var interrupts = File.ReadAllLines(Path.Combine(fixture.Home, "control-trace"))
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Count(entry => entry.GetProperty("direction").GetString() == "harness"
                && entry.GetProperty("type").GetString() == "control_request"
                && entry.GetProperty("outer_id").GetString() == "checkpoint-interrupt");
        Assert.Equal(1, interrupts);
    }

    // --verbose echoes tool results (images are tens of MiB). Echoes Harness never
    // consumes do not count against the stream bound, so a turn with large tool results
    // completes instead of failing after its tools already ran.
    [Fact]
    public async Task LargeToolResultEchoesDoNotExhaustTheStreamBound()
    {
        await using var fixture = new Fixture("large_echo");
        var result = await fixture.ExecuteAsync((_, _) => Task.FromResult(new HarnessToolResult("Large result.", true)));
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    [Fact]
    public async Task FalseSuccessResultDoesNotCompleteTheHarnessTurn()
    {
        await using var fixture = new Fixture("false_success");
        // The failed turn still reports the usage its result frame carries, for billing.
        var usage = new List<HarnessTurnUsage>();
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync(usage: usage.Add));
        Assert.Equal(new HarnessTurnUsage(1, 1, 0, 0), Assert.Single(usage));
    }

    [Fact]
    public async Task TrailingMalformedOutputCannotBeDiscardedAfterASuccessFrame()
    {
        await using var fixture = new Fixture("trailing_malformed");
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync());
        Assert.False(fixture.Admission.IsQuarantined);
    }

    [Fact]
    public async Task MoreThanOneChannelOfTrailingInformationDrainsToRealEof()
    {
        await using var fixture = new Fixture("trailing_information");
        var result = await fixture.ExecuteAsync();
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.False(fixture.Admission.IsQuarantined);
    }

    [Fact]
    public async Task ParentExitWithAnOpenOwnedPipeQuarantinesInsteadOfTreatingCancellationAsEof()
    {
        await using var fixture = new Fixture("open_pipe");
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync());
        Assert.True(fixture.Admission.IsQuarantined);
        var started = File.ReadAllText(Path.Combine(fixture.Home, "started"));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => fixture.Runtime.ReadCatalogAsync(fixture.Provider, CancellationToken.None));
        Assert.Equal(started, File.ReadAllText(Path.Combine(fixture.Home, "started")));
        await fixture.StopOwnedDescendantAsync();
    }

    [Fact]
    public async Task CallerCancellationAfterParentExitCannotCloseAStillOwnedDescendantPipe()
    {
        await using var fixture = new Fixture("cancel_open_pipe");
        using var caller = new CancellationTokenSource();
        var operation = fixture.ExecuteAsync(cancellationToken: caller.Token);
        await fixture.WaitForParentExitAsync();
        caller.Cancel();
        var failure = await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => operation);
        Assert.IsType<AggregateException>(failure.InnerException);
        Assert.True(fixture.Admission.IsQuarantined);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => fixture.Runtime.ReadCatalogAsync(fixture.Provider, CancellationToken.None));
        await fixture.StopOwnedDescendantAsync();
    }

    [Fact]
    public async Task CancellationWhileNativeInitializationIsPendingJoinsTheStartedChild()
    {
        await using var fixture = new Fixture("cancel_start");
        using var caller = new CancellationTokenSource();
        var operation = fixture.ExecuteAsync(cancellationToken: caller.Token);
        var pid = await fixture.WaitForInitializationAsync();
        using var process = Process.GetProcessById(pid);
        caller.Cancel();
        await Assert.ThrowsAsync<ClaudeCodeStreamCancellation>(() => operation);
        Assert.True(process.HasExited);
        Assert.False(fixture.Admission.IsQuarantined);
        Assert.NotEmpty(await fixture.Runtime.GetContinuationScopeAsync(fixture.Provider, CancellationToken.None));
    }

    [Fact]
    public async Task UnqualifiedStartFailureRetainsUncertainOwnershipAndRejectsReplacement()
    {
        var home = Path.Combine(Path.GetTempPath(), "harness-claude-unresolved-start-" + Guid.NewGuid().ToString("N"));
        var admission = new ClaudeCodeAccountAdmission();
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Unresolved native launch", "claude-code", null,
            "sonnet", TimeSpan.FromSeconds(5), true, 0);
        var runtime = new ClaudeCodeRuntime(new(Path.Combine(home, "missing-native"), home, ClaudeCodeSettings.DefaultRequiredVersion),
            new ClaudeCodeRuntimeTests.FixtureAccount(), admission);
        try
        {
            var failure = await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => runtime.ExecuteAsync(provider,
                new([HarnessMessage.User("Must not infer.")], provider.Model), CancellationToken.None));
            Assert.IsType<AggregateException>(failure.InnerException);
            Assert.True(admission.IsQuarantined);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => runtime.ReadCatalogAsync(provider, CancellationToken.None));
            await Assert.ThrowsAsync<AggregateException>(() => runtime.DisposeAsync().AsTask());
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    [Fact]
    public async Task PinnedRuntimeCanAssociateAChildBeforeStartThrowsFromRedirectConstruction()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Native ownership oracle requires Linux.");
        using var process = new Process
        {
            StartInfo = new("/usr/bin/python3")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new FailingDecoderEncoding(),
                ArgumentList = { "-c", "import time; time.sleep(60)" }
            }
        };
        try
        {
            Assert.Throws<IOException>(() => { process.Start(); });
            Assert.True(process.Id > 0);
            Assert.False(process.HasExited);
        }
        finally
        {
            var associated = false;
            try { _ = process.Id; associated = true; }
            catch (InvalidOperationException missingAssociation) when (missingAssociation is not ObjectDisposedException) { }
            if (associated)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class FailingDecoderEncoding : UTF8Encoding
    {
        public override Decoder GetDecoder() => throw new IOException("Synthetic post-spawn redirect construction failure.");
    }

    [Fact]
    public async Task PendingAndUnresolvedAuthenticationBlockFreshExecutionAndContinuationScopes()
    {
        await using var fixture = new Fixture("normal");
        using (await fixture.Admission.AcquireExclusiveAsync(CancellationToken.None))
        { fixture.Admission.BeginManagedLogin(); fixture.Admission.LeaveManagedLoginUnresolved(); }
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => fixture.Runtime.GetContinuationScopeAsync(fixture.Provider, CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => fixture.ExecuteAsync());
        Assert.False(File.Exists(Path.Combine(fixture.Home, "started")));
        Assert.NotEmpty((await fixture.Runtime.ReadCatalogAsync(fixture.Provider, CancellationToken.None)).Models);
    }

    // The fault: Claude Code writes its API error as a message under no model, which failed as an unexpected model switch.
    [Fact]
    public async Task AUsageLimitIsSaidInClaudeCodesWordsWithTheTimeItResets()
    {
        await using var fixture = new Fixture("usage_limit");
        var failure = await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync());
        Assert.Equal("Claude Code: Limit reached.", failure.Message);
        Assert.Null(failure.PartialTurn.Content);
        var limit = Assert.IsType<NativeRateLimitException>(NativeRateLimitException.Find(failure));
        Assert.InRange(limit.RetryAfter!.Value, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }

    [Theory]
    [InlineData("partial_blocks")]
    [InlineData("partial_success")]
    public async Task FailedNativeStreamPreservesEveryUncommittedCompletedBlock(string mode)
    {
        await using var fixture = new Fixture(mode);
        var failure = await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync());
        Assert.Equal("firstlast", failure.PartialTurn.Content);
        Assert.Equal("reason", failure.PartialTurn.ReasoningContent);
    }

    [Theory]
    [InlineData("durable_partial")]
    [InlineData("durable_partial_success")]
    public async Task AlreadyDurableAssistantPrefixIsExcludedFromAFailedNativePartial(string mode)
    {
        await using var fixture = new Fixture(mode);
        var accepted = new List<HarnessOutputItem>();
        var request = new HarnessTurnRequest([HarnessMessage.User("Synthetic partial stream.")], fixture.Provider.Model,
            OutputCompletedCallback: (output, _) => { accepted.AddRange(output); return Task.CompletedTask; });
        var failure = await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.Runtime.ExecuteAsync(fixture.Provider, request, CancellationToken.None));
        Assert.Equal("first", Assert.Single(accepted).Content);
        Assert.Equal("last", failure.PartialTurn.Content);
    }

    // Thinking whose text the API omits is a block with only a signature; blank text can precede the answer. Neither is a
    // message: saving one would break the run (reasoning content is at least one byte) or show an empty reply.
    [Fact]
    public async Task ABlockWithoutTextCompletesTheTurnWithoutADurableOutput()
    {
        await using var fixture = new Fixture("blank_blocks");
        var accepted = new List<HarnessOutputItem>();
        var request = new HarnessTurnRequest([HarnessMessage.User("Synthetic omitted thinking.")], fixture.Provider.Model,
            OutputCompletedCallback: (output, _) => { accepted.AddRange(output); return Task.CompletedTask; });
        var result = await fixture.Runtime.ExecuteAsync(fixture.Provider, request, CancellationToken.None);
        Assert.Equal(new HarnessOutputItem(false, "answer"), Assert.Single(accepted));
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Empty(result.OrderedOutput!);
    }

    [Fact]
    public async Task AReportedSuccessCannotDiscardAnActiveUncommittedContentBlock()
    {
        await using var fixture = new Fixture("active_partial_success");
        var failure = await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync());
        Assert.Equal("first", failure.PartialTurn.Content);
    }

    [Fact]
    public async Task AContentBlockDeltaWithoutATypeFailsWithoutTreatingMessageDeltaAsContent()
    {
        await using var fixture = new Fixture("missing_delta_type");
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.ExecuteAsync());
    }

    [Fact]
    public async Task OversizedStreamDeltasFailBeforeTheUiCallbackReceivesThem()
    {
        await using var fixture = new Fixture("oversized_delta");
        var count = 0;
        var request = new HarnessTurnRequest([HarnessMessage.User("Synthetic oversize stream.")], fixture.Provider.Model,
            ContentDeltaCallback: _ => { count++; return ValueTask.CompletedTask; });
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.Runtime.ExecuteAsync(fixture.Provider, request, CancellationToken.None));
        Assert.Equal(0, count);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal string Home { get; }
        internal ClaudeCodeAccountAdmission Admission { get; } = new();
        internal ClaudeCodeRuntime Runtime { get; }
        internal ProviderConfig Provider { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Native protocol fixture", "claude-code", null,
            "probe-model", TimeSpan.FromSeconds(10), true, 0);
        private readonly string _directory;

        internal Fixture(string mode)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Native fixture requires Linux.");
            _directory = Path.Combine(Path.GetTempPath(), "harness-claude-boundary-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Home = Path.Combine(_directory, "home");
            var executable = Path.Combine(_directory, "native-fixture");
            File.WriteAllText(executable, Script.Replace("MODE_LITERAL", JsonSerializer.Serialize(mode), StringComparison.Ordinal)
                .Replace("NATIVE_VERSION", ClaudeCodeSettings.NativeVersion, StringComparison.Ordinal));
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Runtime = new(new(executable, Home, ClaudeCodeSettings.DefaultRequiredVersion), new ClaudeCodeRuntimeTests.FixtureAccount(), Admission);
        }

        internal Task<HarnessTurnResult> ExecuteAsync(Func<HarnessToolInvocation, CancellationToken, Task<HarnessToolResult>>? callback = null,
            CancellationToken cancellationToken = default, Action<HarnessTurnUsage>? usage = null, Func<HarnessToolCallDelta, ValueTask>? written = null) =>
            Runtime.ExecuteAsync(Provider, new([HarnessMessage.User("Synthetic protocol boundary.")], Provider.Model,
                Tools: callback is null ? null : [HarnessToolCatalog.All[0]], OrderedToolCallback: callback,
                UsageUpdatedCallback: usage, ToolCallDeltaCallback: written), cancellationToken);

        internal async Task WaitForParentExitAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var path = Path.Combine(Home, "parent-pid");
            // The file is there a moment before its content.
            int pid;
            while (!File.Exists(path) || !File.Exists(Path.Combine(Home, "child-pid"))
                || !int.TryParse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture, out pid)) await Task.Delay(10, timeout.Token);
            try
            {
                using var process = Process.GetProcessById(pid);
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (ArgumentException) { }
        }

        internal async Task<int> WaitForInitializationAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var path = Path.Combine(Home, "initialization-received");
            while (!File.Exists(path)) await Task.Delay(10, timeout.Token);
            return int.Parse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture);
        }

        internal async Task StopOwnedDescendantAsync()
        {
            var path = Path.Combine(Home, "child-pid");
            if (!File.Exists(path)) return;
            var pid = int.Parse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (ArgumentException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await StopOwnedDescendantAsync();
            await Runtime.DisposeAsync();
            Directory.Delete(_directory, true);
        }

        private const string Script = """
#!/usr/bin/python3
import os,sys,json,time,uuid
from pathlib import Path
mode=MODE_LITERAL
home=Path(os.environ['HOME'])
(home/'started').open('a').write('started\n')
(home/'pipe-targets').write_text(json.dumps([os.readlink('/proc/self/fd/1'),os.readlink('/proc/self/fd/2')]))
sid=next((a.split('=',1)[1] for a in sys.argv if a.startswith('--session-id=')),'00000000-0000-0000-0000-000000000001')
trace_count=0
def trace(v,direction):
 global trace_count
 if trace_count>=32:return
 trace_count+=1
 r=v.get('request',{})
 m=r.get('message',{})
 (home/'control-trace').open('a').write(json.dumps({'direction':direction,'type':v.get('type'),'outer_id':v.get('request_id',v.get('response',{}).get('request_id')),'method':m.get('method'),'rpc_id':m.get('id')})+'\n')
def out(v):
 trace(v,'native')
 print(json.dumps(v),flush=True)
def result(error=False): out({'type':'result','subtype':'success','is_error':error,'uuid':str(uuid.uuid4()),'session_id':sid,'usage':{'input_tokens':1,'output_tokens':1,'cache_read_input_tokens':0,'cache_creation_input_tokens':0}})
def mcp(outer,method,params=None,rpcid=None):
 m={'jsonrpc':'2.0','method':method}
 if params is not None:m['params']=params
 if rpcid is not None:m['id']=rpcid
 return {'type':'control_request','request_id':outer,'request':{'subtype':'mcp_message','server_name':'harness','message':m}}
for line in sys.stdin:
 x=json.loads(line)
 trace(x,'harness')
 if mode=='checkpoint_cancel' and x.get('type')=='control_request' and x['request']['subtype']=='interrupt':
  out({'type':'control_response','response':{'subtype':'success','request_id':x['request_id'],'response':{}}})
  continue
 if x.get('type')=='control_request' and x['request']['subtype']=='initialize':
  if mode=='cancel_start':
   (home/'initialization-received').write_text(str(os.getpid()))
   time.sleep(60)
   os._exit(0)
  out({'type':'control_response','response':{'subtype':'success','request_id':x['request_id'],'response':{'claude_code_version':'NATIVE_VERSION','models':[{'value':'probe-model','resolvedModel':'probe-model','displayName':'Fixture','description':'Synthetic known model'}]}}})
 elif x.get('type')=='user':
  if mode in ['partial_blocks','partial_success','durable_partial','durable_partial_success','active_partial_success','missing_delta_type','oversized_delta']:
   pieces=[('text','first'),('thinking','reason'),('text','last')] if mode in ['partial_blocks','partial_success'] else [('text','first'),('text','last')]
   if mode=='missing_delta_type':
    out({'type':'stream_event','event':{'type':'content_block_delta','delta':{'text':'invalid'}}})
   elif mode=='oversized_delta':
    out({'type':'stream_event','event':{'type':'content_block_start','content_block':{'type':'text','text':''}}})
    out({'type':'stream_event','event':{'type':'content_block_delta','delta':{'type':'text_delta','text':'x'*1048577}}})
   else:
    for index,(kind,text) in enumerate(pieces):
     out({'type':'stream_event','event':{'type':'content_block_start','index':index,'content_block':{'type':kind}}})
     out({'type':'stream_event','event':{'type':'content_block_delta','index':index,'delta':{'type':'text_delta' if kind=='text' else 'thinking_delta','text' if kind=='text' else 'thinking':text}}})
     if mode=='active_partial_success':break
     out({'type':'stream_event','event':{'type':'content_block_stop','index':index}})
     if mode in ['durable_partial','durable_partial_success'] and index==0:out({'type':'assistant','uuid':str(uuid.uuid4()),'parent_tool_use_id':None,'message':{'model':'probe-model','content':[{'type':'text','text':text}]}})
   if mode in ['partial_success','durable_partial_success','active_partial_success']:result()
   os._exit(0)
  elif mode=='blank_blocks':
   for index,(kind,text) in enumerate([('thinking',''),('text','\n\n'),('text','answer')]):
    out({'type':'stream_event','event':{'type':'content_block_start','index':index,'content_block':{'type':kind}}})
    if text:out({'type':'stream_event','event':{'type':'content_block_delta','index':index,'delta':{'type':'text_delta','text':text}}})
    else:out({'type':'stream_event','event':{'type':'content_block_delta','index':index,'delta':{'type':'signature_delta','signature':'synthetic'}}})
    out({'type':'stream_event','event':{'type':'content_block_stop','index':index}})
    out({'type':'assistant','uuid':str(uuid.uuid4()),'parent_tool_use_id':None,'message':{'model':'probe-model','content':[{'type':kind,kind:text}]}})
   result()
  elif mode=='written_calls':
   def event(kind,**fields):out({'type':'stream_event','event':{'type':kind,**fields}})
   def call(index,cid,name,pieces):
    event('content_block_start',index=index,content_block={'type':'tool_use','id':cid,'name':name,'input':{}})
    for piece in pieces:event('content_block_delta',index=index,delta={'type':'input_json_delta','partial_json':piece})
   event('message_start',message={'id':'msg_1'})
   call(0,'toolu_a','mcp__harness__exec',['','{"command":','"ls"}'])
   event('content_block_stop',index=0)
   call(1,'toolu_other','Bash',['{}'])
   event('content_block_stop',index=1)
   event('message_stop')
   event('message_start',message={'id':'msg_2'})
   call(0,'toolu_b','mcp__harness__exec',['{"comm'])
   event('message_stop')
   result()
  elif mode=='false_success':result(True)
  elif mode=='usage_limit':
   out({'type':'rate_limit_event','uuid':str(uuid.uuid4()),'session_id':sid,'rate_limit_info':{'status':'rejected','resetsAt':int(time.time())+600}})
   out({'type':'assistant','uuid':str(uuid.uuid4()),'parent_tool_use_id':None,'error':'rate_limit','message':{'model':'<synthetic>','content':[{'type':'text','text':'Limit reached.'}]}})
   out({'type':'result','subtype':'success','is_error':True,'api_error_status':429,'result':'Limit reached.','uuid':str(uuid.uuid4()),'session_id':sid,'usage':{'input_tokens':0,'output_tokens':0,'cache_read_input_tokens':0,'cache_creation_input_tokens':0}})
  elif mode in ['trailing_malformed','trailing_information','open_pipe','cancel_open_pipe','normal']:
   if mode in ['open_pipe','cancel_open_pipe']:
    child=os.fork()
    if child==0:
     (home/'child-pid').write_text(str(os.getpid()))
     time.sleep(60)
     os._exit(0)
    (home/'parent-pid').write_text(str(os.getpid()))
   if mode=='cancel_open_pipe':os._exit(0)
   result()
   if mode=='trailing_malformed':print('{invalid json}',flush=True)
   if mode=='trailing_information':
    for i in range(100):out({'type':'system','subtype':'fixture-information','index':i})
   if mode=='open_pipe':os._exit(0)
  else:
   out({'type':'assistant','uuid':str(uuid.uuid4()),'parent_tool_use_id':None,'message':{'model':'probe-model','content':[{'type':'tool_use','id':'toolu_fixture','name':'mcp__harness__exec','input':{}}]}})
   q=mcp('tool','tools/call',{'name':'exec','arguments':{},'_meta':{'claudecode/toolUseId':'foreign' if mode=='wrong_tool_id' else 'toolu_fixture'}},1)
   if mode=='missing_rpc_id':q['request']['message'].pop('id')
   if mode=='object_rpc_id':q['request']['message']['id']={}
   if mode=='wrong_jsonrpc':q['request']['message']['jsonrpc']='1.0'
   out(q)
   if mode=='ping':out(mcp('ping','ping',rpcid=2))
   if mode=='outer_cancel':out({'type':'control_cancel_request','request_id':'tool'})
   if mode=='inner_cancel':out(mcp('cancel','notifications/cancelled',{'requestId':1}))
 elif x.get('type')=='control_response':
  if x['response']['request_id']=='ping':(home/'ping-received').write_text('received')
  elif x['response']['request_id']=='tool':
   if mode=='checkpoint_cancel':out(mcp('cancel2','notifications/cancelled',{'requestId':1}))
   elif mode=='large_echo':
    echo='x'*(1<<20)
    for i in range(72):print(json.dumps({'type':'user','message':{'role':'user','content':[{'type':'tool_result','tool_use_id':'toolu_fixture','content':echo}]}}),flush=True)
    result()
   else:result()
  elif x['response']['request_id']=='cancel2':result()
""";
    }
}
